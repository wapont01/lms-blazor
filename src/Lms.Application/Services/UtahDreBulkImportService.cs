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

public sealed record UtahDreRecord(string Number, string Type, string Name, string Status,
    DateOnly? Issued, DateOnly? Expires, string? Company, string? Broker, string[] Fields);

public sealed class UtahDreBulkImportService(ApplicationDbContext db)
{
    public const string State = "Utah";
    public const string SourcePage = "https://secure.utah.gov/rer/relv/search.html";
    public const string ParserVersion = "utah-dre-summary-all-status-csv-v1";
    public const string IndividualsFile = "Real_Estate_Agents_and_Brokers_Summary.csv";
    public const string CompaniesFile = "Real_Estate_Company_Summary.csv";
    public const long MaxFileBytes = 64L * 1024 * 1024;
    private const string Designation = " - Property Mgnt Sales Agent Designation";
    public static readonly string[] Headers =
    [
        "License #", "License Type", "Last Name", "First Name", "Middle Name", "Status",
        "Issue Date", "Expiration Date", "Association", "Association License Number", "Broker License #"
    ];
    public static IReadOnlyList<FloridaBulkFileDefinition> Definitions { get; } =
    [
        new(IndividualsFile, IndividualsFile, 11) { SourceUrl = SourcePage },
        new(CompaniesFile, CompaniesFile, 11) { SourceUrl = SourcePage }
    ];

    public static string BaseType(string type) => type.EndsWith(Designation, StringComparison.Ordinal)
        ? type[..^Designation.Length] : type;
    public static bool IsRealEstate(string type) =>
        BaseType(type) is "Sales Agent" or "Associate Broker" or "Principal Broker" or "Branch Broker" or "Dual Broker";
    private static bool IsCurrent(string status) => status is "Active" or "Active On Probation";

    public static List<UtahDreRecord> ReadRecords(string path, string file, CancellationToken ct = default,
        Action<long>? progress = null)
    {
        if (file is not (IndividualsFile or CompaniesFile)) throw new InvalidDataException("Unknown Utah summary file.");
        if (new FileInfo(path).Length > MaxFileBytes) throw new InvalidDataException("Utah summary exceeds 64 MiB.");
        var companies = file == CompaniesFile;
        using var parser = new TextFieldParser(path, new UTF8Encoding(false, true), true)
        {
            TextFieldType = FieldType.Delimited, HasFieldsEnclosedInQuotes = true, TrimWhiteSpace = false
        };
        parser.SetDelimiters(",");
        var rows = new List<UtahDreRecord>();
        var identities = new Dictionary<string, UtahDreRecord>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (parser.EndOfData || !parser.ReadFields()!.SequenceEqual(Headers))
                throw new InvalidDataException($"Utah {file} CSV header changed.");
            while (!parser.EndOfData)
            {
                ct.ThrowIfCancellationRequested();
                var fields = parser.ReadFields()!;
                if (fields.Length != Headers.Length) throw new InvalidDataException("Utah CSV column count changed.");
                string Text(int index) => fields[index].Trim();
                var type = Required(Text(1), 120, "license type");
                if (companies ? type is not ("Real Estate Company" or "Branch Office" or "Property Management Company")
                    : !IsRealEstate(type) && BaseType(type) is not ("Continuing Education Instructor" or "Prelicensing Real Estate Instructor"))
                    throw new InvalidDataException($"Unsupported Utah summary license type '{type}'.");
                var name = companies ? Text(8) : string.Join(' ', new[] { Text(3), Text(4), Text(2) }.Where(v => v.Length > 0));
                var row = new UtahDreRecord(Required(Text(0), 40, "license number"), type,
                    Required(name, companies ? 200 : 160, "name"), Required(Text(5), 40, "status"),
                    Date(Text(6)), Date(Text(7)), Optional(Text(9)), Optional(Text(10)), fields);
                if (row.Company?.Length > 40 || row.Broker?.Length > 40)
                    throw new InvalidDataException("Utah relationship number exceeds the model limit.");
                if (companies && !string.Equals(row.Number, row.Company, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Utah company license and association number disagree.");
                if (identities.TryGetValue(row.Number, out var previous)
                    && (previous.Type != row.Type || previous.Name != row.Name || previous.Status != row.Status
                        || previous.Issued != row.Issued || previous.Expires != row.Expires))
                    throw new InvalidDataException($"Conflicting Utah license identity '{row.Number}'.");
                identities.TryAdd(row.Number, row);
                rows.Add(row);
                if (rows.Count > 200_000) throw new InvalidDataException("Utah summary row limit exceeded.");
                if (rows.Count % 10_000 == 0) progress?.Invoke(rows.Count);
            }
        }
        catch (MalformedLineException ex) { throw new InvalidDataException("Malformed Utah CSV.", ex); }
        if (rows.Count == 0) throw new InvalidDataException("Utah summary is empty.");
        return rows;
    }

    public static async Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateArchiveAsync(string root,
        CancellationToken ct = default, Action<string, long, long>? progress = null)
    {
        await using var manifest = File.OpenRead(FloridaBulkImportService.ArchiveFile(root, "manifest.json"));
        var entries = await JsonSerializer.DeserializeAsync<List<FloridaBulkManifestEntry>>(manifest, cancellationToken: ct)
            ?? throw new InvalidDataException("Missing Utah acquisition manifest.");
        if (entries.Count != Definitions.Count || entries.Select(e => e.File).Distinct().Count() != entries.Count
            || Definitions.Any(d => entries.All(e => e.File != d.Name)))
            throw new InvalidDataException("Utah requires both complete official summary CSVs.");
        foreach (var entry in entries)
        {
            if (entry.SourceUrl != SourcePage || entry.Rows <= 0 || entry.Bytes <= 0 || entry.VerifiedAtUtc == default
                || entry.Columns.Count != 1 || !entry.Columns.TryGetValue("11", out var count) || count != entry.Rows
                || entry.SourceRowCount is { } published && published != entry.Rows)
                throw new InvalidDataException("Invalid Utah acquisition manifest.");
            var path = FloridaBulkImportService.ArchiveFile(root, entry.File);
            await using var file = File.OpenRead(path);
            if (file.Length != entry.Bytes || !string.Equals(Convert.ToHexString(await SHA256.HashDataAsync(file, ct)),
                entry.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Utah summary integrity verification failed.");
            if (ReadRecords(path, entry.File, ct, rows => progress?.Invoke(entry.File, rows, file.Length)).Count != entry.Rows)
                throw new InvalidDataException("Utah summary row count differs from the manifest.");
        }
        return entries;
    }

    public async Task<Guid> ImportArchiveAsync(string root, CancellationToken ct = default,
        Action<string, long, long>? progress = null, Action<long>? staged = null)
    {
        var entries = await ValidateArchiveAsync(root, ct, progress);
        var sources = Definitions.ToDictionary(d => d.Name,
            d => ReadRecords(FloridaBulkImportService.ArchiveFile(root, d.Name), d.Name, ct));
        var individualRows = sources[IndividualsFile];
        var companyRows = sources[CompaniesFile];
        var people = individualRows.Where(r => IsRealEstate(r.Type)).DistinctBy(r => r.Number, StringComparer.OrdinalIgnoreCase).ToList();
        var firms = companyRows.GroupBy(r => r.Number, StringComparer.OrdinalIgnoreCase).ToList();
        if (people.Count == 0) throw new InvalidDataException("Utah summary contains no real-estate licensees.");
        var firmRows = firms.ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var links = individualRows.Where(r => IsRealEstate(r.Type) && IsCurrent(r.Status) && r.Company is not null
                && firmRows.TryGetValue(r.Company, out var company) && IsCurrent(company.Status))
            .GroupBy(r => (Person: r.Number.ToUpperInvariant(), Company: r.Company!.ToUpperInvariant())).ToList();
        var brokers = people.Where(r => BaseType(r.Type) != "Sales Agent" && IsCurrent(r.Status))
            .ToDictionary(r => r.Number, r => r.Name, StringComparer.OrdinalIgnoreCase);
        string? Broker(IEnumerable<UtahDreRecord> rows)
        {
            var values = rows.Select(r => r.Broker).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            return values.Count == 1 ? values[0] : null;
        }
        var id = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(ParserVersion + string.Join("|",
            Definitions.Select(d => entries.Single(e => e.File == d.Name).Sha256.ToUpperInvariant())))).AsSpan(0, 16));
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var existing = await db.RegulatoryDataSnapshots.SingleOrDefaultAsync(s => s.Id == id, ct);
        var current = await RegulatoryRoster.Published(db.RegulatoryDataSnapshots.Where(s => s.State == State))
            .Select(s => (Guid?)s.Id).FirstOrDefaultAsync(ct);
        if (existing is not null)
        {
            if (existing.State != State || existing.ParserVersion != ParserVersion
                || existing.Status is not (RegulatorySnapshotStatuses.Approved or RegulatorySnapshotStatuses.PendingReview)
                || await db.RegulatorySourceRecords.CountAsync(r => r.SnapshotId == id, ct) != individualRows.Count + companyRows.Count
                || await db.RegulatoryLicensees.CountAsync(r => r.SnapshotId == id, ct) != people.Count
                || await db.RegulatoryFirms.CountAsync(r => r.SnapshotId == id, ct) != firms.Count
                || await db.RegulatoryFirmLicenseeAffiliations.CountAsync(r => r.SnapshotId == id, ct) != links.Count
                || await db.RegulatoryFirmLocations.AnyAsync(r => r.SnapshotId == id, ct))
                throw new InvalidDataException("Existing Utah snapshot conflicts with the validated summaries.");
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
            [[id, State, "Utah DRE public licensee and company summaries (all published statuses)", SourcePage, ParserVersion,
                entries.Max(e => e.VerifiedAtUtc).UtcDateTime, now, RegulatorySnapshotStatuses.Approved, now, now]], ct);
        long total = 0;
        var sourceRows = sources.SelectMany(file => file.Value.Select((row, index) => (File: file.Key, Row: index + 1, Record: row)))
            .Select((r, index) => (Source: r, Index: index + 1));
        foreach (var batch in sourceRows.Chunk(100))
        {
            await FloridaBulkImportService.InsertBatch(connection, sqlTransaction, "RegulatorySourceRecords",
                ["Id", "SnapshotId", "SourceRowNumber", "LicenseNumber", "LicenseType", "LicenseStatus", "SourceRecordJson"],
                batch.Select(r => new object?[] { Guid.NewGuid(), id, r.Index, r.Source.Record.Number, r.Source.Record.Type,
                    r.Source.Record.Status, JsonSerializer.Serialize(new { source_file = r.Source.File, source_row = r.Source.Row,
                        fields = Headers.Zip(r.Source.Record.Fields).ToDictionary(p => p.First, p => p.Second) }) }).ToList(), ct);
            total += batch.Length; staged?.Invoke(total);
        }
        var personIds = people.ToDictionary(r => r.Number, _ => Guid.NewGuid(), StringComparer.OrdinalIgnoreCase);
        var firmIds = firms.ToDictionary(g => g.Key, _ => Guid.NewGuid(), StringComparer.OrdinalIgnoreCase);
        foreach (var batch in people.Chunk(100))
        {
            await FloridaBulkImportService.InsertBatch(connection, sqlTransaction, "RegulatoryLicensees",
                ["Id", "SnapshotId", "State", "LicenseNumber", "Name", "LicenseType", "LicenseLevel", "LicenseStatus",
                    "LicenseIssuedDate", "OriginalLicenseDate", "LicenseRenewalDate", "IsRestricted", "EthicsAndAgencyOnly", "IsBicEligible"],
                batch.Select(r => new object?[] { personIds[r.Number], id, State, r.Number, r.Name,
                    r.Type.EndsWith(Designation, StringComparison.Ordinal) ? BaseType(r.Type) + " - Property Management" : r.Type,
                    BaseType(r.Type), r.Status, r.Issued, r.Issued, r.Expires, false, false, false }).ToList(), ct);
            total += batch.Length; staged?.Invoke(total);
        }
        foreach (var batch in firms.Chunk(100))
        {
            await FloridaBulkImportService.InsertBatch(connection, sqlTransaction, "RegulatoryFirms",
                ["Id", "SnapshotId", "State", "LicenseNumber", "LegalName", "LicenseStatus", "LicenseIssuedDate", "LicenseRenewalDate", "QualifyingBrokerName"],
                batch.Select(g =>
                {
                    var row = g.First();
                    var broker = Broker(g);
                    return new object?[] { firmIds[g.Key], id, State, g.Key, row.Name, row.Status, row.Issued, row.Expires,
                        broker is null ? null : brokers.GetValueOrDefault(broker) };
                }).ToList(), ct);
        }
        foreach (var batch in links.Chunk(100))
        {
            await FloridaBulkImportService.InsertBatch(connection, sqlTransaction, "RegulatoryFirmLicenseeAffiliations",
                ["Id", "SnapshotId", "FirmId", "LicenseeId", "IsBrokerInCharge", "BrokerInChargeName"],
                batch.Select(g =>
                {
                    var broker = Broker(g);
                    return new object?[] { Guid.NewGuid(), id, firmIds[g.Key.Company], personIds[g.Key.Person],
                        broker is not null && brokers.ContainsKey(g.Key.Person)
                            && string.Equals(broker, g.Key.Person, StringComparison.OrdinalIgnoreCase),
                        broker is null ? null : brokers.GetValueOrDefault(broker) };
                }).ToList(), ct);
        }
        await BulkRosterPublicationGuard.CommitAsync(db, transaction, id, ct);
        return id;
    }

    private static string Required(string value, int max, string field) =>
        value.Length is > 0 && value.Length <= max ? value : throw new InvalidDataException($"Invalid Utah {field}.");
    private static string? Optional(string value) => value is "" or "-" ? null : value;
    private static DateOnly? Date(string value)
    {
        if (Optional(value) is null) return null;
        if (value.StartsWith("=\"", StringComparison.Ordinal) && value.EndsWith('"')) value = value[2..^1];
        return DateOnly.TryParseExact(value, ["M/d/yyyy", "MM/dd/yyyy", "M/d/yy", "MM/dd/yy"],
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date
            : throw new InvalidDataException("Invalid Utah published date.");
    }
}
