using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Lms.Application.Data;
using Lms.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Lms.Application.Services;

public sealed record NebraskaNrecRow
{
    [JsonPropertyName("License_ID"), JsonConverter(typeof(NebraskaFlexibleStringConverter))] public string LicenseId { get; init; } = "";
    [JsonPropertyName("Person_ID"), JsonConverter(typeof(NebraskaFlexibleStringConverter))] public string PersonId { get; init; } = "";
    [JsonConverter(typeof(NebraskaFlexibleStringConverter))] public string County { get; init; } = "";
    public string Phone { get; init; } = "";
    public string RenewalDate { get; init; } = "";
    [JsonPropertyName("First_Name")] public string FirstName { get; init; } = "";
    [JsonPropertyName("LastName")] public string LastName { get; init; } = "";
    [JsonPropertyName("Middle_Name")] public string MiddleName { get; init; } = "";
    public string Name { get; init; } = "";
    [JsonPropertyName("Lic_no")] public string LicenseNumber { get; init; } = "";
    [JsonPropertyName("SSN"), JsonConverter(typeof(NebraskaFlexibleStringConverter))]
    public string DetailKey { get; init; } = "";
    public string Zip { get; init; } = "";
    public string City { get; init; } = "";
    public string State { get; init; } = "";
    public string Business { get; init; } = "";
    public string Status { get; init; } = "";
    [JsonPropertyName("Issue_date")] public string IssueDate { get; init; } = "";
    [JsonPropertyName("Expire_date")] public string ExpireDate { get; init; } = "";
    [JsonPropertyName("License_Type")] public string LicenseType { get; init; } = "";
    [JsonPropertyName("License_Status")] public string LicenseStatus { get; init; } = "";
    [JsonPropertyName("LicenseType_ID"), JsonConverter(typeof(NebraskaFlexibleStringConverter))] public string LicenseTypeId { get; init; } = "";
    public string Disp { get; init; } = "";
    public string Lawfull { get; init; } = "";
    [JsonPropertyName("App_ID"), JsonConverter(typeof(NebraskaFlexibleStringConverter))] public string AppId { get; init; } = "";
    public string Cmpname { get; init; } = "";
    [JsonConverter(typeof(NebraskaFlexibleStringConverter))] public string Sstate { get; init; } = "";
    [JsonPropertyName("First_Name1")] public string DisplayFirstName { get; init; } = "";
    [JsonPropertyName("Last_Name")] public string DisplayLastName { get; init; } = "";
    [JsonPropertyName("Lic_status")] public string PublishedStatus { get; init; } = "";
    [JsonPropertyName("License_Type_ID"), JsonConverter(typeof(NebraskaFlexibleStringConverter))] public string AlternateLicenseTypeId { get; init; } = "";
}

public sealed record NebraskaNrecCompany(
    string Name, string TradeName, string LicenseNumber, string LicenseStatus,
    string Address, string City, string State, string Zip);

public sealed record NebraskaNrecAffiliation(
    string Kind, string Name, string LicenseNumber, string LicenseStatus,
    string Address, string City, string State, string Zip, string? BranchManager);

public sealed record NebraskaNrecDetail(
    string LicenseId, string LicenseNumber, string? Address, string? Email, string? Phone,
    string? Fax, string? Disciplinary, NebraskaNrecCompany[] Companies,
    NebraskaNrecAffiliation[] Affiliations, string[] OtherJurisdictions,
    string[] DisciplinaryActions, string? ComplaintsSummary, string ResponseSha256,
    DateTime RetrievedAtUtc, string? DetailError);

public sealed class NebraskaFlexibleStringConverter : JsonConverter<string>
{
    public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType switch
        {
            JsonTokenType.String => reader.GetString() ?? "",
            JsonTokenType.Number when reader.TryGetInt64(out var number) =>
                number.ToString(CultureInfo.InvariantCulture),
            JsonTokenType.Null => "",
            _ => throw new JsonException($"Expected Nebraska string or integer, received {reader.TokenType}.")
        };

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value);
}

public sealed record NebraskaNrecPage(
    string Scope, int Page, int ReportedTotal, int ExpectedRows, NebraskaNrecRow[] Rows,
    DateTime RetrievedAtUtc);

public sealed record NebraskaNrecScope(
    string Name, string LicenseTypeId, string Status, int ReportedTotal, NebraskaNrecPage[] Pages,
    string[] Warnings);

public sealed record NebraskaNrecCapture(
    string State, string ParserVersion, string SourceUrl, DateTime CheckedAtUtc,
    NebraskaNrecScope[] Scopes, Dictionary<string, int> ReportedTotals,
    NebraskaNrecDetail[] Details);

public sealed class NebraskaNrecBulkImportService(ApplicationDbContext db)
{
    public const string State = "Nebraska";
    public const string SourcePage = "https://nrec.igovsolution.net/online/Verification/Individual";
    public const string CaptureFileName = "nebraska-nrec-capture.json";
    public const string ParserVersion = "nebraska-nrec-individual-affiliations-v1";
    public static IReadOnlyList<FloridaBulkFileDefinition> Definitions { get; } =
        [new(CaptureFileName, CaptureFileName, 1) { SourceUrl = SourcePage, Encoding = "utf-8 JSON" }];

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public static long CheckFile(string path, CancellationToken ct = default) =>
        ReadCapture(path, ct).Scopes.Sum(scope => scope.Pages.Sum(page => page.Rows.Length));

    public static NebraskaNrecCapture ReadCapture(string path, CancellationToken ct = default)
    {
        if (new FileInfo(path).Length is <= 0 or > 256L * 1024 * 1024)
            throw new InvalidDataException("Nebraska capture JSON is empty or exceeds 256 MiB.");
        var capture = JsonSerializer.Deserialize<NebraskaNrecCapture>(File.ReadAllBytes(path), JsonOptions)
            ?? throw new InvalidDataException("Nebraska capture JSON is empty.");
        if (capture.State != State || capture.ParserVersion != ParserVersion || capture.SourceUrl != SourcePage
            || capture.CheckedAtUtc == default || capture.Scopes is null || capture.Scopes.Length != 4
            || capture.Details is null
            || capture.Scopes.Select(scope => scope.Name).Distinct(StringComparer.Ordinal).Count() != 4)
            throw new InvalidDataException("Nebraska capture scope or identity is invalid.");
        var seenPage = new HashSet<(string Scope, int Page)>();
        foreach (var scope in capture.Scopes)
        {
            ct.ThrowIfCancellationRequested();
            if (scope.ReportedTotal <= 0 || scope.Pages is null || scope.Pages.Length == 0
                || scope.Warnings is null
                || scope.Pages.Sum(page => page.ExpectedRows) != scope.ReportedTotal
                || scope.Pages.Sum(page => page.Rows.Length) > scope.ReportedTotal
                || scope.ReportedTotal - scope.Pages.Sum(page => page.Rows.Length) > scope.Warnings.Length
                || capture.ReportedTotals.GetValueOrDefault(scope.Name) != scope.ReportedTotal)
                throw new InvalidDataException($"Nebraska scope {scope.Name} is incomplete.");
            foreach (var page in scope.Pages.OrderBy(page => page.Page))
            {
                if (page.Page < 1 || !seenPage.Add((scope.Name, page.Page))
                    || page.ReportedTotal != scope.ReportedTotal || page.RetrievedAtUtc == default
                    || page.ExpectedRows <= 0 || page.Rows is null
                    || page.Rows.Length > page.ExpectedRows)
                    throw new InvalidDataException($"Nebraska scope {scope.Name} has invalid page evidence.");
                foreach (var row in page.Rows)
                    ValidateRow(row, scope);
            }
        }
        ValidateDetails(capture);
        return capture;
    }

    public static async Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateArchiveAsync(
        string root, CancellationToken ct = default, Action<string, long, long>? progress = null)
    {
        await using var manifest = File.OpenRead(FloridaBulkImportService.ArchiveFile(root, "manifest.json"));
        var entries = await JsonSerializer.DeserializeAsync<List<FloridaBulkManifestEntry>>(manifest,
            cancellationToken: ct) ?? throw new InvalidDataException("Missing Nebraska acquisition manifest.");
        var entry = entries.SingleOrDefault(item => item.File == CaptureFileName);
        if (entries.Count != 1 || entry is null || entry.SourceUrl != SourcePage || entry.Rows <= 0
            || entry.Bytes <= 0 || entry.VerifiedAtUtc == default)
            throw new InvalidDataException("Invalid Nebraska acquisition manifest.");
        var path = FloridaBulkImportService.ArchiveFile(root, CaptureFileName);
        await using var stream = File.OpenRead(path);
        if (stream.Length != entry.Bytes || !Convert.ToHexString(await SHA256.HashDataAsync(stream, ct))
            .Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Nebraska capture hash or size mismatch.");
        var rows = CheckFile(path, ct);
        if (rows != entry.Rows)
            throw new InvalidDataException("Nebraska capture row count differs from its manifest.");
        progress?.Invoke(CaptureFileName, rows, entry.Bytes);
        return entries;
    }

    public async Task<Guid> ImportArchiveAsync(string root, CancellationToken ct = default,
        Action<string, long, long>? progress = null, Action<long>? staged = null)
    {
        await ValidateArchiveAsync(root, ct, progress);
        var capture = ReadCapture(FloridaBulkImportService.ArchiveFile(root, CaptureFileName), ct);
        var observations = capture.Scopes.SelectMany(scope => scope.Pages.SelectMany(page =>
            page.Rows.Select((row, index) => (scope.Name, Scope: scope, Page: page, Row: row, RowNumber: index + 1)))).ToList();
        var fingerprint = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { capture.Scopes, capture.ReportedTotals, capture.Details }, JsonOptions)));
        var id = new Guid(Convert.FromHexString(fingerprint).AsSpan(0, 16));
        var grouped = observations
            .GroupBy(item => (item.Row.LicenseId, item.Row.LicenseType), StringTupleComparer.Instance)
            .Where(group => IsVerifiedCredential(group.First().Row))
            .ToArray();
        foreach (var group in grouped)
        {
            var first = group.First().Row;
            if (group.Skip(1).Any(item => item.Row.LicenseNumber != first.LicenseNumber
                || item.Row.Name != first.Name || item.Row.LicenseStatus != first.LicenseStatus))
                throw new InvalidDataException($"Nebraska credential {first.LicenseId} has conflicting source identity.");
        }
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var existing = await db.RegulatoryDataSnapshots.SingleOrDefaultAsync(s => s.Id == id, ct);
        if (existing is not null)
        {
            var expectedCompanyEvidence = CompanyEvidence(capture);
            var expectedCompanies = expectedCompanyEvidence.Values
                .ToDictionary(CompanyReference, StringComparer.OrdinalIgnoreCase);
            var existingCompanies = await db.RegulatoryFirms
                .Where(firm => firm.SnapshotId == id)
                .ToDictionaryAsync(firm => firm.LicenseNumber, StringComparer.OrdinalIgnoreCase, ct);
            var companiesMatch = existingCompanies.Count == expectedCompanies.Count
                && expectedCompanies.All(pair => existingCompanies.TryGetValue(pair.Key, out var firm)
                    && firm.LegalName == pair.Value.Name
                    && firm.TradeName == (string.IsNullOrWhiteSpace(pair.Value.TradeName)
                        ? null : pair.Value.TradeName.Trim())
                    && firm.LicenseStatus == (string.IsNullOrWhiteSpace(pair.Value.LicenseStatus)
                        ? null : pair.Value.LicenseStatus)
                    && firm.Address == BuildAddress(pair.Value));
            if (existing.State != State || existing.ParserVersion != ParserVersion
                || await db.RegulatorySourceRecords.CountAsync(row => row.SnapshotId == id, ct) != observations.Count)
                throw new InvalidDataException("Existing Nebraska snapshot differs from validated capture.");
            if (await db.RegulatoryLicensees.CountAsync(row => row.SnapshotId == id, ct) == grouped.Length
                && companiesMatch
                && await db.RegulatoryFirmLicenseeAffiliations.CountAsync(row => row.SnapshotId == id, ct) > 0)
            {
                await transaction.CommitAsync(ct);
                staged?.Invoke(observations.Count);
                return id;
            }
            db.RegulatoryFirmLicenseeAffiliations.RemoveRange(
                db.RegulatoryFirmLicenseeAffiliations.Where(row => row.SnapshotId == id));
            db.RegulatoryLicensees.RemoveRange(db.RegulatoryLicensees.Where(row => row.SnapshotId == id));
            db.RegulatoryFirms.RemoveRange(db.RegulatoryFirms.Where(row => row.SnapshotId == id));
            await db.SaveChangesAsync(ct);
        }
        if (existing is null)
        {
            db.RegulatoryDataSnapshots.Add(new RegulatoryDataSnapshot
            {
                Id = id, State = State, ParserVersion = ParserVersion,
                SourceName = $"Nebraska NREC individual roster and company profiles ({observations.Count:N0} source affiliations)",
                SourceUrl = SourcePage, RetrievedAtUtc = capture.CheckedAtUtc, ImportedAtUtc = DateTime.UtcNow,
                Status = RegulatorySnapshotStatuses.PendingReview
            });
        }
        var sourceNumber = 0;
        var detailByNumber = capture.Details
            .Where(detail => detail.DetailError is null && !string.IsNullOrWhiteSpace(detail.LicenseNumber))
            .GroupBy(detail => detail.LicenseNumber, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.OrderByDescending(value => value.RetrievedAtUtc).First(),
                StringComparer.OrdinalIgnoreCase);
        var licenseeById = new Dictionary<string, RegulatoryLicensee>(StringComparer.Ordinal);
        foreach (var group in grouped)
        {
            var representative = group.First().Row;
            detailByNumber.TryGetValue(representative.LicenseNumber, out var detail);
            var licensee = new RegulatoryLicensee
            {
                SnapshotId = id, State = State, LicenseNumber = representative.LicenseNumber,
                Name = representative.Name.Trim(), LicenseType = representative.LicenseType,
                SourceLicenseType = representative.LicenseType,
                LicenseLevel = representative.LicenseType.Equals("Salesperson", StringComparison.OrdinalIgnoreCase)
                    ? "Salesperson" : "Broker",
                LicenseStatus = representative.LicenseStatus,
                LicenseIssuedDate = ParseDate(representative.IssueDate),
                OriginalLicenseDate = ParseDate(representative.IssueDate),
                LicenseRenewalDate = ParseDate(representative.ExpireDate),
                IsRestricted = detail?.Disciplinary?.Equals("Yes", StringComparison.OrdinalIgnoreCase) == true
            };
            db.RegulatoryLicensees.Add(licensee);
            licenseeById[representative.LicenseId] = licensee;
        }
        var companies = CompanyEvidence(capture);
        var firmByKey = new Dictionary<string, RegulatoryFirm>(StringComparer.Ordinal);
        foreach (var company in companies.Values)
        {
            var firm = new RegulatoryFirm
            {
                SnapshotId = id, State = State,
                LicenseNumber = CompanyReference(company),
                LegalName = company.Name,
                TradeName = string.IsNullOrWhiteSpace(company.TradeName) ? null : company.TradeName.Trim(),
                LicenseStatus = string.IsNullOrWhiteSpace(company.LicenseStatus) ? null : company.LicenseStatus,
                Address = BuildAddress(company),
                Industry = RegulatoryIndustries.RealEstate
            };
            db.RegulatoryFirms.Add(firm);
            firmByKey[CompanyKey(company)] = firm;
        }
        var affiliationKeys = new HashSet<(Guid, Guid)>();
        foreach (var detail in capture.Details.Where(item => item.DetailError is null))
        {
            if (!licenseeById.TryGetValue(detail.LicenseId, out var licensee)) continue;
            foreach (var company in detail.Companies.Where(item => !string.IsNullOrWhiteSpace(item.Name)))
            {
                if (!firmByKey.TryGetValue(CompanyKey(company), out var firm)
                    || !affiliationKeys.Add((firm.Id, licensee.Id))) continue;
                db.RegulatoryFirmLicenseeAffiliations.Add(new RegulatoryFirmLicenseeAffiliation
                {
                    SnapshotId = id, FirmId = firm.Id, LicenseeId = licensee.Id,
                    IsBrokerInCharge = licensee.LicenseLevel == "Broker",
                    ContactEmail = string.IsNullOrWhiteSpace(detail.Email) ? null : detail.Email
                });
            }
        }
        if (existing is null)
        {
            foreach (var observation in observations)
            {
                ct.ThrowIfCancellationRequested();
                db.RegulatorySourceRecords.Add(new RegulatorySourceRecord
                {
                    SnapshotId = id, SourceRowNumber = ++sourceNumber,
                    LicenseNumber = observation.Row.LicenseNumber, LicenseType = observation.Row.LicenseType,
                    LicenseStatus = observation.Row.LicenseStatus,
                    SourceRecordJson = JsonSerializer.Serialize(observation.Row, JsonOptions)
                });
            }
        }
        await db.SaveChangesAsync(ct);
        await BulkRosterPublicationGuard.CommitAsync(db, transaction, id, ct);
        staged?.Invoke(observations.Count);
        return id;
    }

    private static bool IsVerifiedCredential(NebraskaNrecRow row) =>
        !string.IsNullOrWhiteSpace(row.LicenseNumber)
        && !row.LicenseNumber.Equals("000000", StringComparison.Ordinal);

    private static void ValidateDetails(NebraskaNrecCapture capture)
    {
        var sourceIdentities = capture.Scopes
            .SelectMany(scope => scope.Pages.SelectMany(page => page.Rows))
            .Where(row => !string.IsNullOrWhiteSpace(row.LicenseId))
            .Select(row => (row.LicenseId, row.LicenseNumber))
            .ToHashSet();
        var seenDetails = new HashSet<(string LicenseId, string LicenseNumber)>();
        foreach (var detail in capture.Details)
        {
            if (string.IsNullOrWhiteSpace(detail.LicenseId)
                || string.IsNullOrWhiteSpace(detail.LicenseNumber)
                || detail.RetrievedAtUtc == default
                || !seenDetails.Add((detail.LicenseId, detail.LicenseNumber))
                || !sourceIdentities.Contains((detail.LicenseId, detail.LicenseNumber)))
                throw new InvalidDataException("Nebraska detail does not match a validated source identity.");
            if (detail.Companies is null || detail.Affiliations is null)
                throw new InvalidDataException($"Nebraska detail {detail.LicenseNumber} has missing company evidence.");
            foreach (var company in detail.Companies)
            {
                if (string.IsNullOrWhiteSpace(company.Name) || company.Name.Length > 200
                    || company.TradeName.Length > 1_000 || company.LicenseNumber.Length > 40
                    || company.LicenseStatus.Length > 40
                    || string.Join(", ", company.Address, company.City, company.State, company.Zip).Length > 500)
                    throw new InvalidDataException(
                        $"Nebraska company profile for detail {detail.LicenseNumber} is invalid.");
                _ = CompanyReference(company);
            }
            foreach (var affiliation in detail.Affiliations)
            {
                if (string.IsNullOrWhiteSpace(affiliation.Kind)
                    || string.IsNullOrWhiteSpace(affiliation.Name)
                        && string.IsNullOrWhiteSpace(affiliation.LicenseNumber)
                    || affiliation.Kind.Length > 60 || affiliation.Name.Length > 200
                    || affiliation.LicenseNumber.Length > 40)
                    throw new InvalidDataException(
                        $"Nebraska affiliation for detail {detail.LicenseNumber} is invalid.");
            }
        }
    }

    private static Dictionary<string, NebraskaNrecCompany> CompanyEvidence(NebraskaNrecCapture capture)
    {
        var companies = new Dictionary<string, NebraskaNrecCompany>(StringComparer.Ordinal);
        foreach (var company in capture.Details
            .Where(detail => detail.DetailError is null)
            .SelectMany(detail => detail.Companies)
            .Where(company => !string.IsNullOrWhiteSpace(company.Name))
            .OrderBy(company => !string.IsNullOrWhiteSpace(company.LicenseNumber) ? 0 : 1)
            .ThenBy(company => company.Name, StringComparer.OrdinalIgnoreCase))
            companies.TryAdd(CompanyKey(company), company);
        return companies;
    }

    private static string CompanyKey(NebraskaNrecCompany company)
    {
        if (!string.IsNullOrWhiteSpace(company.LicenseNumber)
            && !company.LicenseNumber.Equals("000000", StringComparison.Ordinal))
            return "license:" + company.LicenseNumber.Trim();
        var identity = string.Join("|", company.Name.Trim().ToUpperInvariant(),
            company.TradeName.Trim().ToUpperInvariant(), company.Address.Trim().ToUpperInvariant(),
            company.City.Trim().ToUpperInvariant(), company.State.Trim().ToUpperInvariant(),
            company.Zip.Trim().ToUpperInvariant());
        return "dba:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
    }

    private static string CompanyReference(NebraskaNrecCompany company) =>
        !string.IsNullOrWhiteSpace(company.LicenseNumber)
        && !company.LicenseNumber.Equals("000000", StringComparison.Ordinal)
            ? company.LicenseNumber.Trim()
            : "NE-DBA-" + CompanyKey(company)[4..20];

    private static string? BuildAddress(NebraskaNrecCompany company)
    {
        var parts = new[] { company.Address, company.City, company.State, company.Zip }
            .Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value.Trim());
        var address = string.Join(", ", parts);
        return address.Length == 0 ? null : address;
    }

    private static void ValidateRow(NebraskaNrecRow row, NebraskaNrecScope scope)
    {
        if (string.IsNullOrWhiteSpace(row.LicenseId) || row.LicenseId.Length > 40
            || string.IsNullOrWhiteSpace(row.LicenseNumber) || row.LicenseNumber.Length > 40
            || string.IsNullOrWhiteSpace(row.Name) || row.Name.Trim().Length > 160
            || row.LicenseTypeId != scope.LicenseTypeId
            || row.LicenseType.Length is 0 or > 40 || row.LicenseStatus.Length is 0 or > 40
            || !row.LicenseStatus.Equals(scope.Status, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Invalid Nebraska credential in scope {scope.Name}.");
        ParseDate(row.IssueDate);
        ParseDate(row.ExpireDate);
    }

    private static DateOnly? ParseDate(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return DateOnly.TryParseExact(value, ["M/d/yyyy", "MM/dd/yyyy", "M/dd/yyyy", "MM/d/yyyy"],
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date : throw new InvalidDataException($"Invalid Nebraska date '{value}'.");
    }

    private sealed class StringTupleComparer : IEqualityComparer<(string LicenseId, string Type)>
    {
        public static readonly StringTupleComparer Instance = new();
        public bool Equals((string LicenseId, string Type) x, (string LicenseId, string Type) y) =>
            x.LicenseId.Equals(y.LicenseId, StringComparison.OrdinalIgnoreCase)
            && x.Type.Equals(y.Type, StringComparison.OrdinalIgnoreCase);
        public int GetHashCode((string LicenseId, string Type) obj) =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(obj.LicenseId),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Type));
    }
}
