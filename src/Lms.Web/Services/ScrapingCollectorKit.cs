using System.Globalization;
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
        || bodyText.Contains("Verificaci\u00f3n de seguridad", StringComparison.OrdinalIgnoreCase);

    /// <summary>Errors a scraper should retry or defer rather than letting them stop a campaign collection.</summary>
    public static bool IsTransientScrapeError(Exception error) =>
        error is InvalidDataException or TimeoutException or Microsoft.Playwright.PlaywrightException;

    public static string CheckpointPath(string recordRoot, string category, string key) =>
        Path.Combine(recordRoot, category.Replace(' ', '-'), Sanitize(key) + ".json");

    public static string ScanProgressPath(string recordRoot, string category) =>
        Path.Combine(recordRoot, Sanitize(category) + ".scan-progress.json");

    /// <summary>Writes JSON atomically so an interrupted save never leaves a corrupt file.</summary>
    public static async Task SaveJsonAsync<T>(string path, T value, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temporary = path + ".tmp";
        await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(value), ct);
        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>Reads JSON saved by <see cref="SaveJsonAsync{T}"/>; null when missing or unreadable.</summary>
    public static async Task<T?> LoadJsonAsync<T>(string path, CancellationToken ct) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(await File.ReadAllBytesAsync(path, ct),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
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
            catch (Exception error) when (!ct.IsCancellationRequested && IsTransientScrapeError(error))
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
