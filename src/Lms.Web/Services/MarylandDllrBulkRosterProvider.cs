using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lms.Application.Services;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;

namespace Lms.Web.Services;

/// <summary>
/// The Maryland public query in the collector browser. <see cref="SearchAsync"/> waits for the administrator's normal
/// reCAPTCHA completion and then presses Search; <see cref="NextAsync"/> presses the site's own "Next 50" button.
/// </summary>
public interface IMarylandDllrBrowser : IAsyncDisposable
{
    Task<string> SearchAsync(string lastName, Action<string> report, CancellationToken ct);
    Task<string> NextAsync(CancellationToken ct);
}

/// <summary>
/// Live Maryland Real Estate Commission collector: 26 human-verified last-name searches (A-Z prefix) cover
/// every active licensee, then 5 trade-name searches cross-check the roster and add only licenses the name searches
/// missed. Each search is walked to its last "Next 50" page; a completed letter is checkpointed and reused on
/// resume, while an interrupted letter is searched again from page 1 so no page mixes two result sessions.
/// </summary>
public sealed class MarylandDllrBulkRosterProvider(string? checkpointRoot = null,
    Func<string, CancellationToken, Task<IMarylandDllrBrowser>>? browsers = null,
    IReadOnlyList<string>? searches = null, TimeSpan? networkBackoff = null,
    Func<IReadOnlySet<string>?>? selectedTypes = null)
    : IBulkRosterProvider, IBulkRosterFileDownloader, IBulkRosterCheckpointProvider
{
    public static IReadOnlyList<LicenseTypeDefinition> TypeCatalog { get; } =
        new[] { "Salesperson", "Associate Broker", "Broker" }
            .Select(type => new LicenseTypeDefinition(type, LicenseTypeDefinition.RealEstate)).ToArray();
    public IReadOnlyList<LicenseTypeDefinition> Types => TypeCatalog;
    public string? TypeNote => "Maryland's public search lists every type together, so all are collected and unselected types "
        + "are left out when the roster is built (held for review). Firms are built from brokers' trade names, so clearing "
        + "Broker also removes the firms.";

    private const int LetterAttempts = 3;
    private const int NetworkWaits = 20;
    private static readonly TimeSpan Pacing = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan SessionWindow = TimeSpan.FromDays(7);
    private readonly IReadOnlyList<string> lastNames = searches ?? MarylandDllrLiveCapture.Searches;

    public static string VerificationMessage(string search) =>
        $"Maryland: complete the normal verification (\"I'm not a robot\") for "
        + (MarylandDllrLiveCapture.IsTrade(search)
            ? $"trade names containing \"{MarylandDllrLiveCapture.SearchTerm(search)}\" "
            : $"last names starting with \"{search}\" ")
        + "in the collector browser; do not press Search. Collection resumes automatically";

    public BulkRosterResumePolicy ResumePolicy => new(SessionWindow, true,
        "Completed searches from the same campaign are rechecked and reused for 7 days; an interrupted search "
        + "is searched again from its first page.");
    public BulkRosterHumanVerificationPolicy HumanVerification => new(
        "The Maryland public query requires its normal reCAPTCHA before each search (26 last-name and 5 trade-name searches per campaign).",
        BulkRosterHumanVerification.StandardWaitPolicy, BulkRosterHumanVerification.StandardResumePolicy);
    public TimeSpan DownloadTimeout => Timeout.InfiniteTimeSpan;
    public string State => MarylandDllrLiveCapture.State;
    public string ArchiveFolder => "maryland-dllr-bulk";
    public string ParserVersion => MarylandDllrLiveCapture.ParserVersion;
    public string Layout => "Live MREC public query; every active salesperson, associate broker and broker from A-Z "
        + "last-name searches, cross-checked by trade-name searches, with trade name, office address, expiration, manager/team-leader flags and practice notices";
    public IReadOnlyList<FloridaBulkFileDefinition> Files => MarylandDllrLiveCapture.Definitions;
    public string? RowCountUrl => null;
    public Task<long?> GetPublishedRowsAsync(IHttpClientFactory clients, CancellationToken ct) => Task.FromResult<long?>(null);

    public async Task<long> CheckFileAsync(string path, FloridaBulkFileDefinition file, CancellationToken ct,
        Action<long>? progress = null)
    {
        var archive = await MarylandDllrLiveCapture.ValidateAsync(path, ct, lastNames);
        progress?.Invoke(archive.Records.Count);
        return archive.Records.Count;
    }

    public Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateAsync(string root, CancellationToken ct,
        Action<string, long, long>? progress) => MarylandDllrLiveCapture.ValidateBulkArchiveAsync(root, ct, progress);

    public async Task<Guid> ImportAsync(IServiceProvider services, string root, CancellationToken ct,
        Action<string, long, long>? progress, Action<long>? staged)
    {
        await MarylandDllrLiveCapture.ValidateBulkArchiveAsync(root, ct, progress);
        return await services.GetRequiredService<MarylandDllrLiveCapture>().ImportAsync(
            FloridaBulkImportService.ArchiveFile(root, MarylandDllrLiveCapture.CaptureFileName), ct, staged,
            types: selectedTypes?.Invoke());
    }

    public Task<BulkRosterDownloadResult> DownloadFileAsync(HttpClient client, string path,
        FloridaBulkFileDefinition file, CancellationToken ct, Action<long, long?> progress) =>
        DownloadFileAsync(client, path, file, ct, progress, (_, _, _) => { });

    public async Task<BulkRosterDownloadResult> DownloadFileAsync(HttpClient client, string path,
        FloridaBulkFileDefinition file, CancellationToken ct, Action<long, long?> progress,
        Action<string, long, long?> recordProgress)
    {
        if (file != Files[0]) throw new InvalidDataException("Unknown Maryland capture file.");
        if (File.Exists(path)) throw new IOException("Maryland capture output already exists.");
        var root = checkpointRoot ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, "maryland-captures");
        Directory.CreateDirectory(root);
        await using var lease = new FileStream(Path.Combine(root, "collection.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var session = Directory.EnumerateDirectories(root)
            .Where(folder => File.Exists(Path.Combine(folder, "session.json"))
                && !File.Exists(Path.Combine(folder, "complete.json"))
                && File.GetCreationTimeUtc(Path.Combine(folder, "session.json")) >= DateTime.UtcNow - SessionWindow)
            .OrderByDescending(folder => File.GetCreationTimeUtc(Path.Combine(folder, "session.json")))
            .FirstOrDefault();
        if (session is null)
        {
            session = Path.Combine(root, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(session);
            await File.WriteAllTextAsync(Path.Combine(session, "session.json"),
                JsonSerializer.Serialize(new { parser = ParserVersion, startedAtUtc = DateTime.UtcNow }), ct);
        }
        else recordProgress("Resuming Maryland campaign; completed searches are rechecked and reused", 0, null);

        var run = new Run(session, lastNames, recordProgress, ct)
        {
            NetworkBackoff = networkBackoff ?? TimeSpan.FromSeconds(30),
            OpenBrowser = token => (browsers ?? MarylandDllrCollectorBrowser.OpenAsync)(
                Path.Combine(root, "browser-profile"), token)
        };
        await using (run)
        {
            var completed = new List<MarylandDllrSearch>();
            foreach (var lastName in lastNames)
                completed.Add(await run.SearchAsync(lastName, completed.Count));
            await run.CloseBrowserAsync();

            run.Report("Packaging Maryland capture");
            var manifest = new MarylandDllrManifest(DateTime.UtcNow, completed.ToArray());
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var zip = ZipFile.Open(temporary, ZipArchiveMode.Create))
                {
                    foreach (var page in completed.SelectMany(search => search.Pages))
                    {
                        ct.ThrowIfCancellationRequested();
                        zip.CreateEntryFromFile(Path.Combine(session, page.File), page.File);
                    }
                    await using var stream = zip.CreateEntry("manifest.json").Open();
                    await JsonSerializer.SerializeAsync(stream, manifest, cancellationToken: ct);
                }
                run.Report("Validating the packaged Maryland capture");
                var archive = await MarylandDllrLiveCapture.ValidateAsync(temporary, ct, lastNames);
                File.Move(temporary, path);
                await File.WriteAllTextAsync(Path.Combine(session, "complete.json"),
                    JsonSerializer.Serialize(new { completedAtUtc = DateTime.UtcNow }), CancellationToken.None);
                var held = archive.Records.Count(record => record.HoldReason is not null);
                run.Report($"Maryland capture complete: {archive.Records.Count:N0} active licensees from "
                    + $"{lastNames.Count} searches; {archive.CollapsedRepeats:N0} cross-search repeats collapsed, "
                    + $"{archive.CrossCheckAdded:N0} added only by the trade-name cross-check, "
                    + $"{held:N0} held for review");
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }
        var length = new FileInfo(path).Length;
        progress(length, length);
        return new(length, null, null);
    }

    private sealed class Run(string session, IReadOnlyList<string> lastNames, Action<string, long, long?> report,
        CancellationToken ct) : IAsyncDisposable
    {
        private IMarylandDllrBrowser? browser;
        private DateTime lastRequestUtc = DateTime.MinValue;
        private DateTime? pagingStartedUtc;
        private int pagesFetched;
        private int networkWaits;
        private long saved;
        private string? lastPage;
        private string? retryNote;
        public required Func<CancellationToken, Task<IMarylandDllrBrowser>> OpenBrowser { get; init; }
        public TimeSpan NetworkBackoff { get; init; } = TimeSpan.FromSeconds(30);

        public void Report(string message) => report(message, saved, null);

        public async Task CloseBrowserAsync()
        {
            if (browser is not null) await browser.DisposeAsync();
            browser = null;
        }

        public ValueTask DisposeAsync() => new(CloseBrowserAsync());

        public async Task<MarylandDllrSearch> SearchAsync(string lastName, int done)
        {
            var position = $"{done + 1}/{lastNames.Count}";
            var meta = Path.Combine(session, "searches", MarylandDllrLiveCapture.FolderName(lastName) + ".json");
            var label = MarylandDllrLiveCapture.Describe(lastName);
            var reused = await LoadAsync(meta);
            if (reused is not null && await ReusableAsync(reused, lastName))
            {
                saved += reused.Advertised;
                Report($"Maryland {label} ({position}): reusing {reused.Advertised:N0} saved licensees "
                    + $"in {reused.Pages.Length:N0} page(s)");
                return reused;
            }

            for (var attempt = 1; ; attempt++)
            {
                var folder = Path.Combine(session, "pages", MarylandDllrLiveCapture.FolderName(lastName));
                if (Directory.Exists(folder)) Directory.Delete(folder, true);
                try
                {
                    var search = await WalkAsync(lastName, position);
                    Directory.CreateDirectory(Path.GetDirectoryName(meta)!);
                    await File.WriteAllTextAsync(meta + ".tmp", JsonSerializer.Serialize(search), ct);
                    await ScrapingCollectorKit.ReplaceAtomicallyAsync(meta + ".tmp", meta, ct);
                    saved += search.Advertised;
                    retryNote = null;
                    Report($"Maryland {label} ({position}) complete: {search.Advertised:N0} licensees in "
                        + $"{search.Pages.Length:N0} page(s); {saved:N0} saved in total");
                    return search;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested
                    && ex is InvalidDataException or PlaywrightException or TimeoutException)
                {
                    await KeepEvidenceAsync(lastName, attempt, ex);
                    await CloseBrowserAsync();
                    // A dropped connection (DNS, reset, offline) says nothing about the results; wait it out with
                    // bounded backoff instead of spending one of the search's attempts.
                    if (ex is PlaywrightException && ex.Message.Contains("net::ERR_", StringComparison.Ordinal)
                        && networkWaits < NetworkWaits)
                    {
                        networkWaits++;
                        attempt--;
                        var delay = TimeSpan.FromTicks(Math.Min(TimeSpan.FromMinutes(5).Ticks,
                            NetworkBackoff.Ticks << Math.Min(networkWaits - 1, 4)));
                        Report($"Maryland {label}: network unavailable ({ex.Message.Split('\n')[0].Trim()}); waiting "
                            + $"{delay.TotalSeconds:N0}s before searching again (network wait {networkWaits}/{NetworkWaits})");
                        await Task.Delay(delay, ct);
                        continue;
                    }
                    if (attempt >= LetterAttempts)
                        throw new InvalidDataException(
                            $"Maryland {label} failed after {LetterAttempts} attempts: {ex.Message}", ex);
                    // A shifted or broken result walk cannot be patched page by page; search the letter again.
                    retryNote = $"attempt {attempt + 1}/{LetterAttempts} after: {ex.Message}";
                    Report($"Maryland {label}: {ex.Message}; reopening the collector browser and retrying "
                        + $"the search from page 1 ({attempt}/{LetterAttempts - 1})");
                }
            }
        }

        /// <summary>Keeps the page that broke a letter walk and why, since the letter folder is cleared on retry.</summary>
        private async Task KeepEvidenceAsync(string lastName, int attempt, Exception ex)
        {
            var folder = Path.Combine(session, "failures");
            Directory.CreateDirectory(folder);
            var name = $"{MarylandDllrLiveCapture.FolderName(lastName)}-attempt{attempt}";
            if (lastPage is not null)
                await File.WriteAllTextAsync(Path.Combine(folder, name + ".html"), lastPage, CancellationToken.None);
            await File.AppendAllTextAsync(Path.Combine(folder, "retries.log"),
                $"{DateTime.UtcNow:O}\t{name}\t{ex.GetType().Name}\t{ex.Message.ReplaceLineEndings(" ")}{Environment.NewLine}",
                CancellationToken.None);
        }

        private async Task<MarylandDllrSearch> WalkAsync(string lastName, string position)
        {
            browser ??= await OpenBrowser(ct);
            lastPage = null;
            var html = await browser.SearchAsync(lastName,
                message => Report(retryNote is null ? message : $"{message} (search restarted, {retryNote})"), ct);
            var pages = new List<MarylandDllrPage>();
            var numbers = new HashSet<string>(StringComparer.Ordinal);
            int? advertised = null;
            while (true)
            {
                var number = pages.Count + 1;
                html = MarylandDllrLiveCapture.Scrub(html);
                lastPage = html;
                var parsed = MarylandDllrLiveCapture.ParsePage(html);
                MarylandDllrLiveCapture.CheckPage(parsed, lastName, number, advertised);
                advertised ??= parsed.Advertised;
                foreach (var row in parsed.Rows)
                    if (!numbers.Add(MarylandDllrLiveCapture.PagingKey(lastName, row)))
                        throw new InvalidDataException(
                            $"registration {row.RegistrationNumber} ({row.Category}) appeared twice; results shifted while paging");
                var file = MarylandDllrLiveCapture.PageFile(lastName, number);
                var target = Path.Combine(session, file);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                var bytes = new UTF8Encoding(false).GetBytes(html);
                await File.WriteAllBytesAsync(target + ".tmp", bytes, ct);
                await ScrapingCollectorKit.ReplaceAtomicallyAsync(target + ".tmp", target, ct);
                pages.Add(new(number, parsed.ResultsIndex, parsed.Rows.Count, parsed.HasNext, file, bytes.LongLength,
                    Convert.ToHexString(SHA256.HashData(bytes))));
                var total = MarylandDllrLiveCapture.ExpectedPages(parsed.Advertised);
                Report($"Maryland {MarylandDllrLiveCapture.Describe(lastName)} ({position}): page {number:N0}/{total:N0}, "
                    + $"{numbers.Count:N0} of {parsed.Advertised:N0} licensees; {saved + numbers.Count:N0} saved in total"
                    + TimeLeft(total - number));
                if (!parsed.HasNext) return new(lastName, parsed.Advertised, pages.ToArray());
                var wait = lastRequestUtc + Pacing - DateTime.UtcNow;
                if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);
                lastRequestUtc = DateTime.UtcNow;
                pagingStartedUtc ??= DateTime.UtcNow;
                html = await browser.NextAsync(ct);
                pagesFetched++;
            }
        }

        private string TimeLeft(int pages)
        {
            if (pages <= 0 || pagingStartedUtc is not { } started || pagesFetched < 5) return "";
            var left = (DateTime.UtcNow - started) / pagesFetched * pages;
            return left < TimeSpan.FromMinutes(1) ? "; under a minute left for this search"
                : $"; about {Math.Ceiling(left.TotalMinutes):N0} min left for this search";
        }

        private async Task<MarylandDllrSearch?> LoadAsync(string path)
        {
            if (!File.Exists(path)) return null;
            try { return JsonSerializer.Deserialize<MarylandDllrSearch>(await File.ReadAllTextAsync(path, ct)); }
            catch (JsonException) { return null; }
        }

        private async Task<bool> ReusableAsync(MarylandDllrSearch search, string lastName)
        {
            if (search.LastName != lastName || search.Pages.Length != Math.Max(1, MarylandDllrLiveCapture.ExpectedPages(search.Advertised)))
                return false;
            var numbers = new HashSet<string>(StringComparer.Ordinal);
            foreach (var page in search.Pages)
            {
                var path = Path.Combine(session, page.File);
                if (page.File != MarylandDllrLiveCapture.PageFile(lastName, page.Number) || !File.Exists(path)) return false;
                var bytes = await File.ReadAllBytesAsync(path, ct);
                if (bytes.LongLength != page.Bytes || Convert.ToHexString(SHA256.HashData(bytes)) != page.Sha256) return false;
                try
                {
                    var parsed = MarylandDllrLiveCapture.ParsePage(Encoding.UTF8.GetString(bytes));
                    MarylandDllrLiveCapture.CheckPage(parsed, lastName, page.Number, search.Advertised);
                    if (!parsed.Rows.All(row => numbers.Add(MarylandDllrLiveCapture.PagingKey(lastName, row)))) return false;
                }
                catch (InvalidDataException) { return false; }
            }
            return true;
        }
    }
}

/// <summary>Drives the public personal-name query in the collector browser exactly as an administrator would.</summary>
public sealed class MarylandDllrCollectorBrowser : IMarylandDllrBrowser
{
    private const string TokenScript =
        "() => (window.grecaptcha && grecaptcha.getResponse) ? (grecaptcha.getResponse() || '') : ''";
    private const string ResultsTitle = "Results for Active Licensed Real Estate";
    private const float NavigationTimeout = 120_000;
    private readonly IPlaywright playwright;
    private readonly CollectorBrowser browser;
    private IPage page;

    private MarylandDllrCollectorBrowser(IPlaywright playwright, CollectorBrowser browser, IPage page)
    {
        this.playwright = playwright;
        this.browser = browser;
        this.page = page;
    }

    public static async Task<IMarylandDllrBrowser> OpenAsync(string profileRoot, CancellationToken ct)
    {
        var playwright = await Playwright.CreateAsync();
        try
        {
            var browser = await CollectorBrowser.OpenAsync(playwright, profileRoot, ct);
            var page = browser.Context.Pages.FirstOrDefault(value => !value.IsClosed)
                ?? await browser.Context.NewPageAsync();
            return new MarylandDllrCollectorBrowser(playwright, browser, page);
        }
        catch
        {
            playwright.Dispose();
            throw;
        }
    }

    public async Task<string> SearchAsync(string lastName, Action<string> report, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (page.IsClosed) page = await browser.Context.NewPageAsync();
            var field = $"input[name={MarylandDllrLiveCapture.SearchField(lastName)}]";
            var term = MarylandDllrLiveCapture.SearchTerm(lastName);
            await page.GotoAsync(MarylandDllrLiveCapture.SearchUrl(lastName), new PageGotoOptions
            {
                WaitUntil = WaitUntilState.DOMContentLoaded,
                Timeout = NavigationTimeout
            });
            await page.FillAsync(field, term);
            await page.BringToFrontAsync();
            report(MarylandDllrBulkRosterProvider.VerificationMessage(lastName));
            while (!page.IsClosed)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    // An administrator who presses Search anyway still produces a valid first page.
                    if (await page.Locator("h3.title", new() { HasTextString = ResultsTitle }).CountAsync() > 0)
                        return await page.ContentAsync();
                    var token = await page.EvaluateAsync<string>(TokenScript);
                    if (!string.IsNullOrEmpty(token))
                    {
                        await page.FillAsync(field, term);
                        await page.RunAndWaitForNavigationAsync(() => page.ClickAsync("#search-btn"),
                            new PageRunAndWaitForNavigationOptions { Timeout = NavigationTimeout });
                        await page.WaitForLoadStateAsync(LoadState.DOMContentLoaded);
                        return await page.ContentAsync();
                    }
                }
                catch (PlaywrightException) when (!page.IsClosed)
                {
                    // The page was navigating while it was being read; look again.
                }
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
            }
        }
    }

    public async Task<string> NextAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var next = page.Locator("input[type=submit][value=' Next 50 ']");
        if (await next.CountAsync() != 1) throw new InvalidDataException("the results page has no Next 50 button");
        await page.RunAndWaitForNavigationAsync(() => next.ClickAsync(),
            new PageRunAndWaitForNavigationOptions { Timeout = NavigationTimeout });
        await page.WaitForLoadStateAsync(LoadState.DOMContentLoaded);
        return await page.ContentAsync();
    }

    public async ValueTask DisposeAsync()
    {
        try { await browser.DisposeAsync(); }
        finally { playwright.Dispose(); }
    }
}

public sealed class MarylandBulkCollectionOptions : FloridaBulkCollectionOptions;

public sealed class MarylandBulkCollectionService(
    IServiceScopeFactory scopes, IHttpClientFactory clients, IHostApplicationLifetime lifetime,
    IWebHostEnvironment environment, IOptions<MarylandBulkCollectionOptions> options,
    ILogger<MarylandBulkCollectionService> logger, BulkCollectionScheduleStore? schedules = null,
    Func<string, CancellationToken, Task<IMarylandDllrBrowser>>? browsers = null,
    LicenseTypeSelection? typeSelection = null)
    : BulkCollectionService(scopes, clients, lifetime, environment, options.Value, logger,
        new MarylandDllrBulkRosterProvider(Path.Combine(environment.ContentRootPath,
            string.IsNullOrWhiteSpace(options.Value.ArchiveDirectory)
                ? Path.Combine("App_Data", "maryland-dllr-bulk") : options.Value.ArchiveDirectory, "checkpoints"),
            browsers, selectedTypes: () => typeSelection?.Selected("Maryland", MarylandDllrBulkRosterProvider.TypeCatalog)),
        schedules);
