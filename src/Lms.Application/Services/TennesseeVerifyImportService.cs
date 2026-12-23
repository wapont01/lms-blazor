using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lms.Application.Data;
using Lms.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Lms.Application.Services;

public sealed record TennesseePage(string File, int Start, int Rows, int Total, string LicenseType,
    string Sha256, long Bytes, DateTime RetrievedAtUtc, string Url);
public sealed record TennesseeVerification(string State, string Segment, string SourceUrl, string Endpoint,
    Dictionary<string, string> Filters, DateTime StartedAtUtc, DateTime CompletedAtUtc, int Count,
    int Pages, int UniqueSourceIdentities, int UniqueCredentials, TennesseePage[] Responses,
    string[]? DeferredCredentials = null);
public sealed record TennesseeLicenseDetail(string Label, string?[] Values);
public sealed record TennesseeSearchRow(string Id, string Title, string Subtitle, TennesseeLicenseDetail[] Details);
public sealed record TennesseeSearchResponse(int ResultCount, string[] AppliedFilters,
    TennesseeSearchRow[] Results, JsonElement Message);
public sealed record TennesseeVerifiedRow(string Segment, TennesseeSearchRow Row, string Number,
    string LicenseType, DateOnly? Renewal, TennesseePage Page);
public sealed record TennesseeArchive(string Hash, DateTime RetrievedAtUtc,
    IReadOnlyList<TennesseeVerifiedRow> Rows, IReadOnlySet<string> Segments);

public sealed class TennesseeVerifyImportService(ApplicationDbContext db)
{
    public const string State = "Tennessee";
    public const string ParserVersion = "tennessee-verify-active-pages-v1";
    public const string SourcePage = "https://search.cloud.commerce.tn.gov/";
    public const string SearchEndpoint = SourcePage + "api/rs/api/endpoints/v1/portal/search";
    public const string IndividualQueryType = "Real Estate Broker/Affiliate Broker/Timeshare Salesperson";
    public const string CaptureFileName = "tennessee-verify-capture.zip";
    public static IReadOnlyList<FloridaBulkFileDefinition> Definitions { get; } =
        [new(CaptureFileName, CaptureFileName, 1) { SourceUrl = SourcePage }];
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    public static IReadOnlyDictionary<string, string> SegmentTypes { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["individuals"] = IndividualQueryType,
        ["acquisition-agents"] = "Real Estate Acquisition Agent",
        ["vls-agents"] = "Real Estate VLS Designated Agent",
        ["firms"] = "Real Estate Firms"
    };

    public static async Task<TennesseeArchive> ValidateAsync(string root, CancellationToken ct = default)
    {
        if (Directory.Exists(root))
            return await ValidateEvidenceAsync(
                segment => Directory.Exists(Path.Combine(root, segment)),
                (segment, file, limit) => ReadBoundedAsync(Path.Combine(root, segment, file), limit, ct), ct);

        if (new FileInfo(root).Length is <= 0 or > 512L * 1024 * 1024)
            throw new InvalidDataException("Tennessee capture ZIP exceeds its supported size.");
        using var zip = ZipFile.OpenRead(root);
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
        long expandedBytes = 0;
        foreach (var entry in zip.Entries)
        {
            ct.ThrowIfCancellationRequested();
            var parts = entry.FullName.Split('/');
            if (parts.Length != 2 || !SegmentTypes.ContainsKey(parts[0])
                || parts[1] != "verification.json" && !(parts[1].Length == 11
                    && parts[1].EndsWith(".json", StringComparison.Ordinal)
                    && parts[1].AsSpan(0, 6).ToString().All(char.IsAsciiDigit))
                || entry.Length is <= 0 or > 8 * 1024 * 1024
                || !entries.TryAdd(entry.FullName, entry))
                throw new InvalidDataException("Tennessee ZIP contains an unexpected or duplicate evidence path.");
            expandedBytes += entry.Length;
            if (entries.Count > 40004 || expandedBytes > 512L * 1024 * 1024)
                throw new InvalidDataException("Tennessee capture ZIP exceeds its expanded evidence limit.");
        }
        var read = new HashSet<string>(StringComparer.Ordinal);
        var archive = await ValidateEvidenceAsync(
            segment => entries.Keys.Any(path => path.StartsWith(segment + "/", StringComparison.Ordinal)),
            async (segment, file, limit) =>
            {
                var path = segment + "/" + file;
                if (!entries.TryGetValue(path, out var entry) || entry.Length > limit)
                    throw new InvalidDataException($"Missing or oversized Tennessee evidence: {path}.");
                read.Add(path);
                await using var stream = entry.Open();
                using var bytes = new MemoryStream();
                var buffer = new byte[81920];
                int count;
                while ((count = await stream.ReadAsync(buffer, ct)) > 0)
                {
                    if (bytes.Length + count > limit)
                        throw new InvalidDataException($"Tennessee evidence exceeds its size limit: {path}.");
                    await bytes.WriteAsync(buffer.AsMemory(0, count), ct);
                }
                if (bytes.Length != entry.Length)
                    throw new InvalidDataException($"Tennessee ZIP evidence length mismatch: {path}.");
                return bytes.ToArray();
            }, ct);
        if (read.Count != entries.Count)
            throw new InvalidDataException("Tennessee ZIP contains pages not covered by its verification manifests.");
        return archive;
    }

    private static async Task<TennesseeArchive> ValidateEvidenceAsync(Func<string, bool> hasSegment,
        Func<string, string, int, Task<byte[]>> read, CancellationToken ct)
    {
        var rows = new List<TennesseeVerifiedRow>();
        var segments = new HashSet<string>(StringComparer.Ordinal);
        var identities = new HashSet<string>(StringComparer.Ordinal);
        var credentials = new HashSet<string>(StringComparer.Ordinal);
        var fingerprint = new StringBuilder(ParserVersion);
        var retrieved = DateTime.MinValue;
        foreach (var (segment, queryType) in SegmentTypes)
        {
            ct.ThrowIfCancellationRequested();
            if (!hasSegment(segment)) continue;
            var verificationBytes = await read(segment, "verification.json", 8 * 1024 * 1024);
            var verification = JsonSerializer.Deserialize<TennesseeVerification>(verificationBytes, JsonOptions)
                ?? throw new InvalidDataException("Missing Tennessee verification.");
            var v = verification;
            if (v.State != State || v.Segment != segment || v.SourceUrl != SourcePage || v.Endpoint != SearchEndpoint
                || v.Filters is null || v.Filters.Count != 3 || v.Filters.GetValueOrDefault("board") != "Real Estate"
                || v.Filters.GetValueOrDefault("licenseType") != queryType || v.Filters.GetValueOrDefault("licenseStatus") != "Active"
                || v.Count is < 0 or > 500000 || v.UniqueCredentials != v.Count || v.UniqueSourceIdentities != v.Count
                || v.Responses is null || v.Pages != Math.Max(1, (v.Count + 49) / 50) || v.Responses.Length != v.Pages
                || v.StartedAtUtc == default || v.CompletedAtUtc < v.StartedAtUtc || v.CompletedAtUtc > DateTime.UtcNow.AddMinutes(5))
                throw new InvalidDataException("Invalid Tennessee query scope, population or acquisition time.");
            segments.Add(segment);
            var deferredCredentials = new HashSet<string>(
                v.DeferredCredentials ?? [], StringComparer.Ordinal);
            var observedDeferred = new HashSet<string>(StringComparer.Ordinal);
            fingerprint.Append(segment).Append(Convert.ToHexString(SHA256.HashData(verificationBytes)));
            foreach (var (page, index) in v.Responses.Select((page, index) => (page, index)))
            {
                var start = index * 50;
                if (page.Start != start || page.File != $"{start:D6}.json" || page.Total != v.Count
                    || page.Rows != Math.Min(50, Math.Max(0, v.Count - start)) || page.Url != SearchEndpoint
                    || page.LicenseType != queryType || page.RetrievedAtUtc == default
                    || page.RetrievedAtUtc > v.CompletedAtUtc || page.RetrievedAtUtc < v.CompletedAtUtc.AddHours(-24))
                    throw new InvalidDataException("Missing, stale or out-of-order Tennessee page.");
                ct.ThrowIfCancellationRequested();
                var bytes = await read(segment, page.File, 4 * 1024 * 1024);
                if (bytes.Length != page.Bytes || !Convert.ToHexString(SHA256.HashData(bytes))
                    .Equals(page.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Tennessee response hash or size mismatch.");
                var body = ReadResponse(bytes, queryType);
                if (body.ResultCount != v.Count || body.Results.Length != page.Rows)
                    throw new InvalidDataException("Tennessee response is truncated or its query population changed.");
                retrieved = retrieved > page.RetrievedAtUtc ? retrieved : page.RetrievedAtUtc;
                foreach (var row in body.Results)
                {
                    var details = row.Details?.Where(d => d.Label == "License Details").ToArray();
                    var values = details is { Length: 1 } ? details[0].Values : null;
                    var invalid = row.Id is null || row.Id.Length is 0 or > 80 || row.Title is null
                        || row.Title.Trim().Length == 0 || row.Title.Length > (segment == "firms" ? 200 : 160)
                        || row.Subtitle != (segment == "firms" ? "Organization" : "Individual")
                        || values is not { Length: 4 or 5 } || values[0] != queryType
                        || string.IsNullOrWhiteSpace(values[1]) || values[1]!.Length > 40
                        || values[2] is not { Length: > 0 and <= 40 } || !values[2].All(char.IsAsciiDigit)
                        || values[3] != "Active";
                    if (invalid)
                    {
                        if (row.Id is not null && deferredCredentials.Contains(row.Id))
                        {
                            observedDeferred.Add(row.Id);
                            continue;
                        }
                        throw new InvalidDataException($"Invalid Tennessee credential card: {row.Id}.");
                    }
                    var validValues = values!;
                    var number = validValues[2]!;
                    DateOnly? renewal = null;
                    if (validValues.Length == 5 && !string.IsNullOrEmpty(validValues[4]))
                    {
                        if (!DateOnly.TryParseExact(validValues[4], "MM/dd/yyyy", CultureInfo.InvariantCulture,
                            DateTimeStyles.None, out var parsed))
                            throw new InvalidDataException($"Invalid Tennessee expiration: {row.Id}.");
                        renewal = parsed;
                    }
                    if (!identities.Add(row.Id!) || !credentials.Add($"{validValues[1]}|{number}"))
                        throw new InvalidDataException("Duplicate Tennessee identity or credential across pages.");
                    rows.Add(new(segment, row, number, validValues[1]!, renewal, page));
                }
            }
            if (observedDeferred.Count != deferredCredentials.Count)
                throw new InvalidDataException(
                    "Tennessee deferred credential evidence does not match the current capture.");
        }
        if (!segments.Contains("individuals") || !rows.Any(r => r.Segment == "individuals"))
            throw new InvalidDataException("The complete Tennessee individual query is required before firms.");
        return new(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint.ToString()))),
            retrieved, rows, segments);
    }

    private static async Task<byte[]> ReadBoundedAsync(string path, int limit, CancellationToken ct)
    {
        if (new FileInfo(path).Length is <= 0 || new FileInfo(path).Length > limit)
            throw new InvalidDataException("Tennessee evidence file exceeds its size limit.");
        return await File.ReadAllBytesAsync(path, ct);
    }

    public static TennesseeSearchResponse ReadResponse(byte[] bytes, string queryType)
    {
        var body = JsonSerializer.Deserialize<TennesseeSearchResponse>(bytes, JsonOptions)
            ?? throw new InvalidDataException("Missing Tennessee response.");
        var filters = new[] { "board:Real Estate", $"licenseType:{queryType}", "licenseStatus:Active" };
        if (body.ResultCount is < 0 or > 500000 || body.Results is null
            || body.AppliedFilters is null || !body.AppliedFilters.Order().SequenceEqual(filters.Order())
            || body.Message.ValueKind != JsonValueKind.Object
            || !body.Message.TryGetProperty("errors", out var errors) || errors.ValueKind != JsonValueKind.Array
            || errors.GetArrayLength() != 0
            || !body.Message.TryGetProperty("genericErrors", out var genericErrors)
            || genericErrors.ValueKind != JsonValueKind.Array || genericErrors.GetArrayLength() != 0)
            throw new InvalidDataException("Tennessee response is erroneous or outside requested filters.");
        return body;
    }

    public static async Task<string> PackageAsync(string root, string? outputPath = null, CancellationToken ct = default)
    {
        if (!Directory.Exists(root))
            throw new InvalidDataException("Select the directory containing verified Tennessee segment folders.");
        var verified = await ValidateAsync(root, ct);
        outputPath = Path.GetFullPath(outputPath ?? Path.Combine(root, "import", CaptureFileName));
        if (File.Exists(outputPath))
            throw new IOException($"Capture package already exists: {outputPath}.");
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        var temporary = outputPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var zip = ZipFile.Open(temporary, ZipArchiveMode.Create))
            {
                foreach (var segment in verified.Segments.Order())
                {
                    var directory = Path.Combine(root, segment);
                    var manifest = Path.Combine(directory, "verification.json");
                    var verification = JsonSerializer.Deserialize<TennesseeVerification>(
                        await ReadBoundedAsync(manifest, 8 * 1024 * 1024, ct), JsonOptions)
                        ?? throw new InvalidDataException("Missing Tennessee verification.");
                    zip.CreateEntryFromFile(manifest, segment + "/verification.json");
                    foreach (var page in verification.Responses)
                    {
                        ct.ThrowIfCancellationRequested();
                        zip.CreateEntryFromFile(Path.Combine(directory, page.File), segment + "/" + page.File);
                    }
                }
            }
            if ((await ValidateAsync(temporary, ct)).Hash != verified.Hash)
                throw new InvalidDataException("Tennessee evidence changed during packaging.");
            File.Move(temporary, outputPath);
            return outputPath;
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    public static async Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateBulkArchiveAsync(string root,
        CancellationToken ct = default, Action<string, long, long>? progress = null)
    {
        await using var manifest = File.OpenRead(FloridaBulkImportService.ArchiveFile(root, "manifest.json"));
        var entries = await JsonSerializer.DeserializeAsync<List<FloridaBulkManifestEntry>>(manifest, cancellationToken: ct)
            ?? throw new InvalidDataException("Missing Tennessee acquisition manifest.");
        if (entries.Count != 1 || entries[0].File != CaptureFileName)
            throw new InvalidDataException("Tennessee archive requires one complete verified capture ZIP.");
        var entry = entries[0];
        if (entry.SourceUrl != SourcePage || entry.Rows <= 0 || entry.Bytes <= 0 || entry.VerifiedAtUtc == default
            || entry.Columns.Count != 1 || !entry.Columns.TryGetValue("1", out var count) || count != entry.Rows)
            throw new InvalidDataException("Invalid Tennessee acquisition manifest.");
        var path = FloridaBulkImportService.ArchiveFile(root, CaptureFileName);
        await using var file = File.OpenRead(path);
        if (file.Length != entry.Bytes || !Convert.ToHexString(await SHA256.HashDataAsync(file, ct))
            .Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Tennessee capture ZIP integrity verification failed.");
        var archive = await ValidateAsync(path, ct);
        if (archive.Rows.Count != entry.Rows)
            throw new InvalidDataException("Tennessee credential count differs from its acquisition manifest.");
        progress?.Invoke(CaptureFileName, archive.Rows.Count, file.Length);
        return entries;
    }

    public async Task<Guid> ImportBulkArchiveAsync(string root, CancellationToken ct = default,
        Action<string, long, long>? progress = null, Action<long>? staged = null)
    {
        await ValidateBulkArchiveAsync(root, ct, progress);
        return await ImportAsync(FloridaBulkImportService.ArchiveFile(root, CaptureFileName), ct, staged);
    }

    public async Task<Guid> ImportAsync(string root, CancellationToken ct = default, Action<long>? staged = null)
    {
        var archive = await ValidateAsync(root, ct);
        var id = new Guid(Convert.FromHexString(archive.Hash).AsSpan(0, 16));
        var people = archive.Rows.Where(r => r.Segment != "firms").ToList();
        var firms = archive.Rows.Where(r => r.Segment == "firms").ToList();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var existing = await db.RegulatoryDataSnapshots.SingleOrDefaultAsync(s => s.Id == id, ct);
        if (existing is not null)
        {
            var sourceCount = await db.RegulatorySourceRecords.CountAsync(r => r.SnapshotId == id, ct);
            var firmCount = await db.RegulatoryFirms.CountAsync(r => r.SnapshotId == id, ct);
            if (existing.State != State || existing.ParserVersion != ParserVersion
                || existing.Status is not (RegulatorySnapshotStatuses.Approved or RegulatorySnapshotStatuses.PendingReview)
                || await db.RegulatoryLicensees.CountAsync(r => r.SnapshotId == id, ct) != people.Count
                || sourceCount != archive.Rows.Count + (archive.Segments.Contains("firms") ? 0 : firmCount)
                || archive.Segments.Contains("firms") && firmCount != firms.Count
                || await db.RegulatoryFirmLicenseeAffiliations.AnyAsync(a => a.SnapshotId == id, ct)
                || await db.RegulatoryFirmLocations.AnyAsync(a => a.SnapshotId == id, ct))
                throw new InvalidDataException("Existing Tennessee snapshot differs from verified capture.");
            staged?.Invoke(archive.Rows.Count);
            await transaction.CommitAsync(ct);
            return id;
        }
        var baseline = await RegulatoryRoster.Published(db.RegulatoryDataSnapshots.AsNoTracking().Where(s => s.State == State))
            .FirstOrDefaultAsync(ct);
        var previousFirms = baseline is null ? [] : await db.RegulatoryFirms.AsNoTracking()
            .Where(f => f.SnapshotId == baseline.Id).ToListAsync(ct);
        var previousPeople = baseline is null ? [] : await db.RegulatoryLicensees.AsNoTracking()
            .Where(p => p.SnapshotId == baseline.Id).ToListAsync(ct);
        var coveredTypes = archive.Rows.Where(r => r.Segment != "firms").Select(r => r.LicenseType)
            .Concat(archive.Segments.Contains("individuals")
                ? new[] { "Affiliate Broker", "Real Estate Broker", "Time Share Salesperson" } : [])
            .Concat(archive.Segments.Contains("acquisition-agents") ? new[] { "Acquisition Agent License" } : [])
            .Concat(archive.Segments.Contains("vls-agents") ? new[] { "VLS Designated Agent" } : [])
            .ToHashSet(StringComparer.Ordinal);
        if (previousPeople.Any(p => !coveredTypes.Contains(p.LicenseType ?? "")))
            throw new InvalidDataException("Existing Tennessee individual types need coverage before replacing this roster.");
        var incomingFirmNumbers = firms.Select(f => f.Number).ToHashSet(StringComparer.Ordinal);
        var hold = baseline?.ParserVersion == ParserVersion && previousPeople.Count > 0
            && people.Count * 100L <= previousPeople.Count * 90L;
        hold |= archive.Segments.Contains("firms") && previousFirms.Any(f => !incomingFirmNumbers.Contains(f.LicenseNumber));
        var now = DateTime.UtcNow;
        db.RegulatoryDataSnapshots.Add(new()
        {
            Id = id, State = State, ParserVersion = ParserVersion, SourceUrl = SourcePage,
            SourceName = archive.Segments.Contains("firms")
                ? "Tennessee Verify active individuals and firms; no inferred affiliations"
                : "Tennessee Verify active individuals; inherited firms are older evidence",
            RetrievedAtUtc = archive.RetrievedAtUtc, ImportedAtUtc = now,
            Status = hold ? RegulatorySnapshotStatuses.PendingReview : RegulatorySnapshotStatuses.Approved,
            ReviewedAtUtc = hold ? null : now, ActivatedAtUtc = hold ? null : now
        });
        if (!archive.Segments.Contains("firms"))
        {
            foreach (var (original, index) in previousFirms.Select((firm, index) => (firm, index)))
            {
                var firm = (RegulatoryFirm)db.Entry(original).CurrentValues.ToObject();
                firm.Id = Guid.NewGuid(); firm.SnapshotId = id;
                db.RegulatoryFirms.Add(firm);
                db.RegulatorySourceRecords.Add(new()
                {
                    SnapshotId = id, SourceRowNumber = archive.Rows.Count + index + 1,
                    LicenseNumber = firm.LicenseNumber, LicenseType = "Inherited firm", LicenseStatus = firm.LicenseStatus,
                    SourceRecordJson = JsonSerializer.Serialize(new { inheritedSnapshot = baseline!.Id,
                        retrievedAtUtc = baseline.RetrievedAtUtc, firm = original,
                        normalization = "Older firm fields preserved; not refreshed by individual collection. Historical relationships remain in the original snapshot." })
                });
            }
        }
        await db.SaveChangesAsync(ct);
        var connection = db.Database.GetDbConnection();
        var sql = transaction.GetDbTransaction();
        foreach (var batch in archive.Rows.Select((row, index) => (row, index)).Chunk(100))
            await FloridaBulkImportService.InsertBatch(connection, sql, "RegulatorySourceRecords",
                ["Id", "SnapshotId", "SourceRowNumber", "LicenseNumber", "LicenseType", "LicenseStatus", "SourceRecordJson"],
                batch.Select(r => new object?[] { Guid.NewGuid(), id, r.index + 1, r.row.Number, r.row.LicenseType,
                    "Active", JsonSerializer.Serialize(new { segment = r.row.Segment, sourcePage = r.row.Page,
                        card = r.row.Row, normalization = "Exact source name, credential subtype, number, status and expiration. No contact consent, street address or firm affiliation inferred." }) }).ToList(), ct);
        foreach (var batch in people.Chunk(100))
            await FloridaBulkImportService.InsertBatch(connection, sql, "RegulatoryLicensees",
                ["Id", "SnapshotId", "State", "LicenseNumber", "Name", "LicenseType", "SourceLicenseType",
                    "LicenseStatus", "LicenseRenewalDate", "IsRestricted", "EthicsAndAgencyOnly", "IsBicEligible"],
                batch.Select(r => new object?[] { Guid.NewGuid(), id, State, r.Number, r.Row.Title, r.LicenseType,
                    SegmentTypes[r.Segment], "Active", r.Renewal, false, false, false }).ToList(), ct);
        foreach (var batch in firms.Chunk(100))
            await FloridaBulkImportService.InsertBatch(connection, sql, "RegulatoryFirms",
                ["Id", "SnapshotId", "State", "LicenseNumber", "LegalName", "LicenseStatus", "LicenseRenewalDate", "Industry"],
                batch.Select(r => new object?[] { Guid.NewGuid(), id, State, r.Number, r.Row.Title, "Active",
                    r.Renewal, RegulatoryIndustries.RealEstate }).ToList(), ct);
        staged?.Invoke(archive.Rows.Count);
        await transaction.CommitAsync(ct);
        return id;
    }
}
