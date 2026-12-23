using System.Text.Json;
using Lms.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Lms.Application.Data;

public static class MinnesotaPulsePartialSampleSeed
{
    public const string ParserVersion = "mn-pulse-rsp-partial-sample-v1-2026-11-06";
    public const string FileName = "Minnesota_Pulse_Partial_Sample_20261106.json";
    public const string SourceName = "Minnesota PULSE partial RSP crawl sample (not statewide)";
    private const string SourceUrl = "https://www.pulseportal.com/Inquiry/searchEntityForProducerInfoSimple.do?method=menuInit&criteriaNextAction=producerInformationSimple&moduleCode=PRDCR_LIC&serviceCode=RQST_CNSMR&accessCode=MN&functionCode=RE";

    public static async Task SeedAsync(ApplicationDbContext db, string? workspaceRoot = null)
    {
        var root = CaptureSeedRoot.Resolve(workspaceRoot);
        if (root is null) return;
        var path = Path.Combine(root, "docs", "MINNESOTA", "XLXS", FileName);
        if (!File.Exists(path)) return;
        if (await db.RegulatoryDataSnapshots.AnyAsync(s => s.State == "Minnesota" && s.ParserVersion == ParserVersion))
            return;

        await using var stream = File.OpenRead(path);
        var capture = await JsonSerializer.DeserializeAsync<Capture>(stream, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        }) ?? throw new InvalidDataException("Minnesota partial sample is empty.");
        if (capture.State != "Minnesota" || capture.ParserVersion != ParserVersion
            || capture.SourceName != SourceName || capture.Profiles is not { Count: 221 }
            || capture.ProfileCount != capture.Profiles.Count || capture.LicenseCount != 269)
            throw new InvalidDataException("Minnesota partial sample provenance or counts are invalid.");

        var snapshot = new RegulatoryDataSnapshot
        {
            State = "Minnesota", SourceName = SourceName, SourceUrl = SourceUrl,
            ParserVersion = ParserVersion, Status = RegulatorySnapshotStatuses.PendingReview,
            RetrievedAtUtc = capture.Profiles.Max(p => p.CapturedAtUtc).UtcDateTime
        };
        var entities = new HashSet<string>(StringComparer.Ordinal);
        var identities = new HashSet<(string Number, string Type)>();
        var records = new List<RegulatoryLicensee>();
        foreach (var profile in capture.Profiles)
        {
            if (string.IsNullOrWhiteSpace(profile.Name) || string.IsNullOrWhiteSpace(profile.EntityId)
                || !profile.EntityId.All(char.IsAsciiDigit) || !entities.Add(profile.EntityId)
                || profile.CapturedAtUtc == default || profile.Licenses is not { Count: > 0 }
                || profile.SourceSha256 is not { Length: 64 } || !profile.SourceSha256.All(char.IsAsciiHexDigit)
                || !Uri.TryCreate(profile.SourceUrl, UriKind.Absolute, out var url)
                || url.Scheme != "https" || url.Host != "www.pulseportal.com"
                || !url.Query.Split('&', '?').Contains("criteriaId=" + profile.EntityId, StringComparer.Ordinal))
                throw new InvalidDataException("Minnesota partial sample contains invalid profile evidence.");

            foreach (var license in profile.Licenses)
            {
                var level = license.LicenseType switch
                {
                    "Resident Real Est Salesperson" or "Non-Res Real Est Salesperson" => "Salesperson",
                    "Resident Real Estate Broker" or "Non-Res Real Estate Broker" => "Broker",
                    "Closing Agent" => "Closing Agent",
                    _ => throw new InvalidDataException("Minnesota sample contains an unsupported license type.")
                };
                if (string.IsNullOrWhiteSpace(license.LicenseNumber) || !license.LicenseNumber.All(char.IsAsciiDigit)
                    || string.IsNullOrWhiteSpace(license.Status)
                    || !identities.Add((license.LicenseNumber, license.LicenseType)))
                    throw new InvalidDataException("Minnesota sample contains an invalid or duplicate license identity.");
                records.Add(new RegulatoryLicensee
                {
                    Snapshot = snapshot, State = "Minnesota", Name = profile.Name,
                    LicenseNumber = license.LicenseNumber, LicenseType = license.LicenseType,
                    LicenseLevel = level, LicenseStatus = license.Status,
                    LicenseIssuedDate = license.OriginalIssueDate, OriginalLicenseDate = license.OriginalIssueDate,
                    LicenseRenewalDate = license.ExpirationDate
                });
            }
        }
        if (records.Count != capture.LicenseCount)
            throw new InvalidDataException("Minnesota partial sample license count is inconsistent.");
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.RegulatoryDataSnapshots.Add(snapshot);
        db.RegulatoryLicensees.AddRange(records);
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
    }

    private sealed record Capture(string State, string SourceName, string ParserVersion,
        int ProfileCount, int LicenseCount, List<Profile>? Profiles);
    private sealed record Profile(string EntityId, string Name, string SourceUrl,
        DateTimeOffset CapturedAtUtc, string SourceSha256, List<License>? Licenses);
    private sealed record License(string LicenseNumber, string LicenseType, string Status,
        DateOnly? OriginalIssueDate, DateOnly? ExpirationDate);
}
