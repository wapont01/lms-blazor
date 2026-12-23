using Lms.Application.Services;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Lms.Web.Services;

public sealed class ArkansasArecBulkRosterProvider(string checkpointDirectory, ILogger? logger = null,
    string? detailGapDirectory = null)
    : IBulkRosterProvider, IBulkRosterFileDownloader, IBulkRosterCheckpointProvider
{
    public BulkRosterResumePolicy ResumePolicy => new(
        TimeSpan.FromHours(72), false,
        "Verified detail checkpoints can be reused while listing coverage and unresolved records are reacquired.");
    private const string ApiRoot = "https://labor.arkansas.gov/wp-json/metl/v1/";
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    public TimeSpan DownloadTimeout => TimeSpan.FromHours(24);
    public string State => ArkansasArecBulkImportService.State;
    public string ArchiveFolder => "arkansas-arec-bulk";
    public string ParserVersion => ArkansasArecBulkImportService.ParserVersion;
    public string Layout => "AREC all-status roster and every professional license detail; exact duplicates deduplicated; undocumented prefixes unclassified";
    public IReadOnlyList<FloridaBulkFileDefinition> Files => ArkansasArecBulkImportService.Definitions;
    public string? RowCountUrl => null;
    public Task<long?> GetPublishedRowsAsync(IHttpClientFactory clients, CancellationToken ct) =>
        Task.FromResult<long?>(null);

    public Task<long> CheckFileAsync(string path, FloridaBulkFileDefinition file, CancellationToken ct,
        Action<long>? progress = null)
    {
        ct.ThrowIfCancellationRequested();
        var rows = ArkansasArecBulkImportService.CheckFile(path);
        progress?.Invoke(rows);
        return Task.FromResult(rows);
    }

    public Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateAsync(string root, CancellationToken ct,
        Action<string, long, long>? progress) =>
        ArkansasArecBulkImportService.ValidateArchiveAsync(root, ct, progress);

    public Task<Guid> ImportAsync(IServiceProvider services, string root, CancellationToken ct,
        Action<string, long, long>? progress, Action<long>? staged) =>
        services.GetRequiredService<ArkansasArecBulkImportService>()
            .ImportArchiveAsync(root, ct, progress, staged);

    public Task<BulkRosterDownloadResult> DownloadFileAsync(HttpClient client, string path,
        FloridaBulkFileDefinition file, CancellationToken ct, Action<long, long?> progress) =>
        DownloadFileAsync(client, path, file, ct, progress, (_, _, _) => { });

    public async Task<BulkRosterDownloadResult> DownloadFileAsync(HttpClient client, string path,
        FloridaBulkFileDefinition file, CancellationToken ct, Action<long, long?> progress,
        Action<string, long, long?> recordProgress)
    {
        if (file != Files[0]) throw new InvalidDataException("Unknown Arkansas roster file.");
        if (client.DefaultRequestHeaders.Authorization is not null || client.DefaultRequestHeaders.Contains("Cookie"))
            throw new InvalidDataException("Arkansas collection requires an anonymous client.");
        Directory.CreateDirectory(checkpointDirectory);
        await ScrapingCollectorKit.BeginCombinedCampaignAsync(
            checkpointDirectory, State, ct);
        var gaps = new CampaignDetailGaps(detailGapDirectory ?? Path.Combine(checkpointDirectory, "unresolved"));
        var listingEvidence = path + ".listing-evidence";
        Directory.CreateDirectory(listingEvidence);
        var acquired = DateTimeOffset.UtcNow;
        var rows = await ReadListingAsync("Reading all-status listing");
        var unique = rows.DistinctBy(row => row.LicenseNumber, StringComparer.OrdinalIgnoreCase).ToList();
        if (unique.Count != rows.GroupBy(row => row.LicenseNumber, StringComparer.OrdinalIgnoreCase)
            .Count(group => group.All(row => row == group.First())))
            throw new InvalidDataException("Arkansas listing contains conflicting duplicate licenses.");
        var details = new Dictionary<string, ArkansasArecDetail>(StringComparer.OrdinalIgnoreCase);
        var indexHeartbeat = new ProgressHeartbeat();
        var indexed = 0;
        foreach (var row in unique)
        {
            ct.ThrowIfCancellationRequested();
            if (indexHeartbeat.Due())
                recordProgress($"Arkansas indexing saved detail checkpoints: {indexed:N0}/{unique.Count:N0} scanned, "
                    + $"{details.Count:N0} reused; live lookups start after indexing", details.Count, unique.Count);
            indexed++;
            var checkpointPath = CheckpointPath(row);
            if (new FileInfo(checkpointPath).Exists && new FileInfo(checkpointPath).Length > 64 * 1024)
                throw new InvalidDataException("Arkansas detail checkpoint exceeds its safety limit.");
            var saved = await LoadCheckpointAsync<ArkansasArecDetail>(
                checkpointPath, ct);
            if (saved is not null && saved.Detail.RetrievedAtUtc == default && File.Exists(checkpointPath))
            {
                try
                {
                    var legacy = JsonSerializer.Deserialize<ArkansasArecRecord>(
                        await File.ReadAllBytesAsync(checkpointPath, ct), JsonOptions);
                    if (legacy?.Detail is not null)
                        saved = new(legacy.Detail, legacy.Detail.RetrievedAtUtc, null);
                }
                catch (JsonException) { }
            }
            if (saved is null || gaps.IsPending(row.LicenseNumber!))
                continue;
            var listingFingerprint = ScrapingCollectorKit.ListingFingerprint(row, JsonOptions);
            var combinedFingerprint = ScrapingCollectorKit.CombinedFingerprint(
                listingFingerprint, saved.Detail, JsonOptions);
            try { ArkansasArecBulkImportService.ValidateDetail(row with { Detail = saved.Detail }); }
            catch (InvalidDataException) { continue; }
            if (saved.CombinedFingerprint is not null
                && !string.Equals(saved.CombinedFingerprint, combinedFingerprint,
                    StringComparison.OrdinalIgnoreCase))
                continue;
            if (saved.CombinedFingerprint is null || saved.CapturedAtUtc is null)
                await ScrapingCollectorKit.SaveDetailCheckpointAsync(checkpointPath, saved.Detail,
                    listingFingerprint, ct, JsonOptions);
            details.Add(row.LicenseNumber!, saved.Detail);
        }
        recordProgress("Verified saved license details", details.Count, unique.Count);
        async Task RetrievePendingAsync()
        {
        var pending = unique.Where(row => !details.ContainsKey(row.LicenseNumber!)).ToList();
        for (var index = 0; index < pending.Count; index += 2)
        {
            ct.ThrowIfCancellationRequested();
            var batch = await Task.WhenAll(pending.Skip(index).Take(2).Select(async row =>
            {
                var url = ApiRoot + "find?postID=46246&key=license_num&value=" + Uri.EscapeDataString(row.LicenseNumber!);
                var completed = await gaps.TryDetailAsync(row.LicenseNumber!, async () =>
                {
                    var text = await ReadAsync(url, detailRequest: true);
                    if (text.AsSpan().TrimStart().StartsWith("<"))
                        CampaignDetailGaps.RejectAccessChallenge(text);
                    try
                    {
                        using var document = JsonDocument.Parse(text);
                        if (document.RootElement.ValueKind != JsonValueKind.Object)
                            throw new RejectedCampaignDetail("Arkansas detail did not return a JSON object.");
                        foreach (var field in new[] { "license_num", "fullname", "phone", "state", "s_course", "required_topic", "accrued_ce" })
                            if (!document.RootElement.TryGetProperty(field, out _))
                                throw new RejectedCampaignDetail($"Arkansas detail is missing {field}.");
                        // The endpoint also returns private fields; only projected professional fields are saved.
                        var detail = document.RootElement.Deserialize<ArkansasArecDetail>(JsonOptions)
                            ?? throw new RejectedCampaignDetail("Empty Arkansas detail.");
                        var candidate = detail with
                        {
                            RetrievedAtUtc = DateTimeOffset.UtcNow,
                            ResponseSha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))
                        };
                        ArkansasArecBulkImportService.ValidateDetail(row with { Detail = candidate });
                        return candidate;
                    }
                    catch (JsonException) { throw new RejectedCampaignDetail("Malformed Arkansas detail JSON."); }
                    catch (InvalidDataException error) { throw new RejectedCampaignDetail(error.Message); }
                }, message => recordProgress(message, details.Count, unique.Count), ct, row.Name);
                if (completed is null) return null;
                var destination = CheckpointPath(row);
                await ScrapingCollectorKit.SaveDetailCheckpointAsync(destination, completed,
                    ScrapingCollectorKit.ListingFingerprint(row, JsonOptions), ct, JsonOptions);
                gaps.Resolve(row.LicenseNumber!);
                return completed;
            }));
            foreach (var detail in pending.Skip(index).Take(2).Zip(batch)
                         .Where(pair => pair.Second is not null))
                details.Add(detail.First.LicenseNumber!, detail.Second!);
            recordProgress("Retrieving and saving license details", details.Count, unique.Count);
            await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
        }
        }
        await RetrievePendingAsync();
        if (details.Count != unique.Count)
        {
            recordProgress($"Arkansas end-of-run retry for {unique.Count - details.Count:N0} deferred details",
                details.Count, unique.Count);
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
            await RetrievePendingAsync();
        }
        var rechecked = await ReadListingAsync("Rechecking all-status listing");
        if (!rows.SequenceEqual(rechecked))
            throw new InvalidDataException("Arkansas listing changed during collection. Saved details remain available; restart to reconcile changes.");
        if (details.Count != unique.Count) throw CampaignDetailGaps.Incomplete(unique.Count - details.Count);
        recordProgress("Arkansas update complete; every current listing has a detail from this campaign",
            unique.Count, unique.Count);
        var capture = new ArkansasArecCapture(ArkansasArecBulkImportService.SourcePage, rows.Count, rows.Count,
            rows.Select(row => row with { Detail = details[row.LicenseNumber!] }).ToList());
        await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            await JsonSerializer.SerializeAsync(output, capture, cancellationToken: ct);
        ArkansasArecBulkImportService.CheckFile(path);
        var bytes = new FileInfo(path).Length;
        ScrapingCollectorKit.CompleteCombinedCampaign(checkpointDirectory, State);
        recordProgress("All license details captured and validated", details.Count, unique.Count);
        progress(bytes, bytes);
        return new(bytes, null, null);

        string CheckpointPath(ArkansasArecRecord row) => Path.Combine(checkpointDirectory,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(row.LicenseNumber!))) + ".json");

        async Task<LoadedArkansasCheckpoint<T>?> LoadCheckpointAsync<T>(string path,
            CancellationToken token) where T : class
        {
            if (!File.Exists(path)) return null;
            try
            {
                using var document = JsonDocument.Parse(await File.ReadAllBytesAsync(path, token));
                var root = document.RootElement;
                if (root.TryGetProperty("CombinedFingerprint", out var combined)
                    && root.TryGetProperty("Detail", out var detailElement))
                {
                    var detail = detailElement.Deserialize<T>(JsonOptions);
                    DateTimeOffset? capturedAtUtc = root.TryGetProperty("CapturedAtUtc", out var captured)
                        && captured.TryGetDateTimeOffset(out var parsed) ? parsed : null;
                    return detail is null
                        ? null : new(detail, capturedAtUtc, combined.GetString());
                }
                var legacy = await ScrapingCollectorKit.LoadDetailCheckpointAsync<T>(
                    path, token, JsonOptions);
                return legacy is null ? null
                    : new(legacy.Detail, legacy.CapturedAtUtc, legacy.CombinedFingerprint);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                return null;
            }
        }

        async Task<List<ArkansasArecRecord>> ReadListingAsync(string phase)
        {
            var result = new List<ArkansasArecRecord>();
            long? total = null;
            for (var start = 0; total is null || start < total; start += 1000)
            {
                var url = ApiRoot + "all?postID=46246&start=" + start.ToString(CultureInfo.InvariantCulture)
                    + "&length=1000&order%5B0%5D%5Bcolumn%5D=2&order%5B0%5D%5Bdir%5D=asc&columns%5B2%5D%5Bdata%5D=license_num";
                var columns = new[] { "license_num", "fullname", "license_num", "address1", "city", "zip",
                    "company", "status", "expiration_date", "accrued_ce", "is_ce_filed" };
                for (var column = 0; column < columns.Length; column++)
                {
                    if (column == 2) continue;
                    url += "&columns%5B" + column.ToString(CultureInfo.InvariantCulture) + "%5D%5Bdata%5D=" + columns[column];
                }
                var text = await ReadAsync(url);
                var evidencePath = Path.Combine(listingEvidence, (phase.StartsWith("Rechecking", StringComparison.Ordinal)
                    ? "recheck-" : "initial-") + start.ToString(CultureInfo.InvariantCulture) + ".json");
                await File.WriteAllTextAsync(evidencePath, text, new UTF8Encoding(false), ct);
                using var document = JsonDocument.Parse(text);
                var root = document.RootElement;
                var count = root.GetProperty("recordsTotal").GetInt64();
                if (count is <= 0 or > 100_000 || root.GetProperty("recordsFiltered").GetInt64() != count
                    || total is not null && count != total)
                    throw new InvalidDataException("Arkansas statewide listing is filtered or its total changed.");
                total = count;
                var page = root.GetProperty("data").Deserialize<List<ArkansasArecRecord>>(JsonOptions)
                    ?? throw new InvalidDataException("Empty Arkansas listing page.");
                if (page.Count != Math.Min(1000, count - start)
                    || page.Any(row => string.IsNullOrWhiteSpace(row.LicenseNumber)
                        || string.IsNullOrWhiteSpace(row.Name) || string.IsNullOrWhiteSpace(row.Status) || row.Detail is not null))
                    throw new InvalidDataException("Incomplete Arkansas listing page.");
                result.AddRange(page);
                recordProgress(phase, result.Count, total);
            }
            if (!result.Select(row => row.LicenseNumber).SequenceEqual(
                result.Select(row => row.LicenseNumber).Order(StringComparer.Ordinal)))
                throw new InvalidDataException("Arkansas listing is not ordered by license number.");
            return result;
        }

        async Task<string> ReadAsync(string url, bool detailRequest = false)
        {
            var recovery = new CollectionRequestRecovery(message =>
            {
                logger?.LogWarning("Arkansas request {Url}: {Recovery}", url, message);
                recordProgress(message, 0, null);
            });
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var text = await ReadOnceAsync(url);
                    if (!string.IsNullOrWhiteSpace(text)) return text;
                    if (detailRequest) throw new RejectedCampaignDetail("Arkansas detail response was empty.");
                    throw new HttpRequestException($"Arkansas source returned an empty response: {url}");
                }
                catch (Exception exception) when (CollectionRequestRecovery.IsRecoverable(exception, ct))
                {
                    if (exception is OperationCanceledException)
                    {
                        var timeout = new HttpRequestException(
                            $"Arkansas request timed out after 60 seconds: {url}. Saved details are retained; transient recovery will be scheduled.",
                            exception);
                        if (!await recovery.WaitToRetryAsync(timeout, ct)) throw timeout;
                        continue;
                    }
                    if (!await recovery.WaitToRetryAsync(exception, ct)) throw;
                }
            }

        }

        async Task<string> ReadOnceAsync(string url)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            using var request = new HttpRequestMessage(HttpMethod.Get, url + "&_=" + Guid.NewGuid().ToString("N"));
            request.Headers.Accept.ParseAdd("application/json");
            request.Headers.UserAgent.ParseAdd("LmsRosterCollector/1.0");
            request.Headers.Add("X-Requested-With", "XMLHttpRequest");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.RequestMessage?.RequestUri != request.RequestUri)
                throw new InvalidDataException("Arkansas source redirected away from the allowlisted endpoint.");
            if (response.Content.Headers.ContentLength > 8 * 1024 * 1024)
                throw new InvalidDataException("Arkansas response exceeds its safety limit.");
            if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable
                && response.Headers.RetryAfter is { } retry)
            {
                var retryAt = retry.Date ?? DateTimeOffset.UtcNow.Add(retry.Delta ?? TimeSpan.FromMinutes(1));
                throw new BulkRosterSourceException("Arkansas source requested a collection pause.", response.StatusCode, retryAt);
            }
            CollectionRequestRecovery.EnsureSuccess(response, "Arkansas");
            await using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            int read;
            while ((read = await input.ReadAsync(chunk, timeout.Token)) > 0)
            {
                if (buffer.Length + read > 8 * 1024 * 1024)
                    throw new InvalidDataException("Arkansas response exceeds its safety limit.");
                buffer.Write(chunk, 0, read);
            }
            return new UTF8Encoding(false, true).GetString(buffer.ToArray());
        }
    }

    private sealed record LoadedArkansasCheckpoint<T>(
        T Detail, DateTimeOffset? CapturedAtUtc, string? CombinedFingerprint) where T : class;
}
