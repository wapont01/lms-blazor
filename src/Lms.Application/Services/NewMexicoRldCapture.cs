using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lms.Application.Data;
using Lms.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Lms.Application.Services;

public sealed record NewMexicoCaptureEntry(string Category, string File, long Bytes, string Sha256);
public sealed record NewMexicoCaptureManifest(DateTime CapturedAtUtc, NewMexicoCaptureEntry[] Files);
public sealed record NewMexicoCapturedRow(string Category, string Id, string Number, string Holder,
    string Status, DateOnly? Expires, JsonElement Source, string? HoldReason);
public sealed record NewMexicoArchive(string Hash, string SnapshotFingerprint, DateTime CapturedAtUtc,
    IReadOnlyList<NewMexicoCapturedRow> Rows);

public sealed class NewMexicoRldCapture(ApplicationDbContext db)
{
    public const string State = "New Mexico";
    public const string SourcePage = "https://nmrldlpi.my.site.com/bcd/s/rld-public-search";
    public const string ParserVersion = "new-mexico-rld-all-status-v1";
    public const string CaptureFileName = "new-mexico-rld-capture.zip";
    public static IReadOnlyDictionary<string, string> Categories { get; } =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["associate-broker"] = "Associate Broker",
            ["qualifying-broker"] = "Qualifying Broker",
            ["instructor"] = "Continuing Education Instructor",
            ["firms"] = "Trade Name"
        };
    public static IReadOnlyList<FloridaBulkFileDefinition> Definitions { get; } =
        [new(CaptureFileName, CaptureFileName, 1) { SourceUrl = SourcePage }];
    private const int ResponseLimit = 100 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    private const string AmbiguousSourceIdentity = "Multiple prior source records share this source ID.";
    private const string AmbiguousLicenseeIdentity = "Multiple prior licensees share this typed license number.";
    private const string AmbiguousFirmIdentity = "Multiple prior firms share this typed license number.";

    private sealed record Baseline(IReadOnlyList<RegulatorySourceRecord> Sources,
        IReadOnlyList<RegulatoryLicensee> Licensees, IReadOnlyList<RegulatoryFirm> Firms);

    private sealed class PlannedRow(NewMexicoCapturedRow captured, long sourceRowNumber)
    {
        public NewMexicoCapturedRow Captured { get; } = captured;
        public long SourceRowNumber { get; } = sourceRowNumber;
        public string? HoldReason { get; set; } = captured.HoldReason;
        public Guid SourceRecordId { get; set; }
        public Guid? LicenseeId { get; set; }
        public Guid? FirmId { get; set; }
        public bool CreateSourceRecord { get; set; }
        public bool CreateLicensee { get; set; }
        public bool CreateFirm { get; set; }
    }

    public static JsonElement[] ReadResponse(byte[] bytes, string licenseType)
    {
        using var document = JsonDocument.Parse(bytes);
        var root = document.RootElement;
        if (!root.TryGetProperty("actions", out var actions) || actions.ValueKind != JsonValueKind.Array
            || actions.GetArrayLength() != 1)
            throw new InvalidDataException("New Mexico search did not return one action.");
        var action = actions[0];
        if (!action.TryGetProperty("state", out var state) || state.GetString() != "SUCCESS"
            || !action.TryGetProperty("returnValue", out var wrapper) || wrapper.ValueKind != JsonValueKind.Object
            || !wrapper.TryGetProperty("returnValue", out var rows) || rows.ValueKind != JsonValueKind.Array
            || rows.GetArrayLength() == 0)
            throw new InvalidDataException("New Mexico search failed or returned no validated rows.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<JsonElement>();
        foreach (var row in rows.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object || Text(row, "Id").Length == 0
                || !ids.Add(Text(row, "Id")) || Text(row, "Regulatory_Authorization_Type_Name__c") != licenseType)
                throw new InvalidDataException("New Mexico response has duplicate IDs or an unexpected credential type.");
            result.Add(row.Clone());
        }
        return result.ToArray();
    }

    public static JsonElement[] VerifyRepeat(byte[] original, byte[] repeat, string licenseType)
    {
        var firstRows = ReadResponse(original, licenseType);
        var secondRows = ReadResponse(repeat, licenseType);
        var first = firstRows.ToDictionary(row => Text(row, "Id"), StringComparer.Ordinal);
        if (first.Count != secondRows.Length || secondRows.Any(row => !first.TryGetValue(Text(row, "Id"), out var prior)
            || !JsonNode.DeepEquals(JsonNode.Parse(prior.GetRawText()), JsonNode.Parse(row.GetRawText()))))
            throw new InvalidDataException("New Mexico repeated query differs from the original response.");
        return firstRows;
    }

    public static async Task<NewMexicoArchive> ValidateAsync(string path, CancellationToken ct = default)
    {
        if (new FileInfo(path).Length is <= 0 or > 512L * 1024 * 1024)
            throw new InvalidDataException("New Mexico capture ZIP exceeds its size limit.");
        using var zip = ZipFile.OpenRead(path);
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
        long expanded = 0;
        foreach (var entry in zip.Entries)
        {
            if (!entries.TryAdd(entry.FullName, entry) || entry.Length is <= 0 or > ResponseLimit)
                throw new InvalidDataException("New Mexico capture contains duplicate, empty or oversized entries.");
            expanded += entry.Length;
            if (expanded > 512L * 1024 * 1024)
                throw new InvalidDataException("New Mexico capture exceeds its expanded size limit.");
        }
        if (entries.Count != 1 + Categories.Count * 2 || !entries.ContainsKey("manifest.json"))
            throw new InvalidDataException("New Mexico capture is missing required repeated query evidence.");
        var manifestBytes = await ReadEntryAsync(entries["manifest.json"], 1024 * 1024, ct);
        var manifest = JsonSerializer.Deserialize<NewMexicoCaptureManifest>(manifestBytes, JsonOptions)
            ?? throw new InvalidDataException("Missing New Mexico capture manifest.");
        if (manifest.CapturedAtUtc == default || manifest.CapturedAtUtc > DateTime.UtcNow.AddMinutes(5)
            || manifest.Files is null || manifest.Files.Length != Categories.Count * 2)
            throw new InvalidDataException("Invalid New Mexico capture manifest.");
        var all = new List<(string Category, JsonElement Source)>();
        var globalIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (category, licenseType) in Categories)
        {
            byte[]? primaryBytes = null;
            JsonElement[]? primary = null;
            foreach (var suffix in new[] { "primary", "repeat" })
            {
                var name = $"{category}-{suffix}.json";
                var matching = manifest.Files.Where(file => file.Category == category && file.File == name).ToArray();
                if (matching.Length != 1 || !entries.TryGetValue(name, out var entry))
                    throw new InvalidDataException("New Mexico capture manifest does not match its files.");
                var bytes = await ReadEntryAsync(entry, ResponseLimit, ct);
                if (bytes.LongLength != matching[0].Bytes
                    || !Convert.ToHexString(SHA256.HashData(bytes)).Equals(matching[0].Sha256, StringComparison.Ordinal))
                    throw new InvalidDataException("New Mexico capture response hash or size mismatch.");
                if (primaryBytes is null) primaryBytes = bytes;
                else primary = VerifyRepeat(primaryBytes, bytes, licenseType);
            }
            foreach (var row in primary!)
            {
                if (!globalIds.Add(Text(row, "Id")))
                    throw new InvalidDataException("New Mexico source authorization occurs in multiple categories.");
                all.Add((category, row));
            }
        }
        var groups = all.GroupBy(item => (item.Category, Number: Text(item.Source, "Name").ToUpperInvariant()));
        var normalized = new List<NewMexicoCapturedRow>(all.Count);
        foreach (var group in groups)
        {
            var duplicate = group.Skip(1).Any();
            foreach (var item in group)
            {
                var source = item.Source;
                var holder = Text(source, "License_Holder_Name__c");
                var status = Text(source, "Status");
                var number = Text(source, "Name");
                var reasons = new List<string>();
                if (duplicate) reasons.Add("Multiple authorizations share a typed license number.");
                if (number.Length is 0 or > 40) reasons.Add("Missing or overlength license number.");
                if (holder.Length == 0 || holder.Length > (item.Category == "firms" ? 200 : 160))
                    reasons.Add("Missing or overlength holder name.");
                if (status.Length is 0 or > 40) reasons.Add("Missing or overlength status.");
                DateOnly? expires = null;
                if (source.TryGetProperty("periodEnd__c", out var periodEnd)
                    && periodEnd.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                    reasons.Add("Invalid published expiration date.");
                var date = Text(source, "periodEnd__c");
                if (date.Length > 0)
                {
                    if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out var parsed))
                        reasons.Add("Invalid published expiration date.");
                    else expires = parsed;
                }
                normalized.Add(new(item.Category, Text(source, "Id"), number, holder, status, expires, source,
                    reasons.Count == 0 ? null : string.Join(" ", reasons)));
            }
        }
        await using var file = File.OpenRead(path);
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(file, ct));
        return new(hash, Fingerprint(normalized), manifest.CapturedAtUtc, normalized);
    }

    private static async Task<byte[]> ReadEntryAsync(ZipArchiveEntry entry, int limit, CancellationToken ct)
    {
        if (entry.Length is <= 0 || entry.Length > limit) throw new InvalidDataException("New Mexico evidence exceeds its size limit.");
        await using var source = entry.Open();
        using var result = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await source.ReadAsync(buffer, ct)) > 0)
        {
            if (result.Length + read > limit) throw new InvalidDataException("New Mexico evidence exceeds its size limit.");
            await result.WriteAsync(buffer.AsMemory(0, read), ct);
        }
        if (result.Length != entry.Length) throw new InvalidDataException("New Mexico evidence is truncated.");
        return result.ToArray();
    }

    private static string Text(JsonElement row, string field) =>
        row.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String
            ? (value.GetString() ?? "").Trim() : "";

    public static async Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateBulkArchiveAsync(string root,
        CancellationToken ct = default, Action<string, long, long>? progress = null)
    {
        await using var file = File.OpenRead(FloridaBulkImportService.ArchiveFile(root, "manifest.json"));
        var entries = await JsonSerializer.DeserializeAsync<List<FloridaBulkManifestEntry>>(file, cancellationToken: ct)
            ?? throw new InvalidDataException("Missing New Mexico acquisition manifest.");
        if (entries.Count != 1 || entries[0].File != CaptureFileName || entries[0].SourceUrl != SourcePage
            || entries[0].Rows <= 0 || entries[0].Bytes <= 0 || entries[0].VerifiedAtUtc == default
            || entries[0].Columns.Count != 1 || !entries[0].Columns.TryGetValue("1", out var count)
            || count != entries[0].Rows)
            throw new InvalidDataException("Invalid New Mexico acquisition manifest.");
        var path = FloridaBulkImportService.ArchiveFile(root, CaptureFileName);
        var archive = await ValidateAsync(path, ct);
        if (new FileInfo(path).Length != entries[0].Bytes
            || !archive.Hash.Equals(entries[0].Sha256, StringComparison.OrdinalIgnoreCase)
            || archive.Rows.Count != entries[0].Rows)
            throw new InvalidDataException("New Mexico capture differs from its acquisition manifest.");
        progress?.Invoke(CaptureFileName, archive.Rows.Count, entries[0].Bytes);
        return entries;
    }

    public async Task<Guid> ImportAsync(string path, CancellationToken ct = default, Action<long>? staged = null)
    {
        var archive = await ValidateAsync(path, ct);
        var id = new Guid(Convert.FromHexString(archive.SnapshotFingerprint).AsSpan(0, 16));
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var existing = await db.RegulatoryDataSnapshots.AsNoTracking().SingleOrDefaultAsync(snapshot => snapshot.Id == id, ct);
        if (existing is not null)
        {
            if (existing.State != State || existing.ParserVersion != ParserVersion
                || existing.Status is not (RegulatorySnapshotStatuses.Approved or RegulatorySnapshotStatuses.PendingReview)
                || await db.RegulatoryFirmLicenseeAffiliations.AnyAsync(row => row.SnapshotId == id, ct)
                || await db.RegulatoryFirmLocations.AnyAsync(row => row.SnapshotId == id, ct))
                throw new InvalidDataException("Existing New Mexico capture differs from its evidence.");
            if (await db.NewMexicoRosterSnapshots.AnyAsync(snapshot => snapshot.SnapshotId == id, ct))
                await VerifyIncrementalSnapshotAsync(id, archive.Rows, ct);
            else
            {
                if (await db.RegulatorySourceRecords.CountAsync(row => row.SnapshotId == id, ct) != archive.Rows.Count
                    || await db.RegulatoryLicensees.CountAsync(row => row.SnapshotId == id
                        && row.State == State, ct) != archive.Rows.Count(row => row.Category != "firms" && row.HoldReason is null)
                    || await db.RegulatoryFirms.CountAsync(row => row.SnapshotId == id, ct) != archive.Rows.Count(row => row.Category == "firms" && row.HoldReason is null))
                    throw new InvalidDataException("Existing New Mexico capture differs from its evidence.");
                await VerifyLegacySnapshotAsync(id, archive.Rows, ct);
            }
            await transaction.CommitAsync(ct);
            return id;
        }

        var baseline = await LoadBaselineAsync(ct);
        var plans = CreatePlans(archive.Rows, baseline);
        db.RegulatoryDataSnapshots.Add(new()
        {
            Id = id, State = State, SourceName = "New Mexico INCOMPLETE all-status capture; ambiguous authorizations held",
            SourceUrl = SourcePage, ParserVersion = ParserVersion, RetrievedAtUtc = archive.CapturedAtUtc,
            Status = RegulatorySnapshotStatuses.PendingReview
        });
        db.NewMexicoRosterSnapshots.Add(new() { SnapshotId = id });
        await db.SaveChangesAsync(ct);

        var connection = db.Database.GetDbConnection();
        var sql = transaction.GetDbTransaction();
        var newSources = plans.Where(plan => plan.CreateSourceRecord).ToList();
        foreach (var batch in newSources.Chunk(100))
            await FloridaBulkImportService.InsertBatch(connection, sql, "RegulatorySourceRecords",
                ["Id", "SnapshotId", "SourceRowNumber", "LicenseNumber", "LicenseType", "LicenseStatus", "SourceRecordJson"],
                batch.Select(plan => new object?[] { plan.SourceRecordId, id, plan.SourceRowNumber,
                    plan.Captured.Number.Length <= 40 ? plan.Captured.Number : null, Categories[plan.Captured.Category],
                    plan.Captured.Status.Length <= 40 ? plan.Captured.Status : null,
                    SerializeSourceRecord(plan.Captured.Source, plan.HoldReason) }).ToList(), ct);

        foreach (var batch in plans.Chunk(100))
            await FloridaBulkImportService.InsertBatch(connection, sql, "NewMexicoRosterSources",
                ["SnapshotId", "SourceRecordId"],
                batch.Select(plan => new object?[] { id, plan.SourceRecordId }).ToList(), ct);

        var newLicensees = plans.Where(plan => plan.CreateLicensee).ToList();
        foreach (var batch in newLicensees.Chunk(100))
            await FloridaBulkImportService.InsertBatch(connection, sql, "RegulatoryLicensees",
                ["Id", "SnapshotId", "State", "LicenseNumber", "Name", "LicenseType", "SourceLicenseType",
                    "LicenseStatus", "LicenseRenewalDate", "IsRestricted", "EthicsAndAgencyOnly", "IsBicEligible"],
                batch.Select(plan => new object?[] { plan.LicenseeId, id, State, plan.Captured.Number,
                    plan.Captured.Holder, Categories[plan.Captured.Category], Categories[plan.Captured.Category],
                    plan.Captured.Status, plan.Captured.Expires, false, false, false }).ToList(), ct);

        var licenseeMemberships = plans.Where(plan => plan.LicenseeId.HasValue).ToList();
        foreach (var batch in licenseeMemberships.Chunk(100))
            await FloridaBulkImportService.InsertBatch(connection, sql, "NewMexicoRosterLicensees",
                ["SnapshotId", "LicenseeId"],
                batch.Select(plan => new object?[] { id, plan.LicenseeId }).ToList(), ct);

        var newFirms = plans.Where(plan => plan.CreateFirm).ToList();
        foreach (var batch in newFirms.Chunk(100))
            await FloridaBulkImportService.InsertBatch(connection, sql, "RegulatoryFirms",
                ["Id", "SnapshotId", "State", "LicenseNumber", "LegalName", "LicenseStatus", "LicenseRenewalDate", "Industry"],
                batch.Select(plan => new object?[] { plan.FirmId, id, State, plan.Captured.Number,
                    plan.Captured.Holder, plan.Captured.Status, plan.Captured.Expires,
                    RegulatoryIndustries.RealEstate }).ToList(), ct);

        var firmMemberships = plans.Where(plan => plan.FirmId.HasValue).ToList();
        foreach (var batch in firmMemberships.Chunk(100))
            await FloridaBulkImportService.InsertBatch(connection, sql, "NewMexicoRosterFirms",
                ["SnapshotId", "FirmId"],
                batch.Select(plan => new object?[] { id, plan.FirmId }).ToList(), ct);

        staged?.Invoke(archive.Rows.Count);
        await transaction.CommitAsync(ct);
        return id;
    }

    private async Task<Baseline> LoadBaselineAsync(CancellationToken ct)
    {
        var latestIncremental = await (
            from marker in db.NewMexicoRosterSnapshots.AsNoTracking()
            join snapshot in db.RegulatoryDataSnapshots.AsNoTracking() on marker.SnapshotId equals snapshot.Id
            where snapshot.State == State && snapshot.ParserVersion == ParserVersion
                && (snapshot.Status == RegulatorySnapshotStatuses.Approved
                    || snapshot.Status == RegulatorySnapshotStatuses.PendingReview)
            orderby snapshot.RetrievedAtUtc descending, snapshot.ImportedAtUtc descending
            select (Guid?)marker.SnapshotId).FirstOrDefaultAsync(ct);

        if (latestIncremental is Guid incrementalId)
        {
            var sources = await (
                from membership in db.NewMexicoRosterSources.AsNoTracking()
                join source in db.RegulatorySourceRecords.AsNoTracking() on membership.SourceRecordId equals source.Id
                where membership.SnapshotId == incrementalId
                select source).ToListAsync(ct);
            var licensees = await (
                from membership in db.NewMexicoRosterLicensees.AsNoTracking()
                join licensee in db.RegulatoryLicensees.AsNoTracking() on membership.LicenseeId equals licensee.Id
                where membership.SnapshotId == incrementalId
                select licensee).ToListAsync(ct);
            var firms = await (
                from membership in db.NewMexicoRosterFirms.AsNoTracking()
                join firm in db.RegulatoryFirms.AsNoTracking() on membership.FirmId equals firm.Id
                where membership.SnapshotId == incrementalId
                select firm).ToListAsync(ct);
            return new(sources, licensees, firms);
        }

        var legacySnapshotId = await db.RegulatoryDataSnapshots.AsNoTracking()
            .Where(snapshot => snapshot.State == State && snapshot.ParserVersion == ParserVersion
                && (snapshot.Status == RegulatorySnapshotStatuses.Approved
                    || snapshot.Status == RegulatorySnapshotStatuses.PendingReview)
                && db.RegulatorySourceRecords.Any(source => source.SnapshotId == snapshot.Id))
            .OrderByDescending(snapshot => snapshot.RetrievedAtUtc)
            .ThenByDescending(snapshot => snapshot.ImportedAtUtc)
            .Select(snapshot => (Guid?)snapshot.Id)
            .FirstOrDefaultAsync(ct);
        if (legacySnapshotId is not Guid legacyId)
            return new([], [], []);

        return new(
            await db.RegulatorySourceRecords.AsNoTracking().Where(source => source.SnapshotId == legacyId).ToListAsync(ct),
            await db.RegulatoryLicensees.AsNoTracking().Where(licensee => licensee.SnapshotId == legacyId).ToListAsync(ct),
            await db.RegulatoryFirms.AsNoTracking().Where(firm => firm.SnapshotId == legacyId).ToListAsync(ct));
    }

    private static List<PlannedRow> CreatePlans(IReadOnlyList<NewMexicoCapturedRow> rows, Baseline baseline)
    {
        var sourceIndex = baseline.Sources
            .Select(source => (Source: source, Id: ReadSourceId(source)))
            .GroupBy(item => (item.Source.LicenseType, item.Id))
            .ToDictionary(group => group.Key, group => group.Select(item => item.Source).ToList());
        var licenseeIndex = baseline.Licensees
            .Where(licensee => licensee.State == State)
            .GroupBy(licensee => (licensee.LicenseType, Number: licensee.LicenseNumber.ToUpperInvariant()))
            .ToDictionary(group => group.Key, group => group.ToList());
        var firmIndex = baseline.Firms
            .Where(firm => firm.State == State)
            .GroupBy(firm => firm.LicenseNumber.ToUpperInvariant(), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);
        var plans = rows.Select((row, index) => new PlannedRow(row, index + 1L)).ToList();
        foreach (var plan in plans)
        {
            var row = plan.Captured;
            var sourceMatches = sourceIndex.TryGetValue((Categories[row.Category], row.Id), out var priorSources)
                ? priorSources : [];
            if (sourceMatches.Count > 1)
                plan.HoldReason = AddHoldReason(plan.HoldReason, AmbiguousSourceIdentity);
            var samePriorIdentity = sourceMatches.Count == 1
                && sourceMatches[0].LicenseNumber == row.Number && !WasHeld(sourceMatches[0]);

            if (plan.HoldReason is null && row.Category == "firms")
            {
                var matchingFirms = firmIndex.TryGetValue(row.Number.ToUpperInvariant(), out var priorFirms) ? priorFirms : [];
                if (matchingFirms.Count > 1)
                    plan.HoldReason = AddHoldReason(plan.HoldReason, AmbiguousFirmIdentity);
                else if (matchingFirms.Count == 1 && samePriorIdentity && FirmMatches(matchingFirms[0], row))
                    plan.FirmId = matchingFirms[0].Id;
            }
            else if (plan.HoldReason is null)
            {
                var matchingLicensees = licenseeIndex.TryGetValue(
                    (Categories[row.Category], row.Number.ToUpperInvariant()), out var priorLicensees)
                    ? priorLicensees : [];
                if (matchingLicensees.Count > 1)
                    plan.HoldReason = AddHoldReason(plan.HoldReason, AmbiguousLicenseeIdentity);
                else if (matchingLicensees.Count == 1 && samePriorIdentity && LicenseeMatches(matchingLicensees[0], row))
                    plan.LicenseeId = matchingLicensees[0].Id;
            }

            var matchingSource = sourceMatches.Count == 1 ? sourceMatches[0] : null;
            if (matchingSource is not null && SourceMatches(matchingSource, row, plan.HoldReason))
                plan.SourceRecordId = matchingSource.Id;
            else
            {
                plan.SourceRecordId = Guid.NewGuid();
                plan.CreateSourceRecord = true;
            }

            if (plan.HoldReason is null && row.Category == "firms")
            {
                if (!plan.FirmId.HasValue)
                {
                    plan.FirmId = Guid.NewGuid();
                    plan.CreateFirm = true;
                }
            }
            else if (plan.HoldReason is null)
            {
                if (!plan.LicenseeId.HasValue)
                {
                    plan.LicenseeId = Guid.NewGuid();
                    plan.CreateLicensee = true;
                }
            }
        }
        return plans;
    }

    private static string ReadSourceId(RegulatorySourceRecord record)
    {
        try
        {
            using var document = JsonDocument.Parse(record.SourceRecordJson);
            if (!document.RootElement.TryGetProperty("source", out var source)
                || source.ValueKind != JsonValueKind.Object || Text(source, "Id") is not { Length: > 0 } id)
                throw new InvalidDataException("A New Mexico baseline source record has no source identity.");
            return id;
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("A New Mexico baseline source record contains invalid JSON.", ex);
        }
    }

    private static bool WasHeld(RegulatorySourceRecord record)
    {
        using var document = JsonDocument.Parse(record.SourceRecordJson);
        if (!document.RootElement.TryGetProperty("holdReason", out var hold)
            || hold.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
            throw new InvalidDataException("A New Mexico baseline source record has invalid hold evidence.");
        return hold.ValueKind == JsonValueKind.String;
    }

    private static bool SourceMatches(RegulatorySourceRecord record, NewMexicoCapturedRow row, string? holdReason)
    {
        if (record.LicenseNumber != (row.Number.Length <= 40 ? row.Number : null)
            || record.LicenseType != Categories[row.Category]
            || record.LicenseStatus != (row.Status.Length <= 40 ? row.Status : null))
            return false;
        try
        {
            using var document = JsonDocument.Parse(record.SourceRecordJson);
            var root = document.RootElement;
            return root.TryGetProperty("source", out var source)
                && JsonNode.DeepEquals(JsonNode.Parse(source.GetRawText()), JsonNode.Parse(row.Source.GetRawText()))
                && root.TryGetProperty("holdReason", out var hold)
                && hold.ValueKind is JsonValueKind.String or JsonValueKind.Null
                && (hold.ValueKind == JsonValueKind.String ? hold.GetString() : null) == holdReason;
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("A New Mexico baseline source record contains invalid JSON.", ex);
        }
    }

    private static string SerializeSourceRecord(JsonElement source, string? holdReason) =>
        JsonSerializer.Serialize(new { source, holdReason });

    private static string? AddHoldReason(string? reason, string addition) =>
        reason is null ? addition : $"{reason} {addition}";

    private static bool LicenseeMatches(RegulatoryLicensee licensee, NewMexicoCapturedRow row) =>
        licensee.State == State && licensee.LicenseNumber == row.Number && licensee.Name == row.Holder
        && licensee.LicenseType == Categories[row.Category]
        && licensee.SourceLicenseType == Categories[row.Category]
        && licensee.LicenseStatus == row.Status && licensee.LicenseRenewalDate == row.Expires
        && licensee.LicenseLevel is null && licensee.LicenseIssuedDate is null && licensee.OriginalLicenseDate is null
        && licensee.RelatedLicenseNumber is null && licensee.RelatedLicenseType is null && licensee.RelatedLicenseName is null
        && !licensee.IsRestricted && !licensee.EthicsAndAgencyOnly && licensee.IsAdditionalLicenseRecord is null
        && licensee.UpdateHours is null && licensee.ElectiveHours is null && licensee.PostlicensingHours is null
        && !licensee.IsBicEligible;

    private static bool FirmMatches(RegulatoryFirm firm, NewMexicoCapturedRow row) =>
        firm.State == State && firm.LicenseNumber == row.Number && firm.LegalName == row.Holder
        && firm.LicenseStatus == row.Status && firm.LicenseRenewalDate == row.Expires
        && firm.Industry == RegulatoryIndustries.RealEstate && firm.TradeName is null
        && firm.LicenseIssuedDate is null && firm.Address is null && firm.QualifyingBrokerName is null;

    private async Task VerifyIncrementalSnapshotAsync(Guid snapshotId,
        IReadOnlyList<NewMexicoCapturedRow> rows, CancellationToken ct)
    {
        if (await db.RegulatorySourceRecords.AnyAsync(source => source.SnapshotId == snapshotId
                && !db.NewMexicoRosterSources.Any(member => member.SnapshotId == snapshotId
                    && member.SourceRecordId == source.Id), ct)
            || await db.RegulatoryLicensees.AnyAsync(licensee => licensee.SnapshotId == snapshotId
                && !db.NewMexicoRosterLicensees.Any(member => member.SnapshotId == snapshotId
                    && member.LicenseeId == licensee.Id), ct)
            || await db.RegulatoryFirms.AnyAsync(firm => firm.SnapshotId == snapshotId
                && !db.NewMexicoRosterFirms.Any(member => member.SnapshotId == snapshotId
                    && member.FirmId == firm.Id), ct))
            throw new InvalidDataException("Existing New Mexico capture has unreferenced incremental rows.");

        var expectedSources = rows.ToDictionary(row => (row.Category, row.Id));
        var sourceKeys = rows.ToDictionary(row => (Categories[row.Category], row.Id),
            row => (row.Category, row.Id));
        var sourceMemberships = await (
            from membership in db.NewMexicoRosterSources.AsNoTracking()
            join source in db.RegulatorySourceRecords.AsNoTracking() on membership.SourceRecordId equals source.Id
            where membership.SnapshotId == snapshotId
            select source).ToListAsync(ct);
        if (sourceMemberships.Count != rows.Count)
            throw new InvalidDataException("Existing New Mexico source memberships differ from their evidence.");

        var currentRows = new Dictionary<(string Category, string Id), (NewMexicoCapturedRow Row, string? HoldReason)>();
        foreach (var record in sourceMemberships)
        {
            using var document = JsonDocument.Parse(record.SourceRecordJson);
            var root = document.RootElement;
            if (!root.TryGetProperty("source", out var source)
                || !root.TryGetProperty("holdReason", out var hold)
                || hold.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                throw new InvalidDataException("Existing New Mexico source records differ from their evidence.");
            if (record.LicenseType is null)
                throw new InvalidDataException("Existing New Mexico source records differ from their evidence.");
            if (!sourceKeys.TryGetValue((record.LicenseType, Text(source, "Id")), out var key)
                || !expectedSources.Remove(key, out var expected)
                || !SourceMatches(record, expected, hold.ValueKind == JsonValueKind.String ? hold.GetString() : null)
                || !HoldReasonMatches(expected, hold.ValueKind == JsonValueKind.String ? hold.GetString() : null))
                throw new InvalidDataException("Existing New Mexico source records differ from their evidence.");
            currentRows.Add(key, (expected,
                hold.ValueKind == JsonValueKind.String ? hold.GetString() : null));
        }
        if (expectedSources.Count != 0)
            throw new InvalidDataException("Existing New Mexico source memberships differ from their evidence.");

        var expectedLicensees = currentRows.Values
            .Where(item => item.Row.Category != "firms" && item.HoldReason is null)
            .ToDictionary(item => (Categories[item.Row.Category], item.Row.Number), item => item.Row);
        var licenseeMemberships = await (
            from membership in db.NewMexicoRosterLicensees.AsNoTracking()
            join licensee in db.RegulatoryLicensees.AsNoTracking() on membership.LicenseeId equals licensee.Id
            where membership.SnapshotId == snapshotId
            select licensee).ToListAsync(ct);
        if (licenseeMemberships.Count != expectedLicensees.Count)
            throw new InvalidDataException("Existing New Mexico licensee memberships differ from their evidence.");
        foreach (var licensee in licenseeMemberships)
        {
            var key = (licensee.LicenseType ?? "", licensee.LicenseNumber);
            if (!expectedLicensees.Remove(key, out var expected))
                throw new InvalidDataException("Existing New Mexico licensee memberships differ from their evidence.");
            if (!LicenseeMatches(licensee, expected))
                throw new InvalidDataException("Existing New Mexico licensee memberships differ from their evidence.");
        }
        if (expectedLicensees.Count != 0)
            throw new InvalidDataException("Existing New Mexico licensee memberships differ from their evidence.");

        var expectedFirms = currentRows.Values
            .Where(item => item.Row.Category == "firms" && item.HoldReason is null)
            .ToDictionary(item => item.Row.Number, item => item.Row, StringComparer.Ordinal);
        var firmMemberships = await (
            from membership in db.NewMexicoRosterFirms.AsNoTracking()
            join firm in db.RegulatoryFirms.AsNoTracking() on membership.FirmId equals firm.Id
            where membership.SnapshotId == snapshotId
            select firm).ToListAsync(ct);
        if (firmMemberships.Count != expectedFirms.Count)
            throw new InvalidDataException("Existing New Mexico firm memberships differ from their evidence.");
        foreach (var firm in firmMemberships)
        {
            if (!expectedFirms.Remove(firm.LicenseNumber, out var expected) || !FirmMatches(firm, expected))
                throw new InvalidDataException("Existing New Mexico firm memberships differ from their evidence.");
        }
        if (expectedFirms.Count != 0)
            throw new InvalidDataException("Existing New Mexico firm memberships differ from their evidence.");
    }

    private static bool HoldReasonMatches(NewMexicoCapturedRow row, string? storedReason)
    {
        if (storedReason == row.HoldReason) return true;
        if (storedReason is null) return false;
        if (row.HoldReason is not null)
            return storedReason == AddHoldReason(row.HoldReason, AmbiguousSourceIdentity);
        return storedReason == AmbiguousSourceIdentity
            || row.Category == "firms" && storedReason == AmbiguousFirmIdentity
            || row.Category != "firms" && storedReason == AmbiguousLicenseeIdentity;
    }

    private async Task VerifyLegacySnapshotAsync(Guid snapshotId,
        IReadOnlyList<NewMexicoCapturedRow> rows, CancellationToken ct)
    {
        var expectedSources = rows.ToDictionary(row => row.Id, StringComparer.Ordinal);
        await foreach (var record in db.RegulatorySourceRecords.AsNoTracking()
            .Where(record => record.SnapshotId == snapshotId).AsAsyncEnumerable().WithCancellation(ct))
        {
            using var document = JsonDocument.Parse(record.SourceRecordJson);
            var root = document.RootElement;
            if (!root.TryGetProperty("source", out var source)
                || source.ValueKind != JsonValueKind.Object
                || !expectedSources.Remove(Text(source, "Id"), out var expected)
                || !root.TryGetProperty("holdReason", out var hold)
                || hold.ValueKind is not (JsonValueKind.String or JsonValueKind.Null)
                || (hold.ValueKind == JsonValueKind.String ? hold.GetString() : null) != expected.HoldReason
                || record.LicenseNumber != (expected.Number.Length <= 40 ? expected.Number : null)
                || record.LicenseType != Categories[expected.Category]
                || record.LicenseStatus != (expected.Status.Length <= 40 ? expected.Status : null)
                || !JsonNode.DeepEquals(JsonNode.Parse(source.GetRawText()), JsonNode.Parse(expected.Source.GetRawText())))
                throw new InvalidDataException("Existing New Mexico source records differ from their evidence.");
        }
        if (expectedSources.Count != 0)
            throw new InvalidDataException("Existing New Mexico source records differ from their evidence.");

        var expectedPeople = rows.Where(row => row.Category != "firms" && row.HoldReason is null)
            .ToDictionary(row => (row.Number, Type: Categories[row.Category]));
        await foreach (var record in db.RegulatoryLicensees.AsNoTracking()
            .Where(record => record.SnapshotId == snapshotId).AsAsyncEnumerable().WithCancellation(ct))
        {
            if (record.LicenseType is null
                || !expectedPeople.Remove((record.LicenseNumber, record.LicenseType), out var expected)
                || record.State != State || record.Name != expected.Holder
                || record.SourceLicenseType != Categories[expected.Category]
                || record.LicenseStatus != expected.Status || record.LicenseRenewalDate != expected.Expires)
                throw new InvalidDataException("Existing New Mexico licensees differ from their evidence.");
        }
        if (expectedPeople.Count != 0)
            throw new InvalidDataException("Existing New Mexico licensees differ from their evidence.");

        var expectedFirms = rows.Where(row => row.Category == "firms" && row.HoldReason is null)
            .ToDictionary(row => row.Number, StringComparer.Ordinal);
        await foreach (var record in db.RegulatoryFirms.AsNoTracking()
            .Where(record => record.SnapshotId == snapshotId).AsAsyncEnumerable().WithCancellation(ct))
        {
            if (!expectedFirms.Remove(record.LicenseNumber, out var expected)
                || record.State != State || record.LegalName != expected.Holder
                || record.LicenseStatus != expected.Status || record.LicenseRenewalDate != expected.Expires
                || record.Industry != RegulatoryIndustries.RealEstate)
                throw new InvalidDataException("Existing New Mexico firms differ from their evidence.");
        }
        if (expectedFirms.Count != 0)
            throw new InvalidDataException("Existing New Mexico firms differ from their evidence.");
    }

    private static string Fingerprint(IEnumerable<NewMexicoCapturedRow> rows)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Add(System.Text.Encoding.UTF8.GetBytes(ParserVersion));
        foreach (var row in rows.OrderBy(row => row.Category, StringComparer.Ordinal).ThenBy(row => row.Id, StringComparer.Ordinal))
        {
            Add(System.Text.Encoding.UTF8.GetBytes(row.Category));
            Add(System.Text.Encoding.UTF8.GetBytes(row.Id));
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream)) WriteCanonical(writer, row.Source);
            Add(stream.ToArray());
        }
        return Convert.ToHexString(hash.GetHashAndReset());

        void Add(byte[] value)
        {
            Span<byte> length = stackalloc byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(length, value.Length);
            hash.AppendData(length);
            hash.AppendData(value);
        }
    }

    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            writer.WriteStartObject();
            foreach (var property in value.EnumerateObject().OrderBy(property => property.Name, StringComparer.Ordinal))
            {
                writer.WritePropertyName(property.Name);
                WriteCanonical(writer, property.Value);
            }
            writer.WriteEndObject();
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            writer.WriteStartArray();
            foreach (var item in value.EnumerateArray()) WriteCanonical(writer, item);
            writer.WriteEndArray();
        }
        else value.WriteTo(writer);
    }
}
