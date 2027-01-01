using System.Security.Cryptography;
using System.Text.Json;
using Lms.Application.Services;

namespace Lms.Web.Services;

/// <summary>A results page the admin's browser posts after the admin pressed Find for the current prefix.</summary>
public sealed record SouthCarolinaLlrAssistPage(string Prefix, int Page, int Advertised, string SearchedLastName,
    string ResultsHtml, SouthCarolinaLlrDetailCapture[] Details);
public sealed record SouthCarolinaLlrAssistComplete(string Prefix, int Advertised);
public sealed record SouthCarolinaLlrAssistEvent(string Message);
/// <summary>
/// What the extension should do next: <paramref name="Restart"/> asks it to walk the prefix from page 1 again,
/// <paramref name="Missing"/> lists pages still to save.
/// </summary>
public sealed record SouthCarolinaLlrAssistReply(bool Ok, string Message, int[] SavedPages, int[]? Missing = null,
    bool Restart = false, bool NextPrefix = false);

/// <summary>
/// Hands the South Carolina collector's current prefix to the browser extension and checkpoints each page it posts.
/// Every page is parsed and checked before it is written atomically to the campaign session folder.
/// </summary>
public sealed class SouthCarolinaLlrAssistBridge
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private string? session;
    private string? prefix;
    private int? advertised;
    private TaskCompletionSource? done;
    private Action<string>? report;
    private Func<IReadOnlyList<SouthCarolinaLlrRecord>, Task>? pageSaved;
    private long completedRecords;
    private int currentRecords;
    private int currentIssues;
    private IReadOnlyList<SouthCarolinaLlrLink>? links;
    private readonly Dictionary<string, SouthCarolinaLlrLinkCapture> linkCaptures = new(StringComparer.Ordinal);
    private const int LinkBatch = 25;
    private static readonly TimeSpan RecentContactWindow = TimeSpan.FromSeconds(30);
    private long lastContactUtcTicks;

    public static string LinksPath(string session) => Path.Combine(session, SouthCarolinaLlrLiveCapture.LinksFile);

    public DateTime? LastContactUtc => Interlocked.Read(ref lastContactUtcTicks) is > 0 and var ticks
        ? new DateTime(ticks, DateTimeKind.Utc) : null;
    public DateTime? LastPageUtc { get; private set; }
    public int CurrentSavedPages => SavedPages().Length;
    public long SavedRecords => completedRecords + currentRecords;

    public bool HasRecentContact(DateTime utcNow) =>
        LastContactUtc is { } lastContact && utcNow - lastContact < RecentContactWindow;

    private void RecordContact() => Interlocked.Exchange(ref lastContactUtcTicks, DateTime.UtcNow.Ticks);

    // Pages saved before a restart stay valid; ones that no longer pass the checks are discarded and re-fetched.
    private async Task RestoreSavedPagesAsync(CancellationToken ct)
    {
        foreach (var number in SavedPages())
        {
            var file = Path.Combine(session!, SouthCarolinaLlrLiveCapture.PageFile(prefix!, number));
            try
            {
                var page = SouthCarolinaLlrLiveCapture.ReadPage(await File.ReadAllBytesAsync(file, ct));
                var checkedPage = SouthCarolinaLlrLiveCapture.CheckPage(page, prefix!, number, advertised);
                advertised = page.Advertised;
                currentRecords += checkedPage.Records.Count;
                currentIssues += checkedPage.Records.Count(record => record.DetailIssue is not null);
                if (pageSaved is not null) await pageSaved(checkedPage.Records);
            }
            catch (Exception ex) when (ex is InvalidDataException or JsonException)
            {
                File.Delete(file);
            }
        }
    }

    public static string Folder(string session, string prefix) => Path.Combine(session, "pages", prefix);
    public static string CompleteFile(string session, string prefix) => Path.Combine(Folder(session, prefix), "complete.json");

    public IDisposable Attach(string sessionFolder, long savedRecords, Action<string> progress,
        Func<IReadOnlyList<SouthCarolinaLlrRecord>, Task>? pageSaved = null)
    {
        gate.Wait();
        try
        {
            if (session is not null) throw new InvalidOperationException("A South Carolina campaign is already attached.");
            (session, report, completedRecords, this.pageSaved) = (sessionFolder, progress, savedRecords, pageSaved);
            return new Detach(this);
        }
        finally { gate.Release(); }
    }

    /// <summary>Publishes <paramref name="next"/> to the extension and waits until all of its pages are saved.</summary>
    public async Task WaitForPrefixAsync(string next, CancellationToken ct)
    {
        TaskCompletionSource waiter;
        await gate.WaitAsync(ct);
        try
        {
            (prefix, advertised, currentRecords, currentIssues, LastPageUtc) = (next, null, 0, 0, null);
            await RestoreSavedPagesAsync(ct);
            waiter = done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        finally { gate.Release(); }
        await waiter.Task.WaitAsync(ct);
    }

    /// <summary>
    /// Gap pass: publishes linked records no prefix search returned and waits until each one's details page is
    /// saved to <see cref="SouthCarolinaLlrLiveCapture.LinksFile"/>. Captures saved before a restart are kept.
    /// </summary>
    public async Task WaitForLinksAsync(IReadOnlyList<SouthCarolinaLlrLink> pending, CancellationToken ct)
    {
        TaskCompletionSource waiter;
        await gate.WaitAsync(ct);
        try
        {
            (prefix, advertised, links, LastPageUtc) = (null, null, pending, null);
            linkCaptures.Clear();
            var path = LinksPath(session!);
            if (File.Exists(path))
                try
                {
                    var wanted = pending.Select(link => link.LicenseNumber).ToHashSet(StringComparer.Ordinal);
                    foreach (var capture in SouthCarolinaLlrLiveCapture.ReadLinks(await File.ReadAllBytesAsync(path, ct)))
                        if (wanted.Contains(capture.LicenseNumber)) linkCaptures[capture.LicenseNumber] = capture;
                }
                catch (JsonException) { }
            waiter = done = new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (RemainingLinks().Count == 0)
            {
                await WriteLinksAsync(ct);
                links = null;
                done.TrySetResult();
            }
        }
        finally { gate.Release(); }
        await waiter.Task.WaitAsync(ct);
    }

    public int SavedLinks => linkCaptures.Count;

    public async Task<SouthCarolinaLlrAssistReply> SaveLinksAsync(SouthCarolinaLlrLinkCapture[] captures, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            RecordContact();
            if (session is null || links is null)
                return new(false, "South Carolina is not opening linked records now.", [], NextPrefix: true);
            var wanted = links.ToDictionary(link => link.LicenseNumber, StringComparer.Ordinal);
            var accepted = (captures ?? []).Where(capture => capture is not null && wanted.ContainsKey(capture.LicenseNumber))
                .Select(capture => capture with { Cdi = wanted[capture.LicenseNumber].Cdi, CapturedAtUtc = DateTime.UtcNow })
                .ToList();
            if (accepted.Count == 0) return new(false, "none of these records are waiting to be opened", []);
            if (accepted.Count > 1 && accepted.All(capture => capture.DetailHtml is null && capture.Error is not null))
            {
                Report($"South Carolina linked records: details failed for all {accepted.Count:N0} records in this batch "
                    + $"({accepted[0].Error}); batch not saved");
                return new(false, $"details failed for every linked record in this batch ({accepted[0].Error})", []);
            }
            foreach (var capture in accepted) linkCaptures[capture.LicenseNumber] = capture;
            await WriteLinksAsync(ct);
            LastPageUtc = DateTime.UtcNow;
            var remaining = RemainingLinks().Count;
            var issues = linkCaptures.Values.Count(capture => SouthCarolinaLlrLiveCapture.LinkedRecord(capture).DetailIssue is not null);
            Report($"South Carolina linked records no search returned: {linkCaptures.Count:N0} of {links.Count:N0} saved"
                + (issues > 0 ? $", {issues:N0} with details deferred for review" : ""));
            if (remaining == 0)
            {
                links = null;
                done?.TrySetResult();
                return new(true, "complete", [], NextPrefix: true);
            }
            return new(true, "saved", []);
        }
        finally { gate.Release(); }
    }

    private List<SouthCarolinaLlrLink> RemainingLinks() =>
        links?.Where(link => !linkCaptures.ContainsKey(link.LicenseNumber)).ToList() ?? [];

    private async Task WriteLinksAsync(CancellationToken ct)
    {
        var path = LinksPath(session!);
        var ordered = links!.Where(link => linkCaptures.ContainsKey(link.LicenseNumber))
            .Select(link => linkCaptures[link.LicenseNumber]).ToArray();
        await File.WriteAllBytesAsync(path + ".tmp", JsonSerializer.SerializeToUtf8Bytes(ordered), ct);
        await ScrapingCollectorKit.ReplaceAtomicallyAsync(path + ".tmp", path, ct);
    }

    public async Task<object> NextAsync(CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            RecordContact();
            var remaining = RemainingLinks();
            return new
            {
                active = session is not null && (prefix is not null || remaining.Count > 0), prefix, advertised,
                savedPages = SavedPages(), sourcePage = SouthCarolinaLlrLiveCapture.SourcePage,
                links = remaining.Take(LinkBatch).Select(link => new { link.LicenseNumber, link.Cdi, link.Name }).ToArray(),
                linksRemaining = remaining.Count, linksTotal = links?.Count ?? 0
            };
        }
        finally { gate.Release(); }
    }

    public async Task<SouthCarolinaLlrAssistReply> SavePageAsync(SouthCarolinaLlrAssistPage page, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            RecordContact();
            if (session is null || prefix is null || page.Prefix != prefix)
                return new(false, $"South Carolina is not collecting \"{page.Prefix}\" now; waiting for \"{prefix}\".", [],
                    NextPrefix: true);
            if (!string.Equals(page.SearchedLastName?.Trim(), prefix, StringComparison.OrdinalIgnoreCase))
                return new(false, $"The search box shows \"{page.SearchedLastName}\", not \"{prefix}\".", SavedPages());
            var capture = new SouthCarolinaLlrPageCapture(prefix, page.Page, page.Advertised, DateTime.UtcNow,
                page.ResultsHtml, page.Details);
            if (page.Details is { Length: > 0 } captured && captured.All(d => d.DetailHtml is null && d.Error is not null))
            {
                Report($"South Carolina \"{prefix}\": details failed for every record on page {page.Page:N0} "
                    + $"({captured[0].Error}); page not saved");
                return new(false, $"details failed for every record on page {page.Page} ({captured[0].Error})",
                    SavedPages());
            }
            SouthCarolinaLlrCheckedPage checkedPage;
            try { checkedPage = SouthCarolinaLlrLiveCapture.CheckPage(capture, prefix, page.Page); }
            catch (InvalidDataException ex) { return new(false, ex.Message, SavedPages()); }
            var folder = Folder(session, prefix);
            if (advertised is { } known && known != page.Advertised && Directory.Exists(folder))
            {
                Directory.Delete(folder, true);
                (currentRecords, currentIssues) = (0, 0);
                Report($"South Carolina \"{prefix}\": results changed from {known:N0} to {page.Advertised:N0} records; "
                    + "rechecking the search from page 1");
            }
            advertised = page.Advertised;
            Directory.CreateDirectory(folder);
            var target = Path.Combine(session, SouthCarolinaLlrLiveCapture.PageFile(prefix, page.Page));
            var replaced = File.Exists(target);
            await File.WriteAllBytesAsync(target + ".tmp", JsonSerializer.SerializeToUtf8Bytes(capture), ct);
            await ScrapingCollectorKit.ReplaceAtomicallyAsync(target + ".tmp", target, ct);
            if (!replaced)
            {
                currentRecords += checkedPage.Records.Count;
                currentIssues += checkedPage.Records.Count(record => record.DetailIssue is not null);
                if (pageSaved is not null) await pageSaved(checkedPage.Records);
            }
            LastPageUtc = DateTime.UtcNow;
            var pages = SouthCarolinaLlrLiveCapture.ExpectedPages(page.Advertised);
            var saved = SavedPages();
            Report($"South Carolina \"{prefix}\": saved page {page.Page:N0}/{pages:N0} with details "
                + $"({currentRecords:N0} of {page.Advertised:N0} records"
                + (currentIssues > 0 ? $", {currentIssues:N0} with details deferred for review" : "")
                + $"); {completedRecords + currentRecords:N0} records saved in total");
            return new(true, "saved", saved);
        }
        finally { gate.Release(); }
    }

    /// <summary>
    /// Accepts a prefix only when every page is saved and the pages list each license once and exactly the
    /// advertised number of records; otherwise the results shifted while paging and the prefix is walked again.
    /// </summary>
    public async Task<SouthCarolinaLlrAssistReply> CompleteAsync(SouthCarolinaLlrAssistComplete request, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            RecordContact();
            if (session is null || prefix is null || request.Prefix != prefix)
                return new(false, $"South Carolina is not collecting \"{request.Prefix}\" now.", [], NextPrefix: true);
            var expected = SouthCarolinaLlrLiveCapture.ExpectedPages(request.Advertised);
            var missing = Enumerable.Range(1, expected).Except(SavedPages()).ToArray();
            if (missing.Length > 0)
                return new(false, $"{missing.Length:N0} page(s) of \"{prefix}\" are not saved yet.", SavedPages(), missing);
            var keys = new HashSet<string>(StringComparer.Ordinal);
            var pages = new List<SouthCarolinaLlrPrefixPage>();
            string? problem = null;
            for (var number = 1; number <= expected && problem is null; number++)
            {
                var file = SouthCarolinaLlrLiveCapture.PageFile(prefix, number);
                var bytes = await File.ReadAllBytesAsync(Path.Combine(session, file), ct);
                try
                {
                    var checkedPage = SouthCarolinaLlrLiveCapture.CheckPage(SouthCarolinaLlrLiveCapture.ReadPage(bytes),
                        prefix, number, request.Advertised);
                    if (!checkedPage.Records.All(record => keys.Add(record.Row.Key)))
                        problem = $"page {number} repeats a license listed on an earlier page";
                }
                catch (Exception ex) when (ex is InvalidDataException or JsonException) { problem = ex.Message; }
                pages.Add(new(number, file, bytes.LongLength, Convert.ToHexString(SHA256.HashData(bytes))));
            }
            if (problem is null && keys.Count != request.Advertised)
                problem = $"pages list {keys.Count:N0} records instead of {request.Advertised:N0}";
            if (problem is not null)
            {
                Directory.Delete(Folder(session, prefix), true);
                (currentRecords, currentIssues, advertised) = (0, 0, null);
                Report($"South Carolina \"{prefix}\": {problem}; results shifted while paging, rechecking the search "
                    + "from page 1");
                return new(false, problem, [], Restart: true);
            }
            var complete = CompleteFile(session, prefix);
            await File.WriteAllTextAsync(complete + ".tmp",
                JsonSerializer.Serialize(new SouthCarolinaLlrPrefix(prefix, request.Advertised, pages.ToArray())), ct);
            await ScrapingCollectorKit.ReplaceAtomicallyAsync(complete + ".tmp", complete, ct);
            completedRecords += request.Advertised;
            Report($"South Carolina \"{prefix}\" complete: {request.Advertised:N0} records in {expected:N0} page(s); "
                + $"{completedRecords:N0} records saved in total");
            (prefix, advertised) = (null, null);
            done?.TrySetResult();
            return new(true, "complete", [], NextPrefix: true);
        }
        finally { gate.Release(); }
    }

    public void Event(string message)
    {
        RecordContact();
        var text = message.Trim();
        if (text.Length > 400) text = text[..400];
        if (text.Length > 0) Report(text.StartsWith("South Carolina", StringComparison.Ordinal) ? text : "South Carolina: " + text);
    }

    private void Report(string message) => report?.Invoke(message);

    private int[] SavedPages()
    {
        if (session is null || prefix is null || !Directory.Exists(Folder(session, prefix))) return [];
        return Directory.EnumerateFiles(Folder(session, prefix), "*.json")
            .Select(Path.GetFileNameWithoutExtension)
            .Select(name => int.TryParse(name, out var number) ? number : 0)
            .Where(number => number > 0).Order().ToArray();
    }

    private sealed class Detach(SouthCarolinaLlrAssistBridge bridge) : IDisposable
    {
        public void Dispose()
        {
            bridge.gate.Wait();
            try
            {
                bridge.done?.TrySetCanceled();
                (bridge.session, bridge.prefix, bridge.report, bridge.done, bridge.links, bridge.pageSaved) = (null, null, null, null, null, null);
                bridge.linkCaptures.Clear();
            }
            finally { bridge.gate.Release(); }
        }
    }
}

public static class SouthCarolinaLlrAssistEndpoints
{
    public const string Header = "X-Lms-Collector";
    public const string HeaderValue = "sc-llr-assist";
    private const long BodyLimit = 32L * 1024 * 1024;

    /// <summary>
    /// Loopback-only endpoints for the admin's browser extension. The custom header forces a CORS preflight that the
    /// app never answers, so ordinary web pages cannot post here; extension origins are allowed.
    /// </summary>
    public static void MapSouthCarolinaLlrAssist(this WebApplication app)
    {
        var group = app.MapGroup("/api/collectors/south-carolina/assist").AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            var origin = http.Request.Headers.Origin.ToString();
            if (http.Connection.RemoteIpAddress is not { } ip || !System.Net.IPAddress.IsLoopback(ip)
                || http.Request.Headers[Header] != HeaderValue
                || origin.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                || http.Request.ContentLength > BodyLimit)
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            return await next(context);
        });
        group.MapGet("/next", (SouthCarolinaLlrAssistBridge bridge, CancellationToken ct) => bridge.NextAsync(ct));
        group.MapPost("/page", (SouthCarolinaLlrAssistPage page, SouthCarolinaLlrAssistBridge bridge, CancellationToken ct) =>
            bridge.SavePageAsync(page, ct));
        group.MapPost("/complete", (SouthCarolinaLlrAssistComplete request, SouthCarolinaLlrAssistBridge bridge,
            CancellationToken ct) => bridge.CompleteAsync(request, ct));
        group.MapPost("/links", (SouthCarolinaLlrLinkCapture[] captures, SouthCarolinaLlrAssistBridge bridge,
            CancellationToken ct) => bridge.SaveLinksAsync(captures, ct));
        group.MapPost("/event", (SouthCarolinaLlrAssistEvent request, SouthCarolinaLlrAssistBridge bridge) =>
        {
            bridge.Event(request.Message ?? "");
            return Results.Ok();
        });
    }
}
