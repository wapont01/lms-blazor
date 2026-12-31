using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lms.Application.Data;
using Lms.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.VisualBasic.FileIO;

namespace Lms.Application.Services;

public sealed record NorthCarolinaNcrecRow(
    long SourceRowNumber, string LicenseNumber, string PublishedName, string SourceLicenseType,
    string SourceStatus, DateOnly IssueDate, string LicenseLevel, bool BicEligible,
    DateTimeOffset DetailCapturedAtUtc, string DetailSha256, string EvidencePath, string[] Fields,
    string? PrimaryFirm = null, string? BrokerInCharge = null);

public sealed record NorthCarolinaNcrecFirm(
    string LicenseNumber, string LegalName, string? TradeName, string? QualifyingBrokerName);

public sealed record NorthCarolinaNcrecFirmLink(int Firm, int Licensee, bool IsBrokerInCharge, string? BrokerInChargeName);

public sealed record NorthCarolinaNcrecFirms(
    IReadOnlyList<NorthCarolinaNcrecFirm> Firms, IReadOnlyList<NorthCarolinaNcrecFirmLink> Links);

public sealed class NorthCarolinaNcrecBulkImportService(ApplicationDbContext db)
{
    public const string State = "North Carolina";
    public const string ParserVersion = "north-carolina-ncrec-broker-review-v3";
    public const string SourcePage = "https://license.ncrec.gov/ncrec/oecgi3.exe/O4W_LIC_SEARCH_NEW";
    public const string FileName = "north-carolina-brokers.csv";
    /// <summary>Column layout of review CSVs written before the detail's firm fields were exported.</summary>
    public static readonly string[] LegacyHeaders =
    [
        "LicenseNumber", "PublishedName", "SourceLicenseType", "SourceStatus", "IssueDate",
        "LicenseLevel", "BicEligible", "DetailCapturedAtUtc", "DetailSha256", "EvidencePath"
    ];
    public static readonly string[] Headers = [.. LegacyHeaders, "PrimaryFirm", "BrokerInCharge"];
    private static readonly Regex FirmLicense = new(@"^(C\d+)\s+(\S.*)$",
        RegexOptions.CultureInvariant | RegexOptions.Singleline);
    public static IReadOnlyList<FloridaBulkFileDefinition> Definitions { get; } =
        [new(FileName, FileName, Headers.Length) { SourceUrl = SourcePage }];

    public static List<NorthCarolinaNcrecRow> ReadRows(string path, CancellationToken ct = default,
        Action<long>? progress = null, bool allowLegacy = false)
    {
        var records = new List<NorthCarolinaNcrecRow>();
        var identities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var parser = new TextFieldParser(path, new UTF8Encoding(false, true), true)
        {
            TextFieldType = FieldType.Delimited, HasFieldsEnclosedInQuotes = true, TrimWhiteSpace = false
        };
        parser.SetDelimiters(",");
        try
        {
            var header = parser.EndOfData ? null : parser.ReadFields()!;
            var columns = header is not null && header.SequenceEqual(Headers) ? Headers.Length
                : allowLegacy && header is not null && header.SequenceEqual(LegacyHeaders) ? LegacyHeaders.Length
                : throw new InvalidDataException("North Carolina broker review CSV header changed.");
            long rowNumber = 1;
            while (!parser.EndOfData)
            {
                ct.ThrowIfCancellationRequested();
                var fields = parser.ReadFields()!;
                rowNumber++;
                if (fields.Length != columns || rowNumber > 1_000_000)
                    throw new InvalidDataException($"North Carolina row {rowNumber} has invalid columns.");
                var number = Required(fields[0], 40, "license number", rowNumber);
                if (!identities.Add(number))
                    throw new InvalidDataException($"Duplicate North Carolina credential {number} at row {rowNumber}.");
                var bic = Required(fields[6], 3, "BIC eligibility", rowNumber);
                if (bic is not ("Yes" or "No"))
                    throw new InvalidDataException($"Invalid North Carolina BIC eligibility at row {rowNumber}.");
                var capturedText = Required(fields[7], 80, "detail capture timestamp", rowNumber);
                if (!DateTimeOffset.TryParse(capturedText, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var captured))
                    throw new InvalidDataException($"Invalid North Carolina detail timestamp at row {rowNumber}.");
                var hash = Required(fields[8], 64, "detail hash", rowNumber);
                if (hash.Length != 64 || !hash.All(Uri.IsHexDigit))
                    throw new InvalidDataException($"Invalid North Carolina detail hash at row {rowNumber}.");
                records.Add(new(rowNumber, number, Required(fields[1], 160, "published name", rowNumber),
                    Required(fields[2], 40, "license type", rowNumber),
                    Required(fields[3], 40, "status", rowNumber), IssueDate(fields[4], rowNumber),
                    Required(fields[5], 20, "license level", rowNumber), bic == "Yes", captured,
                    hash.ToUpperInvariant(), Required(fields[9], 1000, "evidence path", rowNumber), fields,
                    columns == Headers.Length ? Optional(fields[10], 400, "primary firm", rowNumber) : null,
                    columns == Headers.Length ? Optional(fields[11], 160, "broker-in-charge", rowNumber) : null));
                if ((rowNumber - 1) % 10_000 == 0) progress?.Invoke(rowNumber - 1);
            }
            progress?.Invoke(rowNumber - 1);
        }
        catch (MalformedLineException ex) { throw new InvalidDataException("Malformed North Carolina broker CSV.", ex); }
        catch (DecoderFallbackException ex) { throw new InvalidDataException("North Carolina broker CSV must be UTF-8.", ex); }
        if (records.Count == 0) throw new InvalidDataException("North Carolina broker review CSV is empty.");
        return records;
    }

    public static long CheckFile(string path, CancellationToken ct = default, Action<long>? progress = null) =>
        ReadRows(path, ct, progress).Count;

    public static async Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateArchiveAsync(
        string root, CancellationToken ct = default, Action<string, long, long>? progress = null)
    {
        await using var stream = File.OpenRead(FloridaBulkImportService.ArchiveFile(root, "manifest.json"));
        var entries = await JsonSerializer.DeserializeAsync<List<FloridaBulkManifestEntry>>(stream,
            cancellationToken: ct) ?? throw new InvalidDataException("Missing North Carolina acquisition manifest.");
        if (entries.Count != 1 || entries[0].File != FileName)
            throw new InvalidDataException("North Carolina archive requires the complete broker review CSV.");
        var entry = entries[0];
        if (entry.SourceUrl != SourcePage || entry.Rows <= 0 || entry.Bytes <= 0 || entry.VerifiedAtUtc == default
            || entry.Columns is null || entry.Columns.Count != 1
            || !entry.Columns.TryGetValue(Headers.Length.ToString(CultureInfo.InvariantCulture), out var rows)
            || rows != entry.Rows)
            throw new InvalidDataException("Invalid North Carolina acquisition metadata.");
        var path = FloridaBulkImportService.ArchiveFile(root, FileName);
        await using var file = File.OpenRead(path);
        if (file.Length != entry.Bytes || !Convert.ToHexString(await SHA256.HashDataAsync(file, ct))
            .Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("North Carolina broker CSV hash or size mismatch.");
        if (CheckFile(path, ct, count => progress?.Invoke(FileName, count, entry.Bytes)) != entry.Rows)
            throw new InvalidDataException("North Carolina broker CSV row count differs from its manifest.");
        return entries;
    }

    public async Task<Guid> ImportArchiveAsync(string root, CancellationToken ct = default,
        Action<string, long, long>? progress = null, Action<long>? staged = null)
    {
        var entries = await ValidateArchiveAsync(root, ct, progress);
        var rows = ReadRows(FloridaBulkImportService.ArchiveFile(root, FileName), ct);
        var firms = BuildFirms(rows);
        var id = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(ParserVersion + entries[0].Sha256.ToUpperInvariant()))
            .AsSpan(0, 16));
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var existing = await db.RegulatoryDataSnapshots.SingleOrDefaultAsync(snapshot => snapshot.Id == id, ct);
        if (existing is not null)
        {
            if (existing.State != State || existing.ParserVersion != ParserVersion
                || existing.Status is not (RegulatorySnapshotStatuses.PendingReview or RegulatorySnapshotStatuses.Approved)
                || await db.RegulatoryLicensees.CountAsync(row => row.SnapshotId == id, ct) != rows.Count
                || await db.RegulatorySourceRecords.CountAsync(row => row.SnapshotId == id, ct) != rows.Count
                || await db.RegulatoryFirms.CountAsync(row => row.SnapshotId == id, ct) != firms.Firms.Count
                || await db.RegulatoryFirmLicenseeAffiliations.CountAsync(row => row.SnapshotId == id, ct)
                    != firms.Links.Count)
                throw new InvalidDataException("Existing North Carolina snapshot conflicts with the validated archive.");
            await BulkRosterPublicationGuard.CommitAsync(db, transaction, id, ct,
                alreadyCurrent: existing.Status == RegulatorySnapshotStatuses.Approved);
            staged?.Invoke(rows.Count);
            return id;
        }
        var connection = db.Database.GetDbConnection();
        var sqlTransaction = transaction.GetDbTransaction();
        await FloridaBulkImportService.InsertBatch(connection, sqlTransaction, "RegulatoryDataSnapshots",
            ["Id", "State", "SourceName", "SourceUrl", "ParserVersion", "RetrievedAtUtc", "ImportedAtUtc", "Status"],
            [[id, State, "NCREC incomplete A-Z broker review; 20,136 listing identities remain held",
                SourcePage, ParserVersion, new DateTime(2026, 11, 19, 0, 0, 0, DateTimeKind.Utc),
                DateTime.UtcNow, RegulatorySnapshotStatuses.PendingReview]], ct);
        long stagedRows = 0;
        var licenseeIds = rows.Select(_ => Guid.NewGuid()).ToArray();
        var at = 0;
        foreach (var group in rows.Chunk(200))
        {
            ct.ThrowIfCancellationRequested();
            await FloridaBulkImportService.InsertBatch(connection, sqlTransaction, "RegulatorySourceRecords",
                ["Id", "SnapshotId", "SourceRowNumber", "LicenseNumber", "LicenseType", "LicenseStatus",
                    "SourceRecordJson"],
                group.Select(row => new object?[]
                {
                    Guid.NewGuid(), id, row.SourceRowNumber, row.LicenseNumber, row.SourceLicenseType,
                    row.SourceStatus, JsonSerializer.Serialize(new
                    {
                        source_file = FileName, source_row = row.SourceRowNumber,
                        detail_captured_at_utc = row.DetailCapturedAtUtc, detail_sha256 = row.DetailSha256,
                        evidence_path = row.EvidencePath,
                        fields = Headers.Zip(row.Fields).ToDictionary(pair => pair.First, pair => pair.Second)
                    })
                }).ToList(), ct);
            await FloridaBulkImportService.InsertBatch(connection, sqlTransaction, "RegulatoryLicensees",
                ["Id", "SnapshotId", "State", "LicenseNumber", "Name", "LicenseType", "SourceLicenseType",
                    "LicenseLevel", "LicenseStatus", "LicenseIssuedDate", "OriginalLicenseDate",
                    "IsRestricted", "EthicsAndAgencyOnly", "IsBicEligible"],
                group.Select(row => new object?[]
                {
                    licenseeIds[at++], id, State, row.LicenseNumber, row.PublishedName, "Broker",
                    row.SourceLicenseType, row.LicenseLevel, row.SourceStatus, row.IssueDate, row.IssueDate,
                    false, false, row.BicEligible
                }).ToList(), ct);
            stagedRows += group.Length;
            staged?.Invoke(stagedRows);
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
                    null, null, null, null, item.firm.QualifyingBrokerName, RegulatoryIndustries.RealEstate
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
                    Guid.NewGuid(), id, firmIds[link.Firm], licenseeIds[link.Licensee], null, link.IsBrokerInCharge,
                    link.BrokerInChargeName
                }).ToList(), ct);
        }
        ct.ThrowIfCancellationRequested();
        await BulkRosterPublicationGuard.CommitAsync(db, transaction, id, ct);
        return id;
    }

    private static string Required(string value, int limit, string field, long row)
    {
        var result = value.Trim();
        return result.Length is > 0 && result.Length <= limit ? result
            : throw new InvalidDataException($"Invalid North Carolina {field} at row {row}.");
    }

    private static string Optional(string value, int limit, string field, long row)
    {
        var result = Regex.Replace(value, @"\s+", " ").Trim();
        return result.Length <= limit ? result
            : throw new InvalidDataException($"Invalid North Carolina {field} at row {row}.");
    }

    /// <summary>
    /// The capture holds broker detail pages only. Each prints "Primary Firm" and "Broker-In-Charge" ("Yes" for the
    /// BIC, otherwise the BIC's license number and name). A firm printed with a C-number is keyed by that firm license.
    /// A firm printed without one is a sole proprietorship operating under its BIC's individual license, so it is
    /// keyed by the BIC license number the source prints (the BIC's own number on the BIC's page). Brokers with no
    /// BIC reference on a name-only firm (e.g. "INACTIVE") are not linked. The BIC becomes the qualifying broker
    /// only when every row of the firm points to the same BIC license.
    /// </summary>
    public static NorthCarolinaNcrecFirms BuildFirms(IReadOnlyList<NorthCarolinaNcrecRow> rows)
    {
        var parsed = new List<(int Index, string Number, string Name, string? BicNumber, string? BicName)>();
        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            var firm = (row.PrimaryFirm ?? "").Trim();
            if (firm.Length == 0) continue;
            var (bicNumber, bicName) = IsBic(row) ? (row.LicenseNumber, row.PublishedName)
                : BicReference.Match(row.BrokerInCharge ?? "") is { Success: true } bic
                    ? (bic.Groups[1].Value, bic.Groups[2].Value.Trim()) : ((string?)null, (string?)null);
            if (FirmLicense.Match(firm) is { Success: true } licensed)
                parsed.Add((index, licensed.Groups[1].Value.ToUpperInvariant(), licensed.Groups[2].Value.Trim(),
                    bicNumber, bicName));
            else if (bicNumber is not null)
                parsed.Add((index, bicNumber, firm, bicNumber, bicName));
        }
        var firms = new List<NorthCarolinaNcrecFirm>();
        var firmIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var group in parsed.GroupBy(item => item.Number, StringComparer.Ordinal)
                     .OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            var names = group.Select(item => item.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var others = names.Skip(1).ToList();
            var bics = group.Select(item => item.BicNumber).Distinct(StringComparer.Ordinal).ToList();
            firmIndex[group.Key] = firms.Count;
            firms.Add(new(group.Key, Truncate(names[0], 200)!,
                others.Count == 0 ? null : Truncate(string.Join("; ", others), 1000),
                bics is [not null] ? Truncate(group.First(item => item.BicName is not null).BicName, 160) : null));
        }
        var links = parsed.Select(item => new NorthCarolinaNcrecFirmLink(firmIndex[item.Number], item.Index,
                IsBic(rows[item.Index]), Truncate(item.BicName, 160)))
            .ToList();
        return new(firms, links);
    }

    private static readonly Regex BicReference = new(@"^(\d+)\s+(\S.*)$",
        RegexOptions.CultureInvariant | RegexOptions.Singleline);

    private static bool IsBic(NorthCarolinaNcrecRow row) =>
        string.Equals(row.BrokerInCharge, "Yes", StringComparison.OrdinalIgnoreCase);

    private static string? Truncate(string? value, int length) =>
        value is null ? null : value.Length <= length ? value : value[..length];

    private static DateOnly IssueDate(string value, long row) =>
        DateOnly.TryParseExact(value.Trim(), "MM/dd/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None,
            out var date)
            ? date : throw new InvalidDataException($"Invalid North Carolina issue date at row {row}.");
}
