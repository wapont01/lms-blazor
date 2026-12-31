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
    public const string ParserVersion = "arkansas-arec-agent-roster-v2";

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
        var (firms, affiliations) = BuildFirms(records, licensees, snapshotId);

        var existing = await db.RegulatoryDataSnapshots.SingleOrDefaultAsync(
            snapshot => snapshot.Id == snapshotId, cancellationToken);
        if (existing is not null)
        {
            if (existing.State != State
                || existing.ParserVersion != ParserVersion
                || existing.SourceUrl != SourcePage
                || existing.Status is not (RegulatorySnapshotStatuses.Approved or RegulatorySnapshotStatuses.PendingReview)
                || await db.RegulatoryLicensees.CountAsync(record => record.SnapshotId == snapshotId, cancellationToken) != licensees.Count
                || await db.RegulatoryFirms.CountAsync(firm => firm.SnapshotId == snapshotId, cancellationToken) != firms.Count
                || await db.RegulatoryFirmLicenseeAffiliations.CountAsync(link => link.SnapshotId == snapshotId, cancellationToken) != affiliations.Count
                || records.Any(record => record.Detail is not null)
                    && await db.RegulatorySourceRecords.CountAsync(record => record.SnapshotId == snapshotId, cancellationToken) != records.Count)
            {
                throw new InvalidDataException("Existing Arkansas snapshot does not match the validated AREC roster capture.");
            }

            return snapshotId;
        }

        var sourceName = $"{SourceName} ({entries[0].Rows:N0} source rows; {licensees.Count:N0} unique licenses; {firms.Count:N0} firms)";
        if (sourceName.Length > 120)
        {
            sourceName = $"{SourceName} ({entries[0].Rows:N0} source rows; {licensees.Count:N0} unique licenses)";
        }

        var snapshot = new RegulatoryDataSnapshot
        {
            Id = snapshotId,
            State = State,
            SourceName = sourceName,
            SourceUrl = SourcePage,
            ParserVersion = ParserVersion,
            RetrievedAtUtc = entries[0].VerifiedAtUtc.UtcDateTime,
            Status = RegulatorySnapshotStatuses.Approved,
            ActivatedAtUtc = DateTime.UtcNow
        };

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        db.RegulatoryDataSnapshots.Add(snapshot);
        db.RegulatoryLicensees.AddRange(licensees);
        db.RegulatoryFirms.AddRange(firms);
        db.RegulatoryFirmLicenseeAffiliations.AddRange(affiliations);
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

    /// <summary>
    /// AREC licenses people, not firms: a firm is the company of a principal broker. Each license referenced as a
    /// principal broker (detail "pbroker"), and each PB license that names no other principal broker, becomes a firm
    /// keyed by that broker's license number. Licensees are linked by their pbroker; rows without one fall back to an
    /// exact company-name match only when exactly one firm carries that name.
    /// </summary>
    public static (List<RegulatoryFirm> Firms, List<RegulatoryFirmLicenseeAffiliation> Affiliations) BuildFirms(
        IReadOnlyList<ArkansasArecRecord> records, IReadOnlyList<RegulatoryLicensee> licensees, Guid snapshotId)
    {
        static string? Principal(ArkansasArecRecord record) => EmptyToNull(record.Detail?.PrincipalBroker);
        static string? Company(ArkansasArecRecord record) => record.Company ?? EmptyToNull(record.Detail?.Company);

        var unique = new Dictionary<string, ArkansasArecRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (var record in records)
        {
            unique.TryAdd(record.LicenseNumber!, record);
        }

        var firmNumbers = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var record in unique.Values)
        {
            if (Principal(record) is { } principal && unique.ContainsKey(principal))
            {
                firmNumbers.Add(unique[principal].LicenseNumber!);
            }
            else if (Principal(record) is null
                     && record.LicenseNumber!.StartsWith("PB", StringComparison.OrdinalIgnoreCase))
            {
                firmNumbers.Add(record.LicenseNumber);
            }
        }

        var firms = new List<RegulatoryFirm>();
        var firmByNumber = new Dictionary<string, RegulatoryFirm>(StringComparer.OrdinalIgnoreCase);
        var firmsByCompany = new Dictionary<string, List<RegulatoryFirm>>(StringComparer.OrdinalIgnoreCase);
        foreach (var number in firmNumbers)
        {
            var broker = unique[number];
            var company = Company(broker);
            var firm = new RegulatoryFirm
            {
                Id = Guid.NewGuid(),
                SnapshotId = snapshotId,
                State = State,
                LicenseNumber = broker.LicenseNumber!,
                LegalName = Truncate(company ?? broker.Name!, 200)!,
                LicenseStatus = broker.Status,
                Address = Truncate(Address(broker), 500),
                QualifyingBrokerName = Truncate(broker.Name, 160),
                Industry = RegulatoryIndustries.RealEstate
            };
            firms.Add(firm);
            firmByNumber.Add(firm.LicenseNumber, firm);
            if (company is not null)
            {
                (firmsByCompany.TryGetValue(company, out var list) ? list : firmsByCompany[company] = []).Add(firm);
            }
        }

        var licenseeByNumber = licensees.ToDictionary(licensee => licensee.LicenseNumber, StringComparer.OrdinalIgnoreCase);
        var affiliations = new List<RegulatoryFirmLicenseeAffiliation>();
        foreach (var record in unique.Values)
        {
            RegulatoryFirm? firm = null;
            if (Principal(record) is { } principal)
            {
                firmByNumber.TryGetValue(principal, out firm);
            }
            else if (!firmByNumber.TryGetValue(record.LicenseNumber!, out firm)
                     && Company(record) is { } company
                     && firmsByCompany.TryGetValue(company, out var candidates)
                     && candidates.Count == 1)
            {
                firm = candidates[0];
            }

            if (firm is null || !licenseeByNumber.TryGetValue(record.LicenseNumber!, out var licensee)) continue;
            var isBroker = string.Equals(firm.LicenseNumber, record.LicenseNumber, StringComparison.OrdinalIgnoreCase);
            affiliations.Add(new RegulatoryFirmLicenseeAffiliation
            {
                SnapshotId = snapshotId,
                FirmId = firm.Id,
                LicenseeId = licensee.Id,
                IsBrokerInCharge = isBroker,
                BrokerInChargeName = isBroker ? firm.QualifyingBrokerName : null
            });
        }

        return (firms, affiliations);
    }

    private static string? Address(ArkansasArecRecord record)
    {
        var detail = record.Detail;
        var parts = new[]
        {
            EmptyToNull(detail?.Address1) ?? record.Address1,
            EmptyToNull(detail?.Address2),
            EmptyToNull(detail?.City) ?? record.City,
            EmptyToNull($"{EmptyToNull(detail?.AddressState)} {EmptyToNull(detail?.Zip) ?? record.Zip}")
        };
        var address = string.Join(", ", parts.Where(part => part is not null));
        return address.Length == 0 ? null : address;
    }

    private static string? Truncate(string? value, int length) =>
        value is null ? null : value.Length <= length ? value : value[..length];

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
