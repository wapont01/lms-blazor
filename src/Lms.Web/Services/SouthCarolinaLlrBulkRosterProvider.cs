using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Lms.Application.Services;
using Microsoft.Extensions.Options;

namespace Lms.Web.Services;

/// <summary>
/// Human-assisted South Carolina LLR collector. For each last-name search (436: two-letter prefixes, whole uncommon
/// letters and digits) the admin presses Find in their
/// own browser; the LMS browser extension then walks every results page, fetches each row's details page and public
/// action history at once, and posts them to <see cref="SouthCarolinaLlrAssistBridge"/>. Completed prefixes are
/// checkpointed and reused on resume; a partly saved prefix keeps its saved pages.
/// </summary>
public sealed class SouthCarolinaLlrBulkRosterProvider(SouthCarolinaLlrAssistBridge? bridge = null,
    string? checkpointRoot = null, IReadOnlyList<string>? searches = null,
    Func<IReadOnlySet<string>?>? selectedTypes = null)
    : IBulkRosterProvider, IBulkRosterFileDownloader, IBulkRosterCheckpointProvider
{
    public static IReadOnlyList<LicenseTypeDefinition> TypeCatalog { get; } = new[]
    {
        ("Associate", false), ("Broker", false), ("Broker In Charge", false), ("Property Manager", false),
        ("Property Manager In Charge", false), ("Vacation Time Share Registrant", false), ("Real Estate Office", true),
    }.Select(type => new LicenseTypeDefinition(type.Item1, LicenseTypeDefinition.RealEstate, type.Item2)).ToArray();
    public IReadOnlyList<LicenseTypeDefinition> Types => TypeCatalog;
    public string? TypeNote => "The LLR lookup returns every type at once, so all are collected and unselected types are left out "
        + "when the roster is built (held for review). Inactive records follow their base type; Real Estate Office is the firm type.";

    private static readonly TimeSpan SessionWindow = TimeSpan.FromDays(7);
    private static readonly TimeSpan Reminder = TimeSpan.FromMinutes(3);
    private readonly IReadOnlyList<string> prefixes = searches ?? SouthCarolinaLlrLiveCapture.Prefixes;

    public static string FindMessage(string prefix, bool connected) =>
        $"South Carolina: press Find in your browser for last names starting with \"{prefix}\"; waiting for verification"
        + (connected ? "" : " (the LMS South Carolina extension has not connected yet; open "
            + SouthCarolinaLlrLiveCapture.SourcePage + " in Edge or Chrome with the extension loaded)");

    public static string LinksMessage(int total, int saved, bool starting) => starting
        ? $"South Carolina: opening {total:N0} linked record(s) no search returned ({saved:N0} saved); the extension "
            + "uses the last search session in your browser"
        : $"South Carolina: press Find in your browser for any last name (for example \"ZZ\") so the {total - saved:N0} "
            + $"remaining linked record(s) can be opened; waiting for verification";

    public bool SupportsDownload => bridge is not null;
    public BulkRosterResumePolicy ResumePolicy => new(SessionWindow, true,
        "Completed prefix searches from the same campaign are rechecked and reused for 7 days; saved pages of an "
        + "interrupted prefix are kept and the remaining pages are collected after the next Find.");
    public BulkRosterHumanVerificationPolicy HumanVerification => new(
        "The admin presses Find in their own browser once per last-name search (436 per campaign); the site's normal "
        + "reCAPTCHA check runs there. Paging, details and public actions are then collected automatically.",
        BulkRosterHumanVerification.StandardWaitPolicy, BulkRosterHumanVerification.StandardResumePolicy);
    public TimeSpan DownloadTimeout => Timeout.InfiniteTimeSpan;
    public string State => SouthCarolinaLlrLiveCapture.State;
    public string ArchiveFolder => "south-carolina-llr-bulk";
    public string ParserVersion => SouthCarolinaLlrLiveCapture.ParserVersion;
    public string Layout => "Live LLR Real Estate Commission lookup: 436 last-name searches (two-letter prefixes, whole "
        + "letters E, I, N, O, Q, U, V, X, Y and Z, and 0-9; type All) "
        + "with every licensee and office, each details page (status, dates, office, in-charge and related licensees) "
        + "and public action history; names starting with punctuation are not yet verified as covered";
    public IReadOnlyList<FloridaBulkFileDefinition> Files => SouthCarolinaLlrLiveCapture.Definitions;
    public string? RowCountUrl => null;
    public Task<long?> GetPublishedRowsAsync(IHttpClientFactory clients, CancellationToken ct) => Task.FromResult<long?>(null);

    public async Task<long> CheckFileAsync(string path, FloridaBulkFileDefinition file, CancellationToken ct,
        Action<long>? progress = null)
    {
        var archive = await SouthCarolinaLlrLiveCapture.ValidateAsync(path, ct, prefixes);
        progress?.Invoke(archive.Records.Count);
        return archive.Records.Count;
    }

    public Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateAsync(string root, CancellationToken ct,
        Action<string, long, long>? progress) => SouthCarolinaLlrLiveCapture.ValidateBulkArchiveAsync(root, ct, progress);

    public async Task<Guid> ImportAsync(IServiceProvider services, string root, CancellationToken ct,
        Action<string, long, long>? progress, Action<long>? staged)
    {
        await SouthCarolinaLlrLiveCapture.ValidateBulkArchiveAsync(root, ct, progress);
        return await services.GetRequiredService<SouthCarolinaLlrLiveCapture>().ImportAsync(
            FloridaBulkImportService.ArchiveFile(root, SouthCarolinaLlrLiveCapture.CaptureFileName), ct, staged,
            types: selectedTypes?.Invoke());
    }

    public Task<BulkRosterDownloadResult> DownloadFileAsync(HttpClient client, string path,
        FloridaBulkFileDefinition file, CancellationToken ct, Action<long, long?> progress) =>
        DownloadFileAsync(client, path, file, ct, progress, (_, _, _) => { });

    public async Task<BulkRosterDownloadResult> DownloadFileAsync(HttpClient client, string path,
        FloridaBulkFileDefinition file, CancellationToken ct, Action<long, long?> progress,
        Action<string, long, long?> recordProgress)
    {
        if (bridge is null) throw new InvalidOperationException("South Carolina assisted collection is not configured.");
        if (file != Files[0]) throw new InvalidDataException("Unknown South Carolina capture file.");
        if (File.Exists(path)) throw new IOException("South Carolina capture output already exists.");
        var root = checkpointRoot ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, "south-carolina-captures");
        Directory.CreateDirectory(root);
        await using var lease = new FileStream(Path.Combine(root, "collection.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var session = Directory.EnumerateDirectories(root)
            .Where(folder => File.Exists(Path.Combine(folder, "session.json"))
                && !File.Exists(Path.Combine(folder, "complete.json"))
                && File.GetCreationTimeUtc(Path.Combine(folder, "session.json")) >= DateTime.UtcNow - SessionWindow)
            .OrderByDescending(folder => File.GetCreationTimeUtc(Path.Combine(folder, "session.json")))
            .FirstOrDefault();
        var resumed = session is not null;
        if (session is null)
        {
            session = Path.Combine(root, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(session);
            await File.WriteAllTextAsync(Path.Combine(session, "session.json"),
                JsonSerializer.Serialize(new { parser = ParserVersion, startedAtUtc = DateTime.UtcNow }), ct);
        }

        long saved = 0;
        var attached = false;
        void Report(string message) => recordProgress(message, attached ? bridge.SavedRecords : saved, null);
        var completed = new SouthCarolinaLlrPrefix?[prefixes.Count];
        for (var index = 0; index < prefixes.Count; index++)
        {
            completed[index] = await ReadCompletedAsync(session, prefixes[index], ct);
            saved += completed[index]?.Advertised ?? 0;
        }
        var reused = completed.Count(prefix => prefix is not null);
        if (resumed)
            Report($"Resuming South Carolina campaign: {reused:N0} of {prefixes.Count:N0} prefix searches rechecked "
                + $"and reused ({saved:N0} records)");

        var totalsRoot = checkpointRoot is null ? null : Path.GetDirectoryName(Path.GetFullPath(checkpointRoot));
        var typed = new Dictionary<string, (string Type, bool HasDetails)>(StringComparer.Ordinal);
        async Task AddTypesAsync(SouthCarolinaLlrPrefix prefix)
        {
            foreach (var page in prefix.Pages)
            {
                var bytes = await File.ReadAllBytesAsync(Path.Combine(session, page.File), ct);
                foreach (var record in SouthCarolinaLlrLiveCapture.CheckPage(
                    SouthCarolinaLlrLiveCapture.ReadPage(bytes), prefix.Prefix, page.Number).Records)
                    typed[record.Row.Key] = (string.IsNullOrWhiteSpace(record.Row.Type) ? "Unknown" : record.Row.Type,
                        record.Detail is not null && record.DetailIssue is null);
            }
        }
        Task SaveTypesAsync() => totalsRoot is null ? Task.CompletedTask
            : ScrapingCollectorKit.SaveTypeTotalsAsync(totalsRoot, typed.Values, value => value.Type,
                typed.Values.Where(value => value.HasDetails), ct);
        foreach (var prefix in completed.Where(prefix => prefix is not null))
            await AddTypesAsync(prefix!);
        await SaveTypesAsync();

        IReadOnlyList<SouthCarolinaLlrLink> missingLinks = [];
        using (bridge.Attach(session, saved, Report, async records =>
        {
            foreach (var record in records)
                typed[record.Row.Key] = (string.IsNullOrWhiteSpace(record.Row.Type) ? "Unknown" : record.Row.Type,
                    record.Detail is not null && record.DetailIssue is null);
            await SaveTypesAsync();
        }))
        {
            attached = true;
            for (var index = 0; index < prefixes.Count; index++)
            {
                if (completed[index] is not null) continue;
                var prefix = prefixes[index];
                var wait = bridge.WaitForPrefixAsync(prefix, ct);
                Report(FindMessage(prefix, bridge.LastContactUtc > DateTime.UtcNow - Reminder)
                    + $" (search {index + 1:N0} of {prefixes.Count:N0})");
                while (!wait.IsCompleted)
                {
                    await Task.WhenAny(wait, Task.Delay(Reminder, ct));
                    ct.ThrowIfCancellationRequested();
                    // Re-raise the banner when nothing arrived recently: the search needs Find (again).
                    if (!wait.IsCompleted && !(bridge.LastPageUtc > DateTime.UtcNow - Reminder))
                        Report(FindMessage(prefix, bridge.LastContactUtc > DateTime.UtcNow - Reminder)
                            + (bridge.CurrentSavedPages > 0
                                ? $"; {bridge.CurrentSavedPages:N0} page(s) already saved, resuming after Find"
                                : ""));
                }
                await wait;
                completed[index] = await ReadCompletedAsync(session, prefix, ct)
                    ?? throw new InvalidDataException($"South Carolina \"{prefix}\" checkpoint is missing after completion.");
                await AddTypesAsync(completed[index]!);
                await SaveTypesAsync();
            }

            Report("South Carolina: checking every saved details page for linked records no search returned");
            var records = new List<SouthCarolinaLlrRecord>();
            var heartbeat = new ProgressHeartbeat();
            foreach (var page in completed.SelectMany(prefix => prefix!.Pages.Select(page => (prefix.Prefix, page))))
            {
                ct.ThrowIfCancellationRequested();
                var bytes = await File.ReadAllBytesAsync(Path.Combine(session, page.page.File), ct);
                records.AddRange(SouthCarolinaLlrLiveCapture.CheckPage(
                    SouthCarolinaLlrLiveCapture.ReadPage(bytes), page.Prefix, page.page.Number).Records);
                if (heartbeat.Due())
                    Report($"South Carolina: checking saved details pages for linked records ({records.Count:N0} records checked)");
            }
            missingLinks = SouthCarolinaLlrLiveCapture.MissingLinks(records);
            if (missingLinks.Count > 0)
            {
                var wait = bridge.WaitForLinksAsync(missingLinks, ct);
                Report(LinksMessage(missingLinks.Count, bridge.SavedLinks, true));
                while (!wait.IsCompleted)
                {
                    await Task.WhenAny(wait, Task.Delay(Reminder, ct));
                    ct.ThrowIfCancellationRequested();
                    // Nothing saved recently: the search session expired and the admin must press Find once.
                    if (!wait.IsCompleted && !(bridge.LastPageUtc > DateTime.UtcNow - Reminder))
                        Report(LinksMessage(missingLinks.Count, bridge.SavedLinks, false));
                }
                await wait;
            }
        }

        Report("Packaging South Carolina capture");
        SouthCarolinaLlrPrefixPage? linksEntry = null;
        if (missingLinks.Count > 0)
        {
            var bytes = await File.ReadAllBytesAsync(SouthCarolinaLlrAssistBridge.LinksPath(session), ct);
            linksEntry = new(0, SouthCarolinaLlrLiveCapture.LinksFile, bytes.LongLength,
                Convert.ToHexString(SHA256.HashData(bytes)));
        }
        var manifest = new SouthCarolinaLlrManifest(DateTime.UtcNow, completed.Select(prefix => prefix!).ToArray(), linksEntry);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var zip = ZipFile.Open(temporary, ZipArchiveMode.Create))
            {
                foreach (var page in manifest.Prefixes.SelectMany(prefix => prefix.Pages))
                {
                    ct.ThrowIfCancellationRequested();
                    zip.CreateEntryFromFile(Path.Combine(session, page.File), page.File);
                }
                if (linksEntry is not null)
                    zip.CreateEntryFromFile(SouthCarolinaLlrAssistBridge.LinksPath(session), linksEntry.File);
                await using var stream = zip.CreateEntry("manifest.json").Open();
                await JsonSerializer.SerializeAsync(stream, manifest, cancellationToken: ct);
            }
            Report("Validating the packaged South Carolina capture");
            var archive = await SouthCarolinaLlrLiveCapture.ValidateAsync(temporary, ct, prefixes);
            File.Move(temporary, path);
            await File.WriteAllTextAsync(Path.Combine(session, "complete.json"),
                JsonSerializer.Serialize(new { completedAtUtc = DateTime.UtcNow }), CancellationToken.None);
            var held = archive.Records.Count(record => record.HoldReason is not null);
            var deferred = archive.Records.Count(record => record.DetailIssue is not null);
            Report($"South Carolina capture complete: {archive.Records.Count:N0} licensees and offices from "
                + $"{prefixes.Count:N0} searches and {missingLinks.Count:N0} linked record(s) no search returned; "
                + $"{archive.CollapsedRepeats:N0} cross-search repeats collapsed, "
                + $"{deferred:N0} with details deferred for review, {held:N0} held for review");
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
        var length = new FileInfo(path).Length;
        progress(length, length);
        return new(length, null, null);
    }

    // A completed prefix is reused only when every recorded page still matches its hash.
    private static async Task<SouthCarolinaLlrPrefix?> ReadCompletedAsync(string session, string prefix, CancellationToken ct)
    {
        var file = SouthCarolinaLlrAssistBridge.CompleteFile(session, prefix);
        if (!File.Exists(file)) return null;
        try
        {
            var completed = JsonSerializer.Deserialize<SouthCarolinaLlrPrefix>(await File.ReadAllTextAsync(file, ct));
            if (completed is not null && completed.Prefix == prefix
                && completed.Pages.Length == SouthCarolinaLlrLiveCapture.ExpectedPages(completed.Advertised))
            {
                var valid = true;
                foreach (var page in completed.Pages)
                {
                    var pageFile = Path.Combine(session, page.File);
                    if (!File.Exists(pageFile)
                        || Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(pageFile, ct))) != page.Sha256)
                    {
                        valid = false;
                        break;
                    }
                }
                if (valid) return completed;
            }
        }
        catch (JsonException) { }
        Directory.Delete(SouthCarolinaLlrAssistBridge.Folder(session, prefix), true);
        return null;
    }
}

public sealed class SouthCarolinaBulkCollectionOptions : FloridaBulkCollectionOptions;
public sealed class SouthCarolinaBulkCollectionService(IServiceScopeFactory scopes, IHttpClientFactory clients,
    IHostApplicationLifetime lifetime, IWebHostEnvironment environment, IOptions<SouthCarolinaBulkCollectionOptions> options,
    ILogger<SouthCarolinaBulkCollectionService> logger, SouthCarolinaLlrAssistBridge bridge,
    BulkCollectionScheduleStore? schedules = null, LicenseTypeSelection? typeSelection = null)
    : BulkCollectionService(scopes, clients, lifetime, environment, options.Value, logger,
        new SouthCarolinaLlrBulkRosterProvider(bridge, Path.Combine(environment.ContentRootPath,
            string.IsNullOrWhiteSpace(options.Value.ArchiveDirectory)
                ? Path.Combine("App_Data", "south-carolina-llr-bulk") : options.Value.ArchiveDirectory, "checkpoints"),
            selectedTypes: () => typeSelection?.Selected("South Carolina", SouthCarolinaLlrBulkRosterProvider.TypeCatalog)),
        schedules);
