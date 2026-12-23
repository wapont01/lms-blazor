using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lms.Application.Data;
using Lms.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Lms.Application.Services;

public sealed class MinnesotaPulseBulkImportService(ApplicationDbContext db)
{
    public const string State = "Minnesota";
    public const string PartialParserVersion = "mn-pulse-rsp-partial-sample-v1-2026-11-06";
    public const string LegacyParserVersion = "mn-pulse-statewide-details-v1-2026-12-06";
    public const string ParserVersion = "mn-sircon-statewide-details-v1-2026-12-13";
    public const string FileName = "Minnesota_Pulse_Statewide_Details.json";
    public const string LegacySourcePage = "https://www.pulseportal.com/Inquiry/searchEntityForProducerInfoSimple.do?method=menuInit&criteriaNextAction=producerInformationSimple&moduleCode=PRDCR_LIC&serviceCode=RQST_CNSMR&accessCode=MN&functionCode=RE";
    public const string SourcePage = "https://www.sircon.com/ComplianceExpress/Inquiry/consumerInquiry.do?nonSscrb=Y&osscdMN=Y";
    public static IReadOnlyList<FloridaBulkFileDefinition> Definitions { get; } =
        [new(FileName, FileName, 1) { SourceUrl = SourcePage, Encoding = "utf-8 JSON" }];

    public static async Task<Capture> ReadCaptureAsync(string path, CancellationToken ct = default)
    {
        await using var stream = File.OpenRead(path);
        var capture = await JsonSerializer.DeserializeAsync<Capture>(stream,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true }, ct)
            ?? throw new InvalidDataException("Minnesota partial sample is empty.");
        if (capture.State != State || capture.Profiles is null
            || capture.ParserVersion != ParserVersion
                && capture.ParserVersion != LegacyParserVersion
                && capture.ParserVersion != PartialParserVersion
            || capture.ProfileCount != capture.Profiles.Count || capture.LicenseCount < 1)
            throw new InvalidDataException("Minnesota partial sample provenance or counts are invalid.");
        var entities = new HashSet<string>(StringComparer.Ordinal);
        var licenses = new HashSet<(string Number, string Type)>();
        var count = 0;
        foreach (var profile in capture.Profiles)
        {
            if (string.IsNullOrWhiteSpace(profile.Name) || string.IsNullOrWhiteSpace(profile.EntityId)
                || !profile.EntityId.All(char.IsAsciiDigit) || !entities.Add(profile.EntityId)
                || profile.CapturedAtUtc == default || profile.Licenses is null
                || profile.SourceSha256 is not { Length: 64 } || !profile.SourceSha256.All(char.IsAsciiHexDigit)
                || !Uri.TryCreate(profile.SourceUrl, UriKind.Absolute, out var uri)
                || uri.Scheme != "https"
                || !(uri.Host == "www.pulseportal.com" && uri.AbsolutePath.Contains("producerInformationSimple.do")
                    || uri.Host == "www.sircon.com"
                        && uri.AbsolutePath.EndsWith("/ComplianceExpress/Inquiry/consumerInquiry.do"))
                || !uri.Query.Contains("criteriaId=" + profile.EntityId, StringComparison.Ordinal)
                    && !uri.Query.Contains("licenseNumber=" + profile.EntityId, StringComparison.Ordinal))
                throw new InvalidDataException("Minnesota partial sample profile evidence is invalid.");
            if (profile.Licenses.Count == 0 && string.IsNullOrWhiteSpace(profile.DetailError))
                throw new InvalidDataException("Minnesota profile lacks licenses and an explicit detail deferral.");
            foreach (var license in profile.Licenses)
            {
                if (string.IsNullOrWhiteSpace(license.LicenseType) || license.LicenseType.Length > 100
                    || string.IsNullOrWhiteSpace(license.LicenseNumber) || !license.LicenseNumber.All(char.IsAsciiDigit)
                    || string.IsNullOrWhiteSpace(license.Status)
                    || !licenses.Add((license.LicenseNumber, license.LicenseType)))
                    throw new InvalidDataException("Minnesota partial sample license identity is invalid.");
                count++;
            }
        }
        if (count != capture.LicenseCount
            || capture.ParserVersion == PartialParserVersion
                && (capture.Profiles.Count != 221 || capture.LicenseCount != 269))
            throw new InvalidDataException("Minnesota partial sample license count is inconsistent.");
        return capture;
    }

    public static long CheckFile(string path, CancellationToken ct = default) =>
        ReadCaptureAsync(path, ct).GetAwaiter().GetResult().LicenseCount;

    public static async Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateArchiveAsync(
        string root, CancellationToken ct = default, Action<string, long, long>? progress = null)
    {
        await using var stream = File.OpenRead(FloridaBulkImportService.ArchiveFile(root, "manifest.json"));
        var entries = await JsonSerializer.DeserializeAsync<List<FloridaBulkManifestEntry>>(stream,
            cancellationToken: ct) ?? throw new InvalidDataException("Missing Minnesota acquisition manifest.");
        if (entries.Count != 1 || entries[0].File != FileName)
            throw new InvalidDataException("Minnesota archive requires the partial PULSE capture JSON.");
        var entry = entries[0];
        var path = FloridaBulkImportService.ArchiveFile(root, FileName);
        await using var file = File.OpenRead(path);
        var capture = await ReadCaptureAsync(path, ct);
        if (entry.SourceUrl != SourcePage && entry.SourceUrl != LegacySourcePage
            || entry.Rows != capture.LicenseCount || entry.Bytes <= 0
            || entry.VerifiedAtUtc == default
            || file.Length != entry.Bytes
            || !Convert.ToHexString(await SHA256.HashDataAsync(file, ct))
                .Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Minnesota acquisition metadata is invalid.");
        progress?.Invoke(FileName, capture.LicenseCount, entry.Bytes);
        return entries;
    }

    public async Task<Guid> ImportArchiveAsync(string root, CancellationToken ct = default,
        Action<string, long, long>? progress = null, Action<long>? staged = null)
    {
        var entries = await ValidateArchiveAsync(root, ct, progress);
        var capture = await ReadCaptureAsync(FloridaBulkImportService.ArchiveFile(root, FileName), ct);
        var id = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(capture.ParserVersion + entries[0].Sha256))
            .AsSpan(0, 16));
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var existing = await db.RegulatoryDataSnapshots.SingleOrDefaultAsync(row => row.Id == id, ct);
        if (existing is not null)
        {
            if (existing.State != State || existing.ParserVersion != capture.ParserVersion
                || (await db.RegulatoryLicensees.CountAsync(row => row.SnapshotId == id, ct)
                    + await db.RegulatoryFirms.CountAsync(row => row.SnapshotId == id, ct))
                    != capture.LicenseCount)
                throw new InvalidDataException("Existing Minnesota snapshot conflicts with the validated capture.");
            await BulkRosterPublicationGuard.CommitAsync(db, transaction, id, ct,
                alreadyCurrent: existing.Status == RegulatorySnapshotStatuses.Approved);
            staged?.Invoke(capture.LicenseCount);
            return id;
        }
        db.RegulatoryDataSnapshots.Add(new RegulatoryDataSnapshot
        {
            Id = id, State = State, SourceName = capture.SourceName,
            SourceUrl = SourcePage, ParserVersion = capture.ParserVersion,
            RetrievedAtUtc = capture.Profiles.Max(x => x.CapturedAtUtc).UtcDateTime,
            Status = RegulatorySnapshotStatuses.PendingReview
        });
        var count = 0;
        foreach (var profile in capture.Profiles)
        foreach (var license in profile.Licenses!)
        {
            if (profile.EntityType == "AG")
            {
                db.RegulatoryFirms.Add(new RegulatoryFirm
                {
                    SnapshotId = id, State = State, LegalName = profile.Name,
                    LicenseNumber = license.LicenseNumber, LicenseStatus = license.Status,
                    LicenseIssuedDate = license.OriginalIssueDate,
                    LicenseRenewalDate = license.ExpirationDate,
                    Address = profile.BusinessLocationAddress ?? profile.MailingAddress,
                    QualifyingBrokerName = profile.EmployerName,
                    Industry = RegulatoryIndustries.RealEstate
                });
            }
            else
            {
                db.RegulatoryLicensees.Add(new RegulatoryLicensee
                {
                    SnapshotId = id, State = State, Name = profile.Name,
                    LicenseNumber = license.LicenseNumber, LicenseType = license.LicenseType,
                    SourceLicenseType = license.LicenseType, LicenseLevel = Normalize(license.LicenseType),
                    LicenseStatus = license.Status, LicenseIssuedDate = license.OriginalIssueDate,
                    OriginalLicenseDate = license.OriginalIssueDate,
                    LicenseRenewalDate = license.ExpirationDate
                });
            }
            db.RegulatorySourceRecords.Add(new RegulatorySourceRecord
            {
                SnapshotId = id, SourceRowNumber = count + 1, LicenseNumber = license.LicenseNumber,
                LicenseType = license.LicenseType, LicenseStatus = license.Status,
                SourceRecordJson = JsonSerializer.Serialize(new { profile, license })
            });
            if (++count % 100 == 0) staged?.Invoke(count);
        }
        await db.SaveChangesAsync(ct);
        await BulkRosterPublicationGuard.CommitAsync(db, transaction, id, ct);
        staged?.Invoke(count);
        return id;
    }

    private static string Normalize(string type) => type.Contains("Salesperson", StringComparison.Ordinal)
        ? "Salesperson" : type.Contains("Broker", StringComparison.Ordinal) ? "Broker" : "Closing Agent";

    public sealed record Capture(string State, string SourceName, string ParserVersion, int ProfileCount,
        int LicenseCount, List<Profile> Profiles, string[]? Warnings = null);
    public sealed record Profile(string EntityId, string Name, string SourceUrl, DateTimeOffset CapturedAtUtc,
        string SourceSha256, List<License> Licenses, string? EntityType = null, string? SourceCategory = null,
        string? BusinessLocationAddress = null, string? MailingAddress = null, string? Phone = null,
        string? EmployerName = null, string[]? Associations = null, string? DetailError = null);
    public sealed record License(string LicenseNumber, string LicenseType, string Status,
        DateOnly? OriginalIssueDate, DateOnly? ExpirationDate, DateOnly? EffectiveDate = null);
}
