using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lms.Application.Services;
using Microsoft.Extensions.Options;

namespace Lms.Web.Services;

public sealed class TennesseeVerifyBulkRosterProvider(string? checkpointRoot = null, string? detailGapDirectory = null)
    : IBulkRosterProvider, IBulkRosterFileDownloader, IBulkRosterCheckpointProvider
{
    public BulkRosterResumePolicy ResumePolicy => new(
        TimeSpan.FromHours(24), true,
        "Saved pages are accepted only for 24 hours and are revalidated against the live source before reuse.");
    public bool SupportsDownload => true;
    public TimeSpan DownloadTimeout => TimeSpan.FromMinutes(30);
    public string State => TennesseeVerifyImportService.State;
    public string ArchiveFolder => "tennessee-verify-bulk";
    public string ParserVersion => TennesseeVerifyImportService.ParserVersion;
    public string Layout => "Verified Tennessee Verify active-query capture ZIP; complete individuals required before firms; exact credential subtypes and source evidence retained; no affiliations inferred";
    public IReadOnlyList<FloridaBulkFileDefinition> Files => TennesseeVerifyImportService.Definitions;
    public string? RowCountUrl => null;
    public Task<long?> GetPublishedRowsAsync(IHttpClientFactory clients, CancellationToken ct) =>
        Task.FromResult<long?>(null);

    public async Task<long> CheckFileAsync(string path, FloridaBulkFileDefinition file, CancellationToken ct,
        Action<long>? progress = null)
    {
        var archive = await TennesseeVerifyImportService.ValidateAsync(path, ct);
        progress?.Invoke(archive.Rows.Count);
        return archive.Rows.Count;
    }

    public Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateAsync(string root, CancellationToken ct,
        Action<string, long, long>? progress) =>
        TennesseeVerifyImportService.ValidateBulkArchiveAsync(root, ct, progress);

    public Task<Guid> ImportAsync(IServiceProvider services, string root, CancellationToken ct,
        Action<string, long, long>? progress, Action<long>? staged) =>
        services.GetRequiredService<TennesseeVerifyImportService>().ImportBulkArchiveAsync(root, ct, progress, staged);

    public Task<BulkRosterDownloadResult> DownloadFileAsync(HttpClient client, string path,
        FloridaBulkFileDefinition file, CancellationToken ct, Action<long, long?> progress) =>
        DownloadFileAsync(client, path, file, ct, progress, (_, _, _) => { });

    public async Task<BulkRosterDownloadResult> DownloadFileAsync(HttpClient client, string path,
        FloridaBulkFileDefinition file, CancellationToken ct, Action<long, long?> progress,
        Action<string, long, long?> recordProgress)
    {
        if (file != Files[0]) throw new InvalidDataException("Unknown Tennessee capture file.");
        if (File.Exists(path)) throw new IOException("Tennessee capture output already exists.");
        if (client.DefaultRequestHeaders.Authorization is not null || client.DefaultRequestHeaders.Contains("Cookie"))
            throw new InvalidDataException("Tennessee collection requires an anonymous public-lookup client.");
        FileStream? lease = null;
        string? checkpointSession = null;
        var gaps = new CampaignDetailGaps(detailGapDirectory
            ?? Path.Combine(Path.GetDirectoryName(path)!, "unresolved-tennessee"));
        if (checkpointRoot is not null)
        {
            Directory.CreateDirectory(checkpointRoot);
            lease = new FileStream(Path.Combine(checkpointRoot, "collection.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        await using var checkpointLease = lease;
        if (checkpointRoot is not null)
        {
            checkpointSession = Directory.EnumerateDirectories(checkpointRoot)
                .Where(folder => File.Exists(Path.Combine(folder, "session.json"))
                    && !File.Exists(Path.Combine(folder, "complete.json"))
                    && !File.Exists(Path.Combine(folder, "drift.json"))
                    && File.GetCreationTimeUtc(Path.Combine(folder, "session.json")) >= DateTime.UtcNow.AddHours(-24))
                .OrderByDescending(folder => File.GetCreationTimeUtc(Path.Combine(folder, "session.json")))
                .FirstOrDefault();
            if (checkpointSession is null)
            {
                checkpointSession = Path.Combine(checkpointRoot, Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(checkpointSession);
                await File.WriteAllTextAsync(Path.Combine(checkpointSession, "session.json"),
                    JsonSerializer.Serialize(new { parser = ParserVersion, startedAtUtc = DateTime.UtcNow }), ct);
            }
            else recordProgress("Resuming Tennessee checkpoints; every saved page is rechecked against the source", 0, null);
        }
        var evidence = Path.Combine(Path.GetDirectoryName(path)!, "tennessee-captures", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(evidence);
        recordProgress("Opening Tennessee Verify public search configuration", 0, null);
        var configuration = await ReadAsync(client, TennesseeVerifyImportService.SearchEndpoint + "/configuration",
            null, Path.Combine(evidence, "configuration.json"), ct, recordProgress);
        var template = RequestTemplate(configuration);
        long rows = 0;
        long received = configuration.Length;
        var currentIndex = new Dictionary<string, string>(StringComparer.Ordinal);
        var previousIndex = checkpointRoot is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : await ScrapingCollectorKit.LoadListingIndexAsync(checkpointRoot, "tennessee-roster", ct);
        foreach (var (segment, queryType) in TennesseeVerifyImportService.SegmentTypes)
        {
            ct.ThrowIfCancellationRequested();
            if (segment == "firms")
            {
                recordProgress("Validating complete individual queries before collecting firms", rows, null);
                try
                {
                    await TennesseeVerifyImportService.ValidateAsync(evidence, ct);
                }
                catch (InvalidDataException error) when (!ct.IsCancellationRequested
                    && error.Message.StartsWith("Invalid Tennessee credential card:", StringComparison.Ordinal))
                {
                    var license = error.Message["Invalid Tennessee credential card: ".Length..]
                        .TrimEnd('.');
                    await gaps.DeferAsync(license, error.Message, ct);
                    var verificationPath = Path.Combine(evidence, "individuals", "verification.json");
                    var savedVerification = JsonSerializer.Deserialize<TennesseeVerification>(
                        await File.ReadAllBytesAsync(verificationPath, ct),
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                        ?? throw new InvalidDataException("Missing Tennessee individual verification for deferred card.");
                    var deferred = new HashSet<string>(
                        savedVerification.DeferredCredentials ?? [], StringComparer.Ordinal) { license };
                    await File.WriteAllTextAsync(verificationPath,
                        JsonSerializer.Serialize(savedVerification with { DeferredCredentials = deferred.ToArray() }), ct);
                    recordProgress($"Tennessee license #{license}: detail deferred for administrator verification; continuing with firms",
                        rows, null);
                }
            }
            var directory = Path.Combine(evidence, segment);
            Directory.CreateDirectory(directory);
            var checkpointDirectory = checkpointSession is null ? null : Path.Combine(checkpointSession, segment);
            if (checkpointDirectory is not null) Directory.CreateDirectory(checkpointDirectory);
            var started = DateTime.UtcNow;
            var pages = new List<TennesseePage>();
            int? population = null;
            var filters = new Dictionary<string, string>
            {
                ["board"] = "Real Estate", ["licenseType"] = queryType, ["licenseStatus"] = "Active"
            };
            for (var start = 0; ; start += 50)
            {
                ct.ThrowIfCancellationRequested();
                var request = (JsonObject)template.DeepClone();
                request["start"] = start;
                request["formRequest"]!["values"] = JsonSerializer.SerializeToNode(filters);
                var name = start.ToString("D6", CultureInfo.InvariantCulture) + ".json";
                TennesseePage? checkpoint = null;
                byte[]? savedPage = null;
                var checkpointFile = checkpointDirectory is null ? null : Path.Combine(checkpointDirectory, name);
                var checkpointMetadata = checkpointFile + ".metadata";
                if (checkpointFile is not null && File.Exists(checkpointMetadata))
                {
                    if (new FileInfo(checkpointMetadata).Length is <= 0 or > 16384
                        || !File.Exists(checkpointFile) || new FileInfo(checkpointFile).Length is <= 0 or > 4 * 1024 * 1024)
                        throw new InvalidDataException("Tennessee checkpoint is missing or oversized.");
                    checkpoint = JsonSerializer.Deserialize<TennesseePage>(
                        await File.ReadAllBytesAsync(checkpointMetadata, ct))
                        ?? throw new InvalidDataException("Tennessee checkpoint metadata is empty.");
                    savedPage = await File.ReadAllBytesAsync(checkpointFile, ct);
                    if (checkpoint.File != name || checkpoint.Start != start || checkpoint.LicenseType != queryType
                        || checkpoint.Url != TennesseeVerifyImportService.SearchEndpoint
                        || checkpoint.Bytes != savedPage.Length
                        || checkpoint.Sha256 != Convert.ToHexString(SHA256.HashData(savedPage))
                        || checkpoint.RetrievedAtUtc < DateTime.UtcNow.AddHours(-24)
                        || checkpoint.RetrievedAtUtc > DateTime.UtcNow.AddMinutes(5))
                        throw new InvalidDataException("Tennessee checkpoint identity, age or integrity is invalid.");
                }
                var bytes = await ReadAsync(client, TennesseeVerifyImportService.SearchEndpoint, request,
                    Path.Combine(directory, name), ct, recordProgress, pages.Count == 0 ? null : async attempt =>
                    {
                        var previous = pages[^1];
                        var saved = await File.ReadAllBytesAsync(Path.Combine(directory, previous.File), ct);
                        if (saved.Length != previous.Bytes
                            || Convert.ToHexString(SHA256.HashData(saved)) != previous.Sha256)
                            throw new InvalidDataException("Tennessee saved page changed before pagination recovery.");
                        var previousRequest = (JsonObject)request.DeepClone();
                        previousRequest["start"] = previous.Start;
                        recordProgress($"{segment}: rechecking page {pages.Count:N0} before retrying pagination", rows, null);
                        var verified = await ReadAsync(client, TennesseeVerifyImportService.SearchEndpoint, previousRequest,
                            Path.Combine(directory, $"revalidation-{start:D6}-attempt-{attempt:D2}.json"), ct, recordProgress);
                        received += verified.Length;
                        if (received > 512L * 1024 * 1024)
                            throw new InvalidDataException("Tennessee collected evidence exceeds its 512 MiB safety limit.");
                        var oldPage = TennesseeVerifyImportService.ReadResponse(saved, queryType);
                        var newPage = TennesseeVerifyImportService.ReadResponse(verified, queryType);
                        if (newPage.ResultCount != previous.Total
                            || JsonSerializer.Serialize(oldPage.Results) != JsonSerializer.Serialize(newPage.Results))
                            throw new InvalidDataException("Tennessee pagination changed during recovery; collection stopped.");
                    }, pageBytes =>
                    {
                        // A wrong-type row is treated like an incomplete response: retried, never checkpointed.
                        if (FindMismatchedLicenseType(queryType,
                                TennesseeVerifyImportService.ReadResponse(pageBytes, queryType).Results) is { } mismatch)
                            throw new HttpRequestException(
                                $"Tennessee Verify returned {mismatch.Type} credential {mismatch.Id} for a "
                                + $"{queryType} search; the page was not saved.");
                    });
                received += bytes.Length;
                if (received > 512L * 1024 * 1024)
                    throw new InvalidDataException("Tennessee collected evidence exceeds its 512 MiB safety limit.");
                var response = TennesseeVerifyImportService.ReadResponse(bytes, queryType);
                foreach (var row in response.Results)
                    currentIndex[segment + ":" + row.Id] =
                        ScrapingCollectorKit.ListingFingerprint(row);
                if (checkpoint is not null)
                {
                    var old = TennesseeVerifyImportService.ReadResponse(savedPage!, queryType);
                    if (old.ResultCount != checkpoint.Total || old.Results.Length != checkpoint.Rows
                        || response.ResultCount != checkpoint.Total
                        || JsonSerializer.Serialize(old.Results) != JsonSerializer.Serialize(response.Results))
                    {
                        await File.WriteAllTextAsync(Path.Combine(checkpointSession!, "drift.json"),
                            JsonSerializer.Serialize(new { segment, start, observedAtUtc = DateTime.UtcNow }), ct);
                        throw new InvalidDataException("Tennessee pagination changed during checkpoint revalidation; saved evidence retained and the next run will start a new capture.");
                    }
                    recordProgress($"{segment}: saved page {pages.Count + 1:N0} revalidated", rows, null);
                }
                population ??= response.ResultCount;
                var width = Math.Min(50, Math.Max(0, population.Value - start));
                if (response.ResultCount != population || response.Results.Length != width)
                    throw new InvalidDataException("Tennessee query population changed or a result page is incomplete.");
                var page = new TennesseePage(name, start, width, population.Value, queryType,
                    Convert.ToHexString(SHA256.HashData(bytes)), bytes.Length, DateTime.UtcNow,
                    TennesseeVerifyImportService.SearchEndpoint);
                pages.Add(page);
                if (checkpointFile is not null && checkpoint is null)
                {
                    var temporary = checkpointFile + ".tmp";
                    await File.WriteAllBytesAsync(temporary, bytes, ct);
                    await ScrapingCollectorKit.ReplaceAtomicallyAsync(temporary, checkpointFile, ct);
                    await ScrapingCollectorKit.SaveJsonAsync(checkpointMetadata, page, ct);
                }
                rows += width;
                recordProgress($"{segment}: page {pages.Count:N0}/{Math.Max(1, (population.Value + 49) / 50):N0}; {rows:N0} credentials captured",
                    rows, null);
                if (start + 50 >= population.Value) break;
                await Task.Delay(TimeSpan.FromMilliseconds(100), ct);
            }
            var verification = new TennesseeVerification(State, segment, TennesseeVerifyImportService.SourcePage,
                TennesseeVerifyImportService.SearchEndpoint, filters, started, DateTime.UtcNow,
                population!.Value, pages.Count, population.Value, population.Value, pages.ToArray());
            await File.WriteAllTextAsync(Path.Combine(directory, "verification.json"),
                JsonSerializer.Serialize(verification), ct);
        }
        var delta = ScrapingCollectorKit.CompareListingIndexes(previousIndex, currentIndex);
        recordProgress($"Tennessee update complete; {delta.Added:N0} new, {delta.Changed:N0} changed, "
            + $"{delta.Unchanged:N0} unchanged, {delta.Removed:N0} removed", rows, rows);
        recordProgress("Validating and packaging all individual and firm query evidence", rows, rows);
        await TennesseeVerifyImportService.PackageAsync(evidence, path, ct);
        if (checkpointRoot is not null)
            await ScrapingCollectorKit.SaveListingIndexAsync(
                checkpointRoot, "tennessee-roster", currentIndex, ct);
        if (checkpointSession is not null)
            await File.WriteAllTextAsync(Path.Combine(checkpointSession, "complete.json"),
                JsonSerializer.Serialize(new { completedAtUtc = DateTime.UtcNow }), CancellationToken.None);
        var length = new FileInfo(path).Length;
        progress(length, length);
        return new(length, null, null);
    }

    private static JsonObject RequestTemplate(byte[] bytes)
    {
        var configuration = JsonNode.Parse(bytes) as JsonObject
            ?? throw new InvalidDataException("Tennessee search configuration is not a JSON object.");
        if (configuration["form"]?.GetValue<bool>() != true
            || configuration["recordLimit"]?.GetValue<int>() != 50
            || configuration["formShape"]?["groups"] is not JsonArray groups)
            throw new InvalidDataException("Tennessee public search form or pagination changed; administrator action is required.");
        var expected = new HashSet<string>(StringComparer.Ordinal)
            { "lastName", "firstName", "organizationName", "board", "licenseType", "licenseStatus",
                "licenseNumber", "city", "state", "zip", "county" };
        var metadata = new JsonObject();
        foreach (var group in groups)
        {
            var id = group?["id"]?.GetValue<string>();
            if (id is null || group?["fields"] is not JsonArray fields || metadata.ContainsKey(id))
                throw new InvalidDataException("Tennessee search groups changed.");
            var values = new JsonObject { ["hidden"] = false, ["disabled"] = false };
            foreach (var field in fields)
            {
                var fieldId = field?["id"]?.GetValue<string>();
                if (fieldId is null || !expected.Remove(fieldId) || field?["required"]?.GetValue<bool>() != false
                    || field?["hidden"]?.GetValue<bool>() != false || field?["disabled"]?.GetValue<bool>() != false)
                    throw new InvalidDataException("Tennessee search fields changed or require human verification.");
                if (fieldId is "board" or "licenseType" or "licenseStatus")
                {
                    var required = fieldId == "board" ? new[] { "Real Estate" }
                        : fieldId == "licenseStatus" ? new[] { "Active" }
                        : TennesseeVerifyImportService.SegmentTypes.Values.ToArray();
                    if (field?["options"] is not JsonArray options
                        || required.Any(value => !options.Any(option => option?["value"]?.GetValue<string>() == value)))
                        throw new InvalidDataException("Tennessee required public query options changed.");
                }
                values[fieldId] = field!.DeepClone();
            }
            metadata[id] = values;
        }
        if (expected.Count != 0) throw new InvalidDataException("Tennessee public search configuration is incomplete.");
        return new JsonObject
        {
            ["highlight"] = "true", ["type"] = "credential", ["rows"] = 50, ["start"] = 0,
            ["formRequest"] = new JsonObject { ["metadata"] = metadata, ["values"] = new JsonObject() }
        };
    }

    internal static (string Id, string Type)? FindMismatchedLicenseType(
        string queryType, IEnumerable<TennesseeSearchRow> rows)
    {
        foreach (var row in rows)
        {
            // Cards without one readable type stay on the existing invalid-card deferral path.
            var details = row.Details?.Where(detail => detail.Label == "License Details").ToArray();
            if (details is not { Length: 1 } || details[0].Values is not [{ } type, ..]) continue;
            if (!string.Equals(type.Trim(), queryType.Trim(), StringComparison.OrdinalIgnoreCase))
                return (row.Id, type);
        }
        return null;
    }

    private static async Task<byte[]> ReadAsync(HttpClient client, string url, JsonObject? body,
        string evidencePath, CancellationToken ct, Action<string, long, long?> report,
        Func<int, Task>? beforeRetry = null, Action<byte[]>? validate = null)
    {
        var recovery = new CollectionRequestRecovery(message => report($"Tennessee: {message}", 0, null));
        for (var attempt = 1; ; attempt++)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            TimeSpan? retryAfter = null;
            try
            {
                using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, url);
                request.Headers.Accept.ParseAdd("application/json");
                if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if (response.RequestMessage?.RequestUri?.AbsoluteUri != url)
                    throw new InvalidDataException("Tennessee lookup redirected away from its official public endpoint.");
                const int limit = 4 * 1024 * 1024;
                if (response.Content.Headers.ContentLength > limit)
                    throw new InvalidDataException("Tennessee lookup response exceeds its size limit.");
                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
                using var content = new MemoryStream();
                var buffer = new byte[81920];
                int read;
                while ((read = await stream.ReadAsync(buffer, timeout.Token)) > 0)
                {
                    if (content.Length + read > limit)
                        throw new InvalidDataException("Tennessee lookup response exceeds its size limit.");
                    await content.WriteAsync(buffer.AsMemory(0, read), timeout.Token);
                }
                var bytes = content.ToArray();
                var savedPath = attempt == 1 && response.IsSuccessStatusCode
                    ? evidencePath : evidencePath + $".attempt-{attempt}";
                await File.WriteAllBytesAsync(savedPath, bytes, ct);
                if (!response.IsSuccessStatusCode && response.Headers.RetryAfter is { } retry)
                {
                    retryAfter = retry.Delta ?? retry.Date - DateTimeOffset.UtcNow;
                    if (retryAfter > TimeSpan.FromHours(1))
                        throw new BulkRosterSourceException("Tennessee source requests a longer wait; collection stopped without immediate retry.",
                            response.StatusCode, DateTimeOffset.UtcNow.Add(retryAfter.Value));
                }
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentType?.MediaType != "application/json")
                    throw new InvalidDataException("Tennessee returned a non-JSON response or access challenge; administrator action is required.");
                if (response.Content.Headers.ContentLength is { } length && bytes.Length != length)
                    throw new HttpRequestException("Incomplete Tennessee lookup response.");
                validate?.Invoke(bytes);
                if (savedPath != evidencePath) await File.WriteAllBytesAsync(evidencePath, bytes, ct);
                return bytes;
            }
            catch (Exception ex) when (CollectionRequestRecovery.IsRecoverable(ex, ct))
            {
                if (!await recovery.WaitToRetryAsync(ex, ct, retryAfter)) throw;
                if (beforeRetry is not null) await beforeRetry(attempt + 1);
            }
        }
    }
}

public sealed class TennesseeBulkCollectionOptions : FloridaBulkCollectionOptions;

public sealed class TennesseeBulkCollectionService(IServiceScopeFactory scopes, IHttpClientFactory clients,
    IHostApplicationLifetime lifetime, IWebHostEnvironment environment, IOptions<TennesseeBulkCollectionOptions> options,
    ILogger<TennesseeBulkCollectionService> logger, BulkCollectionScheduleStore? schedules = null)
    : BulkCollectionService(scopes, clients, lifetime, environment, options.Value, logger,
        new TennesseeVerifyBulkRosterProvider(Path.Combine(environment.ContentRootPath,
            string.IsNullOrWhiteSpace(options.Value.ArchiveDirectory)
                ? Path.Combine("App_Data", "tennessee-verify-bulk") : options.Value.ArchiveDirectory, "checkpoints"),
            CampaignDetailGaps.DirectoryFor(environment.ContentRootPath, "Tennessee")), schedules);
