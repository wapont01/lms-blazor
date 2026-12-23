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

public sealed record LouisianaLrecRow(
    long SourceRowNumber, string RecordKind, string LicenseNumber, string SourceLicenseType,
    string PublishedName, string? SourceStatus, string StatusEvidence, string? Expiration,
    string? ProfileFile, string[] Fields);

public sealed class LouisianaLrecBulkImportService(ApplicationDbContext db)
{
    public const string State = "Louisiana";
    public const string ParserVersion = "louisiana-lrec-baton-rouge-capture-v1";
    public const string SourcePage = "https://portal.lrec.gov/public/search";
    public const string IndividualsFile = "Louisiana_All_Captured_Individuals_20261012.csv";
    public const string EntitiesFile = "Louisiana_All_Captured_Entities_20261012.csv";
    public static readonly string[] Headers =
    [
        "State", "Regulator", "RecordKind", "LicenseNumber", "SourceLicenseType", "PublishedName",
        "SourceStatus", "StatusEvidence", "DisplayedAccountCell", "Expiration", "QueryCity",
        "CaptureDate", "SourceReferences", "SourceRowCount", "ProfileFile", "SourceUrl",
        "Coverage", "CampaignSegment"
    ];
    public static IReadOnlyList<FloridaBulkFileDefinition> Definitions { get; } =
    [
        new(IndividualsFile, IndividualsFile, Headers.Length) { SourceUrl = SourcePage },
        new(EntitiesFile, EntitiesFile, Headers.Length) { SourceUrl = SourcePage }
    ];

    public static long CheckFile(string path, string fileName, CancellationToken ct = default,
        Action<long>? progress = null) => ReadRows(path, fileName, ct, progress).Count;

    public static List<LouisianaLrecRow> ReadRows(string path, string fileName,
        CancellationToken ct = default, Action<long>? progress = null)
    {
        var expectedKind = fileName == IndividualsFile ? "Individual"
            : fileName == EntitiesFile ? "Business license"
            : throw new InvalidDataException("Unknown Louisiana LREC source file.");
        var rows = new List<LouisianaLrecRow>();
        var identities = new HashSet<(string Kind, string Number, string Type)>(StringTupleComparer.Instance);
        using var parser = new TextFieldParser(path, new UTF8Encoding(true, true), true)
        {
            TextFieldType = FieldType.Delimited, HasFieldsEnclosedInQuotes = true, TrimWhiteSpace = false
        };
        parser.SetDelimiters(",");
        try
        {
            if (parser.EndOfData || !parser.ReadFields()!.SequenceEqual(Headers))
                throw new InvalidDataException($"Louisiana {fileName} header changed.");
            long rowNumber = 1;
            while (!parser.EndOfData)
            {
                ct.ThrowIfCancellationRequested();
                var fields = parser.ReadFields()!;
                rowNumber++;
                if (fields.Length != Headers.Length || rowNumber > 1_000_000)
                    throw new InvalidDataException($"Louisiana row {rowNumber} has invalid columns.");
                var queryCity = fields[10].Trim();
                if (fields[0].Trim() != State || fields[2].Trim() != expectedKind
                    || fields[15].Trim() != SourcePage || queryCity is not ("" or "Baton Rouge"))
                    throw new InvalidDataException($"Louisiana source identity is invalid at row {rowNumber}.");
                var kind = expectedKind;
                var number = Required(fields[3], 40, "license number", rowNumber);
                var type = Required(fields[4], 120, "license type", rowNumber);
                if (!identities.Add((kind, number, type)))
                    throw new InvalidDataException($"Duplicate Louisiana typed credential at row {rowNumber}.");
                var status = Optional(fields[6], 40);
                var expiration = Optional(fields[9], 20);
                if (expiration is not null && !DateOnly.TryParseExact(expiration, "M/d/yyyy",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                    throw new InvalidDataException($"Invalid Louisiana expiration date at row {rowNumber}.");
                rows.Add(new(rowNumber, kind, number, type,
                    Required(fields[5], 500, "published name", rowNumber), status,
                    Required(fields[7], 500, "status evidence", rowNumber), expiration,
                    Optional(fields[14], 500), fields));
                if ((rowNumber - 1) % 1_000 == 0) progress?.Invoke(rowNumber - 1);
            }
            progress?.Invoke(rowNumber - 1);
        }
        catch (MalformedLineException ex) { throw new InvalidDataException($"Malformed Louisiana {fileName}.", ex); }
        catch (DecoderFallbackException ex) { throw new InvalidDataException($"Louisiana {fileName} must be UTF-8.", ex); }
        if (rows.Count == 0) throw new InvalidDataException($"Louisiana {fileName} is empty.");
        return rows;
    }

    public static async Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateArchiveAsync(
        string root, CancellationToken ct = default, Action<string, long, long>? progress = null)
    {
        await using var stream = File.OpenRead(FloridaBulkImportService.ArchiveFile(root, "manifest.json"));
        var entries = await JsonSerializer.DeserializeAsync<List<FloridaBulkManifestEntry>>(stream,
            cancellationToken: ct) ?? throw new InvalidDataException("Missing Louisiana acquisition manifest.");
        if (entries.Count != Definitions.Count)
            throw new InvalidDataException("Louisiana archive requires individual and entity CSV files.");
        var ordered = new List<FloridaBulkManifestEntry>();
        foreach (var definition in Definitions)
        {
            var matches = entries.Where(entry => entry.File == definition.RelativePath).ToArray();
            if (matches.Length != 1)
                throw new InvalidDataException($"Louisiana archive requires one {definition.Name}.");
            var entry = matches[0];
            if (entry.SourceUrl != SourcePage || entry.Rows <= 0 || entry.Bytes <= 0 || entry.VerifiedAtUtc == default
                || entry.Columns is null || entry.Columns.Count != 1
                || !entry.Columns.TryGetValue(Headers.Length.ToString(CultureInfo.InvariantCulture), out var rows)
                || rows != entry.Rows)
                throw new InvalidDataException($"Invalid Louisiana metadata for {definition.Name}.");
            var path = FloridaBulkImportService.ArchiveFile(root, definition.RelativePath);
            await using var file = File.OpenRead(path);
            if (file.Length != entry.Bytes || !Convert.ToHexString(await SHA256.HashDataAsync(file, ct))
                .Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Louisiana hash or size mismatch for {definition.Name}.");
            if (CheckFile(path, definition.Name, ct, count => progress?.Invoke(definition.Name, count, entry.Bytes))
                != entry.Rows)
                throw new InvalidDataException($"Louisiana row count differs for {definition.Name}.");
            ordered.Add(entry);
        }
        return ordered;
    }

    public async Task<Guid> ImportArchiveAsync(string root, CancellationToken ct = default,
        Action<string, long, long>? progress = null, Action<long>? staged = null)
    {
        var entries = await ValidateArchiveAsync(root, ct, progress);
        var people = ReadRows(FloridaBulkImportService.ArchiveFile(root, IndividualsFile), IndividualsFile, ct);
        var firms = ReadRows(FloridaBulkImportService.ArchiveFile(root, EntitiesFile), EntitiesFile, ct);
        var id = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(ParserVersion
            + string.Concat(entries.Select(entry => entry.Sha256.ToUpperInvariant())))).AsSpan(0, 16));
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var existing = await db.RegulatoryDataSnapshots.SingleOrDefaultAsync(snapshot => snapshot.Id == id, ct);
        if (existing is not null)
        {
            if (existing.State != State || existing.ParserVersion != ParserVersion
                || existing.Status is not (RegulatorySnapshotStatuses.PendingReview or RegulatorySnapshotStatuses.Approved)
                || await db.RegulatoryLicensees.CountAsync(row => row.SnapshotId == id, ct) != people.Count
                || await db.RegulatoryFirms.CountAsync(row => row.SnapshotId == id, ct) != firms.Count
                || await db.RegulatorySourceRecords.CountAsync(row => row.SnapshotId == id, ct) != people.Count + firms.Count)
                throw new InvalidDataException("Existing Louisiana snapshot conflicts with the validated archive.");
            await BulkRosterPublicationGuard.CommitAsync(db, transaction, id, ct,
                alreadyCurrent: existing.Status == RegulatorySnapshotStatuses.Approved);
            staged?.Invoke(people.Count + firms.Count);
            return id;
        }
        var connection = db.Database.GetDbConnection();
        var sqlTransaction = transaction.GetDbTransaction();
        await FloridaBulkImportService.InsertBatch(connection, sqlTransaction, "RegulatoryDataSnapshots",
            ["Id", "State", "SourceName", "SourceUrl", "ParserVersion", "RetrievedAtUtc", "ImportedAtUtc", "Status"],
            [[id, State, "Louisiana LREC Baton Rouge bounded individual and entity capture",
                SourcePage, ParserVersion, new DateTime(2026, 10, 12, 0, 0, 0, DateTimeKind.Utc),
                DateTime.UtcNow, RegulatorySnapshotStatuses.PendingReview]], ct);
        long stagedRows = 0;
        foreach (var pair in new[] { (Rows: people, File: IndividualsFile), (Rows: firms, File: EntitiesFile) })
        {
            foreach (var group in pair.Rows.Chunk(200))
            {
                ct.ThrowIfCancellationRequested();
                await FloridaBulkImportService.InsertBatch(connection, sqlTransaction, "RegulatorySourceRecords",
                    ["Id", "SnapshotId", "SourceRowNumber", "LicenseNumber", "LicenseType", "LicenseStatus",
                        "SourceRecordJson"],
                    group.Select(row => new object?[]
                    {
                        Guid.NewGuid(), id, row.SourceRowNumber + (pair.File == EntitiesFile ? 1_000_000 : 0),
                        row.LicenseNumber, row.SourceLicenseType, row.SourceStatus,
                        JsonSerializer.Serialize(new
                        {
                            source_file = pair.File, source_row = row.SourceRowNumber,
                            status_evidence = row.StatusEvidence, profile_file = row.ProfileFile,
                            fields = Headers.Zip(row.Fields).ToDictionary(item => item.First, item => item.Second)
                        })
                    }).ToList(), ct);
                stagedRows += group.Length;
                staged?.Invoke(stagedRows);
            }
        }
        foreach (var group in people.Chunk(200))
        {
            await FloridaBulkImportService.InsertBatch(connection, sqlTransaction, "RegulatoryLicensees",
                ["Id", "SnapshotId", "State", "LicenseNumber", "Name", "LicenseType", "SourceLicenseType",
                    "LicenseLevel", "LicenseStatus", "LicenseRenewalDate", "IsRestricted",
                    "EthicsAndAgencyOnly", "IsBicEligible"],
                group.Select(row => new object?[]
                {
                    Guid.NewGuid(), id, State, row.LicenseNumber, row.PublishedName,
                    NormalizeIndividualType(row.SourceLicenseType), row.SourceLicenseType,
                    NormalizeIndividualType(row.SourceLicenseType), row.SourceStatus,
                    ParseOptionalDate(row.Expiration), false, false, false
                }).ToList(), ct);
        }
        foreach (var group in firms.Chunk(200))
        {
            await FloridaBulkImportService.InsertBatch(connection, sqlTransaction, "RegulatoryFirms",
                ["Id", "SnapshotId", "State", "LicenseNumber", "LegalName", "LicenseStatus",
                    "LicenseRenewalDate", "Industry"],
                group.Select(row => new object?[]
                {
                    Guid.NewGuid(), id, State, row.LicenseNumber, row.PublishedName, row.SourceStatus,
                    ParseOptionalDate(row.Expiration), RegulatoryIndustries.RealEstate
                }).ToList(), ct);
        }
        ct.ThrowIfCancellationRequested();
        await BulkRosterPublicationGuard.CommitAsync(db, transaction, id, ct);
        return id;
    }

    private static string NormalizeIndividualType(string type) =>
        type is "Salesperson" or "Salesperson - INA" ? "Salesperson"
            : type is "Broker" or "Broker - INA" ? "Broker"
            : type == "Associate Broker" ? "Associate Broker"
            : throw new InvalidDataException($"Unexpected Louisiana individual type '{type}'.");

    private static DateOnly? ParseOptionalDate(string? value) =>
        value is null ? null
            : DateOnly.ParseExact(value, "M/d/yyyy", CultureInfo.InvariantCulture);

    private static string Required(string value, int limit, string field, long row)
    {
        var result = value.Trim();
        return result.Length is > 0 && result.Length <= limit ? result
            : throw new InvalidDataException($"Invalid Louisiana {field} at row {row}.");
    }
    private static string? Optional(string value, int limit)
    {
        var result = value.Trim();
        if (result.Length > limit) throw new InvalidDataException("Louisiana field exceeds the model limit.");
        return result.Length == 0 ? null : result;
    }

    private sealed class StringTupleComparer : IEqualityComparer<(string Kind, string Number, string Type)>
    {
        public static readonly StringTupleComparer Instance = new();
        public bool Equals((string Kind, string Number, string Type) x,
            (string Kind, string Number, string Type) y) =>
            x.Kind == y.Kind && x.Number.Equals(y.Number, StringComparison.OrdinalIgnoreCase) && x.Type == y.Type;
        public int GetHashCode((string Kind, string Number, string Type) value) =>
            HashCode.Combine(value.Kind, StringComparer.OrdinalIgnoreCase.GetHashCode(value.Number), value.Type);
    }
}
