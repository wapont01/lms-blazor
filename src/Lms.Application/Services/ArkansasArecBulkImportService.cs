using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Lms.Application.Data;
using Lms.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Lms.Application.Services;

public sealed class ArkansasArecBulkImportService(ApplicationDbContext db)
{
    public const string State = "Arkansas";
    public const string SourcePage = "https://labor.arkansas.gov/licensing/real-estate-commission/arec-roster/agent-search/";
    public const string FileName = "arkansas-arec-roster.json";
    public const string ParserVersion = "arkansas-arec-agent-roster-v1";

    private const string SourceName = "Arkansas AREC statewide agent roster";
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    private static readonly IReadOnlyDictionary<string, string> LicenseTypes = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["AB"] = "Associate Broker",
        ["EB"] = "Executive Broker",
        ["PB"] = "Principal Broker",
        ["SA"] = "Salesperson"
    };

    public static IReadOnlyList<FloridaBulkFileDefinition> Definitions { get; } =
    [
        new(FileName, FileName, 10) { SourceUrl = SourcePage }
    ];

    public static long CheckFile(string path) => ReadCapture(path).Count;

    public static async Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateArchiveAsync(string root,
        CancellationToken cancellationToken = default, Action<string, long, long>? progress = null)
    {
        await using var manifest = File.OpenRead(FloridaBulkImportService.ArchiveFile(root, "manifest.json"));
        var entries = await JsonSerializer.DeserializeAsync<List<FloridaBulkManifestEntry>>(
            manifest, cancellationToken: cancellationToken)
            ?? throw new InvalidDataException("Missing Arkansas AREC roster manifest.");
        if (entries.Count != Definitions.Count)
        {
            throw new InvalidDataException("The Arkansas import must contain exactly one statewide AREC roster capture.");
        }

        var definition = Definitions[0];
        var entry = entries[0];
        if (entry.File.Replace('/', '\\') != definition.RelativePath
            || entry.SourceUrl != definition.Url
            || entry.Rows <= 0
            || entry.Bytes <= 0
            || entry.VerifiedAtUtc == default
            || entry.Columns is null
            || entry.Columns.Count != 1
            || !entry.Columns.TryGetValue(definition.Columns.ToString(CultureInfo.InvariantCulture), out var declaredRows)
            || declaredRows != entry.Rows)
        {
            throw new InvalidDataException("Invalid manifest metadata for the Arkansas AREC roster capture.");
        }

        var path = FloridaBulkImportService.ArchiveFile(root, entry.File);
        await using (var file = File.OpenRead(path))
        {
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(file, cancellationToken));
            if (file.Length != entry.Bytes || !hash.Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("Arkansas AREC roster capture hash or size mismatch.");
            }
        }

        var rows = CheckFile(path);
        cancellationToken.ThrowIfCancellationRequested();
        if (rows != entry.Rows)
        {
            throw new InvalidDataException("Arkansas AREC roster row count does not match the collection manifest.");
        }

        progress?.Invoke(definition.Name, rows, entry.Bytes);
        return entries;
    }

    public async Task<Guid> ImportArchiveAsync(string root, CancellationToken cancellationToken = default,
        Action<string, long, long>? progress = null, Action<long>? staged = null)
    {
        var entries = await ValidateArchiveAsync(root, cancellationToken, progress);
        var path = FloridaBulkImportService.ArchiveFile(root, entries[0].File);
        var contentHash = await HashFileAsync(path, cancellationToken);
        var snapshotHash = SHA256.HashData(Encoding.UTF8.GetBytes(ParserVersion + ":" + contentHash));
        var snapshotId = new Guid(snapshotHash.AsSpan(0, 16));
        var records = ReadCapture(path);
        var licensees = BuildLicensees(records, snapshotId);

        var existing = await db.RegulatoryDataSnapshots.SingleOrDefaultAsync(
            snapshot => snapshot.Id == snapshotId, cancellationToken);
        if (existing is not null)
        {
            if (existing.State != State
                || existing.ParserVersion != ParserVersion
                || existing.SourceUrl != SourcePage
                || existing.Status is not (RegulatorySnapshotStatuses.Approved or RegulatorySnapshotStatuses.PendingReview)
                || await db.RegulatoryLicensees.CountAsync(record => record.SnapshotId == snapshotId, cancellationToken) != licensees.Count
                || records.Any(record => record.Detail is not null)
                    && await db.RegulatorySourceRecords.CountAsync(record => record.SnapshotId == snapshotId, cancellationToken) != records.Count)
            {
                throw new InvalidDataException("Existing Arkansas snapshot does not match the validated AREC roster capture.");
            }

            return snapshotId;
        }

        var snapshot = new RegulatoryDataSnapshot
        {
            Id = snapshotId,
            State = State,
            SourceName = $"{SourceName} ({entries[0].Rows:N0} source rows; {licensees.Count:N0} unique licenses)",
            SourceUrl = SourcePage,
            ParserVersion = ParserVersion,
            RetrievedAtUtc = entries[0].VerifiedAtUtc.UtcDateTime,
            Status = RegulatorySnapshotStatuses.Approved,
            ActivatedAtUtc = DateTime.UtcNow
        };

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        db.RegulatoryDataSnapshots.Add(snapshot);
        db.RegulatoryLicensees.AddRange(licensees);
        db.RegulatorySourceRecords.AddRange(records.Select((record, index) => new RegulatorySourceRecord
        {
            SnapshotId = snapshotId,
            SourceRowNumber = index + 1,
            LicenseNumber = record.LicenseNumber,
            LicensePrefix = record.LicenseNumber![..2],
            LicenseStatus = record.Status,
            SourceRecordJson = JsonSerializer.Serialize(record)
        }));
        await db.SaveChangesAsync(cancellationToken);
        await BulkRosterPublicationGuard.CommitAsync(db, transaction, snapshotId, cancellationToken);
        staged?.Invoke(licensees.Count);
        return snapshot.Id;
    }

    private static List<RegulatoryLicensee> BuildLicensees(IReadOnlyList<ArkansasArecRecord> records, Guid snapshotId)
    {
        var licensees = new Dictionary<string, RegulatoryLicensee>(StringComparer.OrdinalIgnoreCase);
        foreach (var record in records)
        {
            var licenseNumber = record.LicenseNumber;
            var name = record.Name;
            if (string.IsNullOrWhiteSpace(licenseNumber) || licenseNumber.Length < 2 || string.IsNullOrWhiteSpace(name))
            {
                throw new InvalidDataException("Arkansas AREC capture contains a missing or invalid license number or name.");
            }

            var prefix = licenseNumber[..2].ToUpperInvariant();
            LicenseTypes.TryGetValue(prefix, out var type);
            var licensee = new RegulatoryLicensee
            {
                SnapshotId = snapshotId,
                State = State,
                LicenseNumber = licenseNumber,
                Name = name,
                LicenseType = type ?? "Unclassified",
                SourceLicenseType = prefix,
                LicenseLevel = type,
                LicenseStatus = record.Status,
                LicenseIssuedDate = ParseDate(record.Detail?.IssueDate),
                OriginalLicenseDate = ParseDate(record.Detail?.FirstLicenseDate),
                LicenseRenewalDate = record.ExpirationDate is null
                    ? null
                    : DateOnly.ParseExact(record.ExpirationDate, "yyyy-MM-dd", CultureInfo.InvariantCulture),
                RelatedLicenseName = record.Company,
                RelatedLicenseType = record.Company is null ? null : "Company"
            };
            licensees.TryAdd(licenseNumber, licensee);
        }

        return licensees.Values.ToList();
    }

    private static IReadOnlyList<ArkansasArecRecord> ReadCapture(string path)
    {
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("The Arkansas AREC roster capture was not found.", path);
        }

        using var stream = File.OpenRead(path);
        var capture = JsonSerializer.Deserialize<ArkansasArecCapture>(stream, JsonOptions)
            ?? throw new InvalidDataException("The Arkansas AREC roster capture is empty.");
        if (capture.Source != SourcePage
            || capture.RecordsTotal <= 0
            || capture.RecordsFiltered != capture.RecordsTotal
            || capture.Records is null
            || capture.Records.Count != capture.RecordsTotal)
        {
            throw new InvalidDataException("Arkansas AREC capture does not contain the complete unfiltered statewide result set.");
        }
        if (capture.Records.Any(record => record.Detail is not null) && capture.Records.Any(record => record.Detail is null))
            throw new InvalidDataException("Arkansas AREC detail enrichment must cover every source row, not a partial roster.");

        var records = new List<ArkansasArecRecord>(capture.Records.Count);
        var uniqueRecords = new Dictionary<string, ArkansasArecRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (var sourceRecord in capture.Records)
        {
            var record = Normalize(sourceRecord);
            if (string.IsNullOrWhiteSpace(record.LicenseNumber)
                || record.LicenseNumber.Length > 40
                || string.IsNullOrWhiteSpace(record.Name)
                || record.Name.Length > 160
                || string.IsNullOrWhiteSpace(record.Status)
                || record.Status.Length > 40
                || record.LicenseNumber.Length < 2
                || !char.IsAsciiLetter(record.LicenseNumber[0])
                || !char.IsAsciiLetter(record.LicenseNumber[1]))
            {
                throw new InvalidDataException("Arkansas AREC capture contains a missing or invalid license number, name, or status.");
            }

            if (record.Company?.Length > 160)
            {
                throw new InvalidDataException($"Arkansas AREC company name exceeds the supported length for license {record.LicenseNumber}.");
            }

            if (record.ExpirationDate is not null
                && !DateOnly.TryParseExact(record.ExpirationDate, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out _))
            {
                throw new InvalidDataException($"Arkansas AREC expiration date is invalid for license {record.LicenseNumber}.");
            }

            ValidateDetail(record);
            if (uniqueRecords.TryGetValue(record.LicenseNumber, out var existing))
            {
                if (existing != record)
                {
                    throw new InvalidDataException($"Arkansas AREC capture contains conflicting duplicate rows for license {record.LicenseNumber}.");
                }

                records.Add(record);
                continue;
            }

            uniqueRecords.Add(record.LicenseNumber, record);
            records.Add(record);
        }

        return records;
    }

    public static void ValidateDetail(ArkansasArecRecord record)
    {
        if (record.Detail is not { } detail) return;
        if (detail.LicenseNumber != record.LicenseNumber)
            throw new InvalidDataException($"Arkansas detail license number did not match the listing for {record.LicenseNumber}.");
        if (string.IsNullOrWhiteSpace(detail.Name))
            throw new InvalidDataException($"Arkansas detail name was missing for {record.LicenseNumber}.");
        if (detail.RetrievedAtUtc == default || detail.RetrievedAtUtc > DateTimeOffset.UtcNow.AddMinutes(5))
            throw new InvalidDataException($"Arkansas detail retrieval time was invalid for {record.LicenseNumber}.");
        if (detail.ResponseSha256 is not { Length: 64 } || !detail.ResponseSha256.All(char.IsAsciiHexDigit))
            throw new InvalidDataException($"Arkansas detail response evidence hash was invalid for {record.LicenseNumber}.");
        foreach (var flag in new[] { detail.SafetyCourse, detail.RequiredTopic })
        {
            if (!string.IsNullOrEmpty(flag) && flag is not ("Y" or "N"))
                throw new InvalidDataException($"Invalid Arkansas CE indicator for {record.LicenseNumber}.");
        }
        foreach (var date in new[] { detail.IssueDate, detail.FirstLicenseDate, detail.ExpirationDate })
        {
            if (!string.IsNullOrWhiteSpace(date)
                && !DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                throw new InvalidDataException($"Invalid Arkansas detail date for {record.LicenseNumber}.");
        }
    }

    private static DateOnly? ParseDate(string? value) => string.IsNullOrWhiteSpace(value)
        ? null : DateOnly.ParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static ArkansasArecRecord Normalize(ArkansasArecRecord record) => record with
    {
        LicenseNumber = record.LicenseNumber?.Trim() ?? string.Empty,
        Name = record.Name?.Trim() ?? string.Empty,
        Status = record.Status?.Trim() ?? string.Empty,
        Company = EmptyToNull(record.Company),
        ExpirationDate = EmptyToNull(record.ExpirationDate),
        Zip = EmptyToNull(record.Zip),
        City = EmptyToNull(record.City),
        Address1 = EmptyToNull(record.Address1),
        AccruedCe = EmptyToNull(record.AccruedCe),
        IsCeFiled = EmptyToNull(record.IsCeFiled)
    };

    private static string? EmptyToNull(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static async Task<string> HashFileAsync(string path, CancellationToken cancellationToken)
    {
        await using var file = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(file, cancellationToken));
    }
}

public sealed record ArkansasArecCapture(
    [property: JsonPropertyName("source")] string? Source,
    [property: JsonPropertyName("recordsTotal")] long RecordsTotal,
    [property: JsonPropertyName("recordsFiltered")] long RecordsFiltered,
    [property: JsonPropertyName("records")] List<ArkansasArecRecord>? Records);

public sealed record ArkansasArecRecord(
    [property: JsonPropertyName("license_num")] string? LicenseNumber,
    [property: JsonPropertyName("fullname")] string? Name,
    [property: JsonPropertyName("status")] string? Status,
    [property: JsonPropertyName("expiration_date")] string? ExpirationDate,
    [property: JsonPropertyName("company")] string? Company,
    [property: JsonPropertyName("address1")] string? Address1,
    [property: JsonPropertyName("city")] string? City,
    [property: JsonPropertyName("zip")] string? Zip,
    [property: JsonPropertyName("accrued_ce")] string? AccruedCe,
    [property: JsonPropertyName("is_ce_filed")] string? IsCeFiled)
{
    [JsonPropertyName("detail")]
    public ArkansasArecDetail? Detail { get; init; }
}

public sealed record ArkansasArecDetail
{
    [JsonPropertyName("license_num")] public string? LicenseNumber { get; init; }
    [JsonPropertyName("fullname")] public string? Name { get; init; }
    [JsonPropertyName("status")] public string? Status { get; init; }
    [JsonPropertyName("company")] public string? Company { get; init; }
    [JsonPropertyName("address1")] public string? Address1 { get; init; }
    [JsonPropertyName("address2")] public string? Address2 { get; init; }
    [JsonPropertyName("city")] public string? City { get; init; }
    [JsonPropertyName("state")] public string? AddressState { get; init; }
    [JsonPropertyName("zip")] public string? Zip { get; init; }
    [JsonPropertyName("phone")] public string? FirmPhone { get; init; }
    [JsonPropertyName("s_course")] public string? SafetyCourse { get; init; }
    [JsonPropertyName("required_topic")] public string? RequiredTopic { get; init; }
    [JsonPropertyName("accrued_ce")] public string? AccruedCe { get; init; }
    [JsonPropertyName("required_ce")] public string? RequiredCe { get; init; }
    [JsonPropertyName("is_ce_filed")] public string? IsCeFiled { get; init; }
    [JsonPropertyName("pbroker")] public string? PrincipalBroker { get; init; }
    [JsonPropertyName("canrenew")] public string? CanRenew { get; init; }
    [JsonPropertyName("issue_date")] public string? IssueDate { get; init; }
    [JsonPropertyName("first_license_date")] public string? FirstLicenseDate { get; init; }
    [JsonPropertyName("expiration_date")] public string? ExpirationDate { get; init; }
    public DateTimeOffset RetrievedAtUtc { get; init; }
    public string? ResponseSha256 { get; init; }
}
