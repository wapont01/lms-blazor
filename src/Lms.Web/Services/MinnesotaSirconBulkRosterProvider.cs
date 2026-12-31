using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lms.Application.Services;
using Microsoft.Playwright;
using Microsoft.Extensions.Options;

namespace Lms.Web.Services;

public sealed class MinnesotaSirconBulkRosterProvider(string? checkpointRoot = null,
    EgressIpRotator? egressIpRotator = null, Func<IReadOnlySet<string>?>? selectedTypes = null)
    : IBulkRosterProvider, IBulkRosterFileDownloader, IBulkRosterCheckpointProvider,
        IBulkRosterRecoveryPolicy
{
    private const int MaximumRows = 200;
    internal const int UnknownTotal = -1;
    private static readonly int[] PageSizes = [20, 10];
    private const int PartitionQueryAttempts = 4;
    private const int OutagesBeforeEgressFailover = 2;
    private const int MaximumPrefixLength = 8;
    private static readonly TimeSpan PartitionQueryPacing = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan DetailPacing = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan NavigationTimeout = TimeSpan.FromSeconds(75);
    private static readonly TimeSpan SourceUnavailableRetryDelay = TimeSpan.FromMinutes(15);
    private const string BrowserProfileResetMarker = "browser-profile-reset.pending";
    private const string LetterPrefixes = "ABCDEFGHIJKLMNOPQRSTUVWXYZ";
    private const string NumericPrefixes = "0123456789";
    private const string NamePunctuation = "'-.";
    private static readonly Regex ResultRange = new(
        @"Displaying\s+(\d+)\s*-\s*(\d+)\s*\(of\s+(\d+)\s+matching records\)",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2));
    private static readonly Uri SourceUri = new(MinnesotaPulseBulkImportService.SourcePage);

    public sealed record Scope(string Name, string Value, string EntityType);
    public sealed record Listing(string EntityId, string Name, string DetailUrl, string Fingerprint,
        string? LicenseNumber = null, string[]? LicenseNumbers = null);
    public sealed record PartitionCheckpoint(string Scope, string EntityType, string Prefix, int ReportedTotal,
        Listing[] Rows, DateTimeOffset CapturedAtUtc, string[]? Children = null);
    private sealed record PartitionResult(int ReportedTotal, Listing[] Rows);
    internal sealed class PrefixUnavailableException(BulkRosterSourceException error, bool afterFirstPage = false)
        : BulkRosterSourceException(error.Message, HttpStatusCode.ServiceUnavailable, error.RetryAfterUtc)
    {
        public bool AfterFirstPage { get; } = afterFirstPage;
    }
    internal static IReadOnlyList<int> PageSizeFallbacks => PageSizes;

    public BulkRosterResumePolicy ResumePolicy => new(
        TimeSpan.FromHours(24), true,
        "Sircon prefix splits, completed partitions, and validated details survive retries in the same campaign.");
    public TimeSpan MaximumScheduledRecoveryWait => TimeSpan.FromMinutes(2);
    public bool SupportsDownload => true;
    public TimeSpan DownloadTimeout => TimeSpan.FromDays(30);
    public string State => MinnesotaPulseBulkImportService.State;
    public string ArchiveFolder => "minnesota-pulse-bulk";
    public string ParserVersion => MinnesotaPulseBulkImportService.ParserVersion;
    public string Layout =>
        "Sircon adaptive prefix capture: real-estate individuals and firms, 200-row cap splitting, exact profile details";
    public IReadOnlyList<FloridaBulkFileDefinition> Files => MinnesotaPulseBulkImportService.Definitions;
    public IReadOnlyList<LicenseTypeDefinition> Types { get; } = RequiredRealEstateScopes
        .Select(scope => new LicenseTypeDefinition(scope.Name, LicenseTypeDefinition.RealEstate, scope.EntityType == "AG"))
        .ToArray();
    public string? TypeNote => "Sircon is searched one license type at a time, so only the selected types are collected; "
        + "saved partitions of skipped types are ignored and the partial roster is held for review.";
    public string? RowCountUrl => null;
    public Task<long?> GetPublishedRowsAsync(IHttpClientFactory clients, CancellationToken ct) =>
        Task.FromResult<long?>(null);

    public Task<long> CheckFileAsync(string path, FloridaBulkFileDefinition file, CancellationToken ct,
        Action<long>? progress = null)
    {
        if (file != Files[0]) throw new InvalidDataException("Unknown Minnesota capture file.");
        var count = MinnesotaPulseBulkImportService.CheckFile(path, ct);
        progress?.Invoke(count);
        return Task.FromResult(count);
    }

    public Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateAsync(string root, CancellationToken ct,
        Action<string, long, long>? progress) =>
        MinnesotaPulseBulkImportService.ValidateArchiveAsync(root, ct, progress);

    public Task<Guid> ImportAsync(IServiceProvider services, string root, CancellationToken ct,
        Action<string, long, long>? progress, Action<long>? staged) =>
        services.GetRequiredService<MinnesotaPulseBulkImportService>()
            .ImportArchiveAsync(root, ct, progress, staged);

    public Task<BulkRosterDownloadResult> DownloadFileAsync(HttpClient client, string path,
        FloridaBulkFileDefinition file, CancellationToken ct, Action<long, long?> progress) =>
        DownloadFileAsync(client, path, file, ct, progress, (_, _, _) => { });

    public async Task<BulkRosterDownloadResult> DownloadFileAsync(HttpClient client, string path,
        FloridaBulkFileDefinition file, CancellationToken ct, Action<long, long?> progress,
        Action<string, long, long?> recordProgress)
    {
        if (checkpointRoot is not null)
            await ClearPendingBrowserProfileResetAsync(checkpointRoot, ct, recordProgress);
        try
        {
            return await DownloadFileCoreAsync(client, path, file, ct, progress, recordProgress);
        }
        catch (BulkRosterSourceException error) when (error.StopRetryingCurrentRun)
        {
            if (checkpointRoot is not null)
            {
                try
                {
                    await ResetBrowserProfileAfterSourceDenialAsync(checkpointRoot, ct);
                    recordProgress("Minnesota Sircon browser profile reset; roster checkpoints retained.",
                        -1, null);
                }
                catch (Exception resetError) when (resetError is IOException or UnauthorizedAccessException)
                {
                    recordProgress("Minnesota Sircon browser profile reset is pending for the next resume: "
                        + resetError.Message, -1, null);
                }
            }
            throw;
        }
    }

    private async Task<BulkRosterDownloadResult> DownloadFileCoreAsync(HttpClient client, string path,
        FloridaBulkFileDefinition file, CancellationToken ct, Action<long, long?> progress,
        Action<string, long, long?> recordProgress)
    {
        if (file != Files[0]) throw new InvalidDataException("Unknown Minnesota capture file.");
        if (File.Exists(path)) throw new IOException("Minnesota capture output already exists.");

        FileStream? lease = null;
        if (checkpointRoot is not null)
        {
            Directory.CreateDirectory(checkpointRoot);
            lease = new FileStream(Path.Combine(checkpointRoot, "collection.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        await using var checkpointLease = lease;
        var root = checkpointRoot ?? Path.Combine(Path.GetTempPath(),
            "lms-minnesota-sircon-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var campaignStartedAt = await ScrapingCollectorKit.BeginCombinedCampaignAsync(root, State, ct);
        var reuseSince = campaignStartedAt - ResumePolicy.FreshnessWindow;

        using var playwright = await Playwright.CreateAsync();
        var profileRoot = Path.Combine(root, "browser-profile");
        await using var browser = await CollectorBrowser.OpenAsync(playwright, profileRoot, ct);
        var page = browser.Context.Pages.FirstOrDefault(item => !item.IsClosed)
            ?? await browser.Context.NewPageAsync();
        page.SetDefaultTimeout(45_000);

        var profiles = new Dictionary<string, MinnesotaPulseBulkImportService.Profile>(
            StringComparer.Ordinal);
        var warnings = new List<string>();
        var pendingValidation = new Dictionary<string, (Scope Scope, Listing Row)>(StringComparer.Ordinal);
        var failover = new EgressFailover(egressIpRotator,
            message => recordProgress(message, profiles.Count + pendingValidation.Count, null))
        {
            ClearSessionAsync = () => browser.Context.ClearCookiesAsync()
        };
        var scopes = await DiscoverScopesAsync(page, ct, recordProgress, root);
        if (selectedTypes?.Invoke() is { } chosen)
        {
            scopes = scopes.Where(scope => chosen.Contains(scope.Name)).ToArray();
            warnings.Add("Partial collection: only " + string.Join(", ", chosen.Order(StringComparer.Ordinal))
                + " were collected; other license types are not part of this roster.");
            recordProgress($"Minnesota Sircon: collecting only the {scopes.Count:N0} selected license type(s)",
                0, null);
            if (scopes.Count == 0)
                throw new InvalidDataException("No Minnesota license type is selected for collection.");
        }
        if (scopes.Count == 0)
            throw new InvalidDataException("Minnesota Sircon exposed no real-estate license categories.");
        var typeTotals = await LoadTypeProgressAsync(root, ct);
        var partitionsRoot = Path.Combine(root, "sircon-partitions");
        var detailRoot = Path.Combine(root, "details");
        Directory.CreateDirectory(partitionsRoot);
        Directory.CreateDirectory(detailRoot);
        using var checkpointIndex = checkpointRoot is null ? null : new CollectorCheckpointIndex(root,
            message => recordProgress($"Minnesota Sircon: {message}", profiles.Count + pendingValidation.Count, null));

        BulkRosterSourceException? unresolvedPrefix = null;
        var consecutiveFailures = 0;
        foreach (var scope in scopes)
        {
            ct.ThrowIfCancellationRequested();
            var scopeRows = new Dictionary<string, Listing>(StringComparer.Ordinal);
            var initialPrefixes = InitialPrefixes(scope.EntityType);
            var queue = new Stack<string>(initialPrefixes.Reverse().Select(letter => letter.ToString()));
            var resolved = 0;
            var reused = 0;
            var visited = 0;
            var partitionHeartbeat = new ProgressHeartbeat();
            var rejectedSplits = new List<string>();
            recordProgress($"Minnesota Sircon {scope.Name}: starting listing checkpoint walk",
                profiles.Count + pendingValidation.Count, null);
            while (queue.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var prefix = queue.Pop();
                if (partitionHeartbeat.Due())
                    recordProgress($"Minnesota Sircon {scope.Name}: {visited:N0} listing prefixes inspected, "
                        + $"{reused:N0} completed partitions reused; {queue.Count + 1:N0} queued",
                        profiles.Count + pendingValidation.Count, null);
                visited++;
                var checkpointPath = PartitionPath(partitionsRoot, scope, prefix);
                var checkpoint = await ScrapingCollectorKit.LoadJsonAsync<PartitionCheckpoint>(
                    checkpointPath, ct, checkpointIndex);
                if (IsReusablePartition(checkpoint, scope, prefix, reuseSince) && checkpoint is not null)
                {
                    if (checkpoint.Children is { } children)
                    {
                        if (checkpoint.ReportedTotal == UnknownTotal) rejectedSplits.Add(prefix);
                        foreach (var child in children.Reverse()) queue.Push(child);
                        continue;
                    }
                    foreach (var row in checkpoint.Rows) scopeRows.TryAdd(row.EntityId, row);
                    resolved++;
                    reused++;
                    // Resume missing work first. Revalidate saved pairs before publishing, not on every restart.
                    foreach (var row in checkpoint.Rows)
                    {
                        if (profiles.ContainsKey(row.EntityId) || pendingValidation.ContainsKey(row.EntityId))
                            continue;
                        if (File.Exists(DetailPath(detailRoot, row.EntityId)))
                            pendingValidation.Add(row.EntityId, (scope, row));
                        else
                            await CollectListingDetailsAsync(browser.Context, detailRoot, scope,
                                [row], profiles, warnings, failover, ct, recordProgress, pendingValidation.Count);
                    }
                    continue;
                }

                recordProgress($"Minnesota Sircon {scope.Name}: querying name prefix {prefix}",
                    profiles.Count + pendingValidation.Count, null);
                PartitionCheckpoint partition;
                try
                {
                    partition = await QueryAndSavePartitionAsync(page, partitionsRoot, scope, prefix, reuseSince,
                        failover, ct);
                    if (partition.ReportedTotal != UnknownTotal) consecutiveFailures = 0;
                }
                catch (PrefixUnavailableException error) when (!ct.IsCancellationRequested)
                {
                    await SaveBlockedPartitionAsync(partitionsRoot, scope, prefix, error.Message, ct);
                    if (++consecutiveFailures >= 3) throw;
                    unresolvedPrefix ??= error;
                    failover.Report($"{error.Message} Deferring this filter; continuing other partitions.");
                    continue;
                }
                catch (BulkRosterSourceException error) when (error.StopRetryingCurrentRun)
                {
                    await SaveBlockedPartitionAsync(partitionsRoot, scope, prefix, error.Message, ct);
                    throw;
                }
                if (partition.Children is { } split)
                {
                    if (partition.ReportedTotal == UnknownTotal) rejectedSplits.Add(prefix);
                    foreach (var child in split.Reverse()) queue.Push(child);
                    recordProgress($"Minnesota Sircon {scope.Name}: saved split for prefix {prefix}; "
                        + $"{queue.Count:N0} partitions remain", profiles.Count + pendingValidation.Count, null);
                    continue;
                }

                var rows = partition.Rows;
                foreach (var row in rows) scopeRows.TryAdd(row.EntityId, row);
                resolved++;
                typeTotals[scope.Name] = scopeRows.Count;
                await SaveTypeProgressAsync(root, typeTotals, ct);
                recordProgress($"Minnesota Sircon {scope.Name}: prefix {prefix} complete "
                    + $"({rows.Length:N0}); {scopeRows.Count:N0} distinct identities",
                    profiles.Count + pendingValidation.Count, null);
                await CollectListingDetailsAsync(browser.Context, detailRoot, scope,
                    rows.Where(row => !pendingValidation.ContainsKey(row.EntityId)),
                    profiles, warnings, failover, ct, recordProgress, pendingValidation.Count);
            }

            foreach (var prefix in await FindIsolatedRejectedPrefixesAsync(
                partitionsRoot, scope, rejectedSplits, reuseSince, ct, checkpointIndex))
            {
                // Narrower filters cannot match a name that equals the rejected filter exactly.
                var message = $"Minnesota Sircon rejected {scope.Name} filter {prefix}, but every narrower "
                    + "filter succeeded; a record matching it exactly may be unrenderable and needs review.";
                await SaveBlockedPartitionAsync(partitionsRoot, scope, prefix, message, ct);
                warnings.Add(message);
                failover.Report(message);
            }

            typeTotals[scope.Name] = scopeRows.Count;
            await SaveTypeProgressAsync(root, typeTotals, ct);
            recordProgress($"Minnesota Sircon {scope.Name}: {scopeRows.Count:N0} distinct identities, "
                + $"{resolved:N0} complete partitions ({reused:N0} reused)", profiles.Count + pendingValidation.Count, null);
        }

        if (unresolvedPrefix is not null) throw unresolvedPrefix;
        recordProgress($"Minnesota Sircon: validating {pendingValidation.Count:N0} saved details",
            profiles.Count + pendingValidation.Count, null);
        var remaining = pendingValidation.Count;
        var savedGroups = pendingValidation.Values.ToLookup(item => item.Scope);
        pendingValidation.Clear();
        foreach (var group in savedGroups)
        {
            remaining -= group.Count();
            await CollectListingDetailsAsync(browser.Context, detailRoot, group.Key,
                group.Select(item => item.Row), profiles, warnings, failover, ct, recordProgress,
                remaining);
        }

        await RetryDeferredDetailsAsync(browser.Context, detailRoot, profiles, warnings, failover, ct,
            recordProgress);
        if (failover.Rotations > 0 || failover.Outages > 0)
            warnings.Add($"Minnesota Sircon network outages: {failover.Outages:N0}; "
                + $"egress IP failovers: {failover.Rotations:N0}.");
        var ordered = profiles.Values.OrderBy(profile => profile.EntityId, StringComparer.Ordinal).ToList();
        var valid = ordered.Where(profile => profile.DetailError is null && profile.Licenses.Count > 0)
            .GroupBy(ProfileLicenseKey, StringComparer.Ordinal)
            .Select(group => group.OrderBy(profile => profile.EntityId, StringComparer.Ordinal).First())
            .OrderBy(profile => profile.EntityId, StringComparer.Ordinal)
            .ToList();
        var unresolved = ordered.Count - valid.Count;
        if (valid.Count == 0)
            throw new InvalidDataException("Minnesota Sircon capture returned no validated profile details.");
        var licenseCount = valid.SelectMany(profile => profile.Licenses).Count();
        var capture = new MinnesotaPulseBulkImportService.Capture(
            State, $"Minnesota Sircon public real-estate roster with {valid.Count:N0} verified profile details",
            MinnesotaPulseBulkImportService.ParserVersion, valid.Count, licenseCount, valid,
            warnings.Concat(unresolved > 0
                    ? [$"{unresolved:N0} Minnesota profiles remain deferred and are excluded from publication."]
                    : Array.Empty<string>())
                .Distinct(StringComparer.Ordinal).ToArray());
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            81920, true);
        await JsonSerializer.SerializeAsync(output, capture, cancellationToken: ct);
        await output.DisposeAsync();
        var bytes = new FileInfo(path).Length;
        progress(bytes, bytes);
        recordProgress($"Minnesota Sircon complete: {valid.Count:N0} profiles, {licenseCount:N0} licenses; "
            + $"{unresolved:N0} deferred details excluded", licenseCount, licenseCount);
        ScrapingCollectorKit.CompleteCombinedCampaign(root, State);
        return new(bytes, null, null);
    }

    private static async Task CollectListingDetailsAsync(
        IBrowserContext context, string detailRoot, Scope scope, IEnumerable<Listing> listings,
        Dictionary<string, MinnesotaPulseBulkImportService.Profile> profiles, List<string> warnings,
        EgressFailover failover, CancellationToken ct, Action<string, long, long?> recordProgress,
        int pendingCount = 0)
    {
        var batch = listings.OrderBy(row => row.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var position = 0;
        var detailIndex = ScrapingCollectorKit.TrackDetailIndex($"Minnesota Sircon {scope.Name}", batch.Count);
        foreach (var listing in batch)
        {
            ct.ThrowIfCancellationRequested();
            position++;
            if (profiles.ContainsKey(listing.EntityId))
            {
                detailIndex.MarkSkipped();
                continue;
            }
            var detailPath = DetailPath(detailRoot, listing.EntityId);
            var saved = await ScrapingCollectorKit.LoadDetailCheckpointAsync<
                MinnesotaPulseBulkImportService.Profile>(detailPath, ct);
            var combinedFingerprint = saved is null
                ? null
                : ScrapingCollectorKit.CombinedFingerprint(listing.Fingerprint, saved.Detail);
            MinnesotaPulseBulkImportService.Profile? profile =
                saved is not null && saved.Detail.DetailError is null
                && string.Equals(saved.CombinedFingerprint, combinedFingerprint,
                    StringComparison.OrdinalIgnoreCase)
                    ? saved.Detail
                    : null;
            if (profile is not null)
            {
                profiles.Add(listing.EntityId, profile);
                if (detailIndex.MarkReused())
                    recordProgress(detailIndex.Message(profiles.Count + pendingCount, 0),
                        profiles.Count + pendingCount, null);
                continue;
            }
            profile = await ScrapingCollectorKit.RetryOrDeferAsync(
                MinnesotaPulseBulkImportService.State, listing.EntityId,
                () => failover.RunAsync(() => ReadDetailAsync(context, scope, listing, ct), ct),
                error => DeferredProfile(scope, listing, error),
                message => recordProgress(message, profiles.Count + pendingCount, null), ct);
            await ScrapingCollectorKit.SaveDetailCheckpointAsync(
                detailPath, profile, listing.Fingerprint, ct);
            profiles[listing.EntityId] = profile;
            detailIndex.MarkFetched();
            if (profile.DetailError is not null)
                warnings.Add($"Deferred Minnesota Sircon detail {listing.EntityId}: {profile.DetailError}");
            recordProgress($"Minnesota Sircon {scope.Name}: "
                + $"{(profile.DetailError is null ? "detail" : "unresolved detail")} "
                + $"{profiles.Count + pendingCount:N0}; {listing.Name} "
                + $"(partition {position:N0}/{batch.Count:N0})", profiles.Count + pendingCount, null);
            await Task.Delay(DetailPacing, ct);
        }
    }

    internal static async Task ResetBrowserProfileAfterSourceDenialAsync(
        string checkpointRoot, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(checkpointRoot);
        var marker = Path.Combine(checkpointRoot, BrowserProfileResetMarker);
        await File.WriteAllTextAsync(marker, DateTimeOffset.UtcNow.ToString("O"), ct);
        await ClearPendingBrowserProfileResetAsync(
            checkpointRoot, ct, (_, _, _) => { });
    }

    private static async Task ClearPendingBrowserProfileResetAsync(
        string checkpointRoot, CancellationToken ct, Action<string, long, long?> recordProgress)
    {
        ct.ThrowIfCancellationRequested();
        var marker = Path.Combine(checkpointRoot, BrowserProfileResetMarker);
        if (!File.Exists(marker)) return;

        for (var attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var profileRoot = Path.Combine(checkpointRoot, "browser-profile");
                if (Directory.Exists(profileRoot))
                    Directory.Delete(profileRoot, recursive: true);
                if (Directory.Exists(checkpointRoot))
                {
                    foreach (var recoveryRoot in Directory.EnumerateDirectories(
                                 checkpointRoot, "browser-profile-recovery-*"))
                        Directory.Delete(recoveryRoot, recursive: true);
                }
                File.Delete(marker);
                recordProgress("Minnesota Sircon pending browser profile reset completed.", -1, null);
                return;
            }
            catch (Exception error) when (attempt < 20
                && error is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
            }
        }
    }

    internal static async Task<IReadOnlyList<Scope>> DiscoverScopesAsync(
        IPage page, CancellationToken ct, Action<string, long, long?>? report = null, string? evidenceRoot = null)
    {
        const int attempts = 3;
        for (var attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var scopes = new List<Scope>();
            var missingEntityType = "";
            try
            {
                await NavigateAsync(() => page.GotoAsync(SourceUri.AbsoluteUri, new PageGotoOptions
                    { WaitUntil = WaitUntilState.DOMContentLoaded }));
                ThrowIfSourceUnavailable(await page.Locator("body").InnerTextAsync());
                foreach (var entityType in new[] { "IL", "AG" })
                {
                    ct.ThrowIfCancellationRequested();
                    await SelectEntityTypeAsync(page, entityType);
                    var options = await page.Locator("select[name='licenseType'] option")
                        .EvaluateAllAsync<LicenseOption[]>(
                            "options => options.map(option => ({value: option.value, text: option.textContent.trim()}))");
                    var found = options.Where(option => IsRealEstateScope(option.Text, entityType))
                        .Select(option => new Scope(option.Text, option.Value, entityType)).ToArray();
                    // Individual and business forms each expose real-estate types; an empty side means a bad load.
                    if (found.Length == 0)
                    {
                        missingEntityType = entityType;
                        break;
                    }
                    scopes.AddRange(found);
                    report?.Invoke($"Minnesota Sircon discovered "
                        + $"{scopes.Count:N0} real-estate scope(s) so far", 0, null);
                }
            }
            catch (TimeoutException) when (attempt < attempts)
            {
                missingEntityType = "form load timeout";
            }
            if (missingEntityType.Length == 0)
            {
                var missing = MissingRequiredScopes(scopes);
                if (missing.Count > 0) missingEntityType = "missing " + string.Join(", ", missing);
            }
            if (missingEntityType.Length == 0)
                return scopes.OrderBy(scope => scope.EntityType == "AG" ? 1 : 0)
                    .ThenBy(scope => scope.Name, StringComparer.OrdinalIgnoreCase).ToArray();
            if (attempt >= attempts)
            {
                await SaveDiscoveryEvidenceAsync(page, evidenceRoot, "incomplete", ct);
                throw new InvalidDataException(
                    $"Minnesota Sircon real-estate category discovery incomplete ({missingEntityType}).");
            }
            report?.Invoke($"Minnesota Sircon scope discovery incomplete ({missingEntityType}); "
                + $"retrying {attempt + 1}/{attempts}", 0, null);
            await Task.Delay(TimeSpan.FromSeconds(5 * attempt), ct);
        }
    }

    private static async Task SelectEntityTypeAsync(IPage page, string entityType)
    {
        // Selecting the state and entity type each reload the Sircon form; reading options early sees a stale form.
        await page.Locator("select[name='state']").SelectOptionAsync("MN");
        await page.Locator($"input[type='radio'][name='entityType'][value='{entityType}']").First.ClickAsync();
        await page.WaitForFunctionAsync(
            @"([type, heading]) => {
                const radio = [...document.querySelectorAll(""input[type='radio'][name='entityType']"")]
                    .some(input => input.value === type && input.checked);
                const options = [...document.querySelectorAll(""select[name='licenseType'] option"")]
                    .some(option => option.value.trim() !== '');
                const text = document.body.innerText;
                return radio && options && (!text.includes('Consumer Inquiry') || text.includes(heading));
            }",
            new[] { entityType, entityType == "AG" ? "Firm Consumer Inquiry" : "Individual Consumer Inquiry" },
            new PageWaitForFunctionOptions { Timeout = 30_000 });
    }

    private static async Task SaveDiscoveryEvidenceAsync(
        IPage page, string? evidenceRoot, string reason, CancellationToken ct)
    {
        if (evidenceRoot is null) return;
        try
        {
            var folder = Path.Combine(evidenceRoot, "scope-discovery-failures");
            Directory.CreateDirectory(folder);
            var name = $"{DateTimeOffset.UtcNow:yyyyMMdd'T'HHmmss'Z'}_{reason.Replace(' ', '-')}";
            await File.WriteAllTextAsync(Path.Combine(folder, name + ".html"), await page.ContentAsync(), ct);
            await page.ScreenshotAsync(new PageScreenshotOptions
                { Path = Path.Combine(folder, name + ".png"), FullPage = true });
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
        }
    }

    internal static Listing[] ParseListingPage(string html, bool allowPartial = false)
    {
        if (IsNoResultPage(html)) return [];
        var range = ResultRange.Match(Text(html));
        if (!range.Success)
            throw new InvalidDataException("Minnesota Sircon result range is missing.");
        var first = int.Parse(range.Groups[1].Value, CultureInfo.InvariantCulture);
        var last = int.Parse(range.Groups[2].Value, CultureInfo.InvariantCulture);
        var reported = int.Parse(range.Groups[3].Value, CultureInfo.InvariantCulture);
        if ((!allowPartial && first != 1)
            || last < first || last > reported
            || (!allowPartial && reported != last))
            throw new InvalidDataException("Minnesota Sircon result range is incomplete or paginated.");
        var rows = new Dictionary<string, Listing>(StringComparer.Ordinal);
        foreach (Match match in Regex.Matches(html, @"<tr\b[^>]*>([\s\S]*?)</tr>",
                     RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2)))
        {
            var row = match.Groups[1].Value;
            var detail = Regex.Match(row,
                @"<a\b[^>]*href=""([^""]*action=selectProducer[^""]*criteriaId=(\d+)[^""]*)""[^>]*>"
                + @"([\s\S]*?)</a>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2));
            if (!detail.Success) continue;
            var id = detail.Groups[2].Value;
            var licenseNumbers = Cells(row)
                .SelectMany(value => Regex.IsMatch(value, @"^\d{3,}$",
                        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2))
                    ? [value]
                    // Mixed cells can include trailing fragments; only long digit runs there are licenses.
                    : Regex.Matches(value, @"\b\d{5,}\b",
                            RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2))
                        .Select(match => match.Value))
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            if (licenseNumbers.Length == 0)
                throw new InvalidDataException(
                    $"Minnesota Sircon result {id} is missing its exact license number.");
            var listing = new Listing(id, Text(detail.Groups[3].Value),
                new Uri(SourceUri, WebUtility.HtmlDecode(detail.Groups[1].Value)).AbsoluteUri,
                ScrapingCollectorKit.ListingFingerprint(Text(row)), licenseNumbers[0], licenseNumbers);
            if (!rows.TryAdd(id, listing))
                throw new InvalidDataException($"Minnesota Sircon result identity {id} is duplicated.");
        }
        if (rows.Count != last - first + 1)
            throw new InvalidDataException("Minnesota Sircon result rows do not match the advertised range.");
        return rows.Values.ToArray();
    }

    private static (int First, int Last, int Reported) ParseResultRange(string html)
    {
        var match = ResultRange.Match(Text(html));
        if (!match.Success)
            throw new InvalidDataException("Minnesota Sircon result range is missing.");
        return (int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture),
            int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture),
            int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture));
    }

    internal static MinnesotaPulseBulkImportService.Profile ParseDetail(
        string html, Scope scope, Listing listing)
    {
        var rows = Regex.Matches(html, @"<tr\b[^>]*>([\s\S]*?)</tr>",
                RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2))
            .Select(match => Cells(match.Groups[1].Value)).Where(cells => cells.Count > 0).ToArray();
        var licenses = new List<MinnesotaPulseBulkImportService.License>();
        foreach (var row in rows)
        {
            for (var index = 0; index + 5 < row.Count; index++)
            {
                if (!row[index + 1].All(char.IsAsciiDigit)
                    || !DateOnly.TryParseExact(row[index + 2],
                        ["MM-dd-yyyy", "M-d-yyyy", "MM/dd/yyyy", "M/d/yyyy"],
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out var issued)
                    || !TryDate(row[index + 4], out var effective)
                    || !TryDate(row[index + 5], out var expiration))
                    continue;
                licenses.Add(new(row[index + 1], row[index], row[index + 3], issued,
                    expiration, effective));
                break;
            }
        }
        if (licenses.Count == 0)
            throw new InvalidDataException(
                $"Minnesota Sircon detail {listing.EntityId} contains no exact license rows. Parsed rows: "
                + string.Join(" || ", rows.Take(20).Select(row => string.Join(" | ", row))));
        var name = rows.Where(row => row.Count == 1)
            .Select(row => row[0])
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)
                && !value.StartsWith("Individual Consumer Inquiry", StringComparison.OrdinalIgnoreCase)
                && !value.StartsWith("Firm Consumer Inquiry", StringComparison.OrdinalIgnoreCase)
                && !value.Equals("Licenses", StringComparison.OrdinalIgnoreCase)
                && !value.StartsWith("Qualifications", StringComparison.OrdinalIgnoreCase)
                && !value.StartsWith("There are no", StringComparison.OrdinalIgnoreCase)
                && !value.Equals("Revise Inquiry", StringComparison.OrdinalIgnoreCase));
        if (string.IsNullOrWhiteSpace(name))
            throw new InvalidDataException($"Minnesota Sircon detail {listing.EntityId} is missing its name.");
        string? address = null;
        string? phone = null;
        foreach (var row in rows.Where(row => row.Count == 2))
        {
            if (row[0].Contains("Address", StringComparison.OrdinalIgnoreCase)) address ??= row[1];
            if (row[0].Contains("Phone", StringComparison.OrdinalIgnoreCase)) phone ??= row[1];
        }
        return new(listing.EntityId, name, listing.DetailUrl, DateTimeOffset.UtcNow,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(html))), licenses,
            scope.EntityType, scope.Name, address, null, phone);
    }

    internal static async Task<PartitionCheckpoint> QueryAndSavePartitionAsync(
        IPage page, string root, Scope scope, string prefix, DateTimeOffset reuseSince,
        EgressFailover failover, CancellationToken ct)
    {
        PartitionResult result;
        string[]? children = null;
        try
        {
            result = await QueryPartitionWithFailoverAsync(page, root, scope, prefix, failover, ct);
        }
        catch (PrefixUnavailableException error) when (!ct.IsCancellationRequested
            && scope.EntityType == "IL" && RefineCappedPrefix(prefix).Count > 0)
        {
            // Change axes when a surname filter is rejected; prefer an existing resumable child set.
            children = await ChooseSplitAsync(root, scope, prefix, reuseSince, ct);
            failover.Report($"{error.Message} Saving {children.Length} resumable child partitions; total unknown.");
            result = new(UnknownTotal, []);
        }
        if (result.ReportedTotal >= MaximumRows)
        {
            children = await ChooseSplitAsync(root, scope, prefix, reuseSince, ct);
            if (children.Length == 0)
                throw new InvalidDataException(
                    $"Minnesota Sircon partition {scope.Name} / {prefix} is still capped and has no supported refinement.");
        }
        var partition = new PartitionCheckpoint(scope.Name, scope.EntityType, prefix,
            result.ReportedTotal, result.Rows, DateTimeOffset.UtcNow, children);
        await ScrapingCollectorKit.SaveJsonAsync(PartitionPath(root, scope, prefix), partition, ct);
        DeleteBlockedPartition(root, scope, prefix);
        return partition;
    }

    private static async Task<PartitionResult> QueryPartitionWithFailoverAsync(
        IPage page, string root, Scope scope, string prefix, EgressFailover failover, CancellationToken ct)
    {
        foreach (var pageSize in PageSizes)
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    await Task.Delay(PartitionQueryPacing, ct);
                    return await failover.RunAsync(
                        () => QueryPartitionAsync(page, scope, prefix, pageSize, ct), ct);
                }
                catch (PrefixUnavailableException error) when (!ct.IsCancellationRequested)
                {
                    await CaptureFailurePageAsync(page, root, scope, prefix, pageSize, failover);
                    var failure = DescribePartitionFailure(scope, prefix, pageSize, error);
                    // A later page failing after page 1 rendered is a bad record, not page size; split now.
                    if (pageSize == PageSizes[^1] || error.AfterFirstPage)
                        throw new PrefixUnavailableException(failure, error.AfterFirstPage);
                    failover.Report($"{failure.Message} Retrying on a fresh form with {PageSizes[^1]} rows/page.");
                    break;
                }
                catch (BulkRosterSourceException error) when (!ct.IsCancellationRequested)
                {
                    await CaptureFailurePageAsync(page, root, scope, prefix, pageSize, failover);
                    var failure = DescribePartitionFailure(scope, prefix, pageSize, error);
                    if (pageSize != PageSizes[^1] && error.StatusCode == HttpStatusCode.ServiceUnavailable
                        && !error.StopRetryingCurrentRun)
                    {
                        failover.Report($"{failure.Message} Retrying on a fresh form with "
                            + $"{PageSizes[^1]} rows/page.");
                        break;
                    }
                    throw failure;
                }
                catch (InvalidDataException error) when (!ct.IsCancellationRequested
                    && IsMissingResultRange(error)
                    && attempt >= PartitionQueryAttempts
                    && pageSize != PageSizes[^1])
                {
                    failover.Report($"Minnesota Sircon {scope.Name}: prefix {prefix} returned no result "
                        + $"range at {pageSize} rows/page; retrying once with {PageSizes[^1]} rows/page.");
                    break;
                }
                catch (Exception error) when (!ct.IsCancellationRequested
                    && attempt < PartitionQueryAttempts
                    && (error is TimeoutException || error is PlaywrightException || IsNetworkOutage(error)
                        || (error is InvalidDataException invalid && IsMissingResultRange(invalid))))
                {
                    failover.Report($"Minnesota Sircon {scope.Name}: prefix {prefix} query failed; "
                        + $"retrying ({attempt}/{PartitionQueryAttempts}): {error.Message}");
                    await Task.Delay(TimeSpan.FromSeconds(5 * attempt), ct);
                }
            }
        }
        throw new InvalidOperationException("Minnesota Sircon page-size fallback exhausted.");
    }

    private const int MaxFailureCaptures = 20;

    // Saves what the collector's browser actually showed when Sircon was judged unavailable.
    internal static async Task CaptureFailurePageAsync(
        IPage page, string root, Scope scope, string prefix, int pageSize, EgressFailover failover)
    {
        try
        {
            var directory = Path.Combine(root, "failure-captures");
            Directory.CreateDirectory(directory);
            var name = $"{DateTimeOffset.UtcNow:yyyyMMdd'T'HHmmss'Z'}_{scope.EntityType}_"
                + $"{string.Concat(scope.Name.Where(char.IsLetterOrDigit))}_"
                + $"{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(prefix)))[..12]}_{pageSize}";
            var basePath = Path.Combine(directory, name);
            await File.WriteAllTextAsync(basePath + ".txt",
                $"Scope: {scope.Name} ({scope.EntityType})\nPrefix: '{prefix}'\nRows/page: {pageSize}\n"
                + $"Url: {page.Url}\n\n{await page.Locator("body").InnerTextAsync()}");
            await File.WriteAllTextAsync(basePath + ".html", await page.ContentAsync());
            await page.ScreenshotAsync(new PageScreenshotOptions { Path = basePath + ".png", FullPage = true });
            foreach (var stale in new DirectoryInfo(directory).GetFiles()
                .GroupBy(file => Path.GetFileNameWithoutExtension(file.Name))
                .OrderByDescending(group => group.Key, StringComparer.Ordinal)
                .Skip(MaxFailureCaptures).SelectMany(group => group))
                stale.Delete();
            failover.Report($"Minnesota Sircon: saved failure capture {name} for prefix {prefix} "
                + $"({pageSize} rows/page).");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or PlaywrightException or TimeoutException)
        {
            failover.Report($"Minnesota Sircon: could not save failure capture: {error.Message}");
        }
    }

    internal static BulkRosterSourceException DescribePartitionFailure(
        Scope scope, string prefix, int pageSize, BulkRosterSourceException error) =>
        new($"Minnesota Sircon {scope.Name} / prefix {prefix} ({pageSize} rows/page): {error.Message}",
            error.StatusCode ?? HttpStatusCode.ServiceUnavailable, error.RetryAfterUtc,
            error.StopRetryingCurrentRun);

    private static bool IsMissingResultRange(InvalidDataException error) =>
        error.Message.Contains("result range is missing", StringComparison.OrdinalIgnoreCase);

    private static bool IsNoResultPage(string html)
    {
        var text = Text(html);
        return IsNoResultText(text)
            || Regex.IsMatch(text, @"\b0\s+matching records\b",
                RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2));
    }

    private static bool IsNoResultText(string text) =>
        text.Contains("No licensees found matching the criteria", StringComparison.OrdinalIgnoreCase)
        || text.Contains("No matching licensees", StringComparison.OrdinalIgnoreCase)
        || text.Contains("No records found", StringComparison.OrdinalIgnoreCase)
        || text.Contains("There are no", StringComparison.OrdinalIgnoreCase)
        || text.Contains("No licensees found", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True only for confirmed transport failures (no connectivity, DNS, reset/refused connections).
    /// Verification challenges, access blocks, and parser errors are deliberately excluded.
    /// </summary>
    internal static bool IsNetworkOutage(Exception error)
    {
        if (error is TimeoutException timeout)
        {
            var timeoutMessage = timeout.Message;
            return timeoutMessage.Contains("navigation", StringComparison.OrdinalIgnoreCase)
                || timeoutMessage.Contains("locator", StringComparison.OrdinalIgnoreCase)
                || timeoutMessage.Contains("page.goto", StringComparison.OrdinalIgnoreCase);
        }
        if (error is not (PlaywrightException or HttpRequestException)) return false;
        var message = error.Message;
        return ScrapingCollectorKit.IsConnectionRefusal(message)
            || new[]
            {
                "ERR_INTERNET_DISCONNECTED", "ERR_NETWORK_CHANGED", "ERR_NETWORK_IO_SUSPENDED",
                "ERR_NAME_NOT_RESOLVED", "ERR_NAME_RESOLUTION_FAILED", "ERR_ADDRESS_UNREACHABLE",
                "ERR_CONNECTION_TIMED_OUT", "ERR_TIMED_OUT", "ERR_TUNNEL_CONNECTION_FAILED",
                "ERR_PROXY_CONNECTION_FAILED", "ERR_NETWORK_ACCESS_DENIED", "ERR_EMPTY_RESPONSE"
            }.Any(code => message.Contains(code, StringComparison.OrdinalIgnoreCase));
    }

    internal sealed class EgressFailover(EgressIpRotator? rotator, Action<string> report)
    {
        private int consecutiveOutages;
        public int Outages { get; private set; }
        public int Rotations { get; private set; }

        public void Report(string message) => report(message);

        public Func<Task>? ClearSessionAsync { get; set; }

        public TimeSpan RecoveryDelay { get; set; } = TimeSpan.FromSeconds(10);

        private const int RedirectLoopRecoveries = 2;

        public async Task<T> RunAsync<T>(Func<Task<T>> action, CancellationToken ct)
        {
            for (var recovery = 1; ; recovery++)
            {
                try
                {
                    return await RunOnceAsync(action, ct);
                }
                catch (BulkRosterSourceException error) when (error.StopRetryingCurrentRun
                    && recovery <= RedirectLoopRecoveries && !ct.IsCancellationRequested)
                {
                    report($"Minnesota Sircon: redirect loop; clearing session cookies and rotating egress IP "
                        + $"(recovery {recovery}/{RedirectLoopRecoveries}).");
                    try
                    {
                        if (ClearSessionAsync is { } clear) await clear();
                        if (rotator is not null && await rotator.TryRotateAsync(ct, "Minnesota Sircon redirect loop"))
                            Rotations++;
                    }
                    catch (Exception recoveryError) when (!ct.IsCancellationRequested
                        && recoveryError is InvalidOperationException or HttpRequestException
                            or PlaywrightException)
                    {
                        report($"Minnesota Sircon: redirect-loop recovery step failed: {recoveryError.Message}");
                    }
                    await Task.Delay(RecoveryDelay * recovery, ct);
                }
            }
        }

        private async Task<T> RunOnceAsync<T>(Func<Task<T>> action, CancellationToken ct)
        {
            try
            {
                var result = await action();
                consecutiveOutages = 0;
                return result;
            }
            catch (Exception error) when (!ct.IsCancellationRequested && IsNetworkOutage(error))
            {
                Outages++;
                consecutiveOutages++;
                if (consecutiveOutages >= OutagesBeforeEgressFailover)
                    await TryFailoverAsync(error, ct);
                throw;
            }
        }

        private async Task TryFailoverAsync(Exception error, CancellationToken ct)
        {
            if (rotator is null) return;
            report($"Minnesota Sircon: network outage confirmed ({consecutiveOutages} consecutive); "
                + $"switching egress IP: {error.Message}");
            try
            {
                if (await rotator.TryRotateAsync(ct, "Minnesota Sircon network outage"))
                {
                    Rotations++;
                    consecutiveOutages = 0;
                    report("Minnesota Sircon: egress IP changed; resuming from checkpoints");
                }
                else
                {
                    report("Minnesota Sircon: egress failover skipped (cooldown or not configured)");
                }
            }
            catch (Exception rotationError) when (!ct.IsCancellationRequested
                && rotationError is InvalidOperationException or HttpRequestException)
            {
                report($"Minnesota Sircon: egress failover failed; continuing bounded retries: "
                    + rotationError.Message);
            }
        }
    }

    private static async Task SelectPageSizeAsync(ILocator form, int pageSize)
    {
        if (!PageSizes.Contains(pageSize)) throw new ArgumentOutOfRangeException(nameof(pageSize));
        var control = form.Locator("select[name='maxRecords']");
        var value = pageSize.ToString(CultureInfo.InvariantCulture);
        await control.SelectOptionAsync(new SelectOptionValue { Value = value });
        if (await control.InputValueAsync() != value)
            throw new InvalidDataException($"Minnesota Sircon did not retain {value} rows/page.");
    }

    private static async Task<PartitionResult> QueryPartitionAsync(
        IPage page, Scope scope, string prefix, int pageSize, CancellationToken ct)
    {
        await EnsureScopeFormAsync(page, scope, ct);
        var form = page.Locator("form:has(select[name='licenseType'])").Last;
        await form.Locator("input[name='licenseNumber']").FillAsync("");
        var (lastNamePrefix, firstNamePrefix) = ParseRefinementPrefix(prefix);
        var name = form.Locator(scope.EntityType == "AG"
            ? "input[name='name']" : "input[name='lastName']");
        await name.FillAsync(lastNamePrefix.Length == 1 ? lastNamePrefix + " " : lastNamePrefix);
        var firstName = form.Locator("input[name='firstName']");
        // Sircon requires 2+ characters per name field; a trailing space keeps one-letter prefixes valid.
        if (await firstName.CountAsync() > 0)
            await firstName.FillAsync(firstNamePrefix.Length == 1 ? firstNamePrefix + " " : firstNamePrefix);
        else if (firstNamePrefix.Length > 0)
            throw new InvalidDataException("Minnesota Sircon form is missing the first-name refinement field.");
        await form.Locator("input[name='city']").FillAsync("");
        await form.Locator("select[name='licenseType']").SelectOptionAsync(scope.Value);
        await form.Locator("select[name='qualificationType']").SelectOptionAsync("");
        await SelectPageSizeAsync(form, pageSize);
        await NavigateAsync(() => page.RunAndWaitForNavigationAsync(
            () => form.Locator("#submitButton").ClickAsync(),
            new PageRunAndWaitForNavigationOptions
            {
                WaitUntil = WaitUntilState.DOMContentLoaded,
                Timeout = (int)NavigationTimeout.TotalMilliseconds
            }));
        var rows = new Dictionary<string, Listing>(StringComparer.Ordinal);
        var expectedFirst = 1;
        int? reported = null;
        while (true)
        {
            try
            {
                await WaitForResultsAsync(page, ct);
            }
            // Sircon can fail to render one page of a prefix (e.g. a bad record) while page 1 works;
            // treat it as prefix-specific so the caller splits around it instead of retrying the run.
            catch (BulkRosterSourceException error) when (!error.StopRetryingCurrentRun
                && error.StatusCode == HttpStatusCode.ServiceUnavailable && !ct.IsCancellationRequested)
            {
                throw new PrefixUnavailableException(error, expectedFirst > 1);
            }
            var html = await page.ContentAsync();
            if (IsNoResultPage(html))
            {
                if (expectedFirst != 1)
                    throw new InvalidDataException("Minnesota Sircon returned an empty page during pagination.");
                return new(0, []);
            }
            if (await page.Locator("select[name='licenseType']").CountAsync() == 0)
            {
                if (expectedFirst != 1)
                    throw new InvalidDataException("Minnesota Sircon returned a detail page during pagination.");
                return new(1, [ParseSingleResultDetail(html, page.Url, scope)]);
            }
            var pageRange = ParseResultRange(html);
            if (pageRange.Last - pageRange.First + 1 > pageSize)
                throw new InvalidDataException($"Minnesota Sircon exceeded the requested {pageSize} rows/page.");
            if (pageRange.First != expectedFirst || pageRange.Last < pageRange.First
                || pageRange.Last > pageRange.Reported
                || (reported is not null && reported.Value != pageRange.Reported))
                throw new InvalidDataException("Minnesota Sircon result page range is not sequential.");
            reported = pageRange.Reported;
            if (pageRange.Reported >= MaximumRows)
                return new(pageRange.Reported, []);

            foreach (var row in ParseListingPage(html, allowPartial: true))
            {
                if (!rows.TryAdd(row.EntityId, row))
                    throw new InvalidDataException(
                        $"Minnesota Sircon result identity {row.EntityId} is duplicated across pages.");
            }
            if (pageRange.Last == pageRange.Reported)
                return new(pageRange.Reported, rows.Values.ToArray());

            var next = page.Locator("input[name='buttons.next']");
            if (await next.CountAsync() == 0)
                throw new InvalidDataException("Minnesota Sircon result page is missing its Next button.");
            expectedFirst = pageRange.Last + 1;
            await Task.Delay(PartitionQueryPacing, ct);
            await NavigateAsync(() => page.RunAndWaitForNavigationAsync(
                () => next.ClickAsync(),
                new PageRunAndWaitForNavigationOptions
                {
                    WaitUntil = WaitUntilState.DOMContentLoaded,
                    Timeout = (int)NavigationTimeout.TotalMilliseconds
                }));
        }
    }

    private static async Task EnsureScopeFormAsync(IPage page, Scope scope, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await NavigateAsync(() => page.GotoAsync(SourceUri.AbsoluteUri, new PageGotoOptions
            { WaitUntil = WaitUntilState.DOMContentLoaded }));
        ThrowIfSourceUnavailable(await page.Locator("body").InnerTextAsync());
        await SelectEntityTypeAsync(page, scope.EntityType);
        ThrowIfSourceUnavailable(await page.Locator("body").InnerTextAsync());
    }

    private static Task SaveBlockedPartitionAsync(
        string partitionsRoot, Scope scope, string prefix, string error, CancellationToken ct)
    {
        var path = BlockedPartitionPath(partitionsRoot, scope, prefix);
        return ScrapingCollectorKit.SaveJsonAsync(
            path, new { Scope = scope.Name, scope.EntityType, Prefix = prefix, Error = error,
                CapturedAtUtc = DateTimeOffset.UtcNow }, ct);
    }

    private static void DeleteBlockedPartition(string partitionsRoot, Scope scope, string prefix)
    {
        var path = BlockedPartitionPath(partitionsRoot, scope, prefix);
        if (File.Exists(path)) File.Delete(path);
    }

    private static string BlockedPartitionPath(string partitionsRoot, Scope scope, string prefix) =>
        Path.Combine(partitionsRoot, "blocked", string.Join(
            "_", scope.Name.Split(Path.GetInvalidFileNameChars())), scope.EntityType,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(prefix))) + ".json");

    private static async Task WaitForResultsAsync(IPage page, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 60; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var text = await page.Locator("body").InnerTextAsync();
            ThrowIfSourceUnavailable(text);
            if (IsNoResultText(text)
                || Regex.IsMatch(text, @"Displaying\s+\d+\s*-\s*\d+\s*\(of\s+\d+\s+matching records\)",
                    RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2))
                || await page.Locator("select[name='licenseType']").CountAsync() == 0
                    && text.Contains("Licenses", StringComparison.Ordinal))
                return;
            if (text.Contains("must be entered", StringComparison.OrdinalIgnoreCase)
                || text.Contains("must be at least", StringComparison.OrdinalIgnoreCase)
                || text.Contains("may not contain", StringComparison.OrdinalIgnoreCase)
                || text.Contains("must not contain", StringComparison.OrdinalIgnoreCase)
                || text.Contains("may only contain", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Minnesota Sircon rejected a valid prefix query: {text[..Math.Min(text.Length, 300)]}");
            await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
        }
        var response = (await page.Locator("body").InnerTextAsync()).Replace("\r", " ").Replace("\n", " ");
        throw new TimeoutException("Minnesota Sircon did not produce a result page. "
            + response[..Math.Min(response.Length, 500)]);
    }

    internal static BulkRosterSourceException? DetectSourceUnavailable(
        string message, DateTimeOffset now)
    {
        var unavailableMessage = message.Contains("Unable to process request at this time",
            StringComparison.OrdinalIgnoreCase);
        var redirectLoop = ScrapingCollectorKit.IsRedirectLoop(message);
        if (!unavailableMessage && !redirectLoop) return null;

        var reason = unavailableMessage
            ? "Sircon reported that it is unable to process the request."
            : "Sircon navigation entered a redirect loop.";
        var recoveryMessage = redirectLoop
            ? "This Minnesota attempt will stop because the source has entered a redirect loop; saved checkpoints are retained."
            : "This Minnesota attempt will retry on a fresh form with saved checkpoints retained.";
        return new BulkRosterSourceException(
            $"{reason} {recoveryMessage}",
            HttpStatusCode.ServiceUnavailable, now + SourceUnavailableRetryDelay,
            stopRetryingCurrentRun: redirectLoop);
    }

    private static void ThrowIfSourceUnavailable(string message)
    {
        if (DetectSourceUnavailable(message, DateTimeOffset.UtcNow) is { } error)
            throw error;
    }

    private static async Task<IResponse?> NavigateAsync(Func<Task<IResponse?>> navigate)
    {
        try
        {
            return await navigate();
        }
        catch (PlaywrightException error)
        {
            if (DetectSourceUnavailable(error.Message, DateTimeOffset.UtcNow) is { } sourceError)
                throw sourceError;
            throw;
        }
    }

    internal static Listing ParseSingleResultDetail(string html, string detailUrl, Scope scope)
    {
        var rows = Regex.Matches(html, @"<tr\b[^>]*>([\s\S]*?)</tr>",
                RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2))
            .Select(match => Cells(match.Groups[1].Value)).Where(cells => cells.Count > 0).ToArray();
        var entityId = rows.Where(row => row.Count == 6)
            .Select(row => row[1])
            .FirstOrDefault(value => value.All(char.IsAsciiDigit));
        if (string.IsNullOrWhiteSpace(entityId))
            throw new InvalidDataException("Minnesota Sircon single-result detail is missing its license identity.");
        var name = rows.Where(row => row.Count == 1)
            .Select(row => row[0])
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)
                && !value.StartsWith("Individual Consumer Inquiry", StringComparison.OrdinalIgnoreCase)
                && !value.StartsWith("Firm Consumer Inquiry", StringComparison.OrdinalIgnoreCase)
                && !value.Equals("Licenses", StringComparison.OrdinalIgnoreCase)
                && !value.StartsWith("Qualifications", StringComparison.OrdinalIgnoreCase)
                && !value.StartsWith("There are no", StringComparison.OrdinalIgnoreCase)
                && !value.Equals("Revise Inquiry", StringComparison.OrdinalIgnoreCase));
        if (string.IsNullOrWhiteSpace(name))
            throw new InvalidDataException("Minnesota Sircon single-result detail is missing its name.");
        var exactUrl = $"{new Uri(SourceUri, SourceUri.AbsolutePath).AbsoluteUri}"
            + $"?state=MN&entityType={Uri.EscapeDataString(scope.EntityType)}"
            + $"&licenseType={Uri.EscapeDataString(scope.Value)}"
            + $"&licenseNumber={Uri.EscapeDataString(entityId)}&action=search";
        return new(entityId, name, exactUrl,
            ScrapingCollectorKit.ListingFingerprint(name), entityId, [entityId]);
    }

    internal static async Task<MinnesotaPulseBulkImportService.Profile> ReadDetailAsync(
        IBrowserContext context, Scope scope, Listing listing, CancellationToken ct)
    {
        var detail = await context.NewPageAsync();
        try
        {
            var numbers = listing.LicenseNumbers is { Length: > 0 }
                ? listing.LicenseNumbers
                : string.IsNullOrWhiteSpace(listing.LicenseNumber)
                    ? []
                    : [listing.LicenseNumber];
            if (numbers.Length > 0)
            {
                await EnsureScopeFormAsync(detail, scope, ct);
                var form = detail.Locator("form:has(select[name='licenseType'])").Last;
                foreach (var number in numbers)
                {
                    foreach (var licenseType in new[] { scope.Value, "" }.Distinct(StringComparer.Ordinal))
                    {
                        if (await detail.Locator("select[name='licenseType']").CountAsync() == 0)
                            await EnsureScopeFormAsync(detail, scope, ct);
                        form = detail.Locator("form:has(select[name='licenseType'])").Last;
                        await form.Locator("input[name='licenseNumber']").FillAsync(number);
                        var lastName = form.Locator("input[name='lastName']");
                        if (await lastName.CountAsync() > 0) await lastName.FillAsync("");
                        var firmName = form.Locator("input[name='firmName']");
                        if (await firmName.CountAsync() > 0) await firmName.FillAsync("");
                        var firstName = form.Locator("input[name='firstName']");
                        if (await firstName.CountAsync() > 0) await firstName.FillAsync("");
                        await form.Locator("input[name='city']").FillAsync("");
                        await form.Locator("select[name='licenseType']").SelectOptionAsync(licenseType);
                        await form.Locator("select[name='qualificationType']").SelectOptionAsync("");
                        await SelectPageSizeAsync(form, PageSizes[^1]);
                        await NavigateAsync(() => detail.RunAndWaitForNavigationAsync(
                            () => form.Locator("#submitButton").ClickAsync(),
                            new PageRunAndWaitForNavigationOptions
                            {
                                WaitUntil = WaitUntilState.DOMContentLoaded,
                                Timeout = (int)NavigationTimeout.TotalMilliseconds
                            }));
                        await WaitForResultsAsync(detail, ct);
                        if (!(await detail.Locator("body").InnerTextAsync())
                                .Contains("No licensees found matching the criteria",
                                    StringComparison.Ordinal))
                        {
                            ct.ThrowIfCancellationRequested();
                            var detailHtml = await detail.ContentAsync();
                            return ParseDetail(detailHtml, scope, listing);
                        }
                    }
                }
                throw new InvalidDataException(
                    $"Minnesota Sircon exact lookup did not find a detail for {listing.Name}.");
            }
            else
            {
                await NavigateAsync(() => detail.GotoAsync(listing.DetailUrl, new PageGotoOptions
                    { WaitUntil = WaitUntilState.DOMContentLoaded }));
            }
            ct.ThrowIfCancellationRequested();
            var html = await detail.ContentAsync();
            return ParseDetail(html, scope, listing);
        }
        finally { await detail.CloseAsync(); }
    }

    private static async Task RetryDeferredDetailsAsync(IBrowserContext context, string detailRoot,
        Dictionary<string, MinnesotaPulseBulkImportService.Profile> profiles, List<string> warnings,
        EgressFailover failover, CancellationToken ct, Action<string, long, long?> recordProgress)
    {
        foreach (var (id, saved) in profiles.Where(pair => pair.Value.DetailError is not null).ToArray())
        {
            var scope = new Scope(saved.SourceCategory ?? "Unknown", "", saved.EntityType ?? "IL");
            var listing = new Listing(id, saved.Name, saved.SourceUrl,
                ScrapingCollectorKit.ListingFingerprint(saved));
            recordProgress($"Minnesota Sircon: final detail retry for {id}", profiles.Count, null);
            var profile = await ScrapingCollectorKit.RetryOrDeferAsync(
                MinnesotaPulseBulkImportService.State, id,
                () => failover.RunAsync(() => ReadDetailAsync(context, scope, listing, ct), ct),
                error => DeferredProfile(scope, listing, error),
                message => recordProgress(message, profiles.Count, null), ct);
            await ScrapingCollectorKit.SaveDetailCheckpointAsync(
                DetailPath(detailRoot, id), profile, listing.Fingerprint, ct);
            profiles[id] = profile;
            if (profile.DetailError is not null)
                warnings.Add($"Deferred Minnesota Sircon detail {id} after final retry: {profile.DetailError}");
        }
    }

    private static MinnesotaPulseBulkImportService.Profile DeferredProfile(
        Scope scope, Listing listing, string error) =>
        new(listing.EntityId, listing.Name, listing.DetailUrl, DateTimeOffset.UtcNow,
            new string('0', 64), [], scope.EntityType, scope.Name, DetailError: error);

    internal static string PartitionPath(string root, Scope scope, string prefix) =>
        Path.Combine(root, string.Join("_", scope.Name.Split(Path.GetInvalidFileNameChars())), scope.EntityType,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(prefix))) + ".json");

    private static string DetailPath(string root, string id) =>
        ScrapingCollectorKit.CheckpointPath(root, "profiles", id);

    private static async Task<Dictionary<string, int>> LoadTypeProgressAsync(
        string root, CancellationToken ct)
    {
        var totals = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var path = Path.Combine(root, "type-totals.json");
        if (!File.Exists(path)) return totals;
        try
        {
            await using var stream = File.OpenRead(path);
            var progress = await JsonSerializer.DeserializeAsync<MinnesotaSirconTypeProgress>(
                stream, cancellationToken: ct);
            if (progress?.Totals is not null)
                foreach (var total in progress.Totals)
                    totals[total.Key] = total.Value;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
        }
        return totals;
    }

    private static Task SaveTypeProgressAsync(
        string root, IReadOnlyDictionary<string, int> totals, CancellationToken ct)
    {
        var path = Path.Combine(root, "type-totals.json");
        var progress = new MinnesotaSirconTypeProgress(
            DateTime.UtcNow,
            totals.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase));
        return ScrapingCollectorKit.SaveJsonAsync(path, progress, ct);
    }

    private static string InitialPrefixes(string entityType) =>
        entityType == "AG" ? LetterPrefixes + NumericPrefixes : LetterPrefixes;

    private static string ChildPrefixes(string entityType) =>
        LetterPrefixes + (entityType == "AG" ? NumericPrefixes : "") + NamePunctuation;

    private static string[] LastNameChildren(Scope scope, string prefix) =>
        prefix.Contains('~') || prefix.Length >= MaximumPrefixLength
            ? []
            : ChildPrefixes(scope.EntityType).Select(character => prefix + character).ToArray();

    internal static bool IsReusablePartition(
        PartitionCheckpoint? checkpoint, Scope scope, string prefix, DateTimeOffset reuseSince)
    {
        if (checkpoint is null || checkpoint.Scope != scope.Name || checkpoint.EntityType != scope.EntityType
            || checkpoint.Prefix != prefix || checkpoint.CapturedAtUtc < reuseSince || checkpoint.Rows is null)
            return false;
        if (checkpoint.ReportedTotal == UnknownTotal)
            return scope.EntityType == "IL" && checkpoint.Rows.Length == 0
                && checkpoint.Children is { Length: > 0 } filters
                && (filters.SequenceEqual(LastNameChildren(scope, prefix), StringComparer.Ordinal)
                    || filters.SequenceEqual(RefineCappedPrefix(prefix), StringComparer.Ordinal));
        if (checkpoint.ReportedTotal < MaximumRows)
            return checkpoint.Children is null && checkpoint.ReportedTotal == checkpoint.Rows.Length
                && checkpoint.Rows.All(row => row.LicenseNumbers is { Length: > 0 });

        return checkpoint.Rows.Length == 0 && checkpoint.Children is { Length: > 0 } children
            && (children.SequenceEqual(LastNameChildren(scope, prefix), StringComparer.Ordinal)
                || scope.EntityType == "IL"
                    && children.SequenceEqual(RefineCappedPrefix(prefix), StringComparer.Ordinal));
    }

    internal static async Task<List<string>> FindIsolatedRejectedPrefixesAsync(
        string partitionsRoot, Scope scope, IEnumerable<string> rejectedPrefixes, DateTimeOffset reuseSince,
        CancellationToken ct, CollectorCheckpointIndex? checkpointIndex = null)
    {
        var isolated = new List<string>();
        foreach (var prefix in rejectedPrefixes.Distinct(StringComparer.Ordinal))
        {
            var parent = await ScrapingCollectorKit.LoadJsonAsync<PartitionCheckpoint>(
                PartitionPath(partitionsRoot, scope, prefix), ct, checkpointIndex);
            if (parent?.Children is not { Length: > 0 } children) continue;
            var allResolved = true;
            foreach (var child in children)
            {
                var saved = await ScrapingCollectorKit.LoadJsonAsync<PartitionCheckpoint>(
                    PartitionPath(partitionsRoot, scope, child), ct, checkpointIndex);
                if (!IsReusablePartition(saved, scope, child, reuseSince) || saved!.ReportedTotal == UnknownTotal)
                {
                    allResolved = false;
                    break;
                }
            }
            if (allResolved) isolated.Add(prefix);
        }
        return isolated;
    }

    internal static async Task<string[]> ChooseSplitAsync(
        string partitionsRoot, Scope scope, string prefix, DateTimeOffset reuseSince, CancellationToken ct)
    {
        var lastName = LastNameChildren(scope, prefix);
        if (scope.EntityType != "IL") return lastName;
        var firstName = RefineCappedPrefix(prefix).ToArray();
        if (lastName.Length == 0) return firstName;
        if (firstName.Length == 0) return lastName;

        async Task<int> CountSavedChildrenAsync(string[] children)
        {
            var count = 0;
            foreach (var child in children)
            {
                ct.ThrowIfCancellationRequested();
                var path = PartitionPath(partitionsRoot, scope, child);
                if (!File.Exists(path)) continue;
                var saved = await ScrapingCollectorKit.LoadJsonAsync<PartitionCheckpoint>(path, ct);
                if (IsReusablePartition(saved, scope, child, reuseSince)) count++;
            }
            return count;
        }

        return await CountSavedChildrenAsync(lastName) > await CountSavedChildrenAsync(firstName)
            ? lastName : firstName;
    }

    internal static IReadOnlyList<string> RefineCappedPrefix(string prefix)
    {
        var separator = prefix.IndexOf('~');
        if (separator < 0)
            return LetterPrefixes.Select(letter => $"{prefix}~{letter}").ToArray();

        var lastNamePrefix = prefix[..separator];
        var firstNamePrefix = prefix[(separator + 1)..];
        if (firstNamePrefix.Length >= MaximumPrefixLength)
            return [];
        return LetterPrefixes
            .Select(letter => $"{lastNamePrefix}~{firstNamePrefix}{letter}")
            .ToArray();
    }

    private static (string LastNamePrefix, string FirstNamePrefix) ParseRefinementPrefix(string prefix)
    {
        var separator = prefix.IndexOf('~');
        return separator < 0
            ? (prefix, "")
            : (prefix[..separator], prefix[(separator + 1)..]);
    }

    private static string ProfileLicenseKey(MinnesotaPulseBulkImportService.Profile profile) =>
        string.Join("|", profile.Licenses.Select(license => license.LicenseNumber)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(value => value, StringComparer.Ordinal));

    // Every Minnesota real-estate license type Sircon publishes; a run must cover all of them to be complete.
    internal static readonly (string EntityType, string Name)[] RequiredRealEstateScopes =
    [
        ("IL", "Resident Real Est Salesperson"), ("IL", "Non-Res Real Est Salesperson"),
        ("IL", "Resident Real Estate Broker"), ("IL", "Non-Res Real Estate Broker"),
        ("IL", "Closing Agent"),
        ("AG", "Real Estate Company"), ("AG", "Real Estate Indv Proprietor"), ("AG", "Limited Broker"),
    ];

    internal static IReadOnlyList<string> MissingRequiredScopes(IEnumerable<Scope> scopes) =>
        RequiredRealEstateScopes.Where(required => !scopes.Any(scope => scope.EntityType == required.EntityType
                && scope.Name.Equals(required.Name, StringComparison.OrdinalIgnoreCase)))
            .Select(required => $"{required.EntityType}:{required.Name}").ToArray();

    internal static bool IsRealEstateScope(string label, string entityType) =>
        entityType == "IL"
            ? label.Contains("Real Est Salesperson", StringComparison.OrdinalIgnoreCase)
                || label.Contains("Real Estate Broker", StringComparison.OrdinalIgnoreCase)
                || label.Equals("Closing Agent", StringComparison.OrdinalIgnoreCase)
            : label.Contains("Real Estate", StringComparison.OrdinalIgnoreCase)
                || label.Equals("Limited Broker", StringComparison.OrdinalIgnoreCase);

    private static List<string> Cells(string row) =>
        Regex.Matches(row, @"<(?:td|th)\b[^>]*>([\s\S]*?)(?:</td>|</th>)",
                RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2))
            .Select(match => Text(match.Groups[1].Value)).ToList();

    private static string Text(string html) =>
        WebUtility.HtmlDecode(Regex.Replace(
            Regex.Replace(html, @"<script\b[^>]*>[\s\S]*?</script>|<style\b[^>]*>[\s\S]*?</style>",
                " ", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2)),
            @"<[^>]+>", " ", RegexOptions.Singleline, TimeSpan.FromSeconds(2)))
            .Replace("\r", " ").Replace("\n", " ").Trim();

    private static bool TryDate(string value, out DateOnly? date)
    {
        if (DateOnly.TryParseExact(value, ["MM-dd-yyyy", "M-d-yyyy", "MM/dd/yyyy", "M/d/yyyy"],
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            date = parsed;
            return true;
        }
        date = null;
        return string.IsNullOrWhiteSpace(value) || value == "N/A";
    }

    private sealed class LicenseOption
    {
        public string Value { get; set; } = "";
        public string Text { get; set; } = "";
    }
}

public sealed record MinnesotaSirconTypeProgress(
    DateTime UpdatedAtUtc,
    Dictionary<string, int> Totals);

public sealed partial class MinnesotaSirconBulkCollectionService : BulkCollectionService
{
    public MinnesotaSirconBulkCollectionService(IServiceScopeFactory scopes, IHttpClientFactory clients,
        IHostApplicationLifetime lifetime, IWebHostEnvironment environment, IOptions<MinnesotaBulkCollectionOptions> options,
        ILogger<MinnesotaSirconBulkCollectionService> logger, EgressIpRotator egressIpRotator,
        LicenseTypeSelection? typeSelection = null, BulkCollectionScheduleStore? schedules = null)
        : base(scopes, clients, lifetime, environment, options.Value, logger,
            new MinnesotaSirconBulkRosterProvider(Path.Combine(environment.ContentRootPath,
                string.IsNullOrWhiteSpace(options.Value.ArchiveDirectory)
                    ? Path.Combine("App_Data", "minnesota-pulse-bulk")
                    : options.Value.ArchiveDirectory, "checkpoints"), egressIpRotator,
                () => typeSelection?.Selected(MinnesotaPulseBulkImportService.State, MinnesotaTypes)), schedules) { }

    private static readonly IReadOnlyList<LicenseTypeDefinition> MinnesotaTypes =
        new MinnesotaSirconBulkRosterProvider().Types;
}
