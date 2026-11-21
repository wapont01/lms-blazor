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

public sealed record KansasKrecRecord(string Number, string Name, string Type, string Status,
    DateOnly? Issued, DateOnly? Expires, string? Company, string? CompanyName, string? Address,
    string? Supervisor, string[] Fields);

public sealed class KansasKrecBulkImportService(ApplicationDbContext db)
{
    public const string State = "Kansas";
    public const string ParserVersion = "kansas-krec-all-status-csv-v1";
    public const string SourcePage = "https://www.krec.ks.gov/licensees/licensee-and-exam-information";
    public const string FileName = "Licensee Data.csv";
    public static readonly string[] Headers =
    [
        "last_name", "first_name", "license_no", "license_type", "issue_date2", "date_of_lastR",
        "expiration_date", "license_status", "ce_met", "company_number", "company_name",
        "business_address", "business_city", "business_state", "business_zip", "business_phone", "superBroker"
    ];
    public static IReadOnlyList<FloridaBulkFileDefinition> Definitions { get; } =
        [new(FileName, FileName, 17) { SourceUrl = SourcePage }];

    public static List<KansasKrecRecord> ReadRecords(string path, CancellationToken ct = default, Action<long>? progress = null)
    {
        if (new FileInfo(path).Length > 64L * 1024 * 1024)
            throw new InvalidDataException("Kansas CSV exceeds the supported size.");
        using var parser = new TextFieldParser(path, new UTF8Encoding(false, true), true)
        {
            TextFieldType = FieldType.Delimited, HasFieldsEnclosedInQuotes = true, TrimWhiteSpace = false
        };
        parser.SetDelimiters(",");
        var records = new List<KansasKrecRecord>();
        var identities = new Dictionary<string, KansasKrecRecord>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (parser.EndOfData || !parser.ReadFields()!.SequenceEqual(Headers))
                throw new InvalidDataException("Kansas KREC CSV header changed.");
            while (!parser.EndOfData)
            {
                ct.ThrowIfCancellationRequested();
                var fields = parser.ReadFields()!;
                if (fields.Length != Headers.Length)
                    throw new InvalidDataException("Kansas KREC CSV column count changed.");
                string Text(int index) => fields[index].Trim();
                var type = Text(3);
                if (type is not ("Salesperson" or "Broker"))
                    throw new InvalidDataException($"Unsupported Kansas license type '{type}'.");
                var number = Required(Text(2), 40, "license number");
                var name = Required(string.Join(' ', new[] { Text(1), Text(0) }.Where(v => v.Length > 0)), 160, "name");
                var companyName = Optional(Text(10));
                if (companyName?.Length > 200) throw new InvalidDataException("Kansas company name exceeds the model limit.");
                var row = new KansasKrecRecord(number, name, type, Required(Text(7), 40, "status"),
                    Date(Text(4)), Date(Text(6)), Optional(Text(9)), companyName,
                    Optional(string.Join(", ", new[] { Text(11), Text(12), Text(13), Text(14) }.Where(v => Optional(v) is not null))),
                    Optional(Text(16)), fields);
                if (row.Company?.Length > 40 || row.Supervisor?.Length > 40)
                    throw new InvalidDataException("Kansas relationship number exceeds the model limit.");
                if (row.Address?.Length > 500)
                    throw new InvalidDataException("Kansas business address exceeds the model limit.");
                if (identities.TryGetValue(number, out var previous)
                    && (previous.Name != row.Name || previous.Type != row.Type || previous.Status != row.Status
                        || previous.Issued != row.Issued || previous.Expires != row.Expires))
                    throw new InvalidDataException($"Conflicting Kansas license records for '{number}'.");
                identities.TryAdd(number, row);
                records.Add(row);
                if (records.Count > 200_000) throw new InvalidDataException("Kansas row limit exceeded.");
                if (records.Count % 10_000 == 0) progress?.Invoke(records.Count);
            }
        }
        catch (MalformedLineException ex) { throw new InvalidDataException("Malformed Kansas CSV.", ex); }
        if (records.Count == 0) throw new InvalidDataException("Kansas export contains no records.");
        return records;
    }

    public static long CheckFile(string path, CancellationToken ct = default, Action<long>? progress = null) =>
        ReadRecords(path, ct, progress).Count;

    public static async Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateArchiveAsync(string root,
        CancellationToken ct = default, Action<string, long, long>? progress = null)
    {
        await using var manifest = File.OpenRead(FloridaBulkImportService.ArchiveFile(root, "manifest.json"));
        var entries = await JsonSerializer.DeserializeAsync<List<FloridaBulkManifestEntry>>(manifest, cancellationToken: ct)
            ?? throw new InvalidDataException("Missing Kansas acquisition manifest.");
        if (entries.Count != 1 || entries[0].File != FileName)
            throw new InvalidDataException("Kansas archive requires the complete official Licensee Data.csv.");
        var entry = entries[0];
        if (entry.SourceUrl != SourcePage || entry.Rows <= 0 || entry.Bytes <= 0 || entry.VerifiedAtUtc == default
            || entry.Columns.Count != 1 || !entry.Columns.TryGetValue("17", out var count) || count != entry.Rows
            || entry.SourceRowCount is { } published && published != entry.Rows)
            throw new InvalidDataException("Invalid Kansas acquisition manifest.");
        var path = FloridaBulkImportService.ArchiveFile(root, FileName);
        await using var file = File.OpenRead(path);
        if (file.Length != entry.Bytes || !string.Equals(Convert.ToHexString(await SHA256.HashDataAsync(file, ct)),
            entry.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Kansas CSV integrity verification failed.");
        if (CheckFile(path, ct, rows => progress?.Invoke(FileName, rows, file.Length)) != entry.Rows)
            throw new InvalidDataException("Kansas row count differs from the acquisition manifest.");
        return entries;
    }

    public async Task<Guid> ImportArchiveAsync(string root, CancellationToken ct = default,
        Action<string, long, long>? progress = null, Action<long>? staged = null)
    {
        var entries = await ValidateArchiveAsync(root, ct, progress);
        var source = ReadRecords(FloridaBulkImportService.ArchiveFile(root, FileName), ct);
        var people = source.DistinctBy(r => r.Number, StringComparer.OrdinalIgnoreCase).ToList();
        var active = source.Where(r => r.Status == "Active").ToList();
        var firms = active.Where(r => r.Company is not null && r.CompanyName is not null)
            .GroupBy(r => r.Company!, StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var firm in firms)
            if (firm.Select(r => r.CompanyName!).Distinct(StringComparer.OrdinalIgnoreCase).Count() != 1)
                throw new InvalidDataException($"Kansas company '{firm.Key}' has conflicting names.");
        var links = active.Where(r => r.Company is not null && r.CompanyName is not null)
            .GroupBy(r => (r.Number, r.Company)).ToList();
        foreach (var link in links)
            if (link.Select(r => r.Supervisor).Distinct(StringComparer.OrdinalIgnoreCase).Count() != 1)
                throw new InvalidDataException("Kansas company affiliation has conflicting supervising brokers.");
        var supervisors = active.Where(r => r.Supervisor is not null)
            .GroupBy(r => r.Number).ToDictionary(g => g.Key, g => g.Select(r => r.Supervisor!).Distinct().ToList());
        var brokerNames = people.Where(r => r.Type == "Broker" && r.Status == "Active")
            .ToDictionary(r => r.Number, r => r.Name, StringComparer.OrdinalIgnoreCase);
        var id = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(ParserVersion + entries[0].Sha256.ToUpperInvariant())).AsSpan(0, 16));
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var existing = await db.RegulatoryDataSnapshots.SingleOrDefaultAsync(s => s.Id == id, ct);
        var current = await RegulatoryRoster.Published(db.RegulatoryDataSnapshots.Where(s => s.State == State))
            .Select(s => (Guid?)s.Id).FirstOrDefaultAsync(ct);
        if (existing is not null)
        {
            if (existing.State != State || existing.ParserVersion != ParserVersion
                || existing.Status is not (RegulatorySnapshotStatuses.Approved or RegulatorySnapshotStatuses.PendingReview)
                || await db.RegulatorySourceRecords.CountAsync(r => r.SnapshotId == id, ct) != source.Count
                || await db.RegulatoryLicensees.CountAsync(r => r.SnapshotId == id, ct) != people.Count
                || await db.RegulatoryFirms.CountAsync(r => r.SnapshotId == id, ct) != firms.Count
                || await db.RegulatoryFirmLicenseeAffiliations.CountAsync(r => r.SnapshotId == id, ct) != links.Count)
                throw new InvalidDataException("Existing Kansas snapshot conflicts with the validated source.");
            if (current != id && existing.Status == RegulatorySnapshotStatuses.Approved)
            {
                existing.ActivatedAtUtc = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
            }
            await BulkRosterPublicationGuard.CommitAsync(db, transaction, id, ct, alreadyCurrent: current == id);
            return id;
        }
        var connection = db.Database.GetDbConnection();
        var sqlTransaction = transaction.GetDbTransaction();
        var now = DateTime.UtcNow;
        await FloridaBulkImportService.InsertBatch(connection, sqlTransaction, "RegulatoryDataSnapshots",
            ["Id", "State", "SourceName", "SourceUrl", "ParserVersion", "RetrievedAtUtc", "ImportedAtUtc", "Status", "ReviewedAtUtc", "ActivatedAtUtc"],
            [[id, State, "Kansas KREC monthly Licensee Data Report (all statuses)", SourcePage, ParserVersion,
                entries[0].VerifiedAtUtc.UtcDateTime, now, RegulatorySnapshotStatuses.Approved, now, now]], ct);
        long total = 0;
        foreach (var group in source.Select((record, index) => (Record: record, Row: index + 1)).Chunk(100))
        {
            await FloridaBulkImportService.InsertBatch(connection, sqlTransaction, "RegulatorySourceRecords",
                ["Id", "SnapshotId", "SourceRowNumber", "LicenseNumber", "LicenseType", "LicenseStatus", "SourceRecordJson"],
                group.Select(r => new object?[] { Guid.NewGuid(), id, r.Row, r.Record.Number, r.Record.Type, r.Record.Status,
                    JsonSerializer.Serialize(new { source_file = FileName, source_row = r.Row,
                        fields = Headers.Zip(r.Record.Fields).ToDictionary(p => p.First, p => p.Second) }) }).ToList(), ct);
            total += group.Length; staged?.Invoke(total);
        }
        var personIds = people.ToDictionary(r => r.Number, _ => Guid.NewGuid(), StringComparer.OrdinalIgnoreCase);
        var firmIds = firms.ToDictionary(g => g.Key, _ => Guid.NewGuid(), StringComparer.OrdinalIgnoreCase);
        foreach (var group in people.Chunk(100))
        {
            await FloridaBulkImportService.InsertBatch(connection, sqlTransaction, "RegulatoryLicensees",
                ["Id", "SnapshotId", "State", "LicenseNumber", "Name", "LicenseType", "LicenseLevel", "LicenseStatus",
                    "LicenseIssuedDate", "OriginalLicenseDate", "LicenseRenewalDate", "RelatedLicenseNumber", "RelatedLicenseType",
                    "RelatedLicenseName", "IsRestricted", "EthicsAndAgencyOnly", "IsBicEligible"],
                group.Select(r =>
                {
                    var supervisor = supervisors.TryGetValue(r.Number, out var values) && values.Count == 1 ? values[0] : null;
                    return new object?[] { personIds[r.Number], id, State, r.Number, r.Name, r.Type, r.Type, r.Status,
                        r.Issued, r.Issued, r.Expires, supervisor, supervisor is null ? null : "Supervising Broker",
                        supervisor is null ? null : brokerNames.GetValueOrDefault(supervisor), false, false, false };
                }).ToList(), ct);
            total += group.Length; staged?.Invoke(total);
        }
        foreach (var group in firms.Chunk(100))
        {
            await FloridaBulkImportService.InsertBatch(connection, sqlTransaction, "RegulatoryFirms",
                ["Id", "SnapshotId", "State", "LicenseNumber", "LegalName", "Address"],
                group.Select(g =>
                {
                    var addresses = g.Select(r => r.Address).Where(a => a is not null).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    return new object?[] { firmIds[g.Key], id, State, g.Key, g.First().CompanyName,
                        addresses.Count == 1 ? addresses[0] : null };
                }).ToList(), ct);
        }
        foreach (var group in links.Chunk(100))
        {
            await FloridaBulkImportService.InsertBatch(connection, sqlTransaction, "RegulatoryFirmLicenseeAffiliations",
                ["Id", "SnapshotId", "FirmId", "LicenseeId", "IsBrokerInCharge", "BrokerInChargeName"],
                group.Select(g =>
                {
                    var r = g.First();
                    return new object?[] { Guid.NewGuid(), id, firmIds[r.Company!], personIds[r.Number],
                        r.Type == "Broker" && r.Supervisor == r.Number,
                        r.Supervisor is null ? null : brokerNames.GetValueOrDefault(r.Supervisor) };
                }).ToList(), ct);
        }
        await BulkRosterPublicationGuard.CommitAsync(db, transaction, id, ct);
        return id;
    }

    private static string Required(string value, int max, string field) =>
        value.Length is > 0 && value.Length <= max ? value : throw new InvalidDataException($"Invalid Kansas {field}.");
    private static string? Optional(string value) => value is "" or "-" ? null : value;
    private static DateOnly? Date(string value) => Optional(value) is null ? null
        : DateOnly.TryParseExact(value, ["M/d/yyyy", "MM/dd/yyyy", "M/d/yy", "MM/dd/yy"],
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date
        : throw new InvalidDataException("Invalid Kansas published date.");
}
