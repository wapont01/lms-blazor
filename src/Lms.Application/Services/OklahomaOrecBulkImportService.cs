using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Lms.Application.Data;
using Lms.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Lms.Application.Services;

public sealed record OklahomaPlaceOfPractice(
    string? Name, string? EmployerName, string? StartDate, string? EndDate, bool Primary, bool Active,
    string? Position, string? Phone, string? Email, string? BusinessAddress, string? BusinessCity,
    string? BusinessState, string? BusinessZipCode, bool IsBranchOffice);

public sealed record OklahomaRegistrant(
    string Id, string? FirstName, string? MiddleName, string? LastName, string? OtherName,
    string LicenseNumber, string LicenseCategory, string LicenseStatus, string? PlaceOfPracticeCity,
    string? InitialLicenseDate, string? LicenseExpirationDate, bool HasPublicNotices,
    OklahomaPlaceOfPractice[] PlacesOfPractice, JsonElement[] RegistrationRecords,
    JsonElement[] RegistrationHistory,
    // Raw registry arrays preserved verbatim; their shapes vary and are kept as evidence.
    JsonElement? Certification, JsonElement? EducationDetails, JsonElement? PublicNotices,
    string? DetailError);

public sealed record OklahomaFacility(
    string Id, string Name, string LicenseNumber, string? FacilityStatus, string? FacilityType,
    string? InitialDate, string? EffectiveDate, string? ExpiryDate,
    [property: System.Text.Json.Serialization.JsonPropertyName("manger")] string? Manager, string? Owner,
    string? Street1, string? Street2, string? City, string? State, string? Zip, string? Telephone,
    string? EmailAddress, string? Website, string? ParentFacility, string? TradeNames, string? TeamNames,
    string? DetailError);

public sealed record OklahomaOrecCapture(
    string State, string ParserVersion, string SourceUrl, string CheckedAtUtc,
    OklahomaRegistrant[] Registrants, OklahomaFacility[] Facilities,
    Dictionary<string, int> ReportedTotals, string[] Warnings);

public sealed class OklahomaOrecBulkImportService(ApplicationDbContext db)
{
    public const string State = "Oklahoma";
    public const string ParserVersion = "oklahoma-orec-registrant-v1";
    public const string SourceUrl = "https://orec.us.thentiacloud.net/webs/orec/register/";
    public const string CaptureFileName = "oklahoma-orec-capture.json";
    public const string DeferredDetailPrefix = "Deferred detail failure for ";
    public const string RegistrantsTotalKey = "Registrants";
    public const string FacilitiesTotalKey = "Facilities";
    public static IReadOnlyList<FloridaBulkFileDefinition> Definitions { get; } =
        [new(CaptureFileName, CaptureFileName, 1) { SourceUrl = SourceUrl, Encoding = "utf-8 JSON" }];

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public static OklahomaOrecCapture ReadCapture(string path, CancellationToken ct = default)
    {
        if (new FileInfo(path).Length is <= 0 or > 512L * 1024 * 1024)
            throw new InvalidDataException("Oklahoma capture JSON is empty or exceeds 512 MiB.");
        var capture = JsonSerializer.Deserialize<OklahomaOrecCapture>(File.ReadAllBytes(path), JsonOptions)
            ?? throw new InvalidDataException("Oklahoma capture JSON is empty.");
        Validate(capture, ct);
        return capture;
    }

    public static long CheckFile(string path, CancellationToken ct = default)
    {
        var capture = ReadCapture(path, ct);
        return capture.Registrants.Length + capture.Facilities.Length;
    }

    public static async Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateArchiveAsync(
        string root, CancellationToken ct = default, Action<string, long, long>? progress = null)
    {
        await using var manifest = File.OpenRead(FloridaBulkImportService.ArchiveFile(root, "manifest.json"));
        var entries = await JsonSerializer.DeserializeAsync<List<FloridaBulkManifestEntry>>(manifest, cancellationToken: ct)
            ?? throw new InvalidDataException("Missing Oklahoma acquisition manifest.");
        var entry = entries.SingleOrDefault(item => item.File == CaptureFileName);
        if (entries.Count != 1 || entry is null || entry.SourceUrl != SourceUrl
            || entry.Rows <= 0 || entry.Bytes <= 0 || entry.VerifiedAtUtc == default)
            throw new InvalidDataException("Invalid Oklahoma acquisition manifest.");
        var path = FloridaBulkImportService.ArchiveFile(root, CaptureFileName);
        await using var stream = File.OpenRead(path);
        if (stream.Length != entry.Bytes || !Convert.ToHexString(await SHA256.HashDataAsync(stream, ct))
            .Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Oklahoma archive hash/size mismatch.");
        var capture = ReadCapture(path, ct);
        if (capture.Registrants.Length + capture.Facilities.Length != entry.Rows)
            throw new InvalidDataException("Oklahoma archive row count differs from its manifest.");
        progress?.Invoke(CaptureFileName, entry.Rows, entry.Bytes);
        return entries;
    }

    public async Task<Guid> ImportArchiveAsync(string root, CancellationToken ct = default,
        Action<string, long, long>? progress = null, Action<long>? staged = null)
    {
        await ValidateArchiveAsync(root, ct, progress);
        var capture = ReadCapture(FloridaBulkImportService.ArchiveFile(root, CaptureFileName), ct);
        var totalRows = capture.Registrants.Length + capture.Facilities.Length;
        var verifiedRegistrantGroups = capture.Registrants
            .Where(row => row.DetailError is null)
            .GroupBy(LicenseeIdentity)
            .ToArray();
        var verifiedRegistrants = verifiedRegistrantGroups
            .Select(group => group
                .OrderByDescending(row =>
                    string.Equals(row.LicenseStatus, "Active", StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(row => !string.IsNullOrWhiteSpace(RegistrantName(row)))
                .First())
            .ToArray();
        var verifiedFacilities = capture.Facilities
            .Where(row => row.DetailError is null)
            .GroupBy(row => row.LicenseNumber, StringComparer.OrdinalIgnoreCase)
            .Select(group => group
                .OrderByDescending(row =>
                    string.Equals(row.FacilityStatus, "Active", StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(row => !string.IsNullOrWhiteSpace(row.Name))
                .First())
            .ToArray();
        var fingerprint = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { capture.Registrants, capture.Facilities }, JsonOptions));
        var id = new Guid(fingerprint.AsSpan(0, 16));
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var existing = await db.RegulatoryDataSnapshots.SingleOrDefaultAsync(snapshot => snapshot.Id == id, ct);
        if (existing is not null)
        {
            if (existing.State != State || existing.ParserVersion != ParserVersion
                || await db.RegulatorySourceRecords.CountAsync(row => row.SnapshotId == id, ct) != totalRows)
                throw new InvalidDataException("Existing Oklahoma snapshot differs from the verified capture.");
            var licenseeCount = await db.RegulatoryLicensees.CountAsync(row => row.SnapshotId == id, ct);
            var firmCount = await db.RegulatoryFirms.CountAsync(row => row.SnapshotId == id, ct);
            if (licenseeCount == verifiedRegistrants.Length && firmCount == verifiedFacilities.Length)
            {
                staged?.Invoke(totalRows);
                await transaction.CommitAsync(ct);
                return id;
            }

            db.RegulatoryFirmLicenseeAffiliations.RemoveRange(
                db.RegulatoryFirmLicenseeAffiliations.Where(row => row.SnapshotId == id));
            db.RegulatoryLicensees.RemoveRange(db.RegulatoryLicensees.Where(row => row.SnapshotId == id));
            db.RegulatoryFirms.RemoveRange(db.RegulatoryFirms.Where(row => row.SnapshotId == id));
            await db.SaveChangesAsync(ct);
        }

        var now = DateTime.UtcNow;
        var retrievedAt = DateTime.TryParse(capture.CheckedAtUtc, CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal, out var parsedAt) ? parsedAt : now;
        if (existing is null)
        {
            db.RegulatoryDataSnapshots.Add(new RegulatoryDataSnapshot
            {
                Id = id,
                State = State,
                ParserVersion = ParserVersion,
                SourceName = "Oklahoma OREC public registry registrant and facility detail capture",
                SourceUrl = SourceUrl,
                RetrievedAtUtc = retrievedAt,
                ImportedAtUtc = now,
                Status = RegulatorySnapshotStatuses.PendingReview,
                ActivatedAtUtc = null,
                ReviewedAtUtc = null
            });
        }

        var firmByNumber = new Dictionary<string, RegulatoryFirm>(StringComparer.OrdinalIgnoreCase);
        foreach (var facility in verifiedFacilities)
        {
            var firm = new RegulatoryFirm
            {
                SnapshotId = id, State = State, LicenseNumber = facility.LicenseNumber,
                LegalName = facility.Name,
                TradeName = string.IsNullOrWhiteSpace(facility.TradeNames) ? null : facility.TradeNames,
                Address = BuildAddress(facility),
                LicenseStatus = MapStatus(facility.FacilityStatus)
            };
            db.RegulatoryFirms.Add(firm);
            firmByNumber.TryAdd(facility.LicenseNumber, firm);
        }

        var licenseeById = new Dictionary<string, RegulatoryLicensee>(StringComparer.Ordinal);
        var licenseeByIdentity = new Dictionary<string, RegulatoryLicensee>(StringComparer.OrdinalIgnoreCase);
        foreach (var registrant in verifiedRegistrants)
        {
            var licensee = new RegulatoryLicensee
            {
                SnapshotId = id, State = State, LicenseNumber = registrant.LicenseNumber,
                Name = RegistrantName(registrant), LicenseType = registrant.LicenseCategory,
                SourceLicenseType = registrant.LicenseCategory,
                LicenseStatus = MapStatus(registrant.LicenseStatus),
                OriginalLicenseDate = ParseDate(registrant.InitialLicenseDate),
                LicenseIssuedDate = ParseDate(registrant.InitialLicenseDate),
                LicenseRenewalDate = ParseDate(registrant.LicenseExpirationDate)
            };
            db.RegulatoryLicensees.Add(licensee);
            licenseeByIdentity[LicenseeIdentity(registrant)] = licensee;
        }
        foreach (var group in verifiedRegistrantGroups)
        {
            var canonical = licenseeByIdentity[group.Key];
            foreach (var registrant in group)
                licenseeById[registrant.Id] = canonical;
        }

        if (existing is null)
        {
            var rowNumber = 0;
            foreach (var registrant in capture.Registrants)
            {
                ct.ThrowIfCancellationRequested();
                db.RegulatorySourceRecords.Add(new RegulatorySourceRecord
                {
                    SnapshotId = id, SourceRowNumber = ++rowNumber, LicenseNumber = registrant.LicenseNumber,
                    LicenseType = registrant.LicenseCategory, LicenseStatus = registrant.LicenseStatus,
                    SourceRecordJson = JsonSerializer.Serialize(registrant)
                });
            }
            foreach (var facility in capture.Facilities)
            {
                ct.ThrowIfCancellationRequested();
                db.RegulatorySourceRecords.Add(new RegulatorySourceRecord
                {
                    SnapshotId = id, SourceRowNumber = ++rowNumber, LicenseNumber = facility.LicenseNumber,
                    LicenseType = facility.FacilityType ?? "Facility", LicenseStatus = facility.FacilityStatus ?? "",
                    SourceRecordJson = JsonSerializer.Serialize(facility)
                });
            }
        }

        var affiliations = new Dictionary<(Guid FirmId, Guid LicenseeId), RegulatoryFirmLicenseeAffiliation>();
        foreach (var registrant in capture.Registrants)
        {
            if (!licenseeById.TryGetValue(registrant.Id, out var licensee)) continue;
            // A registrant can list the same employer several times (role changes, branch moves);
            // merge them into the single affiliation the unique key allows.
            foreach (var group in registrant.PlacesOfPractice
                .Select(place => (Place: place, FirmNumber: EmployerLicenseNumber(place.EmployerName)))
                .Where(pair => pair.FirmNumber is not null)
                .GroupBy(pair => pair.FirmNumber!, StringComparer.OrdinalIgnoreCase))
            {
                if (!firmByNumber.TryGetValue(group.Key, out var firm)) continue;
                var effectiveDates = group.Select(pair => ParseDate(pair.Place.StartDate))
                    .Where(date => date is not null).ToArray();
                var key = (firm.Id, licensee.Id);
                if (!affiliations.TryGetValue(key, out var affiliation))
                {
                    affiliation = new RegulatoryFirmLicenseeAffiliation
                    {
                        SnapshotId = id, FirmId = firm.Id, LicenseeId = licensee.Id,
                        RelationshipEffectiveDate = effectiveDates.Length > 0 ? effectiveDates.Min() : null,
                        IsBrokerInCharge = group.Any(pair =>
                            pair.Place.Position?.Contains("Broker", StringComparison.OrdinalIgnoreCase) == true)
                    };
                    affiliations.Add(key, affiliation);
                    db.RegulatoryFirmLicenseeAffiliations.Add(affiliation);
                }
                else
                {
                    var effectiveDate = effectiveDates.Length > 0 ? effectiveDates.Min() : null;
                    if (effectiveDate.HasValue && (!affiliation.RelationshipEffectiveDate.HasValue
                            || effectiveDate < affiliation.RelationshipEffectiveDate))
                        affiliation.RelationshipEffectiveDate = effectiveDate;
                    affiliation.IsBrokerInCharge |= group.Any(pair =>
                        pair.Place.Position?.Contains("Broker", StringComparison.OrdinalIgnoreCase) == true);
                }
            }
        }

        staged?.Invoke(totalRows);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return id;
    }

    private static string LicenseeIdentity(OklahomaRegistrant registrant) =>
        $"{registrant.LicenseNumber?.Trim().ToUpperInvariant()}|{registrant.LicenseCategory?.Trim().ToUpperInvariant()}";

    private static void Validate(OklahomaOrecCapture capture, CancellationToken ct)
    {
        if (capture.State != State || capture.ParserVersion != ParserVersion || capture.SourceUrl != SourceUrl
            || capture.Registrants is null || capture.Registrants.Length == 0
            || capture.Facilities is null || capture.Facilities.Length == 0 || capture.ReportedTotals is null
            || capture.ReportedTotals.Count != 2
            || !capture.ReportedTotals.TryGetValue(RegistrantsTotalKey, out var registrantTotal)
            || registrantTotal != capture.Registrants.Length
            || !capture.ReportedTotals.TryGetValue(FacilitiesTotalKey, out var facilityTotal)
            || facilityTotal != capture.Facilities.Length)
            throw new InvalidDataException("Invalid Oklahoma capture metadata or reported totals.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var registrant in capture.Registrants)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(registrant.Id)
                || (registrant.DetailError is null
                    && (string.IsNullOrWhiteSpace(registrant.LicenseNumber)
                        || string.IsNullOrWhiteSpace(registrant.LicenseCategory)
                        || string.IsNullOrWhiteSpace(RegistrantName(registrant))))
                || registrant.PlacesOfPractice is null || registrant.RegistrationRecords is null
                || registrant.RegistrationHistory is null)
                throw new InvalidDataException($"Invalid Oklahoma registrant row {registrant.Id}.");
            if (!ids.Add("registrant:" + registrant.Id))
                throw new InvalidDataException($"Duplicate Oklahoma registrant: {registrant.Id}.");
        }
        foreach (var facility in capture.Facilities)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(facility.Id)
                || (facility.DetailError is null
                    && (string.IsNullOrWhiteSpace(facility.LicenseNumber)
                        || string.IsNullOrWhiteSpace(facility.Name))))
                throw new InvalidDataException($"Invalid Oklahoma facility row {facility.Id}.");
            if (!ids.Add("facility:" + facility.Id))
                throw new InvalidDataException($"Duplicate Oklahoma facility: {facility.Id}.");
        }
        // Campaign collections defer isolated detail failures for admin review; each must be declared in Warnings.
        var deferred = (capture.Warnings ?? []).Where(warning => warning.StartsWith(DeferredDetailPrefix, StringComparison.Ordinal))
            .Select(warning => warning[DeferredDetailPrefix.Length..].Split(':', 2)[0])
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (capture.Registrants.Any(row => row.DetailError is not null && !deferred.Contains($"registrant {row.LicenseNumber}"))
            || capture.Facilities.Any(row => row.DetailError is not null && !deferred.Contains($"facility {row.LicenseNumber}")))
            throw new InvalidDataException("Oklahoma capture contains undeclared unresolved details.");
    }

    internal static string RegistrantName(OklahomaRegistrant registrant)
    {
        var name = string.Join(" ", new[] { registrant.FirstName, registrant.MiddleName, registrant.LastName }
            .Where(part => !string.IsNullOrWhiteSpace(part)));
        return !string.IsNullOrWhiteSpace(name) ? name : registrant.OtherName?.Trim() ?? "";
    }

    /// <summary>
    /// The registry embeds the employing facility's license number in employerName, e.g.
    /// "Erin Catron &amp; Company LLC - LLC/Association - 174404 - 174404"; the last segment is the number.
    /// </summary>
    public static string? EmployerLicenseNumber(string? employerName)
    {
        if (string.IsNullOrWhiteSpace(employerName)) return null;
        var last = employerName.Split(" - ", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .LastOrDefault();
        return last is not null && last.Length > 0 && last.All(char.IsDigit) ? last : null;
    }

    private static string? BuildAddress(OklahomaFacility facility) =>
        string.Join(", ", new[] { facility.Street1, facility.Street2, facility.City, facility.State, facility.Zip }
            .Where(value => !string.IsNullOrWhiteSpace(value))) is { Length: > 0 } address ? address : null;

    internal static string? MapStatus(string? status) =>
        string.IsNullOrWhiteSpace(status) ? null
        : status.Equals("Lapsed", StringComparison.OrdinalIgnoreCase) ? "Expired"
        : status;

    private static readonly string[] DateFormats = ["yyyy-MM-dd", "MMM-dd-yyyy", "MMM-d-yyyy"];

    public static DateOnly? ParseDate(string? value) =>
        DateOnly.TryParseExact(value?.Trim(), DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            ? parsed : null;
}
