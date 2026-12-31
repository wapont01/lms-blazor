using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Lms.Web.Services;

/// <summary>
/// State-neutral building blocks shared by browser-driven Auto Collect scrapers:
/// "X - Y of Z" result parsing, atomic per-record checkpoints, defer-not-stop detail
/// retries, bounded page recovery with cooldown, verification-challenge detection and
/// resumable per-category scan progress for targeted reconciliation.
/// </summary>
public static class ScrapingCollectorKit
{
    /// <summary>Delay between detail reads so scrapers stay polite to source sites.</summary>
    public static readonly TimeSpan DetailPacing = TimeSpan.FromMilliseconds(800);

    private const string Number = @"(?:[0-9]{1,3}(?:,[0-9]{3})+|[0-9]+)";

    public static (int Total, int PageSize)? ParseFirstResultPage(string text)
    {
        var match = Regex.Match(text, $@"(?<![0-9,])1\s*[-\u2013\u2014]\s*({Number})\s+of\s+({Number})(?![0-9,])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!match.Success
            || !int.TryParse(match.Groups[1].Value, NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var pageSize)
            || !int.TryParse(match.Groups[2].Value, NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var total)
            || pageSize <= 0 || pageSize > total)
            return null;
        return (total, pageSize);
    }

    public static (int Start, int End, int Total)? ParseResultRange(string text)
    {
        var match = Regex.Match(text, $@"(?<![0-9,])({Number})\s*[-\u2013\u2014]\s*({Number})\s+of\s+({Number})(?![0-9,])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!match.Success
            || !int.TryParse(match.Groups[1].Value, NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var start)
            || !int.TryParse(match.Groups[2].Value, NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var end)
            || !int.TryParse(match.Groups[3].Value, NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var total)
            || start <= 0 || end < start || end > total)
            return null;
        return (start, end, total);
    }

    /// <summary>True when the page body shows a human verification challenge (any UI language seen so far).</summary>
    public static bool IsVerificationChallenge(string bodyText) =>
        bodyText.Contains("Performing security verification", StringComparison.OrdinalIgnoreCase)
        || bodyText.Contains("Verificaci\u00f3n de seguridad", StringComparison.OrdinalIgnoreCase)
        || bodyText.Contains("verify you are human", StringComparison.OrdinalIgnoreCase);

    /// <summary>True for normal access-control pages returned as a successful HTTP response.</summary>
    public static bool IsAccessBlock(string bodyText) =>
        IsVerificationChallenge(bodyText)
        || bodyText.Contains("Pardon Our Interruption", StringComparison.OrdinalIgnoreCase)
        || bodyText.Contains("Imperva", StringComparison.OrdinalIgnoreCase)
        || bodyText.Contains("automated access", StringComparison.OrdinalIgnoreCase)
        || bodyText.Contains("Access Denied", StringComparison.OrdinalIgnoreCase)
        || bodyText.Contains("Request unsuccessful", StringComparison.OrdinalIgnoreCase)
        || bodyText.Contains("The request is blocked", StringComparison.OrdinalIgnoreCase);

    /// <summary>True when Chromium reached a network/error page instead of the source site.</summary>
    public static bool IsBrowserErrorPage(string url, string bodyText) =>
        url.StartsWith("chrome-error://", StringComparison.OrdinalIgnoreCase)
        || url.StartsWith("edge://errorpages", StringComparison.OrdinalIgnoreCase)
        || string.IsNullOrWhiteSpace(bodyText)
        || bodyText.Contains("ERR_CONNECTION", StringComparison.OrdinalIgnoreCase)
        || bodyText.Contains("This site can't be reached", StringComparison.OrdinalIgnoreCase)
        || bodyText.Contains("This site can’t be reached", StringComparison.OrdinalIgnoreCase)
        || bodyText.Contains("Webpage not available", StringComparison.OrdinalIgnoreCase);

    /// <summary>Bounded cooldown used for recoverable browser/source access failures.</summary>
    public static TimeSpan AccessRecoveryDelay(int attempt) =>
        TimeSpan.FromSeconds(Math.Min(90, 30 * Math.Max(1, attempt)));

    /// <summary>
    /// True when a source serves its "unavailable / undergoing maintenance" page. Some sources serve this
    /// to a single blocked client or stale browser session while the site works elsewhere.
    /// </summary>
    public static bool IsSiteUnavailablePage(string bodyText) =>
        bodyText.Contains("undergoing maintenance", StringComparison.OrdinalIgnoreCase)
        && bodyText.Contains("not available", StringComparison.OrdinalIgnoreCase);

    /// <summary>True when the browser gave up on a redirect loop, usually a stale session or a blocked IP.</summary>
    public static bool IsRedirectLoop(string message) =>
        message.Contains("ERR_TOO_MANY_REDIRECTS", StringComparison.OrdinalIgnoreCase);

    /// <summary>True for browser network errors where the source closed or refused the connection.</summary>
    public static bool IsConnectionRefusal(string message) =>
        message.Contains("ERR_CONNECTION_CLOSED", StringComparison.OrdinalIgnoreCase)
        || message.Contains("ERR_CONNECTION_RESET", StringComparison.OrdinalIgnoreCase)
        || message.Contains("ERR_CONNECTION_REFUSED", StringComparison.OrdinalIgnoreCase)
        || message.Contains("Failed to fetch", StringComparison.OrdinalIgnoreCase);

    /// <summary>Errors a scraper should retry or defer rather than letting them stop a campaign collection.</summary>
    public static bool IsTransientScrapeError(Exception error) =>
        error is InvalidDataException or TimeoutException or Microsoft.Playwright.PlaywrightException;

    public static string CheckpointPath(string recordRoot, string category, string key) =>
        Path.Combine(recordRoot, category.Replace(' ', '-'), Sanitize(key) + ".json");

    public static string ScanProgressPath(string recordRoot, string category) =>
        Path.Combine(recordRoot, Sanitize(category) + ".scan-progress.json");

    public static string ListingFingerprint<T>(T listing, JsonSerializerOptions? options = null) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(listing, options)));

    public static ListingDeltaDisposition ClassifyListingCheckpoint(
        bool identityExisted, bool hasUsableDetail, string? savedListingFingerprint,
        string currentListingFingerprint, DateTimeOffset? capturedAtUtc = null,
        TimeSpan? maximumReuseAge = null)
    {
        if (hasUsableDetail && savedListingFingerprint is not null
            && capturedAtUtc is not null
            && (maximumReuseAge is null
                || capturedAtUtc >= DateTimeOffset.UtcNow - maximumReuseAge.Value)
            && string.Equals(savedListingFingerprint, currentListingFingerprint,
                StringComparison.OrdinalIgnoreCase))
            return ListingDeltaDisposition.Unchanged;
        return identityExisted ? ListingDeltaDisposition.Changed : ListingDeltaDisposition.New;
    }

    public static string[] ObsoleteDetailCheckpoints(
        string recordRoot, string category, IEnumerable<string> currentKeys)
    {
        var directory = Path.Combine(recordRoot, category.Replace(' ', '-'));
        if (!Directory.Exists(directory)) return [];
        var currentPaths = currentKeys
            .Select(key => Path.GetFullPath(CheckpointPath(recordRoot, category, key)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Directory.EnumerateFiles(directory, "*.json")
            .Where(path => !currentPaths.Contains(Path.GetFullPath(path)))
            .ToArray();
    }

    public static string ListingIndexPath(string recordRoot, string category) =>
        Path.Combine(recordRoot, Sanitize(category) + ".listing-index");

    public static async Task<Dictionary<string, string>> LoadListingIndexAsync(
        string recordRoot, string category, CancellationToken ct)
    {
        var index = await LoadJsonAsync<ListingIndex>(
            ListingIndexPath(recordRoot, category), ct);
        return index?.Fingerprints is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(index.Fingerprints, StringComparer.Ordinal);
    }

    public static Task SaveListingIndexAsync(string recordRoot, string category,
        IReadOnlyDictionary<string, string> fingerprints, CancellationToken ct) =>
        SaveJsonAsync(ListingIndexPath(recordRoot, category),
            new ListingIndex(DateTimeOffset.UtcNow, new Dictionary<string, string>(
                fingerprints, StringComparer.Ordinal)), ct);

    public static ListingDeltaSummary CompareListingIndexes(
        IReadOnlyDictionary<string, string> previous,
        IReadOnlyDictionary<string, string> current)
    {
        var added = 0;
        var changed = 0;
        var unchanged = 0;
        foreach (var (identity, fingerprint) in current)
        {
            if (!previous.TryGetValue(identity, out var saved)) added++;
            else if (string.Equals(saved, fingerprint, StringComparison.OrdinalIgnoreCase)) unchanged++;
            else changed++;
        }
        return new(added, changed, unchanged, previous.Keys.Count(key => !current.ContainsKey(key)));
    }

    public static string ListingPagePath(string recordRoot, string category, int pageOffset) =>
        Path.Combine(recordRoot, Sanitize(category) + ".listing-pages", $"{pageOffset:D8}.json");

    public static Task SaveListingPageAsync<T>(
        string recordRoot, string category, int pageOffset, int total, T[] rows,
        CancellationToken ct, JsonSerializerOptions? options = null) =>
        SaveJsonAsync(ListingPagePath(recordRoot, category, pageOffset),
            new ListingPageCheckpoint<T>(total, DateTimeOffset.UtcNow, rows), ct, options);

    public static Task<ListingPageCheckpoint<T>?> LoadListingPageAsync<T>(
        string recordRoot, string category, int pageOffset, int expectedTotal,
        TimeSpan freshness, CancellationToken ct, JsonSerializerOptions? options = null) =>
        LoadListingPageAsync<T>(recordRoot, category, pageOffset, expectedTotal, freshness, ct, options, null);

    internal static async Task<ListingPageCheckpoint<T>?> LoadListingPageAsync<T>(
        string recordRoot, string category, int pageOffset, int expectedTotal,
        TimeSpan freshness, CancellationToken ct, JsonSerializerOptions? options,
        CollectorCheckpointIndex? checkpointIndex)
    {
        ListingPageCheckpoint<T>? saved;
        try
        {
            var path = ListingPagePath(recordRoot, category, pageOffset);
            saved = JsonSerializer.Deserialize<ListingPageCheckpoint<T>>(
                checkpointIndex is null ? await File.ReadAllBytesAsync(path, ct)
                    : await checkpointIndex.ReadAsync(path, ct),
                options ?? CheckpointJsonOptions);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
        return saved is not null && saved.Total == expectedTotal
            && saved.CapturedAtUtc >= DateTimeOffset.UtcNow - freshness
            && saved.Rows is { Length: > 0 }
                ? saved
                : null;
    }

    internal static async Task<long> CountDetailCheckpointFilesAsync(
        string recordRoot, string category, CancellationToken ct, Action<long> report)
    {
        var directory = Path.GetDirectoryName(CheckpointPath(recordRoot, category, "probe"));
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            return 0;
        return await Task.Run(
            () =>
            {
                var heartbeat = new ProgressHeartbeat();
                long count = 0;
                foreach (var _ in Directory.EnumerateFiles(directory, "*.json"))
                {
                    ct.ThrowIfCancellationRequested();
                    count++;
                    if (heartbeat.Due())
                        report(count);
                }
                return count;
            }, ct);
    }

    /// <summary>
    /// Saves a detail together with the canonical listing fingerprint that determined whether it was current.
    /// </summary>
    public static Task SaveDetailCheckpointAsync<T>(
        string path, T detail, string listingFingerprint, CancellationToken ct,
        JsonSerializerOptions? options = null) where T : class
    {
        var detailFingerprint = ListingFingerprint(detail, options);
        var combinedFingerprint = CombinedFingerprint(listingFingerprint, detailFingerprint);
        return SaveJsonAsync(path, new DetailCheckpoint<T>(
                detail, combinedFingerprint, DateTimeOffset.UtcNow),
            ct, options);
    }

    /// <summary>
    /// Reads the current enveloped checkpoint or a legacy detail-only checkpoint whose listing fingerprint
    /// is intentionally unknown and therefore must be refreshed once.
    /// </summary>
    public static async Task<LoadedDetailCheckpoint<T>?> LoadDetailCheckpointAsync<T>(
        string path, CancellationToken ct, JsonSerializerOptions? options = null) where T : class
    {
        if (!File.Exists(path)) return null;
        try
        {
            var bytes = await File.ReadAllBytesAsync(path, ct);
            using var document = JsonDocument.Parse(bytes);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("Detail", out var detailElement)
                && (root.TryGetProperty("CombinedFingerprint", out var combinedElement)
                    || root.TryGetProperty("ListingFingerprint", out _)))
            {
                var detail = detailElement.Deserialize<T>(options ?? new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true
                });
                DateTimeOffset? capturedAtUtc = root.TryGetProperty("CapturedAtUtc", out var captured)
                    && captured.ValueKind == JsonValueKind.String
                    && captured.TryGetDateTimeOffset(out var parsed)
                        ? parsed
                        : null;
                var combinedFingerprint = combinedElement.ValueKind == JsonValueKind.String
                    ? combinedElement.GetString()
                    : root.TryGetProperty("ListingFingerprint", out var listingElement)
                        && listingElement.ValueKind == JsonValueKind.String
                        && detail is not null
                        && !string.IsNullOrWhiteSpace(listingElement.GetString())
                            ? CombinedFingerprint(
                                listingElement.GetString()!, ListingFingerprint(detail, options))
                            : null;
                return detail is null || string.IsNullOrWhiteSpace(combinedFingerprint)
                    ? null
                    : new(detail, capturedAtUtc, combinedFingerprint);
            }

            var legacy = JsonSerializer.Deserialize<T>(bytes, options ?? new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });
            return legacy is null ? null : new(legacy, null, null);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Writes JSON atomically so an interrupted save never leaves a corrupt file.</summary>
    public static async Task SaveJsonAsync<T>(string path, T value, CancellationToken ct,
        JsonSerializerOptions? options = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(value, options), ct);
        try
        {
            await ReplaceAtomicallyAsync(temporary, path, ct);
        }
        catch
        {
            try { File.Delete(temporary); } catch (IOException) { }
            throw;
        }
    }

    private static readonly JsonSerializerOptions CheckpointJsonOptions = new() { PropertyNameCaseInsensitive = true };

    /// <summary>
    /// Shared admin breakdown file read by the collector details page for every collector that writes it.
    /// </summary>
    public static string TypeTotalsPath(string archiveRoot) =>
        Path.Combine(archiveRoot, "checkpoints", "type-totals.json");

    public static Task SaveTypeTotalsAsync<T>(string archiveRoot, IEnumerable<T> listed, Func<T, string> type,
        IEnumerable<T>? collected, CancellationToken ct)
    {
        static Dictionary<string, int> Count(IEnumerable<T> rows, Func<T, string> type) => rows
            .GroupBy(type, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
        return SaveJsonAsync(TypeTotalsPath(archiveRoot), new CollectorTypeTotals(DateTime.UtcNow,
            Count(listed, type), collected is null ? null : Count(collected, type)), ct);
    }

    /// <summary>Reads JSON saved by <see cref="SaveJsonAsync{T}"/>; null when missing or unreadable.</summary>
    public static Task<T?> LoadJsonAsync<T>(string path, CancellationToken ct) where T : class =>
        LoadJsonAsync<T>(path, ct, null);

    internal static async Task<T?> LoadJsonAsync<T>(string path, CancellationToken ct,
        CollectorCheckpointIndex? checkpointIndex) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(
                checkpointIndex is null ? await File.ReadAllBytesAsync(path, ct)
                    : await checkpointIndex.ReadAsync(path, ct),
                CheckpointJsonOptions);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public static async Task<DateTimeOffset> BeginCombinedCampaignAsync(
        string root, string state, CancellationToken ct)
    {
        var path = Path.Combine(root, "combined-campaign-" + Sanitize(state) + ".json");
        var saved = await LoadJsonAsync<CombinedCampaign>(path, ct);
        if (saved is not null && saved.StartedAtUtc != default)
            return saved.StartedAtUtc;
        var startedAtUtc = DateTimeOffset.UtcNow;
        await SaveJsonAsync(path, new CombinedCampaign(startedAtUtc), ct);
        return startedAtUtc;
    }

    public static DetailIndexProgress TrackDetailIndex(string label, int total) => new(label, total);

    public static void CompleteCombinedCampaign(string root, string state) =>
        File.Delete(Path.Combine(root, "combined-campaign-" + Sanitize(state) + ".json"));

    public static bool WasRefreshedThisCampaign(
        DateTimeOffset? capturedAtUtc, DateTimeOffset campaignStartedAtUtc) =>
        capturedAtUtc >= campaignStartedAtUtc;

    public static string CombinedFingerprint(string listingFingerprint, object detail,
        JsonSerializerOptions? options = null) =>
        CombinedFingerprint(listingFingerprint, ListingFingerprint(detail, options));

    private static string CombinedFingerprint(string listingFingerprint, string detailFingerprint) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            listingFingerprint + ":" + detailFingerprint)));

    public static async Task ReplaceAtomicallyAsync(string temporary, string path, CancellationToken ct,
        int attempts = 8)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(temporary);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        IOException? last = null;
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                File.Move(temporary, path, overwrite: true);
                return;
            }
            catch (IOException error)
            {
                last = error;
                if (attempt < attempts)
                    await Task.Delay(TimeSpan.FromMilliseconds(100 * attempt), ct);
            }
            catch (UnauthorizedAccessException) when (attempt < attempts)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100 * attempt), ct);
            }
        }
        throw last ?? new IOException($"Could not atomically replace '{path}'.");
    }

    /// <summary>
    /// Loads saved scan progress for a category, or starts fresh when none exists or the live
    /// total/page size no longer matches (results shifted, so recorded page boundaries are stale).
    /// </summary>
    public static async Task<CategoryScanProgress> LoadScanProgressAsync(string path, int total, int pageSize,
        CancellationToken ct)
    {
        var progress = File.Exists(path) ? await LoadJsonAsync<CategoryScanProgress>(path, ct) : null;
        return progress is not null && progress.Total == total && progress.PageSize == pageSize && progress.PageSize > 0
            ? progress
            : new CategoryScanProgress { Total = total, PageSize = pageSize };
    }

    /// <summary>
    /// Retries a detail read a few times, then defers the record instead of stopping the campaign.
    /// </summary>
    public static async Task<T> RetryOrDeferAsync<T>(string state, string subject, Func<Task<T>> read,
        Func<string, T> defer, Action<string> report, CancellationToken ct, int attempts = 3)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await read();
            }
            catch (Exception error) when (!ct.IsCancellationRequested
                && (IsTransientScrapeError(error) || error is JsonException))
            {
                if (attempt >= attempts)
                {
                    report($"{state} detail {subject} unresolved; deferred and continuing: {error.Message}");
                    return defer(error.Message);
                }
                report($"{state} detail {subject} failed; retrying ({attempt}/{attempts}): {error.Message}");
                await Task.Delay(TimeSpan.FromSeconds(5 * attempt), ct);
            }
        }
    }

    private static string Sanitize(string value) => string.Concat(value.Select(ch =>
        char.IsLetterOrDigit(ch) ? ch : '_'));
}

/// <summary>
/// Per-category scan progress persisted while paging a result grid: the verified totals and the
/// credential keys observed on each completed page. A resumed or reconciliation pass only needs to
/// revisit pages that are missing, short, or whose records lack usable checkpoints.
/// </summary>
public sealed class CategoryScanProgress
{
    public int Total { get; set; }
    public int PageSize { get; set; }
    public Dictionary<int, string[]> Pages { get; set; } = [];

    public int PageCount => Total == 0 || PageSize == 0 ? 0 : (Total - 1) / PageSize + 1;

    public int ExpectedRows(int page) => page < PageCount ? PageSize : Total - (PageCount - 1) * PageSize;
}

public sealed record DetailCheckpoint<T>(
    T Detail, string CombinedFingerprint,
    DateTimeOffset CapturedAtUtc) where T : class;

public sealed record LoadedDetailCheckpoint<T>(
    T Detail, DateTimeOffset? CapturedAtUtc,
    string? CombinedFingerprint) where T : class;

public sealed record CombinedCampaign(DateTimeOffset StartedAtUtc);

/// <summary>Records per license type; <see cref="Collected"/> counts rows whose details are saved, when tracked.</summary>
public sealed record CollectorTypeTotals(
    DateTime UpdatedAtUtc,
    Dictionary<string, int> Totals,
    Dictionary<string, int>? Collected = null);

public enum ListingDeltaDisposition
{
    New,
    Changed,
    Unchanged
}

public sealed record ListingIndex(DateTimeOffset SavedAtUtc, Dictionary<string, string> Fingerprints);
public sealed record ListingPageCheckpoint<T>(
    int Total, DateTimeOffset CapturedAtUtc, T[] Rows);

public readonly record struct ListingDeltaSummary(int Added, int Changed, int Unchanged, int Removed);

/// <summary>
/// Bounded recovery for stale sessions, dropped grids and paging glitches: short growing cooldowns
/// while resuming at the same page, then a <see cref="BulkRosterSourceException"/> that schedules a
/// retry after a cooldown instead of discarding saved work.
/// </summary>
public sealed class PageRecoveryPolicy(string state, int maxRecoveries = 6)
{
    public int Recoveries { get; private set; }

    public void Reset() => Recoveries = 0;

    public async Task PauseBeforeRetryAsync(string category, long pageNumber, Exception error,
        Action<string> report, CancellationToken ct)
    {
        if (++Recoveries > maxRecoveries)
        {
            report($"{state} {category} page {pageNumber:N0} remains unavailable; " +
                "saved details will be reused after a recovery cooldown.");
            throw new BulkRosterSourceException(
                $"{state} {category} page {pageNumber:N0} failed after {maxRecoveries} recoveries: {error.Message}",
                System.Net.HttpStatusCode.ServiceUnavailable, DateTimeOffset.UtcNow.AddMinutes(2));
        }
        report($"{state} {category} page {pageNumber:N0} interrupted ({error.Message}); " +
            $"reloading and resuming ({Recoveries}/{maxRecoveries})");
        await Task.Delay(TimeSpan.FromSeconds(Math.Min(60, 10 * Recoveries)), ct);
    }
}

/// <summary>
/// Shared admin progress wording for detail passes that first scan saved checkpoints, so a
/// long checkpoint-indexing stretch is visibly moving rather than looking stalled.
/// </summary>
public sealed class DetailIndexProgress(string label, int total)
{
    private readonly ProgressHeartbeat heartbeat = new();

    public string Label { get; } = label;
    public int Total { get; } = total;
    public int Scanned { get; private set; }
    public int Reused { get; private set; }
    public int Fetched { get; private set; }

    /// <summary>Counts a checkpoint reused without a live lookup; true when a progress report is due.</summary>
    public bool MarkReused()
    {
        Scanned++;
        Reused++;
        return heartbeat.Due();
    }

    public bool ReportDue() => heartbeat.Due();

    public void MarkFetched()
    {
        Scanned++;
        Fetched++;
    }

    public void MarkSkipped() => Scanned++;

    public string StartingMessage() =>
        $"{Label} starting detail checkpoint scan: 0/{Total:N0} scanned";

    public string CompleteMessage(long verified, long deferred) =>
        $"{Label} detail scan complete: {Scanned:N0}/{Total:N0} scanned; "
        + $"{Reused:N0} reused, {Fetched:N0} fetched live; {verified:N0} verified, {deferred:N0} deferred";

    public string Message(long verified, long deferred) =>
        Fetched == 0
            ? $"{Label} indexing saved detail checkpoints: {Scanned:N0}/{Total:N0} scanned, "
                + $"{Reused:N0} reused; live lookups start at the first missing detail"
            : $"{Label} details: {Scanned:N0}/{Total:N0} scanned; {Fetched:N0} fetched live this run, "
                + $"{Reused:N0} reused from saved checkpoints; {verified:N0} verified, {deferred:N0} deferred";
}

/// <summary>
/// Time-throttled heartbeat for long local phases (restoring partitions, walking saved prefixes,
/// indexing checkpoints) so admins see movement without every file read rewriting run status.
/// </summary>
public sealed class ProgressHeartbeat(TimeSpan? interval = null)
{
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromSeconds(5);

    private readonly TimeSpan interval = interval ?? DefaultInterval;
    private readonly System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
    private TimeSpan last = TimeSpan.MinValue;

    public bool Due()
    {
        var now = clock.Elapsed;
        if (last != TimeSpan.MinValue && now - last < interval) return false;
        last = now;
        return true;
    }
}
