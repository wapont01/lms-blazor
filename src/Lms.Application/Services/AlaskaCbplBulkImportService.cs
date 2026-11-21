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

public sealed record AlaskaCbplRecord(long Row, string Program, string Type, string Number, string Name,
    string? Dba, string Status, DateOnly? Issued, DateOnly? Expires, string? Address, string[] Fields);

public sealed class AlaskaCbplBulkImportService(ApplicationDbContext db)
{
    public const string State = "Alaska";
    public const string ParserVersion = "alaska-cbpl-full-real-estate-csv-v1";
    public const string SourcePage = "https://www.commerce.alaska.gov/cbp/main/";
    public const string DownloadUrl = "https://www.commerce.alaska.gov/cbp/main/dbDownload/ProfessionalLicenseDownload";
    public const string FileName = "ProfessionalLicenseDownload.csv";
    public static readonly string[] Headers =
    [
        "Program", "ProfType", "LicenseNum", "DBA", "Owners", "Status", "DateIssued", "DateEffective",
        "DateExpired", "ADDRESS1", "ADDRESS2", "CITY", "STATE", "ZIP"
    ];
    public static IReadOnlyList<FloridaBulkFileDefinition> Definitions { get; } =
        [new(FileName, FileName, Headers.Length) { SourceUrl = DownloadUrl }];

    public static List<AlaskaCbplRecord> ReadRecords(string path, out long totalRows,
        CancellationToken ct = default, Action<long>? progress = null)
    {
        using var parser = new TextFieldParser(path, new UTF8Encoding(false, true), true)
        {
            TextFieldType = FieldType.Delimited, HasFieldsEnclosedInQuotes = true, TrimWhiteSpace = false
        };
        parser.SetDelimiters(",");
        var rows = new List<AlaskaCbplRecord>();
        var identities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        totalRows = 0;
        try
        {
            if (parser.EndOfData || !parser.ReadFields()!.SequenceEqual(Headers))
                throw new InvalidDataException("Alaska professional-license CSV header changed.");
            while (!parser.EndOfData)
            {
                ct.ThrowIfCancellationRequested();
                var fields = parser.ReadFields()!;
                totalRows++;
                if (totalRows > 1_000_000 || fields.Length != Headers.Length)
                    throw new InvalidDataException("Alaska CSV column count or one-million-row limit exceeded.");
                if (totalRows % 10_000 == 0) progress?.Invoke(totalRows);
                string Text(int index) => fields[index].Trim();
                var program = Text(0);
                if (program is not ("Real Estate" or "Real Estate Office")) continue;
                var type = Text(1);
                if (program == "Real Estate" && type is not ("Broker" or "Associate Broker" or "Salesperson")
                    || program == "Real Estate Office" && type is not ("Real Estate Office Main" or "Real Estate Office Branch"))
                    throw new InvalidDataException("Unexpected Alaska real-estate license type.");
                var number = Required(Text(2), 40, "license number");
                if (!identities.Add(number))
                    throw new InvalidDataException("Duplicate Alaska real-estate license number.");
                var owners = Text(4);
                var dba = Text(3);
                var name = Required(owners.Length > 0 ? owners : program == "Real Estate Office" ? dba : "",
                    program == "Real Estate" ? 160 : 200, "name");
                if (dba.Length > 200) throw new InvalidDataException("Alaska DBA exceeds the model limit.");
                var address = string.Join(", ", new[] { Text(9), Text(10), Text(11),
                    string.Join(' ', new[] { Text(12), Text(13) }.Where(part => part.Length > 0)) }
                    .Where(part => part.Length > 0));
                if (address.Length > 500) throw new InvalidDataException("Alaska address exceeds the model limit.");
                var issued = Date(Text(6));
                _ = Date(Text(7));
                var expires = Date(Text(8));
                rows.Add(new(totalRows + 1, program, type, number, name, dba.Length == 0 ? null : dba,
                    Required(Text(5), 40, "status"), issued, expires, address.Length == 0 ? null : address, fields));
            }
        }
        catch (MalformedLineException ex) { throw new InvalidDataException("Malformed Alaska professional-license CSV.", ex); }
        catch (DecoderFallbackException ex) { throw new InvalidDataException("Alaska CSV must be valid UTF-8.", ex); }
        if (!rows.Any(row => row.Program == "Real Estate") || !rows.Any(row => row.Program == "Real Estate Office"))
            throw new InvalidDataException("Alaska full export must include real-estate licensees and offices.");
        progress?.Invoke(totalRows);
        return rows;
    }

    public static long CheckFile(string path, CancellationToken ct = default, Action<long>? progress = null)
    {
        _ = ReadRecords(path, out var rows, ct, progress);
        return rows;
    }

    public static async Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateArchiveAsync(string root,
        CancellationToken ct = default, Action<string, long, long>? progress = null)
    {
        await using var manifest = File.OpenRead(FloridaBulkImportService.ArchiveFile(root, "manifest.json"));
        var entries = await JsonSerializer.DeserializeAsync<List<FloridaBulkManifestEntry>>(manifest, cancellationToken: ct)
            ?? throw new InvalidDataException("Missing Alaska acquisition manifest.");
        if (entries.Count != 1 || entries[0].File != FileName)
            throw new InvalidDataException("Alaska archive requires the full professional-license CSV.");
        var entry = entries[0];
        if (entry.SourceUrl != DownloadUrl || entry.Rows <= 0 || entry.Bytes <= 0 || entry.VerifiedAtUtc == default
            || entry.Columns.Count != 1 || !entry.Columns.TryGetValue("14", out var count) || count != entry.Rows)
            throw new InvalidDataException("Invalid Alaska acquisition manifest.");
        var path = FloridaBulkImportService.ArchiveFile(root, FileName);
        await using var file = File.OpenRead(path);
        if (file.Length != entry.Bytes || !Convert.ToHexString(await SHA256.HashDataAsync(file, ct))
            .Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Alaska CSV integrity verification failed.");
        if (CheckFile(path, ct, rows => progress?.Invoke(FileName, rows, file.Length)) != entry.Rows)
            throw new InvalidDataException("Alaska CSV row count differs from its manifest.");
        return entries;
    }

    public async Task<Guid> ImportArchiveAsync(string root, CancellationToken ct = default,
        Action<string, long, long>? progress = null, Action<long>? staged = null)
    {
        var entries = await ValidateArchiveAsync(root, ct, progress);
        var source = ReadRecords(FloridaBulkImportService.ArchiveFile(root, FileName), out _, ct);
        var people = source.Where(row => row.Program == "Real Estate").ToList();
        var offices = source.Where(row => row.Program == "Real Estate Office").ToList();
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(ParserVersion + entries[0].Sha256.ToUpperInvariant()));
        var id = new Guid(digest.AsSpan(0, 16));
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var existing = await db.RegulatoryDataSnapshots.SingleOrDefaultAsync(row => row.Id == id, ct);
        if (existing is not null)
        {
            if (existing.State != State || existing.ParserVersion != ParserVersion
                || existing.Status is not (RegulatorySnapshotStatuses.Approved or RegulatorySnapshotStatuses.PendingReview)
                || await db.RegulatorySourceRecords.CountAsync(row => row.SnapshotId == id, ct) != source.Count
                || await db.RegulatoryLicensees.CountAsync(row => row.SnapshotId == id, ct) != people.Count
                || await db.RegulatoryFirms.CountAsync(row => row.SnapshotId == id, ct) != offices.Count
                || await db.RegulatoryFirmLicenseeAffiliations.AnyAsync(row => row.SnapshotId == id, ct))
                throw new InvalidDataException("Existing Alaska snapshot conflicts with the validated archive.");
            var current = await RegulatoryRoster.Published(db.RegulatoryDataSnapshots.Where(row => row.State == State))
                .Select(row => row.Id).FirstAsync(ct);
            if (current != id) { existing.ActivatedAtUtc = DateTime.UtcNow; await db.SaveChangesAsync(ct); }
            await BulkRosterPublicationGuard.CommitAsync(db, transaction, id, ct, alreadyCurrent: current == id);
            return id;
        }
        var connection = db.Database.GetDbConnection();
        var sqlTransaction = transaction.GetDbTransaction();
        var now = DateTime.UtcNow;
        await FloridaBulkImportService.InsertBatch(connection, sqlTransaction, "RegulatoryDataSnapshots",
            ["Id", "State", "SourceName", "SourceUrl", "ParserVersion", "RetrievedAtUtc", "ImportedAtUtc", "Status", "ReviewedAtUtc", "ActivatedAtUtc"],
            [[id, State, "Alaska CBPL manually acquired full professional CSV - real estate", SourcePage, ParserVersion,
                entries[0].VerifiedAtUtc.UtcDateTime, now, RegulatorySnapshotStatuses.Approved, now, now]], ct);
        long total = 0;
        foreach (var group in source.Chunk(100))
        {
            await FloridaBulkImportService.InsertBatch(connection, sqlTransaction, "RegulatorySourceRecords",
                ["Id", "SnapshotId", "SourceRowNumber", "LicenseNumber", "LicenseType", "LicenseStatus", "SourceRecordJson"],
                group.Select(row => new object?[] { Guid.NewGuid(), id, row.Row, row.Number, row.Type, row.Status,
                    JsonSerializer.Serialize(new { source_file = FileName, source_row = row.Row,
                        fields = Headers.Zip(row.Fields).ToDictionary(pair => pair.First, pair => pair.Second) }) }).ToList(), ct);
            total += group.Length; staged?.Invoke(total);
        }
        foreach (var group in people.Chunk(100))
        {
            await FloridaBulkImportService.InsertBatch(connection, sqlTransaction, "RegulatoryLicensees",
                ["Id", "SnapshotId", "State", "LicenseNumber", "Name", "LicenseType", "SourceLicenseType", "LicenseStatus",
                    "LicenseIssuedDate", "LicenseRenewalDate", "IsRestricted", "EthicsAndAgencyOnly", "IsBicEligible"],
                group.Select(row => new object?[] { Guid.NewGuid(), id, State, row.Number, row.Name, row.Type,
                    row.Type, row.Status, row.Issued, row.Expires, false, false, false }).ToList(), ct);
            total += group.Length; staged?.Invoke(total);
        }
        foreach (var group in offices.Chunk(100))
        {
            await FloridaBulkImportService.InsertBatch(connection, sqlTransaction, "RegulatoryFirms",
                ["Id", "SnapshotId", "State", "LicenseNumber", "LegalName", "TradeName", "LicenseStatus",
                    "LicenseIssuedDate", "LicenseRenewalDate", "Address", "Industry"],
                group.Select(row => new object?[] { Guid.NewGuid(), id, State, row.Number, row.Name,
                    row.Dba == row.Name ? null : row.Dba, row.Status, row.Issued, row.Expires, row.Address,
                    RegulatoryIndustries.RealEstate }).ToList(), ct);
            total += group.Length; staged?.Invoke(total);
        }
        ct.ThrowIfCancellationRequested();
        await BulkRosterPublicationGuard.CommitAsync(db, transaction, id, ct);
        return id;
    }

    private static string Required(string value, int limit, string field) =>
        value.Length is > 0 && value.Length <= limit ? value : throw new InvalidDataException("Invalid Alaska " + field + ".");
    private static DateOnly? Date(string value) => value.Length == 0 ? null
        : DateOnly.TryParseExact(value, ["M/d/yyyy", "MM/dd/yyyy"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date : throw new InvalidDataException("Invalid Alaska published date.");
}
