using System.Security.Cryptography;
using System.Text.Json;
using Lms.Application.Data;
using Lms.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Lms.Application.Services;

public sealed record WisconsinRelationship(
    string RelationshipKind, string Name, string LicenseNumber, string Location, string Type, string? StartDate);

public sealed record WisconsinCredential(
    string CredentialNumber, string Profession, string CredentialType, string Name, string? Dba,
    string City, string State, string ZipCode, string? Granted, string Status, string DetailUrl,
    string? EligibleToPractice, string? ExpirationDate, string? MultiState, int? Orders,
    string? OtherNames, string? Specialities, string? SubSpecialities, WisconsinRelationship[] Relationships,
    string? DetailError);

public sealed record WisconsinDspsCapture(
    string State, string ParserVersion, string SourceUrl, string CheckedAtUtc,
    WisconsinCredential[] Credentials, Dictionary<string, int> ReportedTotals, string[] Warnings);

public sealed class WisconsinDspsBulkImportService(ApplicationDbContext db)
{
    public const string State = "Wisconsin";
    public const string ParserVersion = "wisconsin-dsps-license-detail-v1";
    public const string SourceUrl = "https://license.wi.gov/s/license-lookup";
    public const string CaptureFileName = "wisconsin-dsps-capture.json";
    public const string DeferredDetailPrefix = "Deferred detail failure for ";
    public static IReadOnlyList<FloridaBulkFileDefinition> Definitions { get; } =
        [new(CaptureFileName, CaptureFileName, 1) { SourceUrl = SourceUrl, Encoding = "utf-8 JSON" }];
    public static IReadOnlyList<string> LicenseNames { get; } =
        ["Real Estate Broker", "Real Estate Salesperson", "Real Estate Business Entity"];

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public static WisconsinDspsCapture ReadCapture(string path, CancellationToken ct = default)
    {
        if (new FileInfo(path).Length is <= 0 or > 512L * 1024 * 1024)
            throw new InvalidDataException("Wisconsin capture JSON is empty or exceeds 512 MiB.");
        var capture = JsonSerializer.Deserialize<WisconsinDspsCapture>(
            File.ReadAllBytes(path), JsonOptions)
            ?? throw new InvalidDataException("Wisconsin capture JSON is empty.");
        Validate(capture, ct);
        return capture;
    }

    public static long CheckFile(string path, CancellationToken ct = default) =>
        ReadCapture(path, ct).Credentials.Length;

    public static async Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateArchiveAsync(
        string root, CancellationToken ct = default, Action<string, long, long>? progress = null)
    {
        await using var manifest = File.OpenRead(FloridaBulkImportService.ArchiveFile(root, "manifest.json"));
        var entries = await JsonSerializer.DeserializeAsync<List<FloridaBulkManifestEntry>>(manifest, cancellationToken: ct)
            ?? throw new InvalidDataException("Missing Wisconsin acquisition manifest.");
        var entry = entries.SingleOrDefault(item => item.File == CaptureFileName);
        if (entries.Count != 1 || entry is null || entry.SourceUrl != SourceUrl
            || entry.Rows <= 0 || entry.Bytes <= 0 || entry.VerifiedAtUtc == default)
            throw new InvalidDataException("Invalid Wisconsin acquisition manifest.");
        var path = FloridaBulkImportService.ArchiveFile(root, CaptureFileName);
        await using var stream = File.OpenRead(path);
        if (stream.Length != entry.Bytes || !Convert.ToHexString(await SHA256.HashDataAsync(stream, ct))
            .Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Wisconsin archive hash/size mismatch.");
        var capture = ReadCapture(path, ct);
        if (capture.Credentials.Length != entry.Rows)
            throw new InvalidDataException("Wisconsin archive credential count differs from its manifest.");
        progress?.Invoke(CaptureFileName, entry.Rows, entry.Bytes);
        return entries;
    }

    public async Task<Guid> ImportArchiveAsync(string root, CancellationToken ct = default,
        Action<string, long, long>? progress = null, Action<long>? staged = null)
    {
        await ValidateArchiveAsync(root, ct, progress);
        var capture = ReadCapture(FloridaBulkImportService.ArchiveFile(root, CaptureFileName), ct);
        var fingerprint = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(capture.Credentials,
            JsonOptions));
        var id = new Guid(fingerprint.AsSpan(0, 16));
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var existing = await db.RegulatoryDataSnapshots.SingleOrDefaultAsync(snapshot => snapshot.Id == id, ct);
        if (existing is not null)
        {
            if (existing.State != State || existing.ParserVersion != ParserVersion
                || await db.RegulatoryLicensees.CountAsync(row => row.SnapshotId == id, ct)
                    != capture.Credentials.Count(IsIndividual)
                || await db.RegulatoryFirms.CountAsync(row => row.SnapshotId == id, ct)
                    != capture.Credentials.Count(IsFirm)
                || await db.RegulatorySourceRecords.CountAsync(row => row.SnapshotId == id, ct)
                    != capture.Credentials.Length)
                throw new InvalidDataException("Existing Wisconsin snapshot differs from the verified capture.");
            staged?.Invoke(capture.Credentials.Length);
            await transaction.CommitAsync(ct);
            return id;
        }

        var now = DateTime.UtcNow;
        var retrievedAt = now;
        DateTime parsedAt;
        if (DateTime.TryParse(capture.CheckedAtUtc, out parsedAt))
            retrievedAt = parsedAt.ToUniversalTime();
        db.RegulatoryDataSnapshots.Add(new RegulatoryDataSnapshot
        {
            Id = id,
            State = State,
            ParserVersion = ParserVersion,
            SourceName = "Wisconsin LicensE Real Estate Salesperson, Broker and Business Entity detail capture",
            SourceUrl = SourceUrl,
            RetrievedAtUtc = retrievedAt,
            ImportedAtUtc = now,
            Status = RegulatorySnapshotStatuses.PendingReview,
            ActivatedAtUtc = null,
            ReviewedAtUtc = null
        });

        var firmByNumber = new Dictionary<string, RegulatoryFirm>(StringComparer.OrdinalIgnoreCase);
        var individualByNumber = new Dictionary<string, RegulatoryLicensee>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in capture.Credentials)
        {
            if (IsFirm(row))
            {
                var firm = new RegulatoryFirm
                {
                    SnapshotId = id, State = State, LicenseNumber = row.CredentialNumber,
                    LegalName = row.Name, TradeName = row.Dba, Address = BuildAddress(row),
                    LicenseStatus = MapStatus(row.Status)
                };
                db.RegulatoryFirms.Add(firm);
                firmByNumber[row.CredentialNumber] = firm;
            }
            else
            {
                var licensee = new RegulatoryLicensee
                {
                    SnapshotId = id, State = State, LicenseNumber = row.CredentialNumber,
                    Name = row.Name, LicenseType = row.Profession, SourceLicenseType = row.Profession,
                    LicenseStatus = MapStatus(row.Status),
                    OriginalLicenseDate = ParseDate(row.Granted),
                    LicenseIssuedDate = ParseDate(row.Granted),
                    LicenseRenewalDate = ParseDate(row.ExpirationDate)
                };
                db.RegulatoryLicensees.Add(licensee);
                individualByNumber[row.CredentialNumber] = licensee;
            }
        }

        foreach (var (row, index) in capture.Credentials.Select((row, index) => (row, index)))
        {
            ct.ThrowIfCancellationRequested();
            db.RegulatorySourceRecords.Add(new RegulatorySourceRecord
            {
                SnapshotId = id, SourceRowNumber = index + 1, LicenseNumber = row.CredentialNumber,
                LicenseType = row.Profession, LicenseStatus = row.Status,
                SourceRecordJson = JsonSerializer.Serialize(row)
            });
        }

        foreach (var row in capture.Credentials.Where(IsIndividual))
        {
            if (!individualByNumber.TryGetValue(row.CredentialNumber, out var licensee)) continue;
            // A licensee can list the same firm under several relationship types (e.g. Employer/Association
            // and Managing Person); merge them into the single affiliation the unique key allows.
            foreach (var group in row.Relationships.Where(item =>
                item.RelationshipKind.Equals("Organization", StringComparison.OrdinalIgnoreCase))
                .GroupBy(item => item.LicenseNumber, StringComparer.OrdinalIgnoreCase))
            {
                if (!firmByNumber.TryGetValue(group.Key, out var firm)) continue;
                var effectiveDates = group.Select(item => ParseDate(item.StartDate)).Where(date => date is not null).ToArray();
                db.RegulatoryFirmLicenseeAffiliations.Add(new RegulatoryFirmLicenseeAffiliation
                {
                    SnapshotId = id, FirmId = firm.Id, LicenseeId = licensee.Id,
                    RelationshipEffectiveDate = effectiveDates.Length > 0 ? effectiveDates.Min() : null,
                    IsBrokerInCharge = group.Any(item => item.Type.Contains("Broker", StringComparison.OrdinalIgnoreCase))
                });
            }
        }

        staged?.Invoke(capture.Credentials.Length);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return id;
    }

    private static void Validate(WisconsinDspsCapture capture, CancellationToken ct)
    {
        if (capture.State != State || capture.ParserVersion != ParserVersion || capture.SourceUrl != SourceUrl
            || capture.Credentials is null || capture.Credentials.Length == 0 || capture.ReportedTotals is null
            || capture.ReportedTotals.Count != LicenseNames.Count
            || capture.Credentials.Any(row => string.IsNullOrWhiteSpace(row.CredentialNumber)
                || string.IsNullOrWhiteSpace(row.Name) || !LicenseNames.Contains(row.Profession)
                || string.IsNullOrWhiteSpace(row.DetailUrl) || row.Relationships is null))
            throw new InvalidDataException("Invalid Wisconsin capture metadata or credential row.");
        var identities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in capture.Credentials)
        {
            ct.ThrowIfCancellationRequested();
            if (!identities.Add(row.CredentialNumber))
                throw new InvalidDataException($"Duplicate Wisconsin credential: {row.CredentialNumber}.");
        }
        foreach (var type in LicenseNames)
            if (!capture.ReportedTotals.TryGetValue(type, out var total) || total != capture.Credentials.Count(row =>
                row.Profession == type))
                throw new InvalidDataException($"Wisconsin reported {type} total does not match captured credentials.");
        // Campaign collections defer isolated detail failures for admin review; each must be declared in Warnings.
        var deferred = (capture.Warnings ?? []).Where(warning => warning.StartsWith(DeferredDetailPrefix, StringComparison.Ordinal))
            .Select(warning => warning[DeferredDetailPrefix.Length..].Split(':', 2)[0])
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (capture.Credentials.Any(row => row.DetailError is not null && !deferred.Contains(row.CredentialNumber)))
            throw new InvalidDataException("Wisconsin capture contains unresolved profile details.");
    }

    private static bool IsFirm(WisconsinCredential row) => row.Profession == "Real Estate Business Entity";
    private static bool IsIndividual(WisconsinCredential row) => !IsFirm(row);
    private static string? BuildAddress(WisconsinCredential row) =>
        string.Join(", ", new[] { row.City, row.State, row.ZipCode }.Where(value => !string.IsNullOrWhiteSpace(value)));
    private static string MapStatus(string status) =>
        status.Contains("Active", StringComparison.OrdinalIgnoreCase) ? "Active" :
        status.Contains("Expired", StringComparison.OrdinalIgnoreCase) ? "Expired" : status;
    private static DateOnly? ParseDate(string? value) =>
        DateOnly.TryParse(value, out var parsed) ? parsed : null;
}
