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

public sealed record IowaPlbRecord(string Number, string Type, string Name, DateOnly? Issued,
    DateOnly? Expires, string[] Fields);

public sealed class IowaPlbBulkImportService(ApplicationDbContext db)
{
    public const string State = "Iowa";
    public const string SourcePage = "https://ia-plb.my.site.com/LicenseSearchPage";
    public const string ParserVersion = "iowa-plb-active-groups-csv-v1";
    public const string AkFile = "iowa-active-a-k.csv";
    public const string LzFile = "iowa-active-l-z.csv";
    public const long MaxFileBytes = 64L * 1024 * 1024;
    public static readonly string[] Headers =
    [
        "Number", "License Type", "License Status", "Issue Method", "Display Name", "Primary Phone",
        "Entity Type", "Issue Date", "Expiration Date", "Firm Name"
    ];
    public static IReadOnlyList<FloridaBulkFileDefinition> Definitions { get; } =
    [
        new(AkFile, AkFile, 11) { SourceUrl = SourcePage },
        new(LzFile, LzFile, 11) { SourceUrl = SourcePage }
    ];
    public static bool IsPerson(string type) => type is "Real Estate Salesperson" or "Real Estate Broker Associate"
        or "Real Estate Broker Officer" or "Real Estate Additional Broker Officer";
    public static bool IsFirm(string type) => type is "Real Estate Firm" or "Real Estate Branch"
        or "Real Estate Trade Name" or "Real Estate Broker Sole Proprietor";
    public static bool Consistent(IEnumerable<IowaPlbRecord> records) =>
        records.Select(r => (r.Type, r.Name, r.Issued, r.Expires)).Distinct().Count() == 1;

    public static List<IowaPlbRecord> ReadRecords(string path, CancellationToken ct = default, Action<long>? progress = null)
    {
        if (new FileInfo(path).Length > MaxFileBytes) throw new InvalidDataException("Iowa export exceeds 64 MiB.");
        using var parser = new TextFieldParser(path, new UTF8Encoding(false, true), true)
        {
            TextFieldType = FieldType.Delimited, HasFieldsEnclosedInQuotes = true, TrimWhiteSpace = false
        };
        parser.SetDelimiters(",");
        var records = new List<IowaPlbRecord>();
        try
        {
            if (parser.EndOfData || !parser.ReadFields()!.SequenceEqual(Headers))
                throw new InvalidDataException("Iowa PLB export header changed.");
            while (!parser.EndOfData)
            {
                ct.ThrowIfCancellationRequested();
                var fields = ReadPublishedRow(parser);
                // The official export has ten header cells but an eleventh empty cell on every data row.
                if (fields.Length != 11 || fields[10].Length != 0)
                    throw new InvalidDataException("Iowa PLB export column layout changed.");
                string Text(int index) => fields[index].Trim();
                var type = Text(1);
                if (!IsPerson(type) && !IsFirm(type)) throw new InvalidDataException($"Unsupported Iowa license type '{type}'.");
                if (Text(2) != "Active") throw new InvalidDataException("Iowa Active roster contains another license status.");
                var number = Required(Text(0), 40, "license number");
                if (number[0] is not ('S' or 'T' or 'F' or 'B') || number.Length < 2 || !number[1..].All(char.IsAsciiDigit))
                    throw new InvalidDataException("Invalid Iowa published license number format.");
                records.Add(new(number, type, Required(Text(4), IsPerson(type) ? 160 : 200, "display name"),
                    Date(Text(7)), Date(Text(8)), fields));
                if (records.Count > 200_000) throw new InvalidDataException("Iowa export row limit exceeded.");
                if (records.Count % 10_000 == 0) progress?.Invoke(records.Count);
            }
        }
        catch (MalformedLineException ex) { throw new InvalidDataException("Malformed Iowa PLB CSV.", ex); }
        if (records.Count == 0) throw new InvalidDataException("Iowa export is empty.");
        return records;
    }

    private static string[] ReadPublishedRow(TextFieldParser parser)
    {
        try { return parser.ReadFields()!; }
        catch (MalformedLineException)
        {
            // Some official names contain literal, unescaped quotes inside otherwise quoted cells.
            var line = parser.ErrorLine;
            if (line.Contains('\r') || line.Contains('\n') || !line.StartsWith('"') || !line.EndsWith("\",", StringComparison.Ordinal))
                throw;
            var cells = line[1..^2].Split("\",\"", StringSplitOptions.None);
            if (cells.Length != 10 || cells.Where((_, index) => index is not (4 or 9)).Any(cell => cell.Contains('"'))
                || !cells[4].Contains('"') && !cells[9].Contains('"'))
                throw;
            return [.. cells, ""];
        }
    }

    public static async Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateArchiveAsync(string root,
        CancellationToken ct = default, Action<string, long, long>? progress = null)
    {
        await using var manifest = File.OpenRead(FloridaBulkImportService.ArchiveFile(root, "manifest.json"));
        var entries = await JsonSerializer.DeserializeAsync<List<FloridaBulkManifestEntry>>(manifest, cancellationToken: ct)
            ?? throw new InvalidDataException("Missing Iowa acquisition manifest.");
        if (entries.Count != 2 || entries.Select(e => e.File).Distinct().Count() != 2
            || Definitions.Any(d => entries.All(e => e.File != d.Name)))
            throw new InvalidDataException("Iowa requires both complete Active A-K and L-Z exports.");
        foreach (var entry in entries)
        {
            if (entry.SourceUrl != SourcePage || entry.Rows <= 0 || entry.Bytes <= 0 || entry.VerifiedAtUtc == default
                || entry.Columns.Count != 1 || !entry.Columns.TryGetValue("11", out var count) || count != entry.Rows
                || entry.SourceRowCount is { } published && published != entry.Rows)
                throw new InvalidDataException("Invalid Iowa acquisition manifest.");
            var path = FloridaBulkImportService.ArchiveFile(root, entry.File);
            await using var file = File.OpenRead(path);
            if (file.Length != entry.Bytes || !string.Equals(Convert.ToHexString(await SHA256.HashDataAsync(file, ct)),
                entry.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Iowa export integrity verification failed.");
            if (ReadRecords(path, ct, rows => progress?.Invoke(entry.File, rows, file.Length)).Count != entry.Rows)
                throw new InvalidDataException("Iowa export row count differs from the manifest.");
        }
        return entries;
    }

    public async Task<Guid> ImportArchiveAsync(string root, CancellationToken ct = default,
        Action<string, long, long>? progress = null, Action<long>? staged = null)
    {
        var entries = await ValidateArchiveAsync(root, ct, progress);
        var sources = Definitions.ToDictionary(d => d.Name,
            d => ReadRecords(FloridaBulkImportService.ArchiveFile(root, d.Name), ct));
        var identities = sources.Values.SelectMany(rows => rows).GroupBy(r => r.Number, StringComparer.OrdinalIgnoreCase).ToList();
        var conflicts = identities.Where(g => !Consistent(g)).Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var records = identities.Where(g => !conflicts.Contains(g.Key)).Select(g => g.First()).ToList();
        var people = records.Where(r => IsPerson(r.Type)).ToList();
        var firms = records.Where(r => IsFirm(r.Type)).ToList();
        if (people.Count == 0 || firms.Count == 0) throw new InvalidDataException("Iowa exports lack unambiguous people or business credentials.");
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
                || await db.RegulatorySourceRecords.CountAsync(r => r.SnapshotId == id, ct) != sources.Values.Sum(rows => rows.Count)
                || await db.RegulatoryLicensees.CountAsync(r => r.SnapshotId == id, ct) != people.Count
                || await db.RegulatoryFirms.CountAsync(r => r.SnapshotId == id, ct) != firms.Count
                || await db.RegulatoryFirmLicenseeAffiliations.AnyAsync(r => r.SnapshotId == id, ct)
                || await db.RegulatoryFirmLocations.AnyAsync(r => r.SnapshotId == id, ct))
                throw new InvalidDataException("Existing Iowa snapshot conflicts with the validated exports.");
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
        var sourceName = $"Iowa PLB statewide Active A-K/L-Z exports; {conflicts.Count} conflicting license numbers retained as evidence only";
        await FloridaBulkImportService.InsertBatch(connection, sqlTransaction, "RegulatoryDataSnapshots",
            ["Id", "State", "SourceName", "SourceUrl", "ParserVersion", "RetrievedAtUtc", "ImportedAtUtc", "Status", "ReviewedAtUtc", "ActivatedAtUtc"],
            [[id, State, sourceName, SourcePage, ParserVersion, entries.Max(e => e.VerifiedAtUtc).UtcDateTime, now,
                RegulatorySnapshotStatuses.Approved, now, now]], ct);
        long total = 0;
        var sourceRows = sources.SelectMany(file => file.Value.Select((row, index) => (File: file.Key, Row: index + 1, Record: row)))
            .Select((r, index) => (Source: r, Index: index + 1));
        foreach (var batch in sourceRows.Chunk(100))
        {
            await FloridaBulkImportService.InsertBatch(connection, sqlTransaction, "RegulatorySourceRecords",
                ["Id", "SnapshotId", "SourceRowNumber", "LicenseNumber", "LicenseType", "LicenseStatus", "SourceRecordJson"],
                batch.Select(r => new object?[] { Guid.NewGuid(), id, r.Index, r.Source.Record.Number, r.Source.Record.Type, "Active",
                    JsonSerializer.Serialize(new { source_file = r.Source.File, source_row = r.Source.Row,
                        normalization = conflicts.Contains(r.Source.Record.Number) ? "Conflicting license identity; source evidence only" : "Imported",
                        fields = Headers.Zip(r.Source.Record.Fields).ToDictionary(p => p.First, p => p.Second),
                        trailing_empty_cell = r.Source.Record.Fields[10] }) }).ToList(), ct);
            total += batch.Length; staged?.Invoke(total);
        }
        foreach (var batch in people.Chunk(100))
        {
            await FloridaBulkImportService.InsertBatch(connection, sqlTransaction, "RegulatoryLicensees",
                ["Id", "SnapshotId", "State", "LicenseNumber", "Name", "LicenseType", "LicenseLevel", "LicenseStatus",
                    "LicenseIssuedDate", "OriginalLicenseDate", "LicenseRenewalDate", "IsRestricted", "EthicsAndAgencyOnly", "IsBicEligible"],
                batch.Select(r => new object?[] { Guid.NewGuid(), id, State, r.Number, r.Name, r.Type,
                    r.Type == "Real Estate Salesperson" ? "Salesperson" : r.Type == "Real Estate Broker Associate" ? "Broker" : "Managing Broker",
                    "Active", r.Issued, r.Issued, r.Expires, false, false, false }).ToList(), ct);
            total += batch.Length; staged?.Invoke(total);
        }
        foreach (var batch in firms.Chunk(100))
            await FloridaBulkImportService.InsertBatch(connection, sqlTransaction, "RegulatoryFirms",
                ["Id", "SnapshotId", "State", "LicenseNumber", "LegalName", "LicenseStatus", "LicenseIssuedDate", "LicenseRenewalDate"],
                batch.Select(r => new object?[] { Guid.NewGuid(), id, State, r.Number, r.Name, "Active", r.Issued, r.Expires }).ToList(), ct);
        await BulkRosterPublicationGuard.CommitAsync(db, transaction, id, ct);
        return id;
    }

    private static string Required(string value, int max, string field) =>
        value.Length is > 0 && value.Length <= max ? value : throw new InvalidDataException($"Invalid Iowa {field}.");
    private static DateOnly? Date(string value) => value is "" or "-" ? null
        : DateOnly.TryParseExact(value, ["yyyy-MM-dd", "M/d/yyyy", "MM/dd/yyyy"],
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date
        : throw new InvalidDataException("Invalid Iowa published date.");
}
