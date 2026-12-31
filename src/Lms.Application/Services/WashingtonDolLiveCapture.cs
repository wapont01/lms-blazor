using System.Buffers;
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

/// <summary>One result set of a public DOL search; later sets continue from the previous set's last record id.</summary>
public sealed record WashingtonDolSet(string LicenseType, int Index, string Cursor, string LastRecordId, bool HasMore,
    int Rows, string File, long Bytes, string Sha256);
public sealed record WashingtonDolDetailPart(string File, int Records, long Bytes, string Sha256);
public sealed record WashingtonDolDeferred(string UniqueId, string Kind, string Reason);
public sealed record WashingtonDolManifest(DateTime CapturedAtUtc, WashingtonDolSet[] Sets,
    WashingtonDolDetailPart[] Details, WashingtonDolDeferred[] Deferred);
/// <summary>A license association: <see cref="UniqueId"/> is the other license ("number-type").</summary>
public sealed record WashingtonDolLink(string UniqueId, string Name, string LicenseType, string Status, string Role);
public sealed record WashingtonDolRecord(string UniqueId, string Number, string LicenseType, string Kind, string Name,
    string? Dba, string Status, DateOnly? Issued, DateOnly? Original, DateOnly? Expires, string? Address,
    string? City, string? ParentAccount, string? RelatedUniqueId, bool Discipline,
    WashingtonDolLink[] Parents, WashingtonDolLink[] Children, string? Deferred, string? HoldReason);
public sealed record WashingtonDolArchive(string Hash, DateTime CapturedAtUtc, IReadOnlyList<WashingtonDolRecord> Records,
    IReadOnlyDictionary<string, string> DeferredListings);

/// <summary>
/// Live Washington DOL license lookup capture: every real-estate professional and business license type across all
/// statuses (one admin-completed reCAPTCHA per search, then the site's own "Next Set" paging), each license's detail,
/// endorsements, assumed names and associations, and the detail of every branch office those associations name.
/// </summary>
public sealed class WashingtonDolLiveCapture(ApplicationDbContext db)
{
    public const string State = WashingtonDolBulkImportService.State;
    public const string SourcePage = WashingtonDolBulkImportService.SourcePage;
    public const string ParserVersion = "washington-dol-live-v1";
    public const string CaptureFileName = "washington-dol-live.zip";
    public const int SetSize = 10_000;
    public const string Individual = "individual";
    public const string Firm = "firm";
    public const string School = "school";
    public const string Branch = "branch";
    public const string LicenseLine = "license";
    public const string BranchLine = "branch";
    public const string BranchType = "Real Estate Branch";
    public const string BranchOfficeKind = "Branch office";
    public const string DesignatedBroker = "Designated Broker";
    public static IReadOnlyList<FloridaBulkFileDefinition> Definitions { get; } =
        [new(CaptureFileName, CaptureFileName, 1) { SourceUrl = SourcePage }];
    public static IReadOnlyList<(string LicenseType, string Kind)> Searches { get; } =
    [
        ("Real Estate Broker", Individual),
        ("Real Estate Managing Broker", Individual),
        ("Real Estate Instructor", Individual),
        ("Real Estate Firm", Firm),
        ("Real Estate School", School)
    ];
    private const int EntryLimit = 128 * 1024 * 1024;
    private const long ArchiveLimit = 4L * 1024 * 1024 * 1024;
    private const long ExpandedLimit = 16L * 1024 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public static string KindOf(string licenseType) => licenseType == BranchType ? Branch
        : Searches.FirstOrDefault(search => search.LicenseType == licenseType).Kind
            ?? throw new InvalidDataException($"Unexpected Washington license type '{licenseType}'.");
    public static string SearchMethod(string licenseType) =>
        KindOf(licenseType) == Individual ? "fetchProfessionalSearch" : "fetchBusinessSearch";

    /// <summary>The exact parameters the public form sends for an all-status, all-county search of one type.</summary>
    public static Dictionary<string, object> SearchParams(string licenseType, string lastRecordId) =>
        KindOf(licenseType) == Individual
            ? new()
            {
                ["firstName"] = "", ["middleName"] = "", ["lastName"] = "", ["priorFirstName"] = "",
                ["priorMiddleName"] = "", ["priorLastName"] = "", ["licenseStatus"] = "",
                ["licenseStatusBoolean"] = false, ["city"] = "", ["country"] = "", ["licenseType"] = licenseType,
                ["nameTypes"] = "", ["lastRecordId"] = lastRecordId
            }
            : new()
            {
                ["businessName"] = "", ["assumedName"] = "", ["ubiNumber"] = "", ["licenseStatusBusiness"] = "",
                ["cityBusiness"] = "", ["countryBusiness"] = "", ["licenseTypeBusiness"] = licenseType,
                ["lastRecordId"] = lastRecordId
            };

    public static string SetFile(string licenseType, int index) =>
        $"sets/{Slug(licenseType)}-{index.ToString("D4", CultureInfo.InvariantCulture)}.json";
    public static string PartFile(int index) => $"details/part-{index.ToString("D5", CultureInfo.InvariantCulture)}.jsonl";
    public static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    public static string Fingerprint(string listingRaw, string payloadRaw) => Hash(listingRaw + "\n" + payloadRaw);

    /// <summary>Reads one search set; every row must be of the searched type and appear once.</summary>
    public static (bool HasMore, string LastRecordId, JsonElement[] Rows) ReadSet(byte[] bytes, string licenseType)
    {
        using var document = JsonDocument.Parse(bytes);
        var actions = document.RootElement.TryGetProperty("actions", out var list) && list.ValueKind == JsonValueKind.Array
            && list.GetArrayLength() == 1 ? list : throw new InvalidDataException("Washington search did not return one action.");
        var action = actions[0];
        if (Text(action, "state") != "SUCCESS" || !action.TryGetProperty("returnValue", out var value))
            throw new InvalidDataException("Washington search failed.");
        if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("returnValue", out var inner)
            && inner.ValueKind == JsonValueKind.Object) value = inner;
        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("records", out var records)
            || records.ValueKind != JsonValueKind.Array || records.GetArrayLength() > SetSize
            || !value.TryGetProperty("hasMore", out var more) || more.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new InvalidDataException("Washington search returned no result set.");
        var suffix = "-" + licenseType;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var rows = new List<JsonElement>(records.GetArrayLength());
        foreach (var row in records.EnumerateArray())
        {
            var unique = Text(row, "License_Unique_Id__c");
            if (row.ValueKind != JsonValueKind.Object || !ids.Add(Text(row, "Id")) || Text(row, "Id").Length == 0
                || !unique.EndsWith(suffix, StringComparison.Ordinal) || unique.Length == suffix.Length)
                throw new InvalidDataException("Washington search set has duplicate IDs or another license type.");
            rows.Add(row.Clone());
        }
        var hasMore = more.ValueKind == JsonValueKind.True;
        var last = Text(value, "lastRecordId");
        if (hasMore && (rows.Count == 0 || last.Length == 0))
            throw new InvalidDataException("Washington search set reports more results without a continuation.");
        return (hasMore, last, rows.ToArray());
    }

    /// <summary>One self-verifying detail-part line: listing row (null for branches) plus every detail response.</summary>
    public static string DetailLine(string uniqueId, string kind, string? listingRaw, string payloadRaw)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("u", uniqueId);
            writer.WriteString("kind", kind);
            writer.WriteString("fp", Fingerprint(listingRaw ?? "null", payloadRaw));
            writer.WritePropertyName("listing");
            writer.WriteRawValue(listingRaw ?? "null");
            writer.WritePropertyName("payload");
            writer.WriteRawValue(payloadRaw);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>Parses and verifies a detail line; <paramref name="listingHash"/> returns the saved listing row hash.</summary>
    public static WashingtonDolRecord ParseLine(string line, Func<string, string?>? listingHash)
    {
        using var document = JsonDocument.Parse(line);
        var root = document.RootElement;
        var unique = Text(root, "u");
        var kind = Text(root, "kind");
        if (!root.TryGetProperty("listing", out var listing) || !root.TryGetProperty("payload", out var payload)
            || payload.ValueKind != JsonValueKind.Object
            || Text(root, "fp") != Fingerprint(listing.GetRawText(), payload.GetRawText()))
            throw new InvalidDataException("Washington detail line is incomplete or its fingerprint differs.");
        if (kind == LicenseLine)
        {
            if (listing.ValueKind != JsonValueKind.Object || Text(listing, "License_Unique_Id__c") != unique
                || (listingHash is not null && listingHash(unique) != Hash(listing.GetRawText())))
                throw new InvalidDataException("Washington detail line does not match its saved listing.");
            return Normalize(unique, listing, payload, null);
        }
        if (kind != BranchLine || listing.ValueKind != JsonValueKind.Null || !unique.EndsWith("-" + BranchType, StringComparison.Ordinal))
            throw new InvalidDataException("Washington detail line has an unknown kind.");
        return Normalize(unique, null, payload, null);
    }

    public static IEnumerable<WashingtonDolLink> BranchLinks(WashingtonDolRecord record) =>
        record.Parents.Concat(record.Children).Where(link => link.LicenseType == BranchType);

    public static WashingtonDolRecord Normalize(string uniqueId, JsonElement? listing, JsonElement? payload, string? deferred)
    {
        var licenseType = Searches.Select(search => search.LicenseType).Append(BranchType)
            .FirstOrDefault(type => uniqueId.EndsWith("-" + type, StringComparison.Ordinal) && uniqueId.Length > type.Length + 1)
            ?? throw new InvalidDataException("Washington license has an unknown type.");
        var kind = KindOf(licenseType);
        JsonElement? detail = null;
        var parents = new List<WashingtonDolLink>();
        var children = new List<WashingtonDolLink>();
        if (payload is { } values)
        {
            detail = DetailObject(values.TryGetProperty("detail", out var raw) ? raw : default);
            if (Text(detail.Value, "License_Unique_Id__c") != uniqueId)
                throw new InvalidDataException("Washington detail belongs to another license.");
            if (kind != Branch)
            {
                if (!values.TryGetProperty("associations", out var associations)
                    || !associations.TryGetProperty("records", out var records) || records.ValueKind != JsonValueKind.Array)
                    throw new InvalidDataException("Washington detail has no association list.");
                foreach (var row in records.EnumerateArray())
                {
                    var parent = Link(row, "Parent_License_Name__c", "Parent_License_Type__c",
                        "Parent_License_Applicant_Full_Name__c", "Parent_License_Status__c");
                    if (parent is not null) parents.Add(parent);
                    var child = Link(row, "Child_License_Number__c", "Child_License_Type__c",
                        "Child_License_Applicant_Full_Name__c", "Child_License_Status__c");
                    if (child is not null) children.Add(child);
                }
            }
        }

        string Field(string name)
        {
            var value = detail is { } found ? Text(found, name) : "";
            return value.Length > 0 || listing is not { } row ? value : Text(row, name);
        }
        var reasons = new List<string>();
        var number = uniqueId[..^(licenseType.Length + 1)];
        var name = Field("License_Printable_Name__c");
        if (name.Length == 0)
            name = string.Join(' ', new[] { "Print_First_Name__c", "Print_Middle_Name__c", "Print_Last_Name__c" }
                .Select(Field).Where(part => part.Length > 0));
        name = Regex.Replace(name, @"\s+", " ", RegexOptions.None, TimeSpan.FromSeconds(1)).Trim();
        var status = Field("Status__c");
        if (number.Length is 0 or > 40) reasons.Add("Missing or overlength license number.");
        if (kind != Branch && (name.Length == 0 || name.Length > (kind == Individual ? 160 : 200)))
            reasons.Add("Missing or overlength name.");
        if (kind != Branch && status.Length is 0 or > 40) reasons.Add("Missing or overlength status.");
        var dba = Field("DBA_Name__c");
        var related = Field("Related_License_Unique_Id__c");
        var city = Field("City__c");
        var place = string.Join(' ', new[] { Field("State__c"), Field("Post_Zip_Code__c") }.Where(part => part.Length > 0));
        var address = string.Join(", ", new[] { Field("Street__c"), city, place }.Where(part => part.Length > 0));
        var parentAccount = Field("Ultimate_Parent_Account_Name__c");
        return new(uniqueId, number, licenseType, kind, name,
            dba.Length is > 0 and <= 1000 && !dba.Equals(name, StringComparison.OrdinalIgnoreCase) ? dba : null,
            status, Date(Field("Issue_Date__c"), "issue date", reasons),
            Date(Field("Original_Issue_Date__c"), "original issue date", reasons),
            Date(Field("Expiration_Date__c"), "expiration date", reasons),
            address.Length is > 0 and <= 500 ? address : null, city.Length > 0 ? city : null,
            parentAccount.Length > 0 ? parentAccount : null,
            related.Length > 0 && related != "null-null" ? related : null,
            Flag(detail, "isDisciplinaryAction__c") || Flag(listing, "isDisciplinaryAction__c"),
            parents.ToArray(), children.ToArray(), deferred, reasons.Count == 0 ? null : string.Join(" ", reasons));
    }

    /// <summary>The detail methods return either the record or a one-record list.</summary>
    public static JsonElement DetailObject(JsonElement detail)
    {
        if (detail.ValueKind == JsonValueKind.Array && detail.GetArrayLength() == 1) detail = detail[0];
        return detail.ValueKind == JsonValueKind.Object ? detail
            : throw new InvalidDataException("Washington detail did not return one license.");
    }

    private static WashingtonDolLink? Link(JsonElement row, string numberField, string typeField, string nameField,
        string statusField)
    {
        var number = Text(row, numberField);
        var type = Text(row, typeField);
        return number.Length == 0 || type.Length == 0 ? null
            : new(number + "-" + type, Text(row, nameField), type, Text(row, statusField), Text(row, "Association_Type__c"));
    }

    public static async Task<WashingtonDolArchive> ValidateAsync(string path, CancellationToken ct = default)
    {
        if (new FileInfo(path).Length is <= 0 or > ArchiveLimit)
            throw new InvalidDataException("Washington capture ZIP exceeds its size limit.");
        using var zip = ZipFile.OpenRead(path);
        var entries = Entries(zip);
        if (!entries.TryGetValue("manifest.json", out var manifestEntry))
            throw new InvalidDataException("Washington capture manifest is missing.");
        var manifest = JsonSerializer.Deserialize<WashingtonDolManifest>(
                await ReadEntryAsync(manifestEntry, 64 * 1024 * 1024, ct), JsonOptions)
            ?? throw new InvalidDataException("Washington capture manifest is empty.");
        if (manifest.CapturedAtUtc == default || manifest.CapturedAtUtc > DateTime.UtcNow.AddMinutes(5)
            || manifest.Sets is null || manifest.Details is null || manifest.Deferred is null)
            throw new InvalidDataException("Invalid Washington capture manifest.");
        var referenced = manifest.Sets.Select(set => set?.File).Concat(manifest.Details.Select(part => part?.File))
            .Append("manifest.json").ToList();
        if (referenced.Any(file => file is null) || referenced.Distinct(StringComparer.Ordinal).Count() != entries.Count
            || !referenced.All(file => entries.ContainsKey(file!)))
            throw new InvalidDataException("Washington capture manifest does not match its files.");

        var deferred = new Dictionary<string, WashingtonDolDeferred>(StringComparer.Ordinal);
        foreach (var item in manifest.Deferred)
            if (item?.UniqueId is null || item.Reason is null || item.Kind is not (LicenseLine or BranchLine)
                || !deferred.TryAdd(item.UniqueId, item))
                throw new InvalidDataException("Washington capture has an invalid deferred detail.");

        var listings = new Dictionary<string, string>(StringComparer.Ordinal);
        var deferredListings = new Dictionary<string, string>(StringComparer.Ordinal);
        var repeated = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (licenseType, _) in Searches)
        {
            var sets = manifest.Sets.Where(set => set.LicenseType == licenseType).OrderBy(set => set.Index).ToList();
            if (sets.Count == 0) throw new InvalidDataException($"Washington capture is missing {licenseType}.");
            var ids = new HashSet<string>(StringComparer.Ordinal);
            for (var index = 0; index < sets.Count; index++)
            {
                var set = sets[index];
                if (set.Index != index + 1 || set.File != SetFile(licenseType, set.Index)
                    || set.Cursor != (index == 0 ? "" : sets[index - 1].LastRecordId)
                    || set.HasMore != (index < sets.Count - 1))
                    throw new InvalidDataException($"Washington {licenseType} result sets do not form one complete chain.");
                var bytes = await ReadEntryAsync(entries[set.File], EntryLimit, ct);
                if (bytes.LongLength != set.Bytes || Convert.ToHexString(SHA256.HashData(bytes)) != set.Sha256)
                    throw new InvalidDataException("Washington search set hash or size mismatch.");
                var (hasMore, last, rows) = ReadSet(bytes, licenseType);
                if (hasMore != set.HasMore || last != set.LastRecordId || rows.Length != set.Rows)
                    throw new InvalidDataException("Washington search set differs from its manifest.");
                foreach (var row in rows)
                {
                    if (!ids.Add(Text(row, "Id")))
                        throw new InvalidDataException($"Washington {licenseType} result sets overlap.");
                    var unique = Text(row, "License_Unique_Id__c");
                    var raw = row.GetRawText();
                    if (!listings.TryAdd(unique, Hash(raw))) repeated.Add(unique);
                    else if (deferred.TryGetValue(unique, out var gap) && gap.Kind == LicenseLine) deferredListings[unique] = raw;
                }
            }
        }
        if (manifest.Sets.Length != manifest.Sets.Select(set => (set.LicenseType, set.Index)).Distinct().Count()
            || manifest.Sets.Any(set => Searches.All(search => search.LicenseType != set.LicenseType)))
            throw new InvalidDataException("Washington capture contains an unexpected search set.");

        var records = new List<WashingtonDolRecord>(listings.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var (record, _) in ReadPartsAsync(entries, manifest, unique => listings.GetValueOrDefault(unique), ct))
        {
            if (!seen.Add(record.UniqueId) || deferred.ContainsKey(record.UniqueId))
                throw new InvalidDataException("Washington capture has a repeated or deferred detail.");
            records.Add(record);
        }
        foreach (var unique in listings.Keys)
            if (!seen.Contains(unique) && !(deferred.TryGetValue(unique, out var gap) && gap.Kind == LicenseLine))
                throw new InvalidDataException("Washington capture is missing a license detail.");
        var branches = records.SelectMany(BranchLinks).GroupBy(link => link.UniqueId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        foreach (var record in records.Where(record => record.Kind == Branch))
            if (!branches.ContainsKey(record.UniqueId))
                throw new InvalidDataException("Washington capture has a branch no license names.");
        foreach (var branch in branches.Keys)
            if (!seen.Contains(branch) && !(deferred.TryGetValue(branch, out var gap) && gap.Kind == BranchLine))
                throw new InvalidDataException("Washington capture is missing a branch detail.");
        foreach (var gap in deferred.Values)
        {
            if (gap.Kind == LicenseLine)
            {
                if (!deferredListings.TryGetValue(gap.UniqueId, out var raw))
                    throw new InvalidDataException("Washington deferred detail has no listing.");
                using var listing = JsonDocument.Parse(raw);
                records.Add(Normalize(gap.UniqueId, listing.RootElement, null, gap.Reason));
            }
            else
            {
                if (!branches.TryGetValue(gap.UniqueId, out var link))
                    throw new InvalidDataException("Washington deferred branch is not named by any license.");
                records.Add(Normalize(gap.UniqueId, null, null, gap.Reason) with { Name = link.Name, Status = link.Status });
            }
        }

        // Firms and schools share one license-number space in RegulatoryFirms.
        static (string Scope, string Number) DuplicateKey(WashingtonDolRecord record) =>
            (record.Kind is Firm or School ? "business" : record.LicenseType, record.Number);
        var duplicated = records.GroupBy(DuplicateKey).Where(group => group.Skip(1).Any()).Select(group => group.Key).ToHashSet();
        for (var index = 0; index < records.Count; index++)
        {
            var reason = repeated.Contains(records[index].UniqueId) ? "Listed more than once in the search results."
                : duplicated.Contains(DuplicateKey(records[index])) ? "Multiple source records share this license number." : null;
            if (reason is not null) records[index] = records[index] with { HoldReason = Join(records[index].HoldReason, reason) };
        }
        await using var file = File.OpenRead(path);
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(file, ct));
        return new(hash, manifest.CapturedAtUtc, records, deferredListings);
    }

    private static Dictionary<string, ZipArchiveEntry> Entries(ZipArchive zip)
    {
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
        long expanded = 0;
        foreach (var entry in zip.Entries)
        {
            if (!entries.TryAdd(entry.FullName, entry) || entry.Length is <= 0 or > EntryLimit)
                throw new InvalidDataException("Washington capture contains duplicate, empty or oversized entries.");
            expanded += entry.Length;
            if (expanded > ExpandedLimit) throw new InvalidDataException("Washington capture exceeds its expanded size limit.");
        }
        return entries;
    }

    private static async IAsyncEnumerable<(WashingtonDolRecord Record, string Line)> ReadPartsAsync(
        Dictionary<string, ZipArchiveEntry> entries, WashingtonDolManifest manifest, Func<string, string?>? listingHash,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        for (var index = 0; index < manifest.Details.Length; index++)
        {
            var part = manifest.Details[index];
            if (part.File != PartFile(index + 1) || part.Records <= 0)
                throw new InvalidDataException("Washington detail parts are not numbered consecutively.");
            var bytes = await ReadEntryAsync(entries[part.File], EntryLimit, ct);
            if (bytes.LongLength != part.Bytes || Convert.ToHexString(SHA256.HashData(bytes)) != part.Sha256)
                throw new InvalidDataException("Washington detail part hash or size mismatch.");
            using var reader = new StreamReader(new MemoryStream(bytes), new UTF8Encoding(false, true));
            var count = 0;
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                if (line.Length == 0) continue;
                count++;
                yield return (ParseLine(line, listingHash), line);
            }
            if (count != part.Records) throw new InvalidDataException("Washington detail part count differs from its manifest.");
        }
    }

    public static async Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateBulkArchiveAsync(string root,
        CancellationToken ct = default, Action<string, long, long>? progress = null)
    {
        await using var file = File.OpenRead(FloridaBulkImportService.ArchiveFile(root, "manifest.json"));
        var entries = await JsonSerializer.DeserializeAsync<List<FloridaBulkManifestEntry>>(file, cancellationToken: ct)
            ?? throw new InvalidDataException("Missing Washington acquisition manifest.");
        if (entries.Count != 1 || entries[0].File != CaptureFileName || entries[0].SourceUrl != SourcePage
            || entries[0].Rows <= 0 || entries[0].Bytes <= 0 || entries[0].VerifiedAtUtc == default
            || entries[0].Columns.Count != 1 || !entries[0].Columns.TryGetValue("1", out var count)
            || count != entries[0].Rows)
            throw new InvalidDataException("Invalid Washington acquisition manifest.");
        var path = FloridaBulkImportService.ArchiveFile(root, CaptureFileName);
        var archive = await ValidateAsync(path, ct);
        if (new FileInfo(path).Length != entries[0].Bytes
            || !archive.Hash.Equals(entries[0].Sha256, StringComparison.OrdinalIgnoreCase)
            || archive.Records.Count != entries[0].Rows)
            throw new InvalidDataException("Washington capture differs from its acquisition manifest.");
        progress?.Invoke(CaptureFileName, archive.Records.Count, entries[0].Bytes);
        return entries;
    }

    public async Task<Guid> ImportAsync(string path, CancellationToken ct = default, Action<long>? staged = null)
    {
        var archive = await ValidateAsync(path, ct);
        var id = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(ParserVersion + archive.Hash)).AsSpan(0, 16));
        var accepted = archive.Records.Where(record => record.HoldReason is null).ToList();
        var individuals = accepted.Where(record => record.Kind == Individual).ToList();
        var firms = accepted.Where(record => record.Kind is Firm or School).ToList();
        var branches = accepted.Where(record => record.Kind == Branch).ToList();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var existing = await db.RegulatoryDataSnapshots.AsNoTracking().SingleOrDefaultAsync(row => row.Id == id, ct);
        if (existing is not null)
        {
            if (existing.State != State || existing.ParserVersion != ParserVersion
                || existing.Status is not (RegulatorySnapshotStatuses.PendingReview or RegulatorySnapshotStatuses.Approved)
                || await db.RegulatoryLicensees.CountAsync(row => row.SnapshotId == id, ct) != individuals.Count
                || await db.RegulatoryFirms.CountAsync(row => row.SnapshotId == id, ct) != firms.Count
                || await db.RegulatorySourceRecords.CountAsync(row => row.SnapshotId == id, ct) != archive.Records.Count)
                throw new InvalidDataException("Existing Washington snapshot conflicts with the validated capture.");
            await BulkRosterPublicationGuard.CommitAsync(db, transaction, id, ct,
                alreadyCurrent: existing.Status == RegulatorySnapshotStatuses.Approved);
            staged?.Invoke(archive.Records.Count);
            return id;
        }

        var connection = db.Database.GetDbConnection();
        var sql = transaction.GetDbTransaction();
        var deferredCount = archive.Records.Count(record => record.Deferred is not null);
        await FloridaBulkImportService.InsertBatch(connection, sql, "RegulatoryDataSnapshots",
            ["Id", "State", "SourceName", "SourceUrl", "ParserVersion", "RetrievedAtUtc", "ImportedAtUtc", "Status"],
            [[id, State, "Washington DOL live license lookup; brokers, managing brokers, instructors, firms, schools and "
                + $"branch offices with license associations; {deferredCount} detail(s) deferred for review",
                SourcePage, ParserVersion, archive.CapturedAtUtc, DateTime.UtcNow, RegulatorySnapshotStatuses.PendingReview]], ct);

        var byUnique = archive.Records.ToDictionary(record => record.UniqueId, StringComparer.Ordinal);
        long rowNumber = 0;
        object?[] SourceRow(WashingtonDolRecord record, string? line)
        {
            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WriteString("unique_id", record.UniqueId);
                writer.WriteString("hold_reason", record.HoldReason);
                writer.WriteString("detail_deferred", record.Deferred);
                writer.WritePropertyName("capture");
                writer.WriteRawValue(line ?? archive.DeferredListings.GetValueOrDefault(record.UniqueId) ?? "null");
                writer.WriteEndObject();
            }
            return
            [
                Guid.NewGuid(), id, ++rowNumber, record.Number.Length <= 40 ? record.Number : null, record.LicenseType,
                record.Status.Length <= 40 ? record.Status : null, Encoding.UTF8.GetString(buffer.WrittenSpan)
            ];
        }
        string[] sourceColumns = ["Id", "SnapshotId", "SourceRowNumber", "LicenseNumber", "LicenseType", "LicenseStatus",
            "SourceRecordJson"];
        using (var zip = ZipFile.OpenRead(path))
        {
            var entries = Entries(zip);
            var manifest = JsonSerializer.Deserialize<WashingtonDolManifest>(
                await ReadEntryAsync(entries["manifest.json"], 64 * 1024 * 1024, ct), JsonOptions)!;
            var batch = new List<object?[]>(200);
            await foreach (var (record, line) in ReadPartsAsync(entries, manifest, null, ct))
            {
                batch.Add(SourceRow(byUnique[record.UniqueId], line));
                if (batch.Count < 200) continue;
                await FloridaBulkImportService.InsertBatch(connection, sql, "RegulatorySourceRecords", sourceColumns, batch, ct);
                batch.Clear();
                staged?.Invoke(rowNumber);
            }
            batch.AddRange(archive.Records.Where(record => record.Deferred is not null).Select(record => SourceRow(record, null)));
            foreach (var chunk in batch.Chunk(200))
                await FloridaBulkImportService.InsertBatch(connection, sql, "RegulatorySourceRecords", sourceColumns, chunk.ToList(), ct);
            staged?.Invoke(rowNumber);
        }

        var licenseeIds = individuals.ToDictionary(record => record.UniqueId, _ => Guid.NewGuid(), StringComparer.Ordinal);
        var written = rowNumber;
        foreach (var batch in individuals.Chunk(200))
        {
            ct.ThrowIfCancellationRequested();
            await FloridaBulkImportService.InsertBatch(connection, sql, "RegulatoryLicensees",
                ["Id", "SnapshotId", "State", "LicenseNumber", "Name", "LicenseType", "SourceLicenseType",
                    "LicenseLevel", "LicenseStatus", "LicenseIssuedDate", "OriginalLicenseDate", "LicenseRenewalDate",
                    "RelatedLicenseNumber", "RelatedLicenseType", "IsRestricted", "EthicsAndAgencyOnly", "IsBicEligible"],
                batch.Select(record =>
                {
                    var (relatedNumber, relatedType) = SplitUnique(record.RelatedUniqueId);
                    return new object?[]
                    {
                        licenseeIds[record.UniqueId], id, State, record.Number, record.Name, LicenseeType(record.LicenseType),
                        record.LicenseType, LicenseeType(record.LicenseType), record.Status, record.Issued,
                        record.Original, record.Expires, relatedNumber, relatedType,
                        record.Discipline || record.Status.Contains("Suspend", StringComparison.OrdinalIgnoreCase)
                            || record.Status.Contains("Revok", StringComparison.OrdinalIgnoreCase), false, false
                    };
                }).ToList(), ct);
            staged?.Invoke(written += batch.Length);
        }

        var firmIds = firms.ToDictionary(record => record.UniqueId, _ => Guid.NewGuid(), StringComparer.Ordinal);
        var links = new Dictionary<(Guid Firm, Guid Licensee), (bool Bic, string Name)>();
        void AddLink(Guid firm, string licenseeUnique, string role)
        {
            if (!licenseeIds.TryGetValue(licenseeUnique, out var licensee)) return;
            var bic = role == DesignatedBroker;
            links[(firm, licensee)] = links.TryGetValue((firm, licensee), out var known)
                ? (known.Bic || bic, known.Name) : (bic, byUnique[licenseeUnique].Name);
        }

        var matcher = new RegulatoryLocationMatcher(firms.Where(record => record.Kind == Firm).Select(record =>
            new RegulatoryLocationFirm(record.UniqueId, record.Name, record.City,
                record.Status.Equals("Active", StringComparison.OrdinalIgnoreCase))));
        var sourceOwners = firms.SelectMany(firm => firm.Children.Where(link => link.LicenseType == BranchType)
                .Select(link => (Branch: link.UniqueId, Firm: firm.UniqueId)))
            .GroupBy(pair => pair.Branch, StringComparer.Ordinal)
            .Where(group => group.Select(pair => pair.Firm).Distinct().Count() == 1)
            .ToDictionary(group => group.Key, group => group.First().Firm, StringComparer.Ordinal);
        var locations = branches.Select(branch =>
        {
            if (sourceOwners.TryGetValue(branch.UniqueId, out var owner))
                return (Branch: branch, Firm: (string?)owner, Method: RegulatoryLocationMatchMethods.SourceLink);
            var match = matcher.Match(branch.ParentAccount ?? branch.Name, branch.City);
            return (Branch: branch, Firm: match.FirmLicenseNumber, Method: match.MatchMethod!);
        }).ToList();
        var branchFirms = locations.Where(item => item.Firm is not null && item.Method is RegulatoryLocationMatchMethods.SourceLink
                or RegulatoryLocationMatchMethods.ExactName or RegulatoryLocationMatchMethods.NormalizedName)
            .ToDictionary(item => item.Branch.UniqueId, item => firmIds[item.Firm!], StringComparer.Ordinal);

        foreach (var licensee in individuals)
            foreach (var parent in licensee.Parents)
                if (firmIds.TryGetValue(parent.UniqueId, out var firm) || branchFirms.TryGetValue(parent.UniqueId, out firm))
                    AddLink(firm, licensee.UniqueId, parent.Role);
        foreach (var record in firms)
            foreach (var child in record.Children)
                AddLink(firmIds[record.UniqueId], child.UniqueId, child.Role);
        var designated = links.Where(link => link.Value.Bic)
            .GroupBy(link => link.Key.Firm).ToDictionary(group => group.Key,
                group => group.Select(link => link.Value.Name).Order(StringComparer.Ordinal).First());

        foreach (var batch in firms.Chunk(200))
        {
            ct.ThrowIfCancellationRequested();
            await FloridaBulkImportService.InsertBatch(connection, sql, "RegulatoryFirms",
                ["Id", "SnapshotId", "State", "LicenseNumber", "LegalName", "TradeName", "LicenseStatus",
                    "LicenseIssuedDate", "LicenseRenewalDate", "Address", "QualifyingBrokerName", "Industry"],
                batch.Select(record => new object?[]
                {
                    firmIds[record.UniqueId], id, State, record.Number, record.Name, record.Dba, record.Status,
                    record.Original ?? record.Issued, record.Expires, record.Address,
                    designated.GetValueOrDefault(firmIds[record.UniqueId]) is { Length: <= 160 } broker ? broker : null,
                    record.Kind == School ? RegulatoryIndustries.Education : RegulatoryIndustries.RealEstate
                }).ToList(), ct);
            staged?.Invoke(written += batch.Length);
        }

        foreach (var batch in locations.Chunk(200))
        {
            ct.ThrowIfCancellationRequested();
            await FloridaBulkImportService.InsertBatch(connection, sql, "RegulatoryFirmLocations",
                ["Id", "SnapshotId", "FirmId", "State", "RegistrationNumber", "Name", "Address", "Kind", "MatchMethod"],
                batch.Select(item => new object?[]
                {
                    Guid.NewGuid(), id, item.Firm is null ? null : firmIds[item.Firm], State, item.Branch.Number,
                    Truncate(item.Branch.Name.Length > 0 ? item.Branch.Name : item.Branch.ParentAccount ?? item.Branch.UniqueId, 200),
                    item.Branch.Address, BranchOfficeKind, item.Method
                }).ToList(), ct);
            staged?.Invoke(written += batch.Length);
        }

        foreach (var batch in links.Chunk(200))
        {
            ct.ThrowIfCancellationRequested();
            await FloridaBulkImportService.InsertBatch(connection, sql, "RegulatoryFirmLicenseeAffiliations",
                ["Id", "SnapshotId", "FirmId", "LicenseeId", "IsBrokerInCharge", "BrokerInChargeName"],
                batch.Select(link => new object?[]
                {
                    Guid.NewGuid(), id, link.Key.Firm, link.Key.Licensee, link.Value.Bic,
                    link.Value.Bic && link.Value.Name.Length <= 160 ? link.Value.Name : null
                }).ToList(), ct);
            staged?.Invoke(written += batch.Length);
        }

        ct.ThrowIfCancellationRequested();
        await BulkRosterPublicationGuard.CommitAsync(db, transaction, id, ct);
        return id;
    }

    private static string LicenseeType(string sourceType) => sourceType switch
    {
        "Real Estate Broker" => "Broker",
        "Real Estate Managing Broker" => "Managing Broker",
        "Real Estate Instructor" => "Instructor",
        _ => throw new InvalidDataException($"Unexpected Washington individual license type '{sourceType}'.")
    };

    private static (string? Number, string? Type) SplitUnique(string? unique)
    {
        var dash = unique?.IndexOf('-') ?? -1;
        if (unique is null || dash <= 0 || dash > 40 || unique.Length - dash - 1 is 0 or > 40) return (null, null);
        return (unique[..dash], unique[(dash + 1)..]);
    }

    private static DateOnly? Date(string text, string label, List<string> reasons)
    {
        if (text.Length == 0) return null;
        if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            return date;
        reasons.Add($"Invalid {label}.");
        return null;
    }

    private static bool Flag(JsonElement? row, string field) =>
        row is { ValueKind: JsonValueKind.Object } value && value.TryGetProperty(field, out var flag)
        && flag.ValueKind == JsonValueKind.True;

    private static async Task<byte[]> ReadEntryAsync(ZipArchiveEntry entry, int limit, CancellationToken ct)
    {
        if (entry.Length is <= 0 || entry.Length > limit)
            throw new InvalidDataException("Washington evidence exceeds its size limit.");
        await using var source = entry.Open();
        using var result = new MemoryStream((int)entry.Length);
        await source.CopyToAsync(result, ct);
        if (result.Length != entry.Length) throw new InvalidDataException("Washington evidence is truncated.");
        return result.ToArray();
    }

    private static string Slug(string licenseType) =>
        Regex.Replace(licenseType.ToLowerInvariant(), "[^a-z0-9]+", "-", RegexOptions.None, TimeSpan.FromSeconds(1)).Trim('-');
    private static string Truncate(string value, int length) => value.Length <= length ? value : value[..length];
    private static string Join(string? first, string second) => first is null ? second : first + " " + second;
    public static string Text(JsonElement row, string field) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String
            ? (value.GetString() ?? "").Trim() : "";
}
