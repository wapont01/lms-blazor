using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Lms.Web.Services;

public sealed record CollectionRunDiagnostics(
    IReadOnlyDictionary<string, int> Errors,
    IReadOnlyDictionary<string, int> Recoveries)
{
    private static readonly Regex HttpError = new(
        @"\bHTTP\s+(?<code>[45][0-9]{2})\b|\bstatus code does not indicate success:\s*(?<code>[45][0-9]{2})\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex RecoveryAttempt = new(
        @"\brecovery:.*\([1-9][0-9]*/[1-9][0-9]*\)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static CollectionRunDiagnostics Empty { get; } = new(
        new Dictionary<string, int>(), new Dictionary<string, int>());

    internal CollectionRunDiagnostics Observe(string? previous, string? message)
    {
        if (string.IsNullOrWhiteSpace(message) || string.Equals(previous, message, StringComparison.Ordinal))
            return this;

        var (error, recovery) = Classify(message, previous);
        return error is null && recovery is null ? this : new(Add(Errors, error), Add(Recoveries, recovery));
    }

    internal static bool IsDiagnostic(string message) => Classify(message, null) != (null, null);

    public static string Format(IReadOnlyDictionary<string, int> counts) =>
        counts.Count == 0 ? "None recorded" : string.Join(" · ", counts
            .OrderByDescending(entry => entry.Value)
            .ThenBy(entry => entry.Key, StringComparer.Ordinal)
            .Select(entry => $"{entry.Key}: {entry.Value:N0}"));

    private static (string? Error, string? Recovery) Classify(string message, string? previous)
    {
        if (BulkRosterHumanVerification.IsRequiredMessage(message))
            return (null, BulkRosterHumanVerification.IsRequiredMessage(previous) ? null : "Verification wait");
        return (ErrorType(message), RecoveryType(message));
    }

    internal CollectionRunDiagnostics RecordFailure(Exception exception, string? lastProgress)
    {
        var error = ErrorType(exception.Message) ?? (exception switch
        {
            HttpRequestException { StatusCode: { } status } => $"HTTP {(int)status}",
            HttpRequestException or SocketException => "Network / fetch",
            TimeoutException or OperationCanceledException => "Timeout",
            InvalidDataException or JsonException => "Invalid source data",
            IOException or UnauthorizedAccessException => "File / storage",
            _ => "Other collector failure"
        });
        return lastProgress?.Contains(exception.Message, StringComparison.Ordinal) == true
            && ErrorType(lastProgress) == error
            ? this : this with { Errors = Add(Errors, error) };
    }

    private static string? ErrorType(string message)
    {
        // A cooldown notice summarizes preceding errors rather than reporting another response.
        if (Has(message, "cooldown check succeeded")
            || Has(message, "responses within") && Has(message, "cooling down"))
            return null;
        var http = HttpError.Match(message);
        if (http.Success) return $"HTTP {http.Groups["code"].Value}";
        if (Has(message, "failed to fetch", "net::err_", "connection refused", "connection reset",
                "connection closed", "socket error", "network error"))
            return "Network / fetch";
        if (Has(message, "timed out", "timeout exceeded", "time limit exceeded"))
            return "Timeout";
        if (Has(message, "redirect loop", "too many redirects"))
            return "Redirect loop";
        if (Has(message, "maintenance", "service unavailable")
            && Has(message, "source", "site", "page", "unavailable"))
            return "Source unavailable";
        if (Has(message, "unresolved; deferred", "failed; retrying", "request failed:", "detail recovery:",
                "startup recovery:", "request recovery:", "transient request attempts exhausted:",
                "recovery step failed", "recovery exhausted", "rotation failed", "failover failed"))
            return "Other reported error";
        return null;
    }

    private static string? RecoveryType(string message)
    {
        if (Has(message, "cooling down", "recovery scheduled in"))
            return "Cooldown / backoff";
        if (Has(message, "request budget") && Has(message, "rotating the public ip"))
            return "Planned IP rotation";
        if (!Has(message, "skipped", "not configured", "rotation is unavailable")
            && Has(message, "egress", "public ip", "ip rotation")
            && Has(message, "rotation", "rotating", "rotated", "changed", "failover", "recovery"))
            return "Egress rotation";
        if (Has(message, "opening a fresh browser session", "reopening the collector browser",
                "opening a replacement tab", "reloading the same page", "reloading the public search",
                "fresh form", "session was reopened", "session reopened", "guest-session refresh",
                "clearing session cookies"))
            return "Browser / session reset";
        if (!Has(message, "not retrying", "without retrying")
            && (Has(message, "retrying", "retry attempt", "request recovery",
                    "request attempts exhausted", "session recovery")
                || RecoveryAttempt.IsMatch(message)))
            return "Request retry";
        if (Has(message, "recovery step failed", "recovery exhausted", "rotation failed", "failover failed"))
            return "Recovery failure";
        if (Has(message, "resuming", "rechecking"))
            return "Resume from saved progress";
        return null;
    }

    private static bool Has(string message, params string[] fragments) =>
        fragments.Any(fragment => message.Contains(fragment, StringComparison.OrdinalIgnoreCase));

    private static IReadOnlyDictionary<string, int> Add(IReadOnlyDictionary<string, int> counts, string? key) =>
        key is null ? counts : new Dictionary<string, int>(counts)
        {
            [key] = counts.GetValueOrDefault(key) + 1
        };
}
