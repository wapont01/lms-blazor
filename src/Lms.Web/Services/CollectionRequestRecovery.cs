using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;

namespace Lms.Web.Services;

internal sealed class CollectionRequestRecovery
{
    private const string ExhaustedKey = "Lms.CollectionRecoveryExhausted";
    private static readonly TimeSpan SocketBudget = TimeSpan.FromMinutes(5);
    private readonly Action<string> report;
    private readonly TimeProvider clock;
    private readonly Func<TimeSpan, CancellationToken, Task> delay;
    private readonly TimeSpan maximumScheduledWait;
    private int transientFailures;
    private int scheduledRecoveries;
    private long? socketStarted;

    public CollectionRequestRecovery(Action<string> report, TimeSpan? maximumScheduledWait = null)
        : this(report, TimeProvider.System, Task.Delay, maximumScheduledWait) { }

    internal CollectionRequestRecovery(Action<string> report, TimeProvider clock,
        Func<TimeSpan, CancellationToken, Task> delay, TimeSpan? maximumScheduledWait = null)
    {
        this.report = report;
        this.clock = clock;
        this.delay = delay;
        this.maximumScheduledWait = maximumScheduledWait ?? TimeSpan.FromMinutes(15);
    }

    public static bool IsRecoverable(Exception error, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || error.Data.Contains(ExhaustedKey)
            || error is BulkRosterSourceException { StopRetryingCurrentRun: true })
            return false;
        for (Exception? current = error; current is not null; current = current.InnerException)
            if (current is AuthenticationException
                || current is HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError })
                return false;
        return error is HttpRequestException http && IsTransientStatus(http.StatusCode)
            || error is OperationCanceledException or SocketException or TimeoutException
            || error is IOException && FindSocket(error) is not null;
    }

    public static bool IsTransientStatus(HttpStatusCode? status) =>
        status is null or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError;

    public async Task<bool> WaitToRetryAsync(Exception error, CancellationToken ct,
        TimeSpan? retryAfter = null)
    {
        ct.ThrowIfCancellationRequested();
        if (!IsRecoverable(error, ct)) return false;
        if (error is BulkRosterSourceException { RetryAfterUtc: { } after })
            retryAfter = after - clock.GetUtcNow();
        if (retryAfter > TimeSpan.FromHours(1))
            return Exhausted(error, "Official source requested a longer pause; no immediate retry.");

        var socket = FindSocket(error);
        if (socket?.NativeErrorCode is 10013 or 10065)
            socketStarted ??= clock.GetTimestamp();

        TimeSpan wait;
        if (socketStarted is { } started)
        {
            var remaining = SocketBudget - clock.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero)
                return Exhausted(error, "Five-minute socket recovery budget exhausted.");
            wait = remaining < TimeSpan.FromSeconds(30) ? remaining : TimeSpan.FromSeconds(30);
        }
        else
        {
            if (++transientFailures >= 3)
            {
                var scheduledWait = TimeSpan.FromSeconds(120 * (1 << Math.Min(scheduledRecoveries, 3)));
                if (scheduledWait > maximumScheduledWait) scheduledWait = maximumScheduledWait;
                if (retryAfter > scheduledWait) scheduledWait = retryAfter.Value;
                scheduledRecoveries = Math.Min(scheduledRecoveries + 1, 4);
                report($"Transient request attempts exhausted: {error.Message}; recovery scheduled in "
                    + $"{scheduledWait.TotalSeconds:N0}s. Collection remains incomplete; cancellation is available.");
                await delay(scheduledWait, ct);
                transientFailures = 0;
                return true;
            }
            wait = TimeSpan.FromSeconds(5 * transientFailures);
        }
        if (retryAfter > wait) wait = retryAfter.Value;
        if (socketStarted is { } beginning && wait >= SocketBudget - clock.GetElapsedTime(beginning))
            return Exhausted(error, "Next retry would exceed the five-minute socket recovery budget.");

        report($"Request failed: {error.Message}; retrying in {wait.TotalSeconds:N0}s"
            + (socketStarted.HasValue ? " (bounded socket recovery)." : $" (attempt {transientFailures + 1}/3)."));
        await delay(wait, ct);
        if (socketStarted is { } origin && clock.GetElapsedTime(origin) >= SocketBudget)
            return Exhausted(error, "Five-minute socket recovery budget exhausted.");
        return true;
    }

    private bool Exhausted(Exception error, string message)
    {
        // Prevent an outer file retry from multiplying an exhausted per-request budget.
        error.Data[ExhaustedKey] = true;
        report($"{message} {error.Message}");
        return false;
    }

    private static SocketException? FindSocket(Exception error)
    {
        for (Exception? current = error; current is not null; current = current.InnerException)
            if (current is SocketException socket) return socket;
        return null;
    }

    public static void EnsureSuccess(HttpResponseMessage response, string source)
    {
        if (!response.IsSuccessStatusCode && response.Headers.RetryAfter is { } retry)
        {
            var after = retry.Date ?? DateTimeOffset.UtcNow.Add(retry.Delta ?? TimeSpan.Zero);
            throw new BulkRosterSourceException(
                $"{source} returned HTTP {(int)response.StatusCode}; retry after {after:O}.",
                response.StatusCode, after);
        }
        response.EnsureSuccessStatusCode();
    }
}
