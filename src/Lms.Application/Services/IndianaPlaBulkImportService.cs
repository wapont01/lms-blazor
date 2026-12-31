using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lms.Application.Data;
using Lms.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.VisualBasic.FileIO;

namespace Lms.Application.Services;

public sealed record IndianaPlaRow(
    long SourceRowNumber, string LicenseNumber, string PublishedName, string SourceLicenseType,
    string SourceStatus, DateOnly? OriginalIssueDate, DateOnly? Expiration, string SourceFile,
    int SourceRow, string SourceId, string? HoldReason, string[] Fields);

/// <summary>One "Related Licenses" entry printed on an accepted licensee's official PLA detail page.</summary>
public sealed record IndianaPlaRelation(
    long SourceRowNumber, string LicenseNumber, string RelatedLicenseNumber, string RelatedName,
    string RelatedLicenseType, string RelatedStatus, string Relationship, string[] Fields);

public sealed record IndianaPlaFirm(
    string LicenseNumber, string LegalName, string? TradeName, string SourceLicenseType, string Status,
    string? QualifyingBrokerName);

public sealed record IndianaPlaFirmLink(int Firm, int Licensee, bool IsManager);

public sealed record IndianaPlaFirms(IReadOnlyList<IndianaPlaFirm> Firms, IReadOnlyList<IndianaPlaFirmLink> Links);

public sealed class IndianaPlaBulkImportService(ApplicationDbContext db)
{
    public const string State = "Indiana";
    public const string ParserVersion = "indiana-pla-partitioned-review-v2";
    public const string SourcePage = "https://mylicense.in.gov/EVerification/Search.aspx";
    public const string CandidatesFile = "indiana-candidates.csv";
    public const string HoldsFile = "indiana-holds.csv";
    public const string RelationsFile = "indiana-related-licenses.csv";
    public static readonly string[] CandidateHeaders =
    [
        "LicenseNumber", "PublishedName", "SourceLicenseType", "SourceStatus",
        "OriginalIssueDate", "Expiration", "SourceFile", "SourceRow", "SourceId"
    ];
    public static readonly string[] HoldHeaders = [.. CandidateHeaders, "HoldReason"];
    public static readonly string[] RelationHeaders =
    [
        "LicenseNumber", "RelatedLicenseNumber", "RelatedName", "RelatedLicenseType", "RelatedStatus",
        "Relationship"
    ];
    /// <summary>PLA license types that are firm/office licenses rather than individual credentials.</summary>
    public static readonly IReadOnlySet<string> FirmLicenseTypes = new HashSet<string>(StringComparer.Ordinal)
    {
        "Real Estate Broker Company", "Real Estate Professional Corp", "Real Estate Branch Office"
    };
    private static readonly HashSet<string> ManagerRelationships = new(StringComparer.Ordinal)
        { "Manager", "Branch Manager" };
    private static readonly HashSet<string> FirmRelationships = new(StringComparer.Ordinal)
        { "Employer/Employee", "Manager", "Branch Manager" };
    public static IReadOnlyList<FloridaBulkFileDefinition> Definitions { get; } =
    [
        new(CandidatesFile, CandidatesFile, CandidateHeaders.Length) { SourceUrl = SourcePage },
        new(HoldsFile, HoldsFile, HoldHeaders.Length) { SourceUrl = SourcePage },
        new(RelationsFile, RelationsFile, RelationHeaders.Length) { SourceUrl = SourcePage }
    ];

    public static long CheckFile(string path, string fileName, CancellationToken ct = default,
        Action<long>? progress = null) => fileName == RelationsFile
            ? ReadRelations(path, ct, progress).Count
            : ReadRows(path, fileName, ct, progress).Count;

    public static List<IndianaPlaRelation> ReadRelations(string path, CancellationToken ct = default,
        Action<long>? progress = null)
    {
        var records = new List<IndianaPlaRelation>();
        using var parser = new TextFieldParser(path, new UTF8Encoding(false, true), true)
        {
            TextFieldType = FieldType.Delimited, HasFieldsEnclosedInQuotes = true, TrimWhiteSpace = false
        };
        parser.SetDelimiters(",");
        try
        {
            if (parser.EndOfData || !parser.ReadFields()!.SequenceEqual(RelationHeaders))
                throw new InvalidDataException($"Indiana {RelationsFile} header changed.");
            long rowNumber = 1;
            while (!parser.EndOfData)
            {
                ct.ThrowIfCancellationRequested();
                var fields = parser.ReadFields()!;
                rowNumber++;
                if (fields.Length != RelationHeaders.Length || rowNumber > 2_000_000)
                    throw new InvalidDataException($"Indiana {RelationsFile} row {rowNumber} has invalid columns.");
                records.Add(new(rowNumber, Required(fields[0], 40, "related licensee", rowNumber).ToUpperInvariant(),
                    Required(fields[1], 40, "related license number", rowNumber).ToUpperInvariant(),
                    Required(fields[2], 200, "related name", rowNumber),
                    Required(fields[3], 120, "related license type", rowNumber),
                    Required(fields[4], 40, "related status", rowNumber),
                    Required(fields[5], 80, "relationship", rowNumber), fields));
                if ((rowNumber - 1) % 5_000 == 0) progress?.Invoke(rowNumber - 1);
            }
            progress?.Invoke(rowNumber - 1);
        }
        catch (MalformedLineException ex) { throw new InvalidDataException($"Malformed Indiana {RelationsFile} CSV.", ex); }
        catch (DecoderFallbackException ex) { throw new InvalidDataException($"Indiana {RelationsFile} must be UTF-8.", ex); }
        if (records.Count == 0) throw new InvalidDataException($"Indiana {RelationsFile} is empty.");
        return records;
    }

    /// <summary>
    /// PLA publishes firm licenses (companies, professional corporations, branch offices) only as "Related Licenses"
    /// on each licensee's detail page: firm license number, name, type, status and the relationship. Each distinct
    /// firm-type license number becomes a firm; every accepted licensee listing it as employer or manager is linked.
    /// The managing broker is recorded as qualifying broker only when exactly one licensee manages the firm.
    /// </summary>
    public static IndianaPlaFirms BuildFirms(IReadOnlyList<IndianaPlaRow> accepted,
        IReadOnlyList<IndianaPlaRelation> relations)
    {
        var licenseeIndex = accepted.Select((row, index) => (row.LicenseNumber, index))
            .ToDictionary(item => item.LicenseNumber, item => item.index, StringComparer.OrdinalIgnoreCase);
        var firmRelations = relations
            .Where(row => FirmLicenseTypes.Contains(row.RelatedLicenseType) && FirmRelationships.Contains(row.Relationship))
            .ToList();
        var firms = new List<IndianaPlaFirm>();
        var firmIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in firmRelations.GroupBy(row => row.RelatedLicenseNumber, StringComparer.OrdinalIgnoreCase)
                     .OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            var names = group.Select(row => row.RelatedName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var others = names.Skip(1).ToList();
            var managers = group.Where(row => ManagerRelationships.Contains(row.Relationship))
                .Select(row => licenseeIndex.TryGetValue(row.LicenseNumber, out var index) ? accepted[index].PublishedName : null)
                .OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            firmIndex[group.Key] = firms.Count;
            firms.Add(new(group.Key, Truncate(names[0], 200)!,
                others.Count == 0 ? null : Truncate(string.Join("; ", others), 1000),
                group.First().RelatedLicenseType, group.First().RelatedStatus,
                managers.Count == 1 ? Truncate(managers[0], 160) : null));
        }
        var links = new Dictionary<(int Firm, int Licensee), bool>();
        foreach (var row in firmRelations)
        {
            if (!licenseeIndex.TryGetValue(row.LicenseNumber, out var licensee)) continue;
            var key = (firmIndex[row.RelatedLicenseNumber], licensee);
            links[key] = (links.TryGetValue(key, out var manager) && manager) || ManagerRelationships.Contains(row.Relationship);
        }
        return new(firms, links.Select(pair => new IndianaPlaFirmLink(pair.Key.Firm, pair.Key.Licensee, pair.Value))
            .OrderBy(link => link.Firm).ThenBy(link => link.Licensee).ToList());
    }

    private static string? Truncate(string? value, int length) =>
        value is null ? null : value.Length <= length ? value : value[..length];

    public static List<IndianaPlaRow> ReadRows(string path, string fileName,
        CancellationToken ct = default, Action<long>? progress = null)
    {
        var held = fileName == HoldsFile;
        var headers = held ? HoldHeaders : fileName == CandidatesFile ? CandidateHeaders
            : throw new InvalidDataException("Unknown Indiana PLA source file.");
        var records = new List<IndianaPlaRow>();
        var identities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var parser = new TextFieldParser(path, new UTF8Encoding(false, true), true)
        {
            TextFieldType = FieldType.Delimited, HasFieldsEnclosedInQuotes = true, TrimWhiteSpace = false
        };
        parser.SetDelimiters(",");
        try
        {
            if (parser.EndOfData || !parser.ReadFields()!.SequenceEqual(headers))
                throw new InvalidDataException($"Indiana {fileName} header changed.");
            long rowNumber = 1;
            while (!parser.EndOfData)
            {
                ct.ThrowIfCancellationRequested();
                var fields = parser.ReadFields()!;
                rowNumber++;
                if (fields.Length != headers.Length || rowNumber > 1_000_000)
                    throw new InvalidDataException($"Indiana {fileName} row {rowNumber} has invalid columns.");
                var number = Required(fields[0], 40, "license number", rowNumber);
                var type = Required(fields[2], 120, "license type", rowNumber);
                if (type is not ("Real Estate Broker" or "Real Estate Instructor Permit"))
                    throw new InvalidDataException($"Unexpected Indiana license type '{type}' at row {rowNumber}.");
                if (!int.TryParse(fields[7].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var sourceRow)
                    || sourceRow <= 0)
                    throw new InvalidDataException($"Indiana source row is invalid at row {rowNumber}.");
                var row = new IndianaPlaRow(rowNumber, number.ToUpperInvariant(),
                    Required(fields[1], 160, "published name", rowNumber), type,
                    Required(fields[3], 40, "status", rowNumber),
                    Date(fields[4], "original issue date", rowNumber),
                    Date(fields[5], "expiration", rowNumber),
                    Required(fields[6], 500, "source file", rowNumber), sourceRow,
                    Required(fields[8], 80, "source id", rowNumber),
                    held ? Required(fields[9], 500, "hold reason", rowNumber) : null, fields);
                if (!held && !identities.Add(row.LicenseNumber))
                    throw new InvalidDataException($"Duplicate accepted Indiana credential {row.LicenseNumber}.");
                records.Add(row);
                if ((rowNumber - 1) % 5_000 == 0) progress?.Invoke(rowNumber - 1);
            }
            progress?.Invoke(rowNumber - 1);
        }
        catch (MalformedLineException ex) { throw new InvalidDataException($"Malformed Indiana {fileName} CSV.", ex); }
        catch (DecoderFallbackException ex) { throw new InvalidDataException($"Indiana {fileName} must be UTF-8.", ex); }
        if (records.Count == 0) throw new InvalidDataException($"Indiana {fileName} is empty.");
        return records;
    }

    public static async Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateArchiveAsync(
        string root, CancellationToken ct = default, Action<string, long, long>? progress = null)
    {
        await using var stream = File.OpenRead(FloridaBulkImportService.ArchiveFile(root, "manifest.json"));
        var entries = await JsonSerializer.DeserializeAsync<List<FloridaBulkManifestEntry>>(stream,
            cancellationToken: ct) ?? throw new InvalidDataException("Missing Indiana acquisition manifest.");
        if (entries.Count != Definitions.Count)
            throw new InvalidDataException("Indiana archive requires accepted, held-row and related-license CSV files.");
        var ordered = new List<FloridaBulkManifestEntry>();
        foreach (var definition in Definitions)
        {
            var matches = entries.Where(entry => entry.File == definition.RelativePath).ToArray();
            if (matches.Length != 1)
                throw new InvalidDataException($"Indiana archive requires one {definition.Name}.");
            var entry = matches[0];
            if (entry.SourceUrl != SourcePage || entry.Rows <= 0 || entry.Bytes <= 0 || entry.VerifiedAtUtc == default
                || entry.Columns is null || entry.Columns.Count != 1
                || !entry.Columns.TryGetValue(definition.Columns.ToString(CultureInfo.InvariantCulture), out var rows)
                || rows != entry.Rows)
                throw new InvalidDataException($"Invalid Indiana metadata for {definition.Name}.");
            var path = FloridaBulkImportService.ArchiveFile(root, definition.RelativePath);
            await using var file = File.OpenRead(path);
            if (file.Length != entry.Bytes || !Convert.ToHexString(await SHA256.HashDataAsync(file, ct))
                .Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Indiana hash or size mismatch for {definition.Name}.");
            if (CheckFile(path, definition.Name, ct, count => progress?.Invoke(definition.Name, count, entry.Bytes))
                != entry.Rows)
                throw new InvalidDataException($"Indiana row count differs for {definition.Name}.");
            ordered.Add(entry);
        }
        return ordered;
    }

    public async Task<Guid> ImportArchiveAsync(string root, CancellationToken ct = default,
        Action<string, long, long>? progress = null, Action<long>? staged = null)
    {
        var entries = await ValidateArchiveAsync(root, ct, progress);
        var accepted = ReadRows(FloridaBulkImportService.ArchiveFile(root, CandidatesFile), CandidatesFile, ct);
        var held = ReadRows(FloridaBulkImportService.ArchiveFile(root, HoldsFile), HoldsFile, ct);
        var relations = ReadRelations(FloridaBulkImportService.ArchiveFile(root, RelationsFile), ct);
        var acceptedNumbers = accepted.Select(row => row.LicenseNumber).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (relations.FirstOrDefault(row => !acceptedNumbers.Contains(row.LicenseNumber)) is { } orphan)
            throw new InvalidDataException(
                $"Indiana related license row {orphan.SourceRowNumber} references unaccepted licensee {orphan.LicenseNumber}.");
        var firms = BuildFirms(accepted, relations);
        var evidence = accepted.Concat(held).ToList();
        var id = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(ParserVersion
            + string.Concat(entries.Select(entry => entry.Sha256.ToUpperInvariant())))).AsSpan(0, 16));

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var existing = await db.RegulatoryDataSnapshots.SingleOrDefaultAsync(snapshot => snapshot.Id == id, ct);
        if (existing is not null)
        {
            if (existing.State != State || existing.ParserVersion != ParserVersion
                || existing.Status is not (RegulatorySnapshotStatuses.PendingReview or RegulatorySnapshotStatuses.Approved)
                || await db.RegulatoryLicensees.CountAsync(row => row.SnapshotId == id, ct) != accepted.Count
                || await db.RegulatorySourceRecords.CountAsync(row => row.SnapshotId == id, ct)
                    != evidence.Count + relations.Count
                || await db.RegulatoryFirms.CountAsync(row => row.SnapshotId == id, ct) != firms.Firms.Count
                || await db.RegulatoryFirmLicenseeAffiliations.CountAsync(row => row.SnapshotId == id, ct)
                    != firms.Links.Count)
                throw new InvalidDataException("Existing Indiana snapshot conflicts with the validated archive.");
            await BulkRosterPublicationGuard.CommitAsync(db, transaction, id, ct,
                alreadyCurrent: existing.Status == RegulatorySnapshotStatuses.Approved);
            staged?.Invoke(evidence.Count + relations.Count);
            return id;
        }

        var connection = db.Database.GetDbConnection();
        var sqlTransaction = transaction.GetDbTransaction();
        await FloridaBulkImportService.InsertBatch(connection, sqlTransaction, "RegulatoryDataSnapshots",
            ["Id", "State", "SourceName", "SourceUrl", "ParserVersion", "RetrievedAtUtc", "ImportedAtUtc", "Status"],
            [[id, State, "Indiana PLA Active Broker and Instructor captures; other types and statuses unresolved",
                SourcePage, ParserVersion, new DateTime(2026, 11, 15, 0, 0, 0, DateTimeKind.Utc),
                DateTime.UtcNow, RegulatorySnapshotStatuses.PendingReview]], ct);
        long stagedRows = 0;
        foreach (var group in evidence.Chunk(200))
        {
            ct.ThrowIfCancellationRequested();
            await FloridaBulkImportService.InsertBatch(connection, sqlTransaction, "RegulatorySourceRecords",
                ["Id", "SnapshotId", "SourceRowNumber", "LicenseNumber", "LicenseType", "LicenseStatus",
                    "SourceRecordJson"],
                group.Select(row => new object?[]
                {
                    Guid.NewGuid(), id, row.SourceRowNumber + (row.HoldReason is null ? 0 : 1_000_000),
                    row.LicenseNumber, row.SourceLicenseType, row.SourceStatus,
                    JsonSerializer.Serialize(new
                    {
                        source_file = row.HoldReason is null ? CandidatesFile : HoldsFile,
                        row = row.SourceRowNumber, original_source_file = row.SourceFile,
                        original_source_row = row.SourceRow, source_id = row.SourceId,
                        hold_reason = row.HoldReason,
                        fields = (row.HoldReason is null ? CandidateHeaders : HoldHeaders)
                            .Zip(row.Fields).ToDictionary(pair => pair.First, pair => pair.Second)
                    })
                }).ToList(), ct);
            stagedRows += group.Length;
            staged?.Invoke(stagedRows);
        }
        foreach (var group in relations.Chunk(200))
        {
            ct.ThrowIfCancellationRequested();
            await FloridaBulkImportService.InsertBatch(connection, sqlTransaction, "RegulatorySourceRecords",
                ["Id", "SnapshotId", "SourceRowNumber", "LicenseNumber", "LicenseType", "LicenseStatus",
                    "SourceRecordJson"],
                group.Select(row => new object?[]
                {
                    Guid.NewGuid(), id, row.SourceRowNumber + 2_000_000, row.RelatedLicenseNumber,
                    row.RelatedLicenseType, row.RelatedStatus,
                    JsonSerializer.Serialize(new
                    {
                        source_file = RelationsFile, row = row.SourceRowNumber, licensee = row.LicenseNumber,
                        relationship = row.Relationship,
                        fields = RelationHeaders.Zip(row.Fields).ToDictionary(pair => pair.First, pair => pair.Second)
                    })
                }).ToList(), ct);
            stagedRows += group.Length;
            staged?.Invoke(stagedRows);
        }
        var licenseeIds = accepted.Select(_ => Guid.NewGuid()).ToArray();
        var at = 0;
        foreach (var group in accepted.Chunk(200))
        {
            ct.ThrowIfCancellationRequested();
            await FloridaBulkImportService.InsertBatch(connection, sqlTransaction, "RegulatoryLicensees",
                ["Id", "SnapshotId", "State", "LicenseNumber", "Name", "LicenseType", "SourceLicenseType",
                    "LicenseLevel", "LicenseStatus", "LicenseIssuedDate", "OriginalLicenseDate",
                    "LicenseRenewalDate", "IsRestricted", "EthicsAndAgencyOnly", "IsBicEligible"],
                group.Select(row => new object?[]
                {
                    licenseeIds[at++], id, State, row.LicenseNumber, row.PublishedName, NormalizeType(row.SourceLicenseType),
                    row.SourceLicenseType, NormalizeType(row.SourceLicenseType), row.SourceStatus,
                    row.OriginalIssueDate, row.OriginalIssueDate, row.Expiration, false, false, false
                }).ToList(), ct);
        }
        var firmIds = firms.Firms.Select(_ => Guid.NewGuid()).ToArray();
        foreach (var group in firms.Firms.Select((firm, index) => (firm, index)).Chunk(200))
        {
            ct.ThrowIfCancellationRequested();
            await FloridaBulkImportService.InsertBatch(connection, sqlTransaction, "RegulatoryFirms",
                ["Id", "SnapshotId", "State", "LicenseNumber", "LegalName", "TradeName", "LicenseStatus",
                    "LicenseIssuedDate", "LicenseRenewalDate", "Address", "QualifyingBrokerName", "Industry"],
                group.Select(item => new object?[]
                {
                    firmIds[item.index], id, State, item.firm.LicenseNumber, item.firm.LegalName, item.firm.TradeName,
                    item.firm.Status, null, null, null, item.firm.QualifyingBrokerName, RegulatoryIndustries.RealEstate
                }).ToList(), ct);
        }
        foreach (var group in firms.Links.Chunk(200))
        {
            ct.ThrowIfCancellationRequested();
            await FloridaBulkImportService.InsertBatch(connection, sqlTransaction, "RegulatoryFirmLicenseeAffiliations",
                ["Id", "SnapshotId", "FirmId", "LicenseeId", "RelationshipEffectiveDate", "IsBrokerInCharge",
                    "BrokerInChargeName"],
                group.Select(link => new object?[]
                {
                    Guid.NewGuid(), id, firmIds[link.Firm], licenseeIds[link.Licensee], null, link.IsManager,
                    link.IsManager ? Truncate(accepted[link.Licensee].PublishedName, 160) : null
                }).ToList(), ct);
        }
        ct.ThrowIfCancellationRequested();
        await BulkRosterPublicationGuard.CommitAsync(db, transaction, id, ct);
        return id;
    }

    private static string NormalizeType(string sourceType) =>
        sourceType == "Real Estate Broker" ? "Broker"
            : sourceType == "Real Estate Instructor Permit" ? "Instructor"
            : throw new InvalidDataException($"Unexpected Indiana license type '{sourceType}'.");

    private static string Required(string value, int limit, string field, long row)
    {
        var result = value.Trim();
        return result.Length is > 0 && result.Length <= limit ? result
            : throw new InvalidDataException($"Invalid Indiana {field} at row {row}.");
    }

    private static DateOnly? Date(string value, string field, long row)
    {
        var text = value.Trim();
        if (text.Length == 0) return null;
        return DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None,
            out var date)
            ? date : throw new InvalidDataException($"Invalid Indiana {field} at row {row}.");
    }
}
