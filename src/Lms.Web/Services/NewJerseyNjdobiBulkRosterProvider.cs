using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lms.Application.Services;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;

namespace Lms.Web.Services;

public sealed record NewJerseyNjdobiRowCapture(
    string LicenseReference,
    string Name,
    string EmployeeReference,
    string BusinessAddress,
    string Partition,
    string LicenseType,
    string? StatusDate,
    string? Expiration,
    string? FirstLicensed,
    string? EmployerName,
    string? EmployerReference,
    string? EmployerAddress,
    string? EmployerPhone,
    string? ProfileError);

public sealed record NewJerseyTypeProgress(
    DateTime UpdatedAtUtc,
    Dictionary<string, int> Totals);

public sealed class NewJerseyNjdobiBulkRosterProvider(string? checkpointRoot = null,
    EgressIpRotator? egressIpRotator = null, Func<IReadOnlySet<string>?>? selectedTypes = null)
    : IBulkRosterProvider, IBulkRosterFileDownloader, IBulkRosterCheckpointProvider
{
    public static IReadOnlyList<LicenseTypeDefinition> TypeCatalog { get; } = NewJerseyNjdobiBulkImportService
        .LicenseCategories.Select(category =>
            new LicenseTypeDefinition(category.Name, LicenseTypeDefinition.RealEstate, category.IsFirm)).ToArray();
    public IReadOnlyList<LicenseTypeDefinition> Types => TypeCatalog;
    public string? TypeNote => "Only the selected NJDOBI license categories are searched and saved; categories you skip are not "
        + "collected, and the partial roster is held for review.";

    public BulkRosterResumePolicy ResumePolicy => new(
        TimeSpan.FromHours(24), false,
        "Completed partitions are reused; the current acquisition must still reconcile every category before publication.");
    public bool SupportsDownload => true;
    public TimeSpan DownloadTimeout => Timeout.InfiniteTimeSpan;
    public string State => "New Jersey";
    public string ArchiveFolder => "new-jersey-njdobi-bulk";
    public string ParserVersion => NewJerseyNjdobiBulkImportService.ParserVersion;
    public string Layout => "Adaptive NJDOBI active individual/firm capture; 50-row result pages; exact profile dates, business details and employment reference with resumable per-license checkpoints";
    public BulkRosterHumanVerificationPolicy HumanVerification => new(
        "NJDOBI can serve an Imperva automated-access challenge.",
        BulkRosterHumanVerification.StandardWaitPolicy,
        BulkRosterHumanVerification.StandardResumePolicy);
    public IReadOnlyList<FloridaBulkFileDefinition> Files => NewJerseyNjdobiBulkImportService.Definitions;
    public string? RowCountUrl => null;

    public Task<long?> GetPublishedRowsAsync(IHttpClientFactory clients, CancellationToken ct) =>
        Task.FromResult<long?>(null);

    public Task<long> CheckFileAsync(string path, FloridaBulkFileDefinition file, CancellationToken ct,
        Action<long>? progress = null)
    {
        if (file != Files[0]) throw new InvalidDataException("Unknown New Jersey capture file.");
        var count = NewJerseyNjdobiBulkImportService.CheckFile(path, ct);
        progress?.Invoke(count);
        return Task.FromResult(count);
    }

    public Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateAsync(string root, CancellationToken ct,
        Action<string, long, long>? progress) =>
        NewJerseyNjdobiBulkImportService.ValidateArchiveAsync(root, ct, progress);

    public Task<Guid> ImportAsync(IServiceProvider services, string root, CancellationToken ct,
        Action<string, long, long>? progress, Action<long>? staged) =>
        services.GetRequiredService<NewJerseyNjdobiBulkImportService>().ImportArchiveAsync(root, ct, progress, staged);

    public Task<BulkRosterDownloadResult> DownloadFileAsync(HttpClient client, string path,
        FloridaBulkFileDefinition file, CancellationToken ct, Action<long, long?> progress) =>
        DownloadFileAsync(client, path, file, ct, progress, (_, _, _) => { });

    public async Task<BulkRosterDownloadResult> DownloadFileAsync(HttpClient client, string path,
        FloridaBulkFileDefinition file, CancellationToken ct, Action<long, long?> progress,
        Action<string, long, long?> recordProgress)
    {
        if (file != Files[0]) throw new InvalidDataException("Unknown New Jersey capture file.");
        if (File.Exists(path)) throw new IOException("New Jersey capture output already exists.");
        FileStream? lease = null;
        if (checkpointRoot is not null)
        {
            Directory.CreateDirectory(checkpointRoot);
            lease = new FileStream(Path.Combine(checkpointRoot, "collection.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        await using var checkpointLease = lease;

        using var playwright = await Playwright.CreateAsync();
        var profileRoot = checkpointRoot is not null
            ? Path.Combine(checkpointRoot, "browser-profile")
            : Path.Combine(Path.GetTempPath(), "lms-new-jersey-collector-profile");
        var rows = new Dictionary<string, NewJerseyNjdobiRowCapture>(StringComparer.Ordinal);
        using var checkpointIndex = checkpointRoot is null ? null : new CollectorCheckpointIndex(checkpointRoot,
            message => recordProgress($"New Jersey: {message}", rows.Count, null));
        var previousIndex = checkpointRoot is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : await ScrapingCollectorKit.LoadListingIndexAsync(checkpointRoot, "new-jersey-roster", ct);
        var activeMarker = checkpointRoot is null ? null : Path.Combine(checkpointRoot, "active-capture.json");
        var resumeCheckpoints = activeMarker is null || File.Exists(activeMarker) || previousIndex.Count == 0;
        var completedThisRun = new HashSet<string>(StringComparer.Ordinal);
        if (activeMarker is not null && !File.Exists(activeMarker))
            await ScrapingCollectorKit.SaveJsonAsync(activeMarker,
                new { startedAtUtc = DateTime.UtcNow }, ct);
        await using var session = new NewJerseyCollectorSession(playwright, profileRoot,
            message => recordProgress(message, rows.Count, null), egressIpRotator);
        var unresolved = new List<string>();
        var queue = new Queue<(string Code, string Name, string Prefix)>();
        var chosen = selectedTypes?.Invoke();
        var activeCategories = NewJerseyNjdobiBulkImportService.LicenseCategories
            .Where(category => chosen is null || chosen.Contains(category.Name)).ToArray();
        if (activeCategories.Length == 0)
            throw new InvalidOperationException("No New Jersey license types are selected for collection.");
        if (chosen is not null)
            recordProgress($"Partial collection: only {string.Join(", ", activeCategories.Select(c => c.Name))}; "
                + "the result will be held for review.", rows.Count, null);
        foreach (var category in activeCategories)
        foreach (var letter in "ABCDEFGHIJKLMNOPQRSTUVWXYZ")
            queue.Enqueue((category.Code, category.Name, letter.ToString()));

        if (checkpointRoot is not null && resumeCheckpoints)
        {
            var categories = activeCategories
                .ToDictionary(category => category.Code, category => category.Name, StringComparer.Ordinal);
            var partitionsRoot = Path.Combine(checkpointRoot, "partitions");
            var files = Directory.Exists(partitionsRoot)
                ? Directory.GetFiles(partitionsRoot, "*.json")
                : [];
            var heartbeat = new ProgressHeartbeat();
            var scanned = 0;
            var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            recordProgress($"New Jersey starting listing checkpoint scan: 0/{files.Length:N0} scanned",
                rows.Count, null);
            foreach (var checkpointFile in files)
            {
                ct.ThrowIfCancellationRequested();
                if (heartbeat.Due() && scanned > 0)
                    recordProgress($"New Jersey indexing saved listing partitions: {scanned:N0}/{files.Length:N0} "
                        + $"scanned; {rows.Count:N0} distinct records restored", rows.Count, null);
                var checkpoint = JsonSerializer.Deserialize<NewJerseyPartitionCheckpoint>(
                    await checkpointIndex!.ReadAsync(checkpointFile, ct), options)
                    ?? throw new InvalidDataException($"New Jersey partition checkpoint {checkpointFile} is empty.");
                scanned++;
                var separator = checkpoint.Partition.IndexOf(':');
                if (separator <= 0 || separator == checkpoint.Partition.Length - 1
                    || !categories.TryGetValue(checkpoint.Partition[..separator], out var categoryName)
                    || checkpoint.ReportedTotal < 0 || checkpoint.ReportedTotal > 500 || checkpoint.Rows is null
                    || (checkpoint.CapturedRows ?? checkpoint.Rows.Length) != checkpoint.ReportedTotal
                    || !checkpoint.Rows.All(row => IsUsableResultRow(row, checkpoint.Partition, categoryName)))
                    continue;
                foreach (var row in checkpoint.Rows)
                    rows.TryAdd(row.LicenseReference, row);
            }
            recordProgress($"New Jersey listing checkpoint scan complete: {scanned:N0}/{files.Length:N0} scanned; "
                + $"{rows.Count:N0} distinct records restored; {checkpointIndex!.CacheHits:N0} read from the index",
                rows.Count, null);
            if (rows.Count > 0)
                await SaveTypeTotalsAsync(checkpointRoot, rows.Values, ct);
        }

        var partitionsVisited = 0;
        while (queue.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (categoryCode, categoryName, partition) = queue.Dequeue();
            var partitionKey = $"{categoryCode}:{partition}";
            var checkpointFile = checkpointRoot is null
                ? null
                : Path.Combine(checkpointRoot, "partitions", partitionKey.Replace(':', '-') + ".json");
            IReadOnlyList<NewJerseyNjdobiRowCapture>? savedRows = null;

            if (checkpointFile is not null && File.Exists(checkpointFile)
                && (resumeCheckpoints || completedThisRun.Contains(partitionKey)))
            {
                var bytes = await checkpointIndex!.ReadAsync(checkpointFile, ct);
                if (bytes.Length is <= 0 or > 16 * 1024 * 1024)
                    throw new InvalidDataException("New Jersey partition checkpoint is empty or oversized.");
                var checkpoint = System.Text.Json.JsonSerializer.Deserialize<NewJerseyPartitionCheckpoint>(
                    bytes, new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                    ?? throw new InvalidDataException("New Jersey partition checkpoint is empty.");
                if (checkpoint.Partition != partitionKey || checkpoint.ReportedTotal > 500
                    || checkpoint.Rows is null)
                    throw new InvalidDataException("Invalid New Jersey partition checkpoint.");
                if ((checkpoint.CapturedRows ?? checkpoint.Rows.Length) == checkpoint.ReportedTotal
                    && (checkpoint.ReportedTotal > 0 || checkpoint.CapturedRows is not null)
                    && checkpoint.Rows.All(row => IsUsableResultRow(row, partitionKey, categoryName)))
                    savedRows = checkpoint.Rows;
                else
                {
                    recordProgress($"Revisiting incomplete partition {partitionKey}; listing rows will be reacquired", rows.Count, null);
                }
            }

            if (savedRows is null)
            {
                if (!session.IsOpen)
                    await session.OpenAsync(ct);
                var first = await PostPartitionAsync(session, categoryCode, partition, ct);
                EnsureNotChallenge(first);
                var total = ParseReportedTotal(first);
                partitionsVisited++;

                if (total > 500)
                {
                    if (partition.Length >= 4)
                    {
                        unresolved.Add(partitionKey);
                        recordProgress($"Partition {partitionKey} still exceeds 500; retained as unresolved", rows.Count, null);
                        continue;
                    }
                    for (var index = 25; index >= 0; index--)
                    {
                        var letter = (char)('A' + index);
                        queue.EnqueueFirst((categoryCode, categoryName, partition + letter));
                    }
                    recordProgress($"Splitting partition {partition}: {total:N0} reported matches", rows.Count, null);
                    continue;
                }

                var partitionRows = new List<NewJerseyNjdobiRowCapture>();
                var deferredPartition = false;
                var splitMalformedPartition = false;
                for (var offset = 0; offset < total; offset += 50)
                {
                    ct.ThrowIfCancellationRequested();
                    IReadOnlyList<NewJerseyNjdobiRowCapture> pageRows;
                    try
                    {
                        var html = offset == 0 ? first : await GetPartitionPageAsync(
                            session, categoryCode, partition, offset, total, ct, recordProgress, rows.Count);
                        pageRows = ParsePartitionPage(html, partitionKey, categoryName, offset, total);
                    }
                    catch (InvalidDataException error)
                    {
                        if (partition.Length < 4)
                        {
                            for (var index = 25; index >= 0; index--)
                            {
                                var letter = (char)('A' + index);
                                queue.EnqueueFirst((categoryCode, categoryName, partition + letter));
                            }
                            splitMalformedPartition = true;
                            recordProgress($"{error.Message} Splitting {partitionKey} into finer prefixes "
                                + "to avoid the invalid page; saved records retained.", rows.Count, null);
                        }
                        else
                        {
                            unresolved.Add(partitionKey);
                            deferredPartition = true;
                            recordProgress($"{error.Message} Deferring {partitionKey} for later review; "
                                + "the campaign will continue without counting incomplete rows.",
                                rows.Count, null);
                        }
                        break;
                    }
                    foreach (var row in pageRows)
                    {
                        partitionRows.Add(row);
                        recordProgress($"{partitionKey}: {partitionRows.Count:N0}/{total:N0} result rows; {row.LicenseReference}",
                            rows.Count + partitionRows.Count, null);
                    }
                    recordProgress($"{partition}: page {offset / 50 + 1:N0}/{Math.Max(1, (total + 49) / 50):N0}; {partitionRows.Count:N0} rows",
                        rows.Count + partitionRows.Count, null);
                }
                if (splitMalformedPartition || deferredPartition) continue;

                var distinctPartitionRows = partitionRows
                    .GroupBy(row => row.LicenseReference, StringComparer.Ordinal)
                    .Select(group => group.First())
                    .ToArray();
                if (partitionRows.Count != total)
                    throw new InvalidDataException($"New Jersey partition {partitionKey} returned {partitionRows.Count} source rows; expected {total}. Prior checkpoints retained for recovery.");

                if (checkpointFile is not null)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(checkpointFile)!);
                    var checkpoint = new NewJerseyPartitionCheckpoint(partitionKey, total,
                        DateTime.UtcNow, distinctPartitionRows, partitionRows.Count);
                    await ScrapingCollectorKit.SaveJsonAsync(checkpointFile, checkpoint, ct);
                }
                savedRows = distinctPartitionRows;
            }
            completedThisRun.Add(partitionKey);

            foreach (var row in savedRows)
                rows.TryAdd(row.LicenseReference, row);
            if (checkpointRoot is not null)
                await SaveTypeTotalsAsync(checkpointRoot, rows.Values, ct);
            recordProgress($"Partition {partitionKey} saved; {rows.Count:N0} distinct records", rows.Count, null);
        }

        if (unresolved.Count > 0)
            throw new InvalidDataException(
                $"New Jersey adaptive capture stopped with unresolved partitions: {string.Join(", ", unresolved)}.");
        if (rows.Count == 0)
            throw new InvalidDataException("New Jersey capture returned no active-salesperson rows.");

        var listingIndex = rows.Values.ToDictionary(row => row.LicenseReference,
            row => ScrapingCollectorKit.ListingFingerprint(row),
            StringComparer.Ordinal);
        var detailCount = 0;
        var detailDeferred = 0;
        var detailIndex = ScrapingCollectorKit.TrackDetailIndex("New Jersey", listingIndex.Count);
        recordProgress(detailIndex.StartingMessage(), detailCount, listingIndex.Count);
        foreach (var (reference, listingFingerprint) in listingIndex.OrderBy(
                     pair => pair.Key, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            var checkpoint = checkpointRoot is null ? null
                : ScrapingCollectorKit.CheckpointPath(checkpointRoot, "new-jersey-details", reference);
            var saved = checkpoint is null ? null
                : await ScrapingCollectorKit.LoadDetailCheckpointAsync<
                    NewJerseyNjdobiRowCapture>(checkpoint, ct);
            var savedCombinedFingerprint = saved is null ? null
                : ScrapingCollectorKit.CombinedFingerprint(
                    listingFingerprint, saved.Detail);
            if (CanReuseDeferred(saved?.Detail, saved?.CombinedFingerprint,
                    savedCombinedFingerprint))
            {
                rows[reference] = saved!.Detail;
                detailDeferred++;
                if (detailIndex.MarkReused())
                    recordProgress(detailIndex.Message(detailCount, detailDeferred),
                        detailCount, listingIndex.Count);
                continue;
            }
            if (saved is not null
                && string.Equals(saved.CombinedFingerprint, savedCombinedFingerprint,
                    StringComparison.OrdinalIgnoreCase)
                && saved.Detail.ProfileError is null && HasUsableProfile(saved.Detail))
            {
                rows[reference] = saved.Detail;
                detailCount++;
                if (detailIndex.MarkReused())
                    recordProgress(detailIndex.Message(detailCount, detailDeferred),
                        detailCount, listingIndex.Count);
                continue;
            }

            if (!session.IsOpen)
                await session.OpenAsync(ct);
            var profile = await FetchProfileOrDeferAsync(
                session, rows[reference], ct,
                message => recordProgress(message, detailCount, listingIndex.Count));
            rows[reference] = profile;
            if (profile.ProfileError is null)
                detailCount++;
            else
                detailDeferred++;
            if (checkpoint is not null)
                await ScrapingCollectorKit.SaveDetailCheckpointAsync(
                    checkpoint, profile, listingFingerprint, ct);
            detailIndex.MarkFetched();
            recordProgress($"{detailIndex.Message(detailCount, detailDeferred)} ({reference})",
                detailCount, listingIndex.Count);
        }
        recordProgress(detailIndex.CompleteMessage(detailCount, detailDeferred), detailCount, listingIndex.Count);
        var deferredReferences = listingIndex.Keys
            .Where(reference => ShouldRetryDeferred(rows[reference]))
            .OrderBy(reference => reference, StringComparer.Ordinal)
            .ToArray();
        for (var index = 0; index < deferredReferences.Length; index++)
        {
            ct.ThrowIfCancellationRequested();
            var reference = deferredReferences[index];
            if (!session.IsOpen)
                await session.OpenAsync(ct);
            recordProgress(
                $"New Jersey deferred-detail retry {index + 1:N0}/{deferredReferences.Length:N0}; {reference}",
                detailCount, listingIndex.Count);
            var retried = await FetchProfileOrDeferAsync(
                session, rows[reference], ct,
                message => recordProgress(message, detailCount, listingIndex.Count),
                maximumAttempts: 1);
            rows[reference] = retried;
            var checkpoint = checkpointRoot is null ? null
                : ScrapingCollectorKit.CheckpointPath(
                    checkpointRoot, "new-jersey-details", reference);
            if (checkpoint is not null)
                await ScrapingCollectorKit.SaveDetailCheckpointAsync(
                    checkpoint, retried, listingIndex[reference], ct);
            if (retried.ProfileError is null && HasUsableProfile(retried))
            {
                detailCount++;
                detailDeferred--;
            }
            recordProgress(
                $"New Jersey deferred-detail retry complete; {detailCount:N0}/{listingIndex.Count:N0} "
                + $"verified, {detailDeferred:N0} deferred ({reference})",
                detailCount, listingIndex.Count);
            await Task.Delay(ScrapingCollectorKit.DetailPacing * 2, ct);
        }
        if (detailCount == 0)
            throw new InvalidDataException(
                "New Jersey captured listings but no exact profile details were verified.");
        // A partial run only saw the selected types: keep every other type's detail checkpoints and index entries
        // so a later run of those types resumes from them instead of re-fetching.
        if (checkpointRoot is not null && chosen is null)
            foreach (var obsolete in ScrapingCollectorKit.ObsoleteDetailCheckpoints(
                         checkpointRoot, "new-jersey-details", listingIndex.Keys))
                File.Delete(obsolete);

        var ordered = rows.Values
            .OrderBy(row => row.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(row => row.LicenseReference, StringComparer.Ordinal)
            .ToArray();
        var currentIndex = rows.Values.ToDictionary(row => row.LicenseReference,
            row => ScrapingCollectorKit.CombinedFingerprint(
                listingIndex[row.LicenseReference], row), StringComparer.Ordinal);
        var delta = ScrapingCollectorKit.CompareListingIndexes(previousIndex, currentIndex);
        recordProgress($"New Jersey update complete; {delta.Added:N0} new, {delta.Changed:N0} changed, "
            + $"{delta.Unchanged:N0} unchanged, {delta.Removed:N0} removed", ordered.Length, ordered.Length);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using var stream = new StreamWriter(path, false, new UTF8Encoding(false));
        await stream.WriteLineAsync("LicenseReference,Name,EmployeeReference,BusinessAddress,LicenseType,LicenseStatus,Partition,StatusDate,Expiration,FirstLicensed,EmployerName,EmployerReference,EmployerAddress,EmployerPhone,ProfileError");
        foreach (var row in ordered)
        {
            await stream.WriteLineAsync(string.Join(',', new[]
            {
                EscapeCsv(row.LicenseReference),
                EscapeCsv(row.Name),
                EscapeCsv(row.EmployeeReference),
                EscapeCsv(row.BusinessAddress),
                EscapeCsv(row.LicenseType),
                "ACTIVELY LICENSED",
                EscapeCsv(row.Partition),
                EscapeCsv(row.StatusDate ?? ""),
                EscapeCsv(row.Expiration ?? ""),
                EscapeCsv(row.FirstLicensed ?? ""),
                EscapeCsv(row.EmployerName ?? ""),
                EscapeCsv(row.EmployerReference ?? ""),
                EscapeCsv(row.EmployerAddress ?? ""),
                EscapeCsv(row.EmployerPhone ?? ""),
                EscapeCsv(row.ProfileError ?? "")
            }));
        }
        await stream.DisposeAsync();
        if (checkpointRoot is not null)
        {
            var saved = chosen is null
                ? currentIndex
                : previousIndex.Concat(currentIndex).GroupBy(pair => pair.Key, StringComparer.Ordinal)
                    .ToDictionary(group => group.Key, group => group.Last().Value, StringComparer.Ordinal);
            await ScrapingCollectorKit.SaveListingIndexAsync(checkpointRoot, "new-jersey-roster", saved, ct);
        }
        if (activeMarker is not null) File.Delete(activeMarker);

        progress(new FileInfo(path).Length, new FileInfo(path).Length);
        recordProgress($"New Jersey capture complete: {ordered.Length:N0} distinct active licensees and firms "
            + $"across {partitionsVisited:N0} partitions; {detailCount:N0} exact details, "
            + $"{detailDeferred:N0} deferred for review",
            ordered.Length, ordered.Length);
        return new BulkRosterDownloadResult(new FileInfo(path).Length, null, null);
    }

    internal static async Task OpenVerifiedSearchAsync(IPage page, CancellationToken ct,
        Action<string, long, long?> report)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        report("Opening NJDOBI public licensee search; complete any normal access challenge if shown", 0, null);
        try
        {
            await page.GotoAsync(NewJerseyNjdobiBulkImportService.SourceUrl, new PageGotoOptions
            {
                WaitUntil = WaitUntilState.DOMContentLoaded,
                Timeout = 30_000
            });
        }
        catch (Exception error) when (error is PlaywrightException or TimeoutException)
        {
            report("New Jersey lookup navigation timed out; the collector will restore a fresh session", 0, null);
        }
        while (true)
        {
            try { timeout.Token.ThrowIfCancellationRequested(); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException("New Jersey lookup did not become usable within 60 seconds.");
            }
            var text = await page.Locator("body").InnerTextAsync();
            if (text.Contains("Real Estate Licensee Search", StringComparison.OrdinalIgnoreCase)
                && await page.GetByRole(AriaRole.Button, new PageGetByRoleOptions
                {
                    Name = "Search", Exact = true
                }).CountAsync() > 0)
                return;
            if (IsChallenge(text))
            {
                report("New Jersey automated-access challenge is visible; restoring a fresh session after the wait", 0, null);
                await Task.Delay(TimeSpan.FromSeconds(15), timeout.Token);
                continue;
            }
            var state = SearchReadinessMessage(page.Url, text);
            report(state, 0, null);
            if (IsBrowserErrorPage(page.Url, text))
                throw new IOException(state);
            await Task.Delay(TimeSpan.FromSeconds(5), timeout.Token);
        }
    }

    internal static string SearchReadinessMessage(string url, string bodyText)
    {
        if (IsBrowserErrorPage(url, bodyText))
            return $"New Jersey lookup cannot load from the collector browser ({BrowserErrorSummary(bodyText)}).";
        var summary = Regex.Replace(bodyText, @"\s+", " ").Trim();
        if (summary.Length > 120) summary = summary[..120] + "...";
        return string.IsNullOrWhiteSpace(summary)
            ? "New Jersey collector browser returned an empty page while opening the lookup."
            : $"New Jersey collector browser is checking an unrecognized lookup page: {summary}";
    }

    internal static bool IsBrowserErrorPage(string url, string bodyText) =>
        ScrapingCollectorKit.IsBrowserErrorPage(url, bodyText);

    private static string BrowserErrorSummary(string bodyText)
    {
        var match = Regex.Match(bodyText, @"ERR_[A-Z_]+");
        return match.Success ? match.Value : "browser network error";
    }

    private static Task SaveTypeTotalsAsync(string root,
        IEnumerable<NewJerseyNjdobiRowCapture> rows, CancellationToken ct)
    {
        var totals = rows
            .GroupBy(row => row.LicenseType, StringComparer.OrdinalIgnoreCase)
            .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
        return ScrapingCollectorKit.SaveJsonAsync(Path.Combine(root, "type-totals.json"),
            new NewJerseyTypeProgress(DateTime.UtcNow, totals), ct);
    }

    private static async Task<string> PostPartitionAsync(NewJerseyCollectorSession session, string categoryCode, string partition,
        CancellationToken ct)
    {
        var values = new Dictionary<string, string>
        {
            ["LicenseeName"] = partition,
            ["LicenseeRefNum"] = "",
            ["LicenseType"] = categoryCode,
            ["LicenseStatus"] = "ACTIVELY LICENSED"
        };
        var html = await session.ReadAsync(
            "https://www-dobi.nj.gov/DOBI_LicSearch/recLicenseeSearchServlet",
            EncodeForm(values), ct);
        return html;
    }

    internal static bool IsUsableResultRow(NewJerseyNjdobiRowCapture row,
        string? expectedPartition = null, string? expectedLicenseType = null) =>
        Regex.IsMatch(row.LicenseReference, @"^\d{7}$")
        && !string.IsNullOrWhiteSpace(row.Name)
        && NewJerseyNjdobiBulkImportService.LicenseCategories.Any(category =>
            category.Name == row.LicenseType)
        && !string.IsNullOrWhiteSpace(row.Partition)
        && (expectedPartition is null || row.Partition == expectedPartition)
        && (expectedLicenseType is null || row.LicenseType == expectedLicenseType);

    public static NewJerseyNjdobiRowCapture ParseProfileDetails(NewJerseyNjdobiRowCapture row, string html)
    {
        var text = Regex.Replace(html, @"<br\s*/?>", "\n", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"<[^>]+>", "\n", RegexOptions.IgnoreCase);
        text = WebUtility.HtmlDecode(text);
        text = Regex.Replace(text, @"[ \t]+\n", "\n");
        text = Regex.Replace(text, @"\n{3,}", "\n\n");

        string? Label(string name)
        {
            var match = Regex.Match(text, @"(?mi)^" + Regex.Escape(name) + @"\s*:\s*(.+)$");
            return match.Success ? match.Groups[1].Value.Trim() : null;
        }

        string? LastLabel(string name)
        {
            Match? last = null;
            foreach (Match match in Regex.Matches(text, @"(?mi)^" + Regex.Escape(name) + @"\s*:\s*(.+)$"))
                last = match;
            return last?.Groups[1].Value.Trim();
        }

        var status = Label("License Status");
        var statusDate = status is null
            ? null
            : Regex.Match(status, @"\b\d{2}/\d{2}/\d{4}\b").Value;
        if (statusDate == "") statusDate = null;

        var employerAddress = Label("Address");
        if (employerAddress is not null)
        {
            var start = text.IndexOf("Address:", StringComparison.OrdinalIgnoreCase);
            if (start >= 0)
            {
                var tail = text[(start + "Address:".Length)..];
                var phone = Regex.Match(tail, @"(?ims)(.+?)\n\s*Phone\s+Number\(s\)\s*:");
                if (phone.Success)
                    employerAddress = phone.Groups[1].Value.Trim();
            }
        }

        return row with
        {
            StatusDate = statusDate,
            Expiration = Label("License Expiration"),
            FirstLicensed = Label("Date First Licensed in NJ"),
            EmployerName = LastLabel("Name"),
            EmployerReference = LastLabel("Reference number"),
            EmployerAddress = employerAddress,
            EmployerPhone = Label("Phone Number(s)"),
            ProfileError = null
        };
    }

    internal static bool CanReuseDeferred(
        NewJerseyNjdobiRowCapture? detail, string? savedFingerprint, string? currentFingerprint) =>
        detail?.ProfileError is not null
        && string.Equals(savedFingerprint, currentFingerprint, StringComparison.OrdinalIgnoreCase);

    internal static bool ShouldRetryDeferred(NewJerseyNjdobiRowCapture detail) =>
        detail.ProfileError is not null;

    private static async Task<NewJerseyNjdobiRowCapture> FetchProfileOrDeferAsync(
        NewJerseyCollectorSession session, NewJerseyNjdobiRowCapture row,
        CancellationToken ct, Action<string> report, int maximumAttempts = 2)
    {
        for (var attempt = 1; attempt <= maximumAttempts; attempt++)
        {
            try
            {
                var categoryCode = NewJerseyNjdobiBulkImportService.LicenseCategories
                    .Single(category => category.Name == row.LicenseType).Code;
                var form = EncodeForm(new Dictionary<string, string>
                {
                    ["refNum"] = row.LicenseReference,
                    ["licCode"] = "",
                    ["licName"] = "",
                    ["licStatus"] = "ACTIVELY LICENSED",
                    ["empRefnum"] = row.EmployeeReference,
                    ["licType"] = categoryCode
                });
                var html = await session.ReadAsync(
                    "https://www-dobi.nj.gov/DOBI_LicSearch/licSearchResult?&callFunc=getRECEmployeeList",
                    form, ct);
                EnsureNotChallenge(html);
                var profile = ParseProfileDetails(row, html);
                ValidateProfile(profile, html);
                return profile;
            }
            catch (Exception error) when (!ct.IsCancellationRequested
                && (error is InvalidDataException or IOException or TimeoutException
                    or HttpRequestException or PlaywrightException or JsonException))
            {
                if (attempt < maximumAttempts)
                {
                    var reopen = error is InvalidDataException;
                    report($"New Jersey detail {row.LicenseReference} failed; "
                        + $"{(reopen ? "reopening the verified session and " : "")}retrying "
                        + $"{attempt}/{maximumAttempts}: {error.Message}");
                    if (reopen) await session.RefreshAsync(ct);
                    await Task.Delay(TimeSpan.FromSeconds(5 * attempt), ct);
                    continue;
                }
                return row with { ProfileError = error.Message };
            }
        }
        throw new InvalidOperationException("Unreachable New Jersey detail retry state.");
    }

    private static bool HasUsableProfile(NewJerseyNjdobiRowCapture? row) =>
        row is not null && row.ProfileError is null
        && !string.IsNullOrWhiteSpace(row.StatusDate)
        && !string.IsNullOrWhiteSpace(row.Expiration)
        && !string.IsNullOrWhiteSpace(row.FirstLicensed);

    internal const string ProfileValidationPrefix = "New Jersey profile did not validate: ";

    internal static void ValidateProfile(NewJerseyNjdobiRowCapture profile, string html)
    {
        var failure = ProfileValidationFailure(profile, html);
        if (failure is not null)
            throw new InvalidDataException(ProfileValidationPrefix + failure);
    }

    private static string? ProfileValidationFailure(NewJerseyNjdobiRowCapture profile, string html)
    {
        var text = WebUtility.HtmlDecode(Regex.Replace(
            Regex.Replace(html, @"<br\s*/?>", "\n", RegexOptions.IgnoreCase),
            @"<[^>]+>", "\n", RegexOptions.IgnoreCase));
        text = Regex.Replace(text, @"[ \t]+\n", "\n");
        var reference = Regex.Match(text, @"REFERENCE\s+NUMBER\s*:\s*(\d{7})",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        var licenseType = Regex.Match(text, @"License\s+Type\s*:\s*([^\r\n]+)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        var status = Regex.Match(text, @"License\s+Status\s*:\s*([^\r\n]+)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!reference.Success && !licenseType.Success && !status.Success)
            return "empty or unrecognized profile response.";
        if (!reference.Success) return "profile reference number was missing.";
        if (reference.Groups[1].Value != profile.LicenseReference)
            return "profile reference number did not match the roster row.";
        if (!licenseType.Success) return "license type was missing.";
        if (!licenseType.Groups[1].Value.Trim().Equals(profile.LicenseType, StringComparison.OrdinalIgnoreCase))
            return "license type did not match the roster row.";
        if (!status.Success) return "license status was missing.";
        if (!status.Groups[1].Value.Contains("ACTIVELY LICENSED", StringComparison.OrdinalIgnoreCase))
            return "license status was not active.";
        if (!HasUsableProfile(profile))
        {
            var missing = new[]
            {
                string.IsNullOrWhiteSpace(profile.StatusDate) ? "status date" : null,
                string.IsNullOrWhiteSpace(profile.Expiration) ? "expiration" : null,
                string.IsNullOrWhiteSpace(profile.FirstLicensed) ? "first licensed date" : null
            }.Where(value => value is not null);
            return $"required dates were missing ({string.Join(", ", missing)}).";
        }
        return null;
    }

    private static async Task<string> GetPartitionPageAsync(NewJerseyCollectorSession session,
        string categoryCode, string partition, int offset, int expectedTotal, CancellationToken ct,
        Action<string, long, long?> report, long restoredRows)
    {
        Exception? lastError = null;
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            if (attempt > 1)
            {
                await PostPartitionAsync(session, categoryCode, partition, ct);
                await Task.Delay(TimeSpan.FromSeconds(5 * attempt), ct);
            }
            var html = await session.ReadAsync(
                $"https://www-dobi.nj.gov/DOBI_LicSearch/LicenseeSearchResults.jsp?pager.offset={offset}",
                null, ct);
            try
            {
                ParsePartitionPage(html, $"{categoryCode}:{partition}",
                    NewJerseyNjdobiBulkImportService.LicenseCategories
                        .Single(category => category.Code == categoryCode).Name, offset, expectedTotal);
                return html;
            }
            catch (InvalidDataException error)
            {
                lastError = error;
                if (attempt < 3)
                {
                    report($"{error.Message} Re-submitting {categoryCode}:{partition} and retrying page "
                        + $"{offset / 50 + 1} ({attempt}/3); saved records retained.", restoredRows, null);
                    await session.RefreshAsync(ct);
                }
            }
        }
        throw lastError!;
    }

    internal static IReadOnlyList<NewJerseyNjdobiRowCapture> ParsePartitionPage(string html,
        string partitionKey, string licenseType, int offset, int total)
    {
        EnsureNotChallenge(html);
        ValidatePageRange(html, offset, total);
        var rows = ParseRows(html, partitionKey, licenseType);
        var expected = Math.Min(50, total - offset);
        if (rows.Count != expected)
        {
            var sourceRows = Regex.Matches(html, @"<tr[^>]*>.*?</tr>",
                RegexOptions.IgnoreCase | RegexOptions.Singleline).Cast<Match>()
                .Count(match => Regex.Matches(match.Value, @"<td[^>]*>", RegexOptions.IgnoreCase).Count == 7);
            throw new InvalidDataException(
                $"New Jersey {partitionKey} page {offset / 50 + 1} is short or invalid: "
                + $"accepted {rows.Count:N0} of {expected:N0} expected rows ({sourceRows:N0} seven-cell result rows returned). "
                + "Prior checkpoints retained.");
        }
        return rows;
    }

    public static int ParseReportedTotal(string html)
    {
        EnsureNotChallenge(html);
        var match = Regex.Match(html,
            @"of\s*<strong>(\d+)</strong>\s*found",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.None,
            CultureInfo.InvariantCulture, out var total))
            return total;
        if (Regex.IsMatch(html,
            @"No\s+(?:matching\s+)?(?:records|results|licensees|matches)\s+(?:(?:were\s+)?found|returned)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            return 0;
        // NJ omits the count/range entirely when the results fit on one page.
        // The old zero fallback silently discarded these small partitions.
        if (html.Contains("Licensee Search results", StringComparison.OrdinalIgnoreCase)
            && html.Contains("Licensee Name", StringComparison.OrdinalIgnoreCase)
            && html.Contains("Emp Ref Num", StringComparison.OrdinalIgnoreCase)
            && !Regex.IsMatch(html, @"pager\.offset\s*=\s*[1-9]\d*", RegexOptions.IgnoreCase))
        {
            var count = NewJerseyNjdobiBulkImportService.LicenseCategories
                .Sum(category => ParseRows(html, "", category.Name).Count);
            if (count is > 0 and <= 50) return count;
        }
        throw new InvalidDataException("New Jersey search response has no reported total or explicit no-results message.");
    }

    internal static void ValidatePageRange(string html, int offset, int total)
    {
        var text = WebUtility.HtmlDecode(Regex.Replace(html, "<[^>]+>", " "));
        var range = ScrapingCollectorKit.ParseResultRange(text);
        if (range is null && offset == 0 && total <= 50 && ParseReportedTotal(html) == total)
            return;
        if (range is null || range.Value.Start != offset + 1
            || range.Value.End != Math.Min(offset + 50, total) || range.Value.Total != total)
            throw new InvalidDataException("New Jersey paging returned a stale range or changed total; prior checkpoints retained.");
    }

    public static bool RequiresAdaptiveSplit(string partition, int total) =>
        total > 500 && partition.Length < 4;

    public static IReadOnlyList<string> AdaptiveChildren(string partition)
    {
        if (partition.Length >= 4)
            return Array.Empty<string>();
        return Enumerable.Range(0, 26)
            .Select(index => partition + (char)('A' + index))
            .ToArray();
    }

    public static IReadOnlyList<NewJerseyNjdobiRowCapture> ParseRows(string html, string partition,
        string licenseType = "SALESPERSON")
    {
        EnsureNotChallenge(html);
        var rows = new List<NewJerseyNjdobiRowCapture>();
        foreach (Match tr in Regex.Matches(html, @"<tr[^>]*>(.*?)</tr>", RegexOptions.IgnoreCase | RegexOptions.Singleline))
        {
            var cells = Regex.Matches(tr.Groups[1].Value, @"<td[^>]*>(.*?)</td>",
                RegexOptions.IgnoreCase | RegexOptions.Singleline);
            if (cells.Count != 7) continue;
            var values = cells.Cast<Match>().Select(match => DecodeCell(match.Groups[1].Value)).ToArray();
            var links = ParseOfficialRowLinks(cells);
            var reference = ResolveOfficialField(values[2], links?.LicenseReference);
            var employeeReference = ResolveOfficialField(values[1], links?.EmployeeReference);
            var displayedRowIsValid = Regex.IsMatch(values[2], @"^\d{7}$")
                && Regex.IsMatch(values[1], @"^\d{7}$")
                && values[4].Equals(licenseType, StringComparison.OrdinalIgnoreCase)
                && values[5].Equals("ACTIVELY LICENSED", StringComparison.OrdinalIgnoreCase);
            if (displayedRowIsValid)
            {
                rows.Add(new(values[2].Trim(), values[0].Trim(), values[1].Trim(), values[3].Trim(),
                    partition, licenseType, null, null, null, null, null, null, null, null));
                continue;
            }
            if (reference is null || employeeReference is null || links is null
                || !reference.Equals(links.LicenseReference, StringComparison.Ordinal)
                || !employeeReference.Equals(links.EmployeeReference, StringComparison.Ordinal)
                || !MatchesOfficialValue(values[4], licenseType)
                || !links.Code.Equals(
                    NewJerseyNjdobiBulkImportService.LicenseCategories
                        .SingleOrDefault(category => category.Name == licenseType).Code,
                    StringComparison.OrdinalIgnoreCase)
                || !links.StatusCode.Equals(links.Code, StringComparison.OrdinalIgnoreCase)
                || !MatchesOfficialValue(values[5], "ACTIVELY LICENSED")
                || !links.Status.Equals("ACTIVELY LICENSED", StringComparison.OrdinalIgnoreCase))
                continue;
            rows.Add(new(reference, values[0].Trim(), employeeReference, values[3].Trim(),
                partition, licenseType, null, null, null, null, null, null, null, null));
        }
        return rows;
    }

    private static OfficialRowLinks? ParseOfficialRowLinks(MatchCollection cells)
    {
        var nameLink = Regex.Match(WebUtility.HtmlDecode(cells[0].Groups[1].Value),
            @"getRealEstateList\(\s*['""](?<reference>\d+)\s*,\s*(?<code>[A-Z]+)\s*,",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        var statusLink = Regex.Match(WebUtility.HtmlDecode(cells[5].Groups[1].Value),
            @"getRECEmployeeList\(\s*['""](?<reference>\d+)\s*,\s*(?<employee>\d+)\s*,"
            + @"\s*(?<status>[^,'""]+)\s*,\s*(?<code>[A-Z]+)\s*['""]\s*\)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!nameLink.Success || !statusLink.Success
            || !nameLink.Groups["reference"].Value.Equals(
                statusLink.Groups["reference"].Value, StringComparison.Ordinal))
            return null;
        return new(
            nameLink.Groups["reference"].Value,
            statusLink.Groups["employee"].Value,
            statusLink.Groups["status"].Value.Replace('!', ' ').Trim(),
            nameLink.Groups["code"].Value,
            statusLink.Groups["code"].Value);
    }

    private static string? ResolveOfficialField(string displayed, string? official)
    {
        var text = displayed.Trim();
        if (!Regex.IsMatch(official ?? "", @"^\d{7}$")) return null;
        return IsBlankOfficialValue(text) || text == official ? official : null;
    }

    private static bool MatchesOfficialValue(string displayed, string expected) =>
        IsBlankOfficialValue(displayed)
        || displayed.Trim().Equals(expected, StringComparison.OrdinalIgnoreCase);

    private static bool IsBlankOfficialValue(string value) =>
        value.Length == 0 || value.Equals("null", StringComparison.OrdinalIgnoreCase);

    private sealed record OfficialRowLinks(
        string LicenseReference, string EmployeeReference, string Status, string Code, string StatusCode);

    private static string DecodeCell(string html)
    {
        var text = Regex.Replace(html, @"<br\s*/?>", "\n", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"<[^>]+>", "", RegexOptions.IgnoreCase);
        text = WebUtility.HtmlDecode(text);
        return Regex.Replace(text, @"[ \t]+", " ").Trim();
    }

    private static void EnsureNotChallenge(string html)
    {
        if (IsChallenge(html))
        {
            throw new BulkRosterSourceException(
                "New Jersey returned an automated-access challenge; retrying after a 3-minute cooldown.",
                HttpStatusCode.TooManyRequests, DateTimeOffset.UtcNow.AddMinutes(3));
        }
    }

    internal static bool IsChallenge(string text) =>
        ScrapingCollectorKit.IsAccessBlock(text);

    internal static string EncodeForm(IReadOnlyDictionary<string, string> values) =>
        string.Join("&", values.Select(pair =>
            $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value).Replace("%20", "+")}"));

    private static string EscapeCsv(string value)
    {
        value = Regex.Replace(value, @"\r?\n", " ");
        if (!value.Contains(',') && !value.Contains('"') && !value.Contains('\n') && !value.Contains('\r'))
            return value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }

    private sealed record NewJerseyPartitionCheckpoint(
        string Partition,
        int ReportedTotal,
        DateTime RetrievedAtUtc,
        NewJerseyNjdobiRowCapture[] Rows,
        int? CapturedRows = null);

}

internal static class QueueExtensions
{
    public static void EnqueueFirst<T>(this Queue<T> queue, T item)
    {
        var remaining = queue.ToArray();
        queue.Clear();
        queue.Enqueue(item);
        foreach (var value in remaining) queue.Enqueue(value);
    }
}

public sealed class NewJerseyBulkCollectionOptions : FloridaBulkCollectionOptions;

public sealed class NewJerseyBulkCollectionService(IServiceScopeFactory scopes, IHttpClientFactory clients,
    IHostApplicationLifetime lifetime, IWebHostEnvironment environment,
    IOptions<NewJerseyBulkCollectionOptions> options, ILogger<NewJerseyBulkCollectionService> logger,
    EgressIpRotator egressIpRotator,
    LicenseTypeSelection? typeSelection = null,
    BulkCollectionScheduleStore? schedules = null)
    : BulkCollectionService(scopes, clients, lifetime, environment, options.Value, logger,
        new NewJerseyNjdobiBulkRosterProvider(Path.Combine(environment.ContentRootPath,
            string.IsNullOrWhiteSpace(options.Value.ArchiveDirectory)
                ? Path.Combine("App_Data", "new-jersey-njdobi-bulk")
                : options.Value.ArchiveDirectory, "checkpoints"), egressIpRotator,
            () => typeSelection?.Selected("New Jersey", NewJerseyNjdobiBulkRosterProvider.TypeCatalog)), schedules);
