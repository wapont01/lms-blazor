using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lms.Application.Data;
using Lms.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Lms.Application.Services;

/// <summary>
/// One public eLIPSE search. Partition queries (no sweep field) form a per-type tree on the
/// "&lt;digits&gt;-RE-" license-number substring; sweep queries look for exact short numbers that
/// a capped node cannot reach through its children.
/// </summary>
public sealed record MassachusettsDolQuery(string Key, string LicenseType, string Node, string? SweepField,
    string? SweepValue, int Rows, bool Capped, string? File, long Bytes, string? Sha256);
public sealed record MassachusettsDolGap(string LicenseType, string Node, string[] Found, int Queries, string Outcome);
public sealed record MassachusettsDolManifest(DateTime CapturedAtUtc, MassachusettsDolQuery[] Queries,
    MassachusettsDolGap[] Gaps);
public sealed record MassachusettsDolRecord(string Id, string Number, string LicenseType, string Kind, string Name,
    string? Dba, string Status, DateOnly? Issued, DateOnly? Expires, string? AffiliatedNumber,
    string? AffiliatedName, string? AffiliationType, JsonElement Source, string QueryKey, string? HoldReason);
public sealed record MassachusettsDolArchive(string Hash, DateTime CapturedAtUtc,
    IReadOnlyList<MassachusettsDolRecord> Records, IReadOnlyList<MassachusettsDolGap> Gaps);

public sealed class MassachusettsDolLiveCapture(ApplicationDbContext db)
{
    public const string State = MassachusettsDolBulkImportService.State;
    public const string SourcePage = MassachusettsDolBulkImportService.SourcePage;
    public const string ParserVersion = "massachusetts-dol-live-v2";
    public const string CaptureFileName = "massachusetts-dol-live.zip";
    public const string Board = "Board of Registration of Real Estate Brokers and Salespersons";
    public const int ResultCap = 5000;
    public const string Individual = "individual";
    public const string Firm = "firm";
    public const string School = "school";
    public const string GapFound = "found";
    public const string GapUnresolved = "unresolved";
    public static IReadOnlyList<FloridaBulkFileDefinition> Definitions { get; } =
        [new(CaptureFileName, CaptureFileName, 1) { SourceUrl = SourcePage }];
    public static IReadOnlyDictionary<string, string> Types { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["Real Estate Salesperson"] = Individual,
        ["Real Estate Broker"] = Individual,
        ["Real Estate Attorney Broker"] = Individual,
        ["Real Estate School Instructor"] = Individual,
        ["Real Estate Salesperson Reciprocal"] = Individual,
        ["Real Estate Broker Reciprocal"] = Individual,
        ["Real Estate Corporation"] = Firm,
        ["Real Estate Limited Liability Company (LLC)"] = Firm,
        ["Real Estate General Partnership"] = Firm,
        ["Real Estate Limited Partnership"] = Firm,
        ["Real Estate School"] = School
    };
    private const int ResponseLimit = 64 * 1024 * 1024;
    private const long ArchiveLimit = 1024L * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public static string NumberFilter(string node) => node.Length == 0 ? "" : node + "-RE-";
    public static string QueryKey(string licenseType, string node, string? field = null, string? value = null) =>
        Slug(licenseType) + "/" + (node.Length == 0 ? "all" : node)
        + (field is null ? "" : $"/gap/{field}-{value}");
    public static IEnumerable<string> Children(string node) =>
        Enumerable.Range(0, 10).Select(digit => digit.ToString(CultureInfo.InvariantCulture) + node);
    public static bool IsGapNumber(string number, string node) =>
        node.Length > 0 && Regex.IsMatch(number, "^" + Regex.Escape(node) + "-RE-[A-Z]+$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>Single-field substring filters the public form accepts, used to reach exact short numbers.
    /// City and zip are exact-match fields in eLIPSE, so they cannot partition a sweep.</summary>
    public static IEnumerable<(string Field, string Value)> SweepFilters(string licenseType)
    {
        var letters = Enumerable.Range('a', 26).Select(c => ((char)c).ToString());
        var digits = Enumerable.Range(0, 10).Select(d => d.ToString(CultureInfo.InvariantCulture));
        var fields = Types[licenseType] == Individual
            ? new[] { "lastName", "firstName", "middleName" }.SelectMany(field => letters.Select(v => (field, v)))
            : new[] { "businessName", "dba" }.SelectMany(field => letters.Select(v => (field, v)))
                .Concat(digits.Select(v => ("businessName", v)));
        return fields;
    }

    public static Dictionary<string, string> SearchFields(string licenseType, string node, string? field = null,
        string? value = null)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["businessName"] = "", ["dba"] = "", ["licenceNumber"] = NumberFilter(node), ["board"] = Board,
            ["restrictions"] = "", ["licenceType"] = licenseType, ["firstName"] = "", ["middleName"] = "",
            ["lastName"] = "", ["city"] = "", ["state"] = "", ["zip"] = ""
        };
        if (field is not null)
        {
            if (!fields.ContainsKey(field) || field is "board" or "licenceType" or "licenceNumber")
                throw new ArgumentException("Unsupported Massachusetts sweep field.", nameof(field));
            fields[field] = value ?? "";
        }
        return fields;
    }

    public static JsonElement[] ReadResponse(byte[] bytes, string licenseType, string node)
    {
        using var document = JsonDocument.Parse(bytes);
        var root = document.RootElement;
        if (!root.TryGetProperty("actions", out var actions) || actions.ValueKind != JsonValueKind.Array
            || actions.GetArrayLength() != 1)
            throw new InvalidDataException("Massachusetts search did not return one action.");
        var action = actions[0];
        if (!action.TryGetProperty("state", out var state) || state.GetString() != "SUCCESS"
            || !action.TryGetProperty("returnValue", out var wrapper))
            throw new InvalidDataException("Massachusetts search failed.");
        var rows = wrapper.ValueKind == JsonValueKind.Object && wrapper.TryGetProperty("returnValue", out var inner)
            ? inner : wrapper;
        if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > ResultCap)
            throw new InvalidDataException("Massachusetts search returned no result list.");
        var filter = NumberFilter(node);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<JsonElement>(rows.GetArrayLength());
        foreach (var row in rows.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object || Text(row, "Id").Length == 0 || !ids.Add(Text(row, "Id"))
                || Text(row, "License_Type__c") != licenseType
                || !Text(row, "License_Number__c").Contains(filter, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Massachusetts response has duplicate IDs, another type or another number range.");
            result.Add(row.Clone());
        }
        return result.ToArray();
    }

    public static async Task<MassachusettsDolArchive> ValidateAsync(string path, CancellationToken ct = default)
    {
        if (new FileInfo(path).Length is <= 0 or > ArchiveLimit)
            throw new InvalidDataException("Massachusetts capture ZIP exceeds its size limit.");
        using var zip = ZipFile.OpenRead(path);
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
        long expanded = 0;
        foreach (var entry in zip.Entries)
        {
            if (!entries.TryAdd(entry.FullName, entry) || entry.Length is <= 0 or > ResponseLimit)
                throw new InvalidDataException("Massachusetts capture contains duplicate, empty or oversized entries.");
            expanded += entry.Length;
            if (expanded > ArchiveLimit)
                throw new InvalidDataException("Massachusetts capture exceeds its expanded size limit.");
        }
        if (!entries.TryGetValue("manifest.json", out var manifestEntry))
            throw new InvalidDataException("Massachusetts capture manifest is missing.");
        var manifest = JsonSerializer.Deserialize<MassachusettsDolManifest>(
                await ReadEntryAsync(manifestEntry, 16 * 1024 * 1024, ct), JsonOptions)
            ?? throw new InvalidDataException("Massachusetts capture manifest is empty.");
        if (manifest.CapturedAtUtc == default || manifest.CapturedAtUtc > DateTime.UtcNow.AddMinutes(5)
            || manifest.Queries is null || manifest.Gaps is null)
            throw new InvalidDataException("Invalid Massachusetts capture manifest.");
        ValidatePlan(manifest);
        var referenced = manifest.Queries.Where(query => query.File is not null).Select(query => query.File!)
            .Append("manifest.json").ToHashSet(StringComparer.Ordinal);
        if (referenced.Count != entries.Count || !referenced.All(entries.ContainsKey))
            throw new InvalidDataException("Massachusetts capture manifest does not match its files.");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var captured = new List<(JsonElement Row, string Key)>();
        var gapsFound = new Dictionary<(string Type, string Node), SortedSet<string>>();
        foreach (var query in manifest.Queries.Where(query => query.File is not null))
        {
            var bytes = await ReadEntryAsync(entries[query.File!], ResponseLimit, ct);
            if (bytes.LongLength != query.Bytes
                || !Convert.ToHexString(SHA256.HashData(bytes)).Equals(query.Sha256, StringComparison.Ordinal))
                throw new InvalidDataException("Massachusetts capture response hash or size mismatch.");
            var rows = ReadResponse(bytes, query.LicenseType, query.Node);
            if (rows.Length != query.Rows || rows.Length == ResultCap != query.Capped)
                throw new InvalidDataException("Massachusetts capture row count differs from its manifest.");
            foreach (var row in rows)
            {
                if (query.SweepField is not null)
                {
                    var number = Text(row, "License_Number__c").ToUpperInvariant();
                    if (!IsGapNumber(number, query.Node)) continue;
                    var key = (query.LicenseType, query.Node);
                    if (!gapsFound.TryGetValue(key, out var found)) gapsFound[key] = found = new(StringComparer.Ordinal);
                    found.Add(number);
                }
                if (seen.Add(Text(row, "Id"))) captured.Add((row, query.Key));
            }
        }
        foreach (var gap in manifest.Gaps)
        {
            var found = gapsFound.TryGetValue((gap.LicenseType, gap.Node), out var numbers) ? numbers : [];
            if (gap.Found is null || !found.SetEquals(gap.Found)
                || gap.Outcome != (found.Count > 0 ? GapFound : GapUnresolved))
                throw new InvalidDataException("Massachusetts short-number sweep report differs from its evidence.");
        }

        var records = captured.Select(item => Normalize(item.Row, item.Key)).ToList();
        // Business records share one license-number space in RegulatoryFirms, so compare them across business types.
        static (string Scope, string Number) DuplicateKey(MassachusettsDolRecord record) =>
            (record.Kind == Individual ? record.LicenseType : "business", record.Number);
        var duplicated = records.GroupBy(DuplicateKey)
            .Where(group => group.Skip(1).Any()).Select(group => group.Key).ToHashSet();
        for (var index = 0; index < records.Count; index++)
            if (duplicated.Contains(DuplicateKey(records[index])))
                records[index] = records[index] with
                {
                    HoldReason = Join(records[index].HoldReason, "Multiple source records share this license number.")
                };
        await using var file = File.OpenRead(path);
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(file, ct));
        return new(hash, manifest.CapturedAtUtc, records, manifest.Gaps);
    }

    private static void ValidatePlan(MassachusettsDolManifest manifest)
    {
        var partitions = new Dictionary<(string Type, string Node), MassachusettsDolQuery>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var query in manifest.Queries)
        {
            if (query?.Node is null || query.LicenseType is null || !Types.ContainsKey(query.LicenseType)
                || !Regex.IsMatch(query.Node, "^[0-9]{0,6}$")
                || query.Key != QueryKey(query.LicenseType, query.Node!, query.SweepField, query.SweepValue)
                || !keys.Add(query.Key) || query.Rows is < 0 or > ResultCap || query.Capped != (query.Rows == ResultCap)
                || query.File is not null && (query.Sha256 is null || query.Bytes <= 0))
                throw new InvalidDataException("Massachusetts capture contains an invalid query entry.");
            if (query.SweepField is null)
            {
                if (query.Capped ? query.File is not null : query.File is null)
                    throw new InvalidDataException("Massachusetts capture must retain every uncapped partition and no capped one.");
                partitions[(query.LicenseType, query.Node!)] = query;
            }
            else if (query.Node!.Length == 0
                || !SweepFilters(query.LicenseType).Contains((query.SweepField, query.SweepValue ?? "")))
                throw new InvalidDataException("Massachusetts capture contains an unsupported sweep query.");
        }
        foreach (var type in Types.Keys)
            if (!partitions.ContainsKey((type, "")))
                throw new InvalidDataException($"Massachusetts capture is missing {type}.");
        var gaps = new HashSet<(string, string)>();
        foreach (var gap in manifest.Gaps)
            if (gap is null || !gaps.Add((gap.LicenseType, gap.Node))
                || !partitions.TryGetValue((gap.LicenseType, gap.Node), out var node) || !node.Capped || gap.Node.Length == 0
                || gap.Queries != manifest.Queries.Count(query => query.SweepField is not null
                    && query.LicenseType == gap.LicenseType && query.Node == gap.Node))
                throw new InvalidDataException("Massachusetts capture has an invalid short-number sweep report.");
        foreach (var ((type, node), query) in partitions)
        {
            if (node.Length > 0 && !(partitions.TryGetValue((type, node[1..]), out var parent) && parent.Capped))
                throw new InvalidDataException("Massachusetts capture has a partition without a capped parent.");
            if (!query.Capped) continue;
            if (Children(node).Any(child => !partitions.ContainsKey((type, child))))
                throw new InvalidDataException("Massachusetts capture is missing partitions under a capped result.");
            if (node.Length > 0 && !gaps.Contains((type, node)))
                throw new InvalidDataException("Massachusetts capture is missing a short-number sweep report.");
        }
        if (manifest.Queries.Any(query => query.SweepField is not null && !gaps.Contains((query.LicenseType, query.Node))))
            throw new InvalidDataException("Massachusetts sweep query has no report.");
    }

    private static MassachusettsDolRecord Normalize(JsonElement row, string key)
    {
        var reasons = new List<string>();
        var type = Text(row, "License_Type__c");
        var kind = Types[type];
        var number = Text(row, "License_Number__c").ToUpperInvariant();
        var name = Text(row, "Name__c");
        if (name.Length == 0)
            name = string.Join(' ', new[] { "First_Name__c", "Middle_Name__c", "Last_Name__c" }
                .Select(field => Text(row, field)).Where(part => part.Length > 0));
        name = Regex.Replace(name, @"\s+", " ", RegexOptions.None, TimeSpan.FromSeconds(1));
        var status = Text(row, "StatusCalculation__c");
        if (status.Length == 0) status = Text(row, "Status__c");
        if (number.Length is 0 or > 40) reasons.Add("Missing or overlength license number.");
        if (name.Length == 0 || name.Length > (kind == Individual ? 160 : 200)) reasons.Add("Missing or overlength name.");
        if (status.Length is 0 or > 40) reasons.Add("Missing or overlength status.");
        var dba = Text(row, "DBA__c");
        return new(Text(row, "Id"), number, type, kind, name,
            dba.Length is > 0 and <= 1000 && !dba.Equals(name, StringComparison.OrdinalIgnoreCase) ? dba : null,
            status, Date(row, "License_Issue_Date__c", reasons), Date(row, "Expiration_Date__c", reasons),
            NullIfEmpty(Text(row, "Affiliated_License_Number__c").ToUpperInvariant()),
            NullIfEmpty(Text(row, "Affiliated_Person_Name__c")), NullIfEmpty(Text(row, "Affiliation_Type__c")),
            row, key, reasons.Count == 0 ? null : string.Join(" ", reasons));
    }

    public static async Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateBulkArchiveAsync(string root,
        CancellationToken ct = default, Action<string, long, long>? progress = null)
    {
        await using var file = File.OpenRead(FloridaBulkImportService.ArchiveFile(root, "manifest.json"));
        var entries = await JsonSerializer.DeserializeAsync<List<FloridaBulkManifestEntry>>(file, cancellationToken: ct)
            ?? throw new InvalidDataException("Missing Massachusetts acquisition manifest.");
        if (entries.Count != 1 || entries[0].File != CaptureFileName || entries[0].SourceUrl != SourcePage
            || entries[0].Rows <= 0 || entries[0].Bytes <= 0 || entries[0].VerifiedAtUtc == default
            || entries[0].Columns.Count != 1 || !entries[0].Columns.TryGetValue("1", out var count)
            || count != entries[0].Rows)
            throw new InvalidDataException("Invalid Massachusetts acquisition manifest.");
        var path = FloridaBulkImportService.ArchiveFile(root, CaptureFileName);
        var archive = await ValidateAsync(path, ct);
        if (new FileInfo(path).Length != entries[0].Bytes
            || !archive.Hash.Equals(entries[0].Sha256, StringComparison.OrdinalIgnoreCase)
            || archive.Records.Count != entries[0].Rows)
            throw new InvalidDataException("Massachusetts capture differs from its acquisition manifest.");
        progress?.Invoke(CaptureFileName, archive.Records.Count, entries[0].Bytes);
        return entries;
    }

    public async Task<Guid> ImportAsync(string path, CancellationToken ct = default, Action<long>? staged = null)
    {
        var archive = await ValidateAsync(path, ct);
        var id = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(ParserVersion + archive.Hash)).AsSpan(0, 16));
        var accepted = archive.Records.Where(record => record.HoldReason is null).ToList();
        var individuals = accepted.Where(record => record.Kind == Individual).ToList();
        var firms = accepted.Where(record => record.Kind != Individual).ToList();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var existing = await db.RegulatoryDataSnapshots.AsNoTracking().SingleOrDefaultAsync(row => row.Id == id, ct);
        if (existing is not null)
        {
            if (existing.State != State || existing.ParserVersion != ParserVersion
                || existing.Status is not (RegulatorySnapshotStatuses.PendingReview or RegulatorySnapshotStatuses.Approved)
                || await db.RegulatoryLicensees.CountAsync(row => row.SnapshotId == id, ct) != individuals.Count
                || await db.RegulatoryFirms.CountAsync(row => row.SnapshotId == id, ct) != firms.Count
                || await db.RegulatorySourceRecords.CountAsync(row => row.SnapshotId == id, ct)
                    != archive.Records.Count + archive.Gaps.Count)
                throw new InvalidDataException("Existing Massachusetts snapshot conflicts with the validated capture.");
            await BulkRosterPublicationGuard.CommitAsync(db, transaction, id, ct,
                alreadyCurrent: existing.Status == RegulatorySnapshotStatuses.Approved);
            staged?.Invoke(archive.Records.Count);
            return id;
        }

        var unresolved = archive.Gaps.Count(gap => gap.Outcome == GapUnresolved);
        var connection = db.Database.GetDbConnection();
        var sql = transaction.GetDbTransaction();
        await FloridaBulkImportService.InsertBatch(connection, sql, "RegulatoryDataSnapshots",
            ["Id", "State", "SourceName", "SourceUrl", "ParserVersion", "RetrievedAtUtc", "ImportedAtUtc", "Status"],
            [[id, State, $"Massachusetts eLIPSE live capture; individuals, firms and Broker of Record links; "
                + $"{unresolved} short-number sweep(s) unresolved for review", SourcePage, ParserVersion,
                archive.CapturedAtUtc, DateTime.UtcNow, RegulatorySnapshotStatuses.PendingReview]], ct);

        long rowNumber = 0;
        foreach (var batch in archive.Records.Chunk(200))
        {
            ct.ThrowIfCancellationRequested();
            await FloridaBulkImportService.InsertBatch(connection, sql, "RegulatorySourceRecords",
                ["Id", "SnapshotId", "SourceRowNumber", "LicenseNumber", "LicenseType", "LicenseStatus", "SourceRecordJson"],
                batch.Select(record => new object?[]
                {
                    Guid.NewGuid(), id, ++rowNumber, record.Number.Length <= 40 ? record.Number : null,
                    record.LicenseType, record.Status.Length <= 40 ? record.Status : null,
                    JsonSerializer.Serialize(new { query = record.QueryKey, hold_reason = record.HoldReason, source = record.Source })
                }).ToList(), ct);
            staged?.Invoke(rowNumber);
        }
        await FloridaBulkImportService.InsertBatch(connection, sql, "RegulatorySourceRecords",
            ["Id", "SnapshotId", "SourceRowNumber", "LicenseNumber", "LicenseType", "LicenseStatus", "SourceRecordJson"],
            archive.Gaps.Select(gap => new object?[]
            {
                Guid.NewGuid(), id, ++rowNumber, null, gap.LicenseType,
                gap.Outcome == GapFound ? "Short number found" : "Short number unresolved",
                JsonSerializer.Serialize(new
                {
                    short_number_sweep = gap.Node + "-RE-*", gap.Found, gap.Queries, outcome = gap.Outcome,
                    note = gap.Outcome == GapFound ? "Exact short license numbers found by single-field public searches."
                        : "No exact short license number was reached; it may not exist or may sit only in capped results."
                })
            }).ToList(), ct);

        var licenseeIds = individuals.ToDictionary(record => record, _ => Guid.NewGuid());
        var written = rowNumber;
        foreach (var batch in individuals.Chunk(200))
        {
            ct.ThrowIfCancellationRequested();
            await FloridaBulkImportService.InsertBatch(connection, sql, "RegulatoryLicensees",
                ["Id", "SnapshotId", "State", "LicenseNumber", "Name", "LicenseType", "SourceLicenseType",
                    "LicenseLevel", "LicenseStatus", "LicenseIssuedDate", "OriginalLicenseDate",
                    "LicenseRenewalDate", "IsRestricted", "EthicsAndAgencyOnly", "IsBicEligible"],
                batch.Select(record => new object?[]
                {
                    licenseeIds[record], id, State, record.Number, record.Name, NormalizeType(record.LicenseType),
                    record.LicenseType, record.LicenseType.EndsWith("Reciprocal", StringComparison.Ordinal)
                        ? "Reciprocal" : NormalizeType(record.LicenseType),
                    record.Status, record.Issued, record.Issued, record.Expires,
                    record.Status is "Revoked" or "Suspended" or "Surrendered by Discipline", false, false
                }).ToList(), ct);
            staged?.Invoke(written += batch.Length);
        }

        var firmIds = firms.ToDictionary(record => record, _ => Guid.NewGuid());
        foreach (var batch in firms.Chunk(200))
        {
            await FloridaBulkImportService.InsertBatch(connection, sql, "RegulatoryFirms",
                ["Id", "SnapshotId", "State", "LicenseNumber", "LegalName", "TradeName", "LicenseStatus",
                    "LicenseIssuedDate", "LicenseRenewalDate", "QualifyingBrokerName", "Industry"],
                batch.Select(record => new object?[]
                {
                    firmIds[record], id, State, record.Number, record.Name, record.Dba, record.Status,
                    record.Issued, record.Expires,
                    record.AffiliatedName is { Length: <= 160 } ? record.AffiliatedName : null,
                    record.Kind == School ? RegulatoryIndustries.Education : RegulatoryIndustries.RealEstate
                }).ToList(), ct);
            staged?.Invoke(written += batch.Length);
        }

        var byNumber = individuals.GroupBy(record => record.Number, StringComparer.Ordinal)
            .Where(group => !group.Skip(1).Any()).ToDictionary(group => group.Key, group => licenseeIds[group.Single()],
                StringComparer.Ordinal);
        var links = firms.Where(record => record.AffiliatedNumber is not null && byNumber.ContainsKey(record.AffiliatedNumber))
            .ToList();
        foreach (var batch in links.Chunk(200))
        {
            await FloridaBulkImportService.InsertBatch(connection, sql, "RegulatoryFirmLicenseeAffiliations",
                ["Id", "SnapshotId", "FirmId", "LicenseeId", "IsBrokerInCharge", "BrokerInChargeName"],
                batch.Select(record => new object?[]
                {
                    Guid.NewGuid(), id, firmIds[record], byNumber[record.AffiliatedNumber!],
                    record.AffiliationType == "Broker of Record",
                    record.AffiliatedName is { Length: <= 160 } ? record.AffiliatedName : null
                }).ToList(), ct);
            staged?.Invoke(written += batch.Length);
        }

        ct.ThrowIfCancellationRequested();
        await BulkRosterPublicationGuard.CommitAsync(db, transaction, id, ct);
        return id;
    }

    private static string NormalizeType(string sourceType) => sourceType switch
    {
        "Real Estate Salesperson" or "Real Estate Salesperson Reciprocal" => "Salesperson",
        "Real Estate Broker" or "Real Estate Broker Reciprocal" => "Broker",
        "Real Estate Attorney Broker" => "Attorney Broker",
        "Real Estate School Instructor" => "School Instructor",
        _ => throw new InvalidDataException($"Unexpected Massachusetts individual license type '{sourceType}'.")
    };

    private static DateOnly? Date(JsonElement row, string field, List<string> reasons)
    {
        var text = Text(row, field);
        if (text.Length == 0) return null;
        if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            return date;
        reasons.Add($"Invalid {field}.");
        return null;
    }

    private static async Task<byte[]> ReadEntryAsync(ZipArchiveEntry entry, int limit, CancellationToken ct)
    {
        if (entry.Length is <= 0 || entry.Length > limit)
            throw new InvalidDataException("Massachusetts evidence exceeds its size limit.");
        await using var source = entry.Open();
        using var result = new MemoryStream((int)entry.Length);
        await source.CopyToAsync(result, ct);
        if (result.Length != entry.Length) throw new InvalidDataException("Massachusetts evidence is truncated.");
        return result.ToArray();
    }

    private static string Slug(string licenseType) =>
        Regex.Replace(licenseType.ToLowerInvariant(), "[^a-z0-9]+", "-", RegexOptions.None, TimeSpan.FromSeconds(1)).Trim('-');
    private static string? NullIfEmpty(string value) => value.Length == 0 ? null : value;
    private static string Join(string? first, string second) => first is null ? second : first + " " + second;
    internal static string Text(JsonElement row, string field) =>
        row.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String
            ? (value.GetString() ?? "").Trim() : "";
}
