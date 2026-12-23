using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lms.Application.Data;
using Lms.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Lms.Application.Services;

public sealed record NewJerseyNjdobiRow(
    string LicenseReference,
    string Name,
    string EmployeeReference,
    string BusinessAddress,
    string LicenseType,
    string LicenseStatus,
    string Partition,
    string? StatusDate,
    string? Expiration,
    string? FirstLicensed,
    string? EmployerName,
    string? EmployerReference,
    string? EmployerAddress,
    string? EmployerPhone,
    string? ProfileError);

public sealed class NewJerseyNjdobiBulkImportService(ApplicationDbContext db)
{
    public const string State = "New Jersey";
    public const string ParserVersion = "nj-dobi-adaptive-active-details-v3";
    public const string SourceUrl = "https://www-dobi.nj.gov/DOBI_LicSearch/recSearch.jsp";
    public const string CaptureFileName = "new-jersey-njdobi-active-salespersons.csv";

    public static IReadOnlyList<FloridaBulkFileDefinition> Definitions { get; } =
        [new(CaptureFileName, CaptureFileName, 15) { SourceUrl = SourceUrl }];

    public static IReadOnlyList<(string Code, string Name, bool IsFirm)> LicenseCategories { get; } =
        Array.AsReadOnly(new[]
        {
            ("SP", "SALESPERSON", false),
            ("SB", "BROKER/SALESPERSON", false),
            ("RB", "BROKER OF RECORD", false),
            ("SR", "SALESPERSON (REFERRAL)", false),
            ("BO", "BRANCH OFFICE", true),
            ("CO", "REAL ESTATE COMPANY", true),
            ("RC", "REAL ESTATE REFERRAL COMPANY", true)
        });

    public static IReadOnlyList<NewJerseyNjdobiRow> ReadRows(string path, CancellationToken ct = default)
    {
        if (new FileInfo(path).Length is <= 0 or > 256L * 1024 * 1024)
            throw new InvalidDataException("New Jersey capture CSV is empty or exceeds 256 MiB.");
        var rows = new List<NewJerseyNjdobiRow>();
        using var reader = new StreamReader(path, Encoding.UTF8, true);
        var header = reader.ReadLine();
        if (header?.TrimStart('\uFEFF') != "LicenseReference,Name,EmployeeReference,BusinessAddress,LicenseType,LicenseStatus,Partition,StatusDate,Expiration,FirstLicensed,EmployerName,EmployerReference,EmployerAddress,EmployerPhone,ProfileError")
            throw new InvalidDataException("Invalid New Jersey capture CSV header.");
        while (!reader.EndOfStream)
        {
            ct.ThrowIfCancellationRequested();
            var line = reader.ReadLine();
            if (line is null) break;
            var fields = ReadCsvLine(line);
            if (fields.Count != 15)
                throw new InvalidDataException("New Jersey capture CSV has an invalid row.");
            if (!long.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out _)
                || string.IsNullOrWhiteSpace(fields[1])
                || !LicenseCategories.Any(category => category.Name == fields[4])
                || fields[5] != "ACTIVELY LICENSED"
                || string.IsNullOrWhiteSpace(fields[6]))
                throw new InvalidDataException("New Jersey capture CSV contains an invalid active-salesperson row.");
            rows.Add(new(fields[0], fields[1], fields[2], fields[3], fields[4], fields[5], fields[6],
                fields[7], fields[8], fields[9], fields[10], fields[11], fields[12], fields[13], fields[14]));
        }
        if (rows.Count == 0 || rows.Select(row => row.LicenseReference).Distinct(StringComparer.Ordinal).Count() != rows.Count)
            throw new InvalidDataException("New Jersey capture must contain unique license references.");
        return rows;
    }

    public static long CheckFile(string path, CancellationToken ct = default) => ReadRows(path, ct).Count;

    public static async Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateArchiveAsync(
        string root, CancellationToken ct = default, Action<string, long, long>? progress = null)
    {
        await using var manifest = File.OpenRead(FloridaBulkImportService.ArchiveFile(root, "manifest.json"));
        var entries = await JsonSerializer.DeserializeAsync<List<FloridaBulkManifestEntry>>(manifest, cancellationToken: ct)
            ?? throw new InvalidDataException("Missing New Jersey archive manifest.");
        var matches = entries.Where(entry => entry.File == CaptureFileName).ToArray();
        if (matches.Length != 1)
            throw new InvalidDataException($"New Jersey archive requires exactly one {CaptureFileName}.");
        var entry = matches[0];
        if (entry.SourceUrl != SourceUrl || entry.Rows <= 0 || entry.Bytes <= 0
            || entry.VerifiedAtUtc == default || entry.Columns.Count != 1
            || !entry.Columns.TryGetValue("15", out var columns) || columns != entry.Rows)
            throw new InvalidDataException("Invalid New Jersey archive manifest.");
        var path = FloridaBulkImportService.ArchiveFile(root, CaptureFileName);
        await using var stream = File.OpenRead(path);
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
        if (stream.Length != entry.Bytes || !hash.Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("New Jersey archive hash/size mismatch.");
        var count = CheckFile(path, ct);
        if (count != entry.Rows)
            throw new InvalidDataException("New Jersey archive row count mismatch.");
        progress?.Invoke(CaptureFileName, count, stream.Length);
        return entries;
    }

    public async Task<Guid> ImportArchiveAsync(string root, CancellationToken ct = default,
        Action<string, long, long>? progress = null, Action<long>? staged = null)
    {
        await ValidateArchiveAsync(root, ct, progress);
        var path = FloridaBulkImportService.ArchiveFile(root, CaptureFileName);
        var rows = ReadRows(path, ct);
        var fingerprint = SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n',
            rows.Select(row => $"{row.LicenseReference}|{row.Name}|{row.EmployeeReference}|{row.BusinessAddress}|{row.LicenseType}|{row.StatusDate}|{row.Expiration}|{row.FirstLicensed}|{row.EmployerName}|{row.EmployerReference}|{row.EmployerAddress}|{row.EmployerPhone}|{row.Partition}"))));
        var id = new Guid(fingerprint.AsSpan(0, 16));
        var individualRows = rows.Where(row =>
            LicenseCategories.Any(category => category.Name == row.LicenseType && !category.IsFirm)).ToArray();
        var firmRows = rows.Where(row =>
            LicenseCategories.Any(category => category.Name == row.LicenseType && category.IsFirm)).ToArray();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var existing = await db.RegulatoryDataSnapshots.SingleOrDefaultAsync(snapshot => snapshot.Id == id, ct);
        if (existing is not null)
        {
            if (existing.State != State || existing.ParserVersion != ParserVersion
                || await db.RegulatoryLicensees.CountAsync(row => row.SnapshotId == id, ct) != individualRows.Length
                || await db.RegulatoryFirms.CountAsync(row => row.SnapshotId == id, ct) != firmRows.Length)
                throw new InvalidDataException("Existing New Jersey snapshot differs from this capture.");
            staged?.Invoke(rows.Count);
            await transaction.CommitAsync(ct);
            return id;
        }
        var now = DateTime.UtcNow;
        db.RegulatoryDataSnapshots.Add(new RegulatoryDataSnapshot
        {
            Id = id,
            State = State,
            ParserVersion = ParserVersion,
            SourceName = "New Jersey DOBI active real-estate licensees and firms",
            SourceUrl = SourceUrl,
            RetrievedAtUtc = now,
            ImportedAtUtc = now,
            Status = RegulatorySnapshotStatuses.PendingReview,
            ReviewedAtUtc = null,
            ActivatedAtUtc = null
        });
        for (var index = 0; index < rows.Count; index++)
        {
            ct.ThrowIfCancellationRequested();
            var row = rows[index];
            db.RegulatorySourceRecords.Add(new RegulatorySourceRecord
            {
                SnapshotId = id,
                SourceRowNumber = index + 1,
                LicenseNumber = row.LicenseReference,
                LicenseType = row.LicenseType,
                LicenseStatus = "ACTIVELY LICENSED",
                SourceRecordJson = JsonSerializer.Serialize(row)
            });
        }
        var licensees = new List<(NewJerseyNjdobiRow Row, RegulatoryLicensee Entity)>();
        foreach (var row in individualRows)
        {
            var licensee = new RegulatoryLicensee
            {
                SnapshotId = id,
                State = State,
                LicenseNumber = row.LicenseReference,
                Name = row.Name,
                LicenseType = row.LicenseType,
                SourceLicenseType = row.LicenseType,
                LicenseStatus = "Active",
                OriginalLicenseDate = ParseDate(row.FirstLicensed),
                LicenseIssuedDate = ParseDate(row.FirstLicensed),
                LicenseRenewalDate = ParseDate(row.Expiration)
            };
            db.RegulatoryLicensees.Add(licensee);
            licensees.Add((row, licensee));
        }
        var firms = new Dictionary<string, RegulatoryFirm>(StringComparer.Ordinal);
        foreach (var row in firmRows)
        {
            var firm = new RegulatoryFirm
            {
                SnapshotId = id,
                State = State,
                LicenseNumber = row.LicenseReference,
                LegalName = row.Name,
                Address = row.BusinessAddress,
                LicenseStatus = "Active"
            };
            db.RegulatoryFirms.Add(firm);
            firms.TryAdd(row.LicenseReference, firm);
        }
        foreach (var (row, licensee) in licensees)
        {
            var employerReference = string.IsNullOrWhiteSpace(row.EmployerReference)
                ? row.EmployeeReference
                : row.EmployerReference;
            if (string.IsNullOrWhiteSpace(employerReference)
                || !firms.TryGetValue(employerReference, out var firm))
                continue;
            db.RegulatoryFirmLicenseeAffiliations.Add(new RegulatoryFirmLicenseeAffiliation
            {
                SnapshotId = id,
                FirmId = firm.Id,
                LicenseeId = licensee.Id,
                IsBrokerInCharge = row.LicenseType == "BROKER OF RECORD"
            });
        }
        staged?.Invoke(rows.Count);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return id;
    }

    private static IReadOnlyList<string> ReadCsvLine(string line)
    {
        var fields = new List<string>();
        var text = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (ch == '"' && i + 1 < line.Length && line[i + 1] == '"' && quoted)
            {
                text.Append('"');
                i++;
            }
            else if (ch == '"')
                quoted = !quoted;
            else if (ch == ',' && !quoted)
            {
                fields.Add(text.ToString());
                text.Clear();
            }
            else
                text.Append(ch);
        }
        fields.Add(text.ToString());
        return fields;
    }

    private static DateOnly? ParseDate(string? value) =>
        DateOnly.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date
            : null;
}
