using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.Playwright;

namespace Lms.Web.Services;

internal sealed record NewJerseyBrowserResponse(int Status, string Body, string? RetryAfter = null);

internal sealed class NewJerseyRequestPolicy
{
    private readonly Action<string> report;
    private readonly Func<TimeSpan, CancellationToken, Task> delay;
    private readonly TimeProvider clock;
    private DateTimeOffset lastSuccess;
    private DateTimeOffset lastRestore;
    private DateTimeOffset? rotationRecoveryStartedAt;
    private int cleanStreak;

    internal TimeSpan Pacing { get; private set; } = TimeSpan.FromMilliseconds(1500);

    internal NewJerseyRequestPolicy(Action<string> report,
        Func<TimeSpan, CancellationToken, Task>? delay = null, TimeProvider? clock = null)
    {
        this.report = report;
        this.delay = delay ?? Task.Delay;
        this.clock = clock ?? TimeProvider.System;
        lastSuccess = this.clock.GetUtcNow();
    }

    internal async Task<string> ReadAsync(Func<Task<NewJerseyBrowserResponse>> read,
        Func<Task> restoreSession, CancellationToken ct, Func<CancellationToken, Task<bool>>? recoverAccess = null)
    {
        var accessRecoveryAttempted = false;
        for (var attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            await delay(Pacing, ct);
            var restore = false;
            TimeSpan? retryAfter = null;
            try
            {
                var response = await read().WaitAsync(ct);
                retryAfter = ParseRetryAfter(response.RetryAfter, clock.GetUtcNow());
                var blocked = response.Status is 403 or 405 or 429
                    || ScrapingCollectorKit.IsAccessBlock(response.Body);
                if (rotationRecoveryStartedAt is { } rotationStartedAt)
                {
                    var elapsed = clock.GetUtcNow() - rotationStartedAt;
                    var outcome = blocked
                        ? $"blocked again (HTTP {response.Status})"
                        : response.Status is >= 200 and < 300
                            ? $"accepted (HTTP {response.Status})"
                            : $"returned HTTP {response.Status}";
                    report($"New Jersey first response after IP rotation {outcome} in {elapsed.TotalSeconds:N0}s.");
                    rotationRecoveryStartedAt = null;
                }
                if (blocked)
                {
                    Pacing = TimeSpan.FromMilliseconds(Math.Min(6000, Pacing.TotalMilliseconds + 500));
                    cleanStreak = 0;
                    throw new BulkRosterSourceException(
                        $"New Jersey rate-limit/access block (HTTP {response.Status}); pacing {Pacing.TotalMilliseconds:N0}ms.",
                        HttpStatusCode.TooManyRequests, null);
                }
                if (response.Status < 200 || response.Status >= 300)
                    throw new HttpRequestException($"New Jersey returned HTTP {response.Status}.",
                        null, (HttpStatusCode)response.Status);
                lastSuccess = clock.GetUtcNow();
                if (++cleanStreak >= 100)
                {
                    Pacing = TimeSpan.FromMilliseconds(Math.Max(800, Pacing.TotalMilliseconds - 200));
                    cleanStreak = 0;
                    report($"New Jersey clean request streak; pacing {Pacing.TotalMilliseconds:N0}ms.");
                }
                return response.Body;
            }
            catch (Exception error) when (!ct.IsCancellationRequested
                && (error is PlaywrightException || CollectionRequestRecovery.IsRecoverable(error, ct)))
            {
                if (rotationRecoveryStartedAt is { } rotationStartedAt)
                {
                    var elapsed = clock.GetUtcNow() - rotationStartedAt;
                    report($"New Jersey first request after IP rotation failed with {error.GetType().Name} in {elapsed.TotalSeconds:N0}s.");
                    rotationRecoveryStartedAt = null;
                }
                cleanStreak = 0;
                var rateLimited = error is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests }
                    || error is PlaywrightException && ScrapingCollectorKit.IsRedirectLoop(error.Message);
                restore = error is PlaywrightException;
                var wait = rateLimited
                    ? ScrapingCollectorKit.AccessRecoveryDelay(attempt)
                    : TimeSpan.FromSeconds(Math.Min(180, 5 * attempt));
                if (retryAfter > wait) wait = retryAfter.Value;
                if (rateLimited && recoverAccess is not null && !accessRecoveryAttempted)
                {
                    accessRecoveryAttempted = true;
                    report("New Jersey access is blocked; stopping browser work and rotating host egress IP before resuming the checkpoint.");
                    if (await recoverAccess(ct))
                    {
                        lastSuccess = clock.GetUtcNow();
                        lastRestore = lastSuccess;
                        rotationRecoveryStartedAt = lastSuccess;
                        continue;
                    }
                }
                if (attempt >= 10)
                {
                    report($"New Jersey request recovery exhausted; saved records retained: {error.Message}");
                    throw;
                }
                report($"{error.Message} Retrying in {wait.TotalSeconds:N0}s ({attempt}/10); saved records retained.");
                await delay(wait, ct);
                // Do not churn a healthy browser on ordinary rate limits. Only refresh a
                // blocked source session after each cooldown so a ready page can resume promptly.
                restore |= rateLimited;
            }
            if (restore)
            {
                report("New Jersey restoring the collector session before resuming the same request.");
                await restoreSession().WaitAsync(ct);
                lastRestore = clock.GetUtcNow();
            }
        }
    }

    internal static TimeSpan? ParseRetryAfter(string? value, DateTimeOffset now)
    {
        if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
            return TimeSpan.FromSeconds(seconds);
        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date))
            return date > now ? date - now : TimeSpan.Zero;
        return null;
    }
}

internal sealed class NewJerseyCollectorSession(IPlaywright playwright, string profileRoot,
    Action<string> report, EgressIpRotator? egressIpRotator = null) : IAsyncDisposable
{
    private const string SearchUrl = "https://www-dobi.nj.gov/DOBI_LicSearch/recLicenseeSearchServlet";
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    private readonly NewJerseyRequestPolicy policy = new(report);
    private static readonly TimeSpan RotationRecoveryInterval = TimeSpan.FromMinutes(10);
    private CollectorBrowser? browser;
    private IPage? page;
    private string? recoveryProfileRoot;
    private string? searchForm;
    private bool replaySearch;
    private DateTimeOffset lastRotationAttempt;

    internal bool IsOpen => page is { IsClosed: false };

    internal Task OpenAsync(CancellationToken ct) => RestoreAsync(ct);
    internal Task RefreshAsync(CancellationToken ct) => RestoreAsync(ct);

    internal Task<string> ReadAsync(string url, string? form, CancellationToken ct) =>
        policy.ReadAsync(async () =>
        {
            // NJ pagination is stored in the server session, not in the pager URL.
            // Re-submit the partition before retrying a page after browser recovery.
            if (replaySearch && form is null && searchForm is not null)
            {
                var replay = await SendAsync(SearchUrl, searchForm, ct);
                if (replay.Status != 200 || NewJerseyNjdobiBulkRosterProvider.IsChallenge(replay.Body))
                    return replay;
                NewJerseyNjdobiBulkRosterProvider.ParseReportedTotal(replay.Body);
                replaySearch = false;
            }
            var response = await SendAsync(url, form, ct);
            if (url == SearchUrl && response.Status == 200
                && !NewJerseyNjdobiBulkRosterProvider.IsChallenge(response.Body))
            {
                searchForm = form;
                replaySearch = false;
            }
            return response;
        }, () => RestoreAsync(ct), ct, token => RecoverAccessAsync(token, restoreSession: true));

    private async Task<NewJerseyBrowserResponse> SendAsync(string url, string? form, CancellationToken ct) =>
        JsonSerializer.Deserialize<NewJerseyBrowserResponse>(
            await (page ?? throw new InvalidOperationException("New Jersey browser is not open."))
                .EvaluateAsync<string>(
                    """
                    async input => {
                      const controller = new AbortController();
                      const timeout = setTimeout(() => controller.abort(), 45000);
                      try {
                        const options = { credentials: 'include', signal: controller.signal };
                        if (input.form !== null) {
                          options.method = 'POST';
                          options.headers = { 'Content-Type': 'application/x-www-form-urlencoded' };
                          options.body = input.form;
                        }
                        const response = await fetch(input.url, options);
                        return JSON.stringify({ status: response.status, body: await response.text(),
                          retryAfter: response.headers.get('Retry-After') });
                      } finally { clearTimeout(timeout); }
                    }
                    """, new { url, form }).WaitAsync(ct), JsonOptions)
        ?? throw new InvalidDataException("New Jersey browser returned no response.");

    private Task RestoreAsync(CancellationToken ct) => RestoreAsync(ct, allowAccessRecovery: true);

    private async Task RestoreAsync(CancellationToken ct, bool allowAccessRecovery)
    {
        string? activeRecoveryProfileRoot = null;
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (attempt > 1 || page is null || page.IsClosed
                    || page.Context.Browser is { IsConnected: false })
                {
                    await CloseBrowserAsync();
                    var activeProfileRoot = attempt == 1
                        ? profileRoot
                        : activeRecoveryProfileRoot ??= Path.Combine(Path.GetDirectoryName(profileRoot)!,
                            $"{Path.GetFileName(profileRoot)}-recovery-{Guid.NewGuid():N}");
                    recoveryProfileRoot = attempt == 1 ? null : activeProfileRoot;
                    browser = await CollectorBrowser.OpenAsync(playwright, activeProfileRoot, ct);
                    page = browser.Context.Pages.FirstOrDefault(value => !value.IsClosed)
                        ?? await browser.Context.NewPageAsync();
                }

                await NewJerseyNjdobiBulkRosterProvider.OpenVerifiedSearchAsync(page, ct,
                    (message, _, _) => report(message));
                replaySearch = true;
                return;
            }
            catch (Exception error) when (!ct.IsCancellationRequested
                && (error is PlaywrightException or TimeoutException or IOException
                    or OperationCanceledException))
            {
                if (attempt >= 3)
                {
                    if (allowAccessRecovery && egressIpRotator is not null)
                    {
                        report("New Jersey source remained unavailable after fresh profiles; attempting bounded host egress recovery.");
                        await RecoverAccessAsync(ct, restoreSession: false);
                        await RestoreAsync(ct, allowAccessRecovery: false);
                        return;
                    }
                    throw new BulkRosterSourceException(
                        $"New Jersey could not restore a usable source session after {attempt} attempts.",
                        HttpStatusCode.ServiceUnavailable, DateTimeOffset.UtcNow.AddMinutes(5));
                }
                var wait = TimeSpan.FromSeconds(10 * attempt);
                report($"New Jersey source session restore timed out; reopening in {wait.TotalSeconds:N0}s ({attempt}/3)");
                await Task.Delay(wait, ct);
            }
        }
        throw new InvalidOperationException("Unreachable New Jersey restore state.");
    }

    private async Task<bool> RecoverAccessAsync(CancellationToken ct, bool restoreSession)
    {
        if (egressIpRotator is null) return false;
        if (DateTimeOffset.UtcNow - lastRotationAttempt < RotationRecoveryInterval)
        {
            report("New Jersey access remains blocked; reusing the current IP while the existing session recovery interval is active.");
            if (restoreSession) await RestoreAsync(ct, allowAccessRecovery: false);
            return false;
        }
        lastRotationAttempt = DateTimeOffset.UtcNow;
        await CloseBrowserAsync();
        bool rotated;
        try
        {
            rotated = await egressIpRotator.TryRotateAsync(ct, "New Jersey NJDOBI access block");
        }
        catch (Exception error) when (error is HttpRequestException or IOException
            or InvalidOperationException or OperationCanceledException)
        {
            report($"Host egress IP rotation failed: {error.Message}. Continuing bounded request recovery.");
            if (restoreSession)
            {
                await RestoreAsync(ct, allowAccessRecovery: false);
                report("New Jersey collector session was reopened without changing host egress IP.");
            }
            return false;
        }
        if (restoreSession) await RestoreAsync(ct, allowAccessRecovery: false);
        if (rotated)
        {
            report(restoreSession
                ? "New Jersey host egress IP changed and the collector session was reopened."
                : "New Jersey host egress IP changed; reopening the collector session.");
        }
        else
        {
            report(restoreSession
                ? "Host egress IP rotation was unavailable or skipped; the collector session was reopened with the existing IP."
                : "Host egress IP rotation was unavailable or skipped; reopening the collector session with the existing IP.");
        }
        return rotated;
    }

    private async Task CloseBrowserAsync()
    {
        if (browser is not null) await browser.DisposeAsync();
        browser = null;
        page = null;
        if (recoveryProfileRoot is not null)
        {
            DeleteRecoveryProfile(recoveryProfileRoot, report);
            recoveryProfileRoot = null;
        }
    }

    internal static void DeleteRecoveryProfile(string path, Action<string> report)
    {
        if (!CollectorBrowser.TryDeleteDirectory(path))
            report($"Could not remove temporary New Jersey recovery profile {path}; it will be swept on a later session open.");
    }

    public async ValueTask DisposeAsync() => await CloseBrowserAsync();
}
