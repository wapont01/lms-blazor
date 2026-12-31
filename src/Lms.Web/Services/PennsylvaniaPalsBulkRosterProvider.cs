using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lms.Application.Services;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;

namespace Lms.Web.Services;

public sealed class PennsylvaniaPalsBulkRosterProvider(string? checkpointRoot = null,
    EgressIpRotator? egressIpRotator = null, Func<IReadOnlySet<string>?>? selectedTypes = null)
    : IBulkRosterProvider, IBulkRosterFileDownloader, IBulkRosterCheckpointProvider
{
    public static IReadOnlyList<LicenseTypeDefinition> TypeCatalog { get; } = new[]
    {
        "Real Estate Salesperson-Standard", "Real Estate Salesperson-Reciprocal",
        "Associate Broker (AB)-Standard", "Associate Broker (AB)-Reciprocal",
        "Broker (Sole Proprietor)-Standard", "Broker (Sole Proprietor)-Reciprocal",
        "Broker (Corp LLC Partner)-Standard", "Broker (Corp LLC Partner)-Reciprocal",
        "Broker Multi-Licensee-Standard", "Broker Multi-Licensee-Reciprocal", "Broker Exam (BE)",
        "Builder Owner Salesperson-Standard", "Builder Owner Salesperson-Reciprocal", "Builder-Owner Registration",
        "Campground Membership Salesperson-STD", "Time Share Salesperson-Standard",
        "Cemetery Salesperson-Standard", "Cemetery Associate Broker-Standard",
        "Cemetery Broker (Sole Prop)-Standard", "Cemetery Broker (Corp Partner LLC)-STD",
        "Cemetery Broker of Record-Standard", "Cemetery Registration-Standard",
        "Rental Listing Referral Agent (RR)-STD", "Rental Listing Referral Agent (SR)-STD",
        "Manager of Record-Standard", "Promotional Property", "Promotional Property Developer",
        "Branch Office", "Real Estate Education Provider (RE)", "Real Estate Education Provider (RU)",
        "Real Estate Education Provider (RUC)", "RE Satellite Education Provider",
        "Real Estate Instructor", "Real Estate Course", "Real Estate CE Course"
    }.Select(name => new LicenseTypeDefinition(name, LicenseTypeDefinition.RealEstate, name == "Branch Office")).ToArray();
    public IReadOnlyList<LicenseTypeDefinition> Types => TypeCatalog;
    public string? TypeNote => "PALS is searched one license type at a time, so only the selected types are walked; "
        + "saved results of skipped types are left out, and the partial roster is held for review.";
    public BulkRosterResumePolicy ResumePolicy => new(
        TimeSpan.FromDays(7), false,
        "Completed partitions and partial pages resume for seven days; every new campaign refreshes each listing and its detail before combined fingerprint comparison.");
    private const int MaximumPartitionRows = 500;
    private const int MaximumPrefixLength = 4;
    private const int MinimumRowsBeforePrefixSplit = 150;
    private const int MaximumDeferralPasses = 2;
    private const int PageSize = 50;
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public bool SupportsDownload => true;
    public TimeSpan DownloadTimeout => Timeout.InfiniteTimeSpan;
    public string State => PennsylvaniaPalsBulkImportService.State;
    public string ArchiveFolder => "pennsylvania-pals-bulk";
    public string ParserVersion => PennsylvaniaPalsBulkImportService.ParserVersion;
    public string Layout => "PALS adaptive person/facility prefix capture; 50-row API pages; 500-row partition limit";
    public BulkRosterHumanVerificationPolicy HumanVerification => new(
        "PALS security verification can appear after access loss or a session restoration.",
        BulkRosterHumanVerification.StandardWaitPolicy,
        BulkRosterHumanVerification.StandardResumePolicy);
    public IReadOnlyList<FloridaBulkFileDefinition> Files => PennsylvaniaPalsBulkImportService.Definitions;
    public string? RowCountUrl => null;
    public Task<long?> GetPublishedRowsAsync(IHttpClientFactory clients, CancellationToken ct) =>
        Task.FromResult<long?>(null);

    public Task<long> CheckFileAsync(string path, FloridaBulkFileDefinition file, CancellationToken ct,
        Action<long>? progress = null)
    {
        if (file != Files[0]) throw new InvalidDataException("Unknown Pennsylvania capture file.");
        var count = PennsylvaniaPalsBulkImportService.CheckFile(path, ct);
        progress?.Invoke(count);
        return Task.FromResult(count);
    }

    public Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateAsync(string root, CancellationToken ct,
        Action<string, long, long>? progress) =>
        PennsylvaniaPalsBulkImportService.ValidateArchiveAsync(root, ct, progress);

    public Task<Guid> ImportAsync(IServiceProvider services, string root, CancellationToken ct,
        Action<string, long, long>? progress, Action<long>? staged) =>
        services.GetRequiredService<PennsylvaniaPalsBulkImportService>().ImportArchiveAsync(
            root, ct, progress, staged);

    public Task<BulkRosterDownloadResult> DownloadFileAsync(HttpClient client, string path,
        FloridaBulkFileDefinition file, CancellationToken ct, Action<long, long?> progress) =>
        DownloadFileAsync(client, path, file, ct, progress, (_, _, _) => { });

    public async Task<BulkRosterDownloadResult> DownloadFileAsync(HttpClient client, string path,
        FloridaBulkFileDefinition file, CancellationToken ct, Action<long, long?> progress,
        Action<string, long, long?> recordProgress)
    {
        if (file != Files[0]) throw new InvalidDataException("Unknown Pennsylvania capture file.");
        if (File.Exists(path)) throw new IOException("Pennsylvania capture output already exists.");

        FileStream? lease = null;
        if (checkpointRoot is not null)
        {
            Directory.CreateDirectory(checkpointRoot);
            lease = new FileStream(Path.Combine(checkpointRoot, "collection.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        await using var checkpointLease = lease;

        var root = checkpointRoot ?? Path.Combine(Path.GetTempPath(),
            "lms-pennsylvania-pals-" + Guid.NewGuid().ToString("N"));
        var partitionsRoot = Path.Combine(root, "partitions");
        // Split decisions let a resumed run skip slow re-queries of broad parent partitions.
        var splitsRoot = Path.Combine(partitionsRoot, "splits");
        var profileRoot = Path.Combine(root, "browser-profile");
        Directory.CreateDirectory(splitsRoot);
        var activeMarker = Path.Combine(root, "active-capture.json");
        var hasActiveMarker = File.Exists(activeMarker);
        var campaign = await ScrapingCollectorKit.LoadJsonAsync<PennsylvaniaActiveCapture>(
            activeMarker, ct);
        var facilitiesFirst = campaign?.FacilitiesFirst == true;
        if (facilitiesFirst)
            recordProgress("Pennsylvania PALS starting with Facility searches; "
                + "individual listing and detail checkpoints will be restored afterward", 0, null);
        else
            recordProgress("Pennsylvania PALS starting resume preparation: loading the previous roster index", 0, null);
        var previousIndex = facilitiesFirst ? null : await ScrapingCollectorKit.LoadListingIndexAsync(
            root, "pennsylvania-roster", ct);
        var resumeCheckpoints = hasActiveMarker || previousIndex?.Count == 0;
        if (campaign is null)
        {
            campaign = new(DateTimeOffset.UtcNow);
            await ScrapingCollectorKit.SaveJsonAsync(activeMarker, campaign, ct);
        }
        var listingCutoffUtc = ListingCutoffUtc(campaign);
        var completedThisRun = new HashSet<string>(StringComparer.Ordinal);
        var allRows = new Dictionary<string, PennsylvaniaPalsRow>(StringComparer.OrdinalIgnoreCase);
        var typeTotals = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var warnings = new List<string>();
        var splitParents = new HashSet<string>(StringComparer.Ordinal);
        var restoredPartitions = new HashSet<string>(StringComparer.Ordinal);
        var initialDistinctRows = 0;
        var resumedPartitions = 0;
        var refreshedPartitions = 0;
        var walkedPartitions = 0;
        var walkHeartbeat = new ProgressHeartbeat();

        using var playwright = await Playwright.CreateAsync();
        await using var session = new PennsylvaniaPalsCollectorSession(playwright, profileRoot,
            (message, rows, expectedRows) => recordProgress(message,
                rows > 0 ? rows : allRows.Count, 0), egressIpRotator);
        var deferredDetails = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        (int Verified, int Deferred) detailCounts = default;
        var modes = facilitiesFirst
            ? new[] { PennsylvaniaPalsMode.Facility, PennsylvaniaPalsMode.Person }
            : new[] { PennsylvaniaPalsMode.Person, PennsylvaniaPalsMode.Facility };
        HashSet<string?>? savedSplitFiles = null;
        foreach (var mode in modes)
        {
            if (mode == PennsylvaniaPalsMode.Person)
            {
                var beforeRestore = allRows.Count;
                if (resumeCheckpoints)
                {
                    using var checkpointIndex = checkpointRoot is null ? null : new CollectorCheckpointIndex(root,
                        message => recordProgress($"Pennsylvania PALS: {message}", allRows.Count, null));
                    await RestoreSavedRowsAsync(partitionsRoot, allRows, typeTotals, splitParents,
                        listingCutoffUtc, ct, restoredPartitions, recordProgress, checkpointIndex,
                        onlyMode: facilitiesFirst ? PennsylvaniaPalsMode.Person : null);
                    if (checkpointIndex is not null)
                        recordProgress($"Pennsylvania PALS listing checkpoint index complete: "
                            + $"{checkpointIndex.CacheHits:N0} read from the index", allRows.Count, null);
                    savedSplitFiles = Directory.EnumerateFiles(splitsRoot, "*.json")
                        .Select(Path.GetFileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
                }
                var restored = allRows.Count - beforeRestore;
                if (selectedTypes?.Invoke() is { } keep)
                {
                    foreach (var key in allRows.Where(pair => !keep.Contains(pair.Value.LicenceType ?? "")).Select(pair => pair.Key).ToArray())
                        allRows.Remove(key);
                    restored = Math.Max(0, allRows.Count - beforeRestore);
                }
                if (restored > 0)
                {
                    await ReportTypeProgressAsync("Completed checkpoint totals remain available to collection.");
                    recordProgress($"Restored {restored:N0} distinct Pennsylvania credentials from completed partitions",
                        allRows.Count, null);
                    var candidates = allRows.Values.Where(row => !facilitiesFirst || row.IsFacility != 1);
                    detailCounts = await CollectDetailsAsync(session.ReadDetailAsync, root, allRows, candidates,
                        campaign.StartedAtUtc, warnings, recordProgress, ct, detailCounts,
                        deferredDetails: deferredDetails);
                }
                initialDistinctRows += restored;
                recordProgress("Pennsylvania PALS starting Person prefix walk; already restored listing and detail "
                    + "checkpoints will not be scanned again during the walk", allRows.Count, 0);
            }
            var scope = await session.DiscoverScopeAsync(mode, ct);
            var chosenTypes = selectedTypes?.Invoke();
            var queue = new Queue<PennsylvaniaPalsPartition>(
                scope.LicenseTypes.Where(type => chosenTypes is null || chosenTypes.Contains(type.Name)).Select(type =>
                    new PennsylvaniaPalsPartition(mode, type.Name, type.Value, "", "")));
            if (chosenTypes is not null)
                recordProgress($"Partial collection: {queue.Count:N0} {mode} license types selected; "
                    + "the result will be held for review.", allRows.Count, null);
            var deferred = new List<(PennsylvaniaPalsPartition Partition, string Error)>();
            var deferralPass = 0;
            while (queue.Count > 0 || (deferred.Count > 0 && deferralPass < MaximumDeferralPasses))
            {
                ct.ThrowIfCancellationRequested();
                if (queue.Count == 0)
                {
                    deferralPass++;
                    recordProgress($"Pennsylvania PALS: retrying {deferred.Count:N0} deferred {mode} partitions "
                        + $"(pass {deferralPass}/{MaximumDeferralPasses}); keeping the collector browser open",
                        allRows.Count, null);
                    foreach (var item in deferred) queue.Enqueue(item.Partition);
                    deferred.Clear();
                    continue;
                }
                var partition = queue.Dequeue();
                var partitionKey = partition.Key;
                walkedPartitions++;
                if (walkHeartbeat.Due())
                    recordProgress($"Pennsylvania PALS walking {mode} listing partitions: {walkedPartitions:N0} visited "
                        + $"({resumedPartitions:N0} reused, {refreshedPartitions:N0} freshly saved, "
                        + $"{queue.Count:N0} queued); at {partitionKey}", allRows.Count, 0);
                var checkpointName = CheckpointFileName(partitionKey);
                var checkpointPath = Path.Combine(partitionsRoot, checkpointName);
                var splitPath = Path.Combine(splitsRoot, checkpointName);
                var wasRestored = restoredPartitions.Contains(partitionKey);
                if ((!wasRestored || savedSplitFiles?.Contains(checkpointName) == true)
                    && await LoadSplitAsync(splitPath, partitionKey, ct) is { } savedSplit)
                {
                    EnqueueSplit(queue, partition, savedSplit.ByCounty, scope.Counties);
                    continue;
                }
                if (splitParents.Contains(partitionKey))
                {
                    EnqueueSplit(queue, partition, string.IsNullOrEmpty(partition.County), scope.Counties);
                    continue;
                }
                if (wasRestored)
                {
                    resumedPartitions++;
                    continue;
                }
                var checkpoint = resumeCheckpoints || completedThisRun.Contains(partitionKey)
                    ? await LoadCheckpointAsync(checkpointPath, partitionKey, mode, listingCutoffUtc, ct)
                    : null;
                if (checkpoint is null)
                {
                    recordProgress($"Pennsylvania PALS: querying {partitionKey}", allRows.Count, 0);
                    try
                    {
                        checkpoint = await CollectPartitionAsync(session, partition, checkpointPath + ".progress.json", ct,
                            (message, _, _) => recordProgress(message, allRows.Count, 0));
                    }
                    catch (InvalidDataException error) when (partition.Prefix.Length < MaximumPrefixLength)
                    {
                        foreach (var child in Children(partition).Reverse())
                            EnqueueFirst(queue, partition with { Prefix = child });
                        recordProgress($"{error.Message} Splitting {partitionKey} into finer prefixes; "
                            + "completed checkpoints retained.", allRows.Count, 0);
                        continue;
                    }
                    catch (BulkRosterSourceException error) when (error.StopRetryingCurrentRun)
                    {
                        throw;
                    }
                    catch (Exception error) when (!ct.IsCancellationRequested
                        && error is InvalidDataException or JsonException or PlaywrightException
                            or TimeoutException or IOException or HttpRequestException
                            or BulkRosterSourceException or InvalidOperationException)
                    {
                        deferred.Add((partition, error.Message));
                        recordProgress($"Deferred Pennsylvania PALS {partitionKey} for a later pass: {error.Message} "
                            + "Campaign continuing with completed checkpoints.", allRows.Count, 0);
                        continue;
                    }
                    if (ShouldSplitCountyPartition(partition, checkpoint.ReportedTotal))
                    {
                        await SaveSplitAsync(splitPath, partitionKey, checkpoint.ReportedTotal, false, ct);
                        EnqueueSplit(queue, partition, false, scope.Counties);
                        recordProgress($"Pennsylvania PALS: splitting large county partition {partitionKey} "
                            + $"into finer name prefixes ({checkpoint.ReportedTotal:N0} reported rows)",
                                allRows.Count, 0);
                        continue;
                    }
                    if (checkpoint.ReportedTotal >= MaximumPartitionRows)
                    {
                        if (string.IsNullOrEmpty(partition.County))
                        {
                            await SaveSplitAsync(splitPath, partitionKey, checkpoint.ReportedTotal, true, ct);
                            EnqueueSplit(queue, partition, true, scope.Counties);
                            recordProgress($"Pennsylvania PALS: statewide {mode} type "
                                + $"{partition.LicenseTypeName} reached the 500-row cap; expanding to 67 counties",
                                allRows.Count, 0);
                            continue;
                        }
                        if (partition.Prefix.Length >= MaximumPrefixLength)
                        {
                            var warning = $"Pennsylvania PALS partition {partitionKey} still reaches the 500-row cap; "
                                + "rows beyond the cap need a later finer partition strategy.";
                            warnings.Add(warning);
                            recordProgress(warning, allRows.Count, 0);
                            continue;
                        }
                        await SaveSplitAsync(splitPath, partitionKey, checkpoint.ReportedTotal, false, ct);
                        EnqueueSplit(queue, partition, false, scope.Counties);
                        recordProgress($"Pennsylvania PALS: splitting capped {partitionKey} into finer prefixes",
                            allRows.Count, 0);
                        continue;
                    }
                    await SaveCheckpointAsync(checkpointPath, checkpoint, ct);
                    refreshedPartitions++;
                }
                else
                {
                    resumedPartitions++;
                }
                completedThisRun.Add(partitionKey);
                var newRows = AddNewListings(checkpoint.Rows, allRows, typeTotals);
                if (newRows.Count > 0)
                {
                    detailCounts = await CollectDetailsAsync(session.ReadDetailAsync, root, allRows, newRows,
                        campaign.StartedAtUtc, warnings, recordProgress, ct, detailCounts, reportScanBoundaries: false,
                        deferredDetails: deferredDetails);
                    await ReportTypeProgressAsync("Collection checkpoints remain saved.");
                }
                var newDistinctRows = allRows.Count - initialDistinctRows;
                recordProgress($"Pennsylvania PALS: processed {partitionKey}; "
                    + $"{refreshedPartitions:N0} freshly saved, {resumedPartitions:N0} resumed; "
                    + $"{newDistinctRows:N0} new credentials, {allRows.Count:N0} distinct total",
                    allRows.Count, 0);
            }
            foreach (var item in deferred)
                warnings.Add($"Unresolved Pennsylvania PALS {item.Partition.Key} after "
                    + $"{MaximumDeferralPasses} deferred passes: {item.Error}");
            if (!allRows.Values.Any(row => (row.IsFacility == 1) == (mode == PennsylvaniaPalsMode.Facility)))
                throw new InvalidDataException($"Pennsylvania PALS returned no {mode} credentials "
                    + $"across {scope.LicenseTypes.Count:N0} verified license types"
                    + (deferred.Count > 0 ? $"; {deferred.Count:N0} partitions are still unresolved" : "")
                    + ". No partial roster was published; checkpoints were retained.");
        }
        if (deferredDetails.Count > 0)
        {
            recordProgress($"Pennsylvania end-of-run retry for {deferredDetails.Count:N0} deferred details",
                detailCounts.Verified, 0);
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
            detailCounts = await CollectDetailsAsync(session.ReadDetailAsync, root, allRows,
                deferredDetails.Select(number => allRows[number]),
                campaign.StartedAtUtc, warnings, recordProgress, ct, (detailCounts.Verified, 0),
                retryDeferred: true, deferredDetails: deferredDetails);
        }

        var individuals = allRows.Values.Where(row => row.IsFacility != 1)
            .OrderBy(row => row.LicenseNumber, StringComparer.OrdinalIgnoreCase).ToArray();
        var facilities = allRows.Values.Where(row => row.IsFacility == 1)
            .OrderBy(row => row.LicenseNumber, StringComparer.OrdinalIgnoreCase).ToArray();
        var currentIndex = allRows.ToDictionary(
            pair => (pair.Value.IsFacility == 1 ? "facility:" : "individual:") + pair.Key,
            pair => ScrapingCollectorKit.ListingFingerprint(pair.Value, JsonOptions),
            StringComparer.Ordinal);
        previousIndex ??= await ScrapingCollectorKit.LoadListingIndexAsync(root, "pennsylvania-roster", ct);
        var delta = ScrapingCollectorKit.CompareListingIndexes(previousIndex, currentIndex);
        recordProgress($"Pennsylvania update complete; {delta.Added:N0} new, {delta.Changed:N0} changed, "
            + $"{delta.Unchanged:N0} unchanged, {delta.Removed:N0} removed", allRows.Count, allRows.Count);

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var capture = new PennsylvaniaPalsCapture(
            PennsylvaniaPalsBulkImportService.State,
            PennsylvaniaPalsBulkImportService.ParserVersion,
            PennsylvaniaPalsBulkImportService.SourceUrl,
            DateTime.UtcNow.ToString("O"),
            individuals,
            facilities,
            new Dictionary<string, int>
            {
                [PennsylvaniaPalsBulkImportService.IndividualsTotalKey] = individuals.Length,
                [PennsylvaniaPalsBulkImportService.FacilitiesTotalKey] = facilities.Length
            },
            warnings.ToArray());
        var partial = path + ".partial";
        await using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            await JsonSerializer.SerializeAsync(output, capture, JsonOptions, ct);
        File.Move(partial, path, overwrite: false);
        // A partial run keeps the saved index entries of the types it did not visit.
        var savedIndex = selectedTypes?.Invoke() is null
            ? currentIndex
            : previousIndex.Concat(currentIndex).GroupBy(pair => pair.Key, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Last().Value, StringComparer.Ordinal);
        await ScrapingCollectorKit.SaveListingIndexAsync(
            root, "pennsylvania-roster", savedIndex, ct);
        File.Delete(activeMarker);
        var bytes = new FileInfo(path).Length;
        progress(bytes, bytes);
        recordProgress($"Pennsylvania PALS complete: {individuals.Length:N0} individuals and "
            + $"{facilities.Length:N0} facilities; {detailCounts.Verified:N0} verified details and "
            + $"{detailCounts.Deferred:N0} deferred", allRows.Count, allRows.Count);
        return new BulkRosterDownloadResult(bytes, null, null);

        async Task ReportTypeProgressAsync(string retainedMessage)
        {
            try
            {
                await SaveTypeProgressAsync(root, typeTotals, ct);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                recordProgress($"Pennsylvania PALS type-total display is temporarily unavailable: "
                    + $"{error.Message} {retainedMessage}", allRows.Count, null);
            }
        }
    }

    internal static async Task<(int Verified, int Deferred)> CollectDetailsAsync(
        Func<PennsylvaniaPalsRow, CancellationToken, Task<JsonElement>> readDetail, string root,
        IDictionary<string, PennsylvaniaPalsRow> allRows,
        IEnumerable<PennsylvaniaPalsRow> candidates, DateTimeOffset campaignStartedAtUtc,
        ICollection<string> warnings, Action<string, long, long?> recordProgress,
        CancellationToken ct, (int Verified, int Deferred) counts = default, bool retryDeferred = false,
        bool reportScanBoundaries = true, ISet<string>? deferredDetails = null)
    {
        var detailRoot = Path.Combine(root, "details");
        var orderedCandidates = candidates
            .OrderBy(row => row.LicenseNumber, StringComparer.Ordinal)
            .ToArray();
        var tracker = ScrapingCollectorKit.TrackDetailIndex("Pennsylvania PALS", orderedCandidates.Length);
        if (reportScanBoundaries && tracker.Total > 0)
            recordProgress(tracker.StartingMessage(), counts.Verified, 0);
        using var checkpointReadGate = new SemaphoreSlim(4);
        foreach (var batch in orderedCandidates.Chunk(32))
        {
            var loaded = await Task.WhenAll(batch.Select(async source =>
            {
                ct.ThrowIfCancellationRequested();
                var alreadyEnriched = allRows.TryGetValue(source.LicenseNumber, out var current)
                    && current.Detail is not null;
                var listing = current is not null
                    ? current with { Detail = null }
                    : source with { Detail = null };
                var category = listing.IsFacility == 1 ? "facilities" : "individuals";
                var checkpointPath = ScrapingCollectorKit.CheckpointPath(
                    detailRoot, category, listing.LicenseNumber);
                var listingFingerprint = ScrapingCollectorKit.ListingFingerprint(listing, JsonOptions);
                await checkpointReadGate.WaitAsync(ct);
                try
                {
                    var saved = await ScrapingCollectorKit.LoadDetailCheckpointAsync<PennsylvaniaPalsDetailEvidence>(
                        checkpointPath, ct, JsonOptions);
                    return (source, listing, checkpointPath, listingFingerprint, saved, alreadyEnriched);
                }
                finally
                {
                    checkpointReadGate.Release();
                }
            }));
            foreach (var (source, listing, checkpointPath, listingFingerprint, saved, alreadyEnriched) in loaded)
            {
            ct.ThrowIfCancellationRequested();
            var completedThisCampaign = saved?.CapturedAtUtc >= campaignStartedAtUtc
                && string.Equals(saved.CombinedFingerprint,
                    ScrapingCollectorKit.CombinedFingerprint(
                        listingFingerprint, saved.Detail, JsonOptions),
                    StringComparison.OrdinalIgnoreCase);
            if (completedThisCampaign)
            {
                if (saved!.Detail.Error is null && saved.Detail.Content is { } currentContent
                    && IsUsableDetail(currentContent, listing))
                {
                    allRows[listing.LicenseNumber] = listing with { Detail = currentContent };
                    deferredDetails?.Remove(listing.LicenseNumber);
                    if (!alreadyEnriched) counts.Verified++;
                    if (tracker.MarkReused())
                        ReportDetailProgress();
                    continue;
                }
                if (!retryDeferred)
                {
                    deferredDetails?.Add(listing.LicenseNumber);
                    if (!alreadyEnriched) counts.Deferred++;
                    if (tracker.MarkReused())
                        ReportDetailProgress();
                    continue;
                }
            }

            var priorContent = saved?.Detail.Content;
            if (reportScanBoundaries && tracker.Fetched == 0)
                recordProgress($"Pennsylvania PALS starting live detail lookups: {tracker.Scanned:N0}/{tracker.Total:N0} "
                    + $"scanned, {tracker.Reused:N0} reused from saved checkpoints", counts.Verified, 0);
            var detail = await ScrapingCollectorKit.RetryOrDeferAsync(
                PennsylvaniaPalsBulkImportService.State, listing.LicenseNumber,
                async () =>
                {
                    JsonElement content;
                    try
                    {
                        content = await readDetail(listing, ct);
                    }
                    catch (PennsylvaniaDetailServerErrorException error)
                    {
                        recordProgress($"Pennsylvania PALS license #{listing.LicenseNumber}: detail deferred after HTTP 500; "
                            + "continuing with the next license", counts.Verified, 0);
                        warnings.Add($"Pennsylvania license #{listing.LicenseNumber}: detail deferred - {error.Message}");
                        return new PennsylvaniaPalsDetailEvidence(listing.LicenseNumber, priorContent, error.Message);
                    }
                    if (DetailRejectionReason(content, listing) is { } reason)
                        throw new InvalidDataException(reason);
                    return new PennsylvaniaPalsDetailEvidence(listing.LicenseNumber, content, null);
                },
                error =>
                {
                    warnings.Add($"Pennsylvania license #{listing.LicenseNumber}: detail deferred - {error}");
                    return new PennsylvaniaPalsDetailEvidence(
                        listing.LicenseNumber, priorContent, error);
                },
                message => recordProgress(message, counts.Verified, 0), ct);
            await ScrapingCollectorKit.SaveDetailCheckpointAsync(
                checkpointPath, detail, listingFingerprint, ct, JsonOptions);
            tracker.MarkFetched();
            if (detail.Error is null && detail.Content is { } content)
            {
                allRows[listing.LicenseNumber] = listing with { Detail = content };
                deferredDetails?.Remove(listing.LicenseNumber);
                counts.Verified++;
            }
            else
            {
                if (priorContent is { } retained)
                    allRows[listing.LicenseNumber] = listing with { Detail = retained };
                deferredDetails?.Add(listing.LicenseNumber);
                counts.Deferred++;
            }
            await Task.Delay(ScrapingCollectorKit.DetailPacing, ct);
            if (tracker.ReportDue())
                ReportDetailProgress();
            }
        }
        if (reportScanBoundaries && tracker.Total > 0)
            recordProgress(tracker.CompleteMessage(counts.Verified, counts.Deferred), counts.Verified, 0);
        return counts;

        void ReportDetailProgress() =>
            recordProgress(tracker.Message(counts.Verified, counts.Deferred), counts.Verified, 0);
    }

    internal static bool IsUsableDetail(JsonElement detail, PennsylvaniaPalsRow listing) =>
        DetailRejectionReason(detail, listing) is null;

    internal static IReadOnlyList<PennsylvaniaPalsRow> AddNewListings(
        IEnumerable<PennsylvaniaPalsRow> listings, Dictionary<string, PennsylvaniaPalsRow> allRows,
        Dictionary<string, int> typeTotals)
    {
        var newRows = new List<PennsylvaniaPalsRow>();
        foreach (var row in listings)
        {
            if (!allRows.TryAdd(row.LicenseNumber, row))
                continue;
            typeTotals[row.LicenceType] = typeTotals.GetValueOrDefault(row.LicenceType) + 1;
            newRows.Add(row);
        }
        return newRows;
    }

    internal static DateTimeOffset ListingCutoffUtc(PennsylvaniaActiveCapture campaign) =>
        campaign.ListingBaselineUtc ?? campaign.StartedAtUtc.AddDays(-7);

    internal static string? DetailRejectionReason(JsonElement detail, PennsylvaniaPalsRow listing)
    {
        if (string.IsNullOrWhiteSpace(listing.LicenseNumber))
            return "Pennsylvania PALS listing has no license number to match its detail.";
        if (detail.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return "Pennsylvania PALS detail response was empty.";
        if (detail.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
            return $"Pennsylvania PALS detail response was {detail.ValueKind} instead of a profile object.";
        if (detail.ValueKind == JsonValueKind.Object && !detail.EnumerateObject().Any()
            || detail.ValueKind == JsonValueKind.Array && detail.GetArrayLength() == 0)
            return "Pennsylvania PALS detail profile had no fields.";
        return ContainsExactString(detail, listing.LicenseNumber)
            ? null
            : "Pennsylvania PALS detail profile did not contain the listing license number.";
    }

    private static bool ContainsExactString(JsonElement element, string expected)
    {
        if (element.ValueKind == JsonValueKind.String)
            return element.GetString()?.Equals(expected, StringComparison.OrdinalIgnoreCase) == true;
        if (element.ValueKind == JsonValueKind.Object)
            return element.EnumerateObject().Any(property => ContainsExactString(property.Value, expected));
        if (element.ValueKind == JsonValueKind.Array)
            return element.EnumerateArray().Any(item => ContainsExactString(item, expected));
        return false;
    }

    private static async Task<PennsylvaniaPartitionCheckpoint> CollectPartitionAsync(
        PennsylvaniaPalsCollectorSession session, PennsylvaniaPalsPartition partition, string progressPath,
        CancellationToken ct, Action<string, long, long?> recordProgress)
    {
        var mode = partition.Mode;
        var rows = new Dictionary<string, PennsylvaniaPalsRow>(StringComparer.OrdinalIgnoreCase);
        var savedProgress = await LoadPartitionProgressAsync(progressPath, partition.Key, ct);
        foreach (var row in savedProgress?.Rows ?? [])
            rows.TryAdd(row.LicenseNumber, row);
        int total = savedProgress?.ReportedTotal ?? -1;
        var pageNumber = savedProgress?.NextPage ?? 1;
        if (ShouldSplitCountyPartition(partition, total))
        {
            try { File.Delete(progressPath); } catch (FileNotFoundException) { }
            return new(partition.Key, mode, total, DateTime.UtcNow, Array.Empty<PennsylvaniaPalsRow>());
        }
        while (total < 0 || rows.Count < total)
        {
            var page = await session.ReadPageAsync(partition, pageNumber, ct);
            if (total < 0)
                total = page.ReportedTotal;
            else if (page.ReportedTotal != total)
                throw new InvalidDataException(
                    $"Pennsylvania PALS {partition.Key} changed total from {total} to {page.ReportedTotal} while paging.");
            foreach (var row in page.Rows)
            {
                var normalized = NormalizeSearchRow(row, mode)
                    ?? throw new InvalidDataException(
                        $"Pennsylvania PALS {partition.Key} returned an invalid credential on page {pageNumber}.");
                rows.TryAdd(normalized.LicenseNumber, normalized);
            }
            if (ShouldSplitCountyPartition(partition, total))
            {
                try { File.Delete(progressPath); } catch (FileNotFoundException) { }
                return new(partition.Key, mode, total, DateTime.UtcNow, Array.Empty<PennsylvaniaPalsRow>());
            }
            recordProgress($"Pennsylvania PALS {partition.Key}: page {pageNumber:N0}, "
                + $"{rows.Count:N0}/{total:N0} distinct rows", rows.Count, total);
            await SavePartitionProgressAsync(progressPath, new(
                partition.Key, total, DateTime.UtcNow, rows.Values.ToArray(), pageNumber + 1), ct);
            if (total >= MaximumPartitionRows || total == 0)
            {
                // Capped partitions are split into children, so their pages are never resumed.
                try { File.Delete(progressPath); } catch (FileNotFoundException) { }
                return new(partition.Key, mode, total, DateTime.UtcNow, Array.Empty<PennsylvaniaPalsRow>());
            }
            if (page.Rows.Count == 0 || rows.Count > total)
                throw new InvalidDataException(
                    $"Pennsylvania PALS {partition.Key} returned an incomplete page range.");
            pageNumber++;
            await Task.Delay(TimeSpan.FromMilliseconds(900), ct);
        }
        if (rows.Count != total)
            throw new InvalidDataException(
                $"Pennsylvania PALS {partition.Key} returned {rows.Count} distinct rows; expected {total}.");
        try { File.Delete(progressPath); } catch (FileNotFoundException) { }
        return new(partition.Key, mode, total, DateTime.UtcNow, rows.Values.ToArray());
    }

    /// <summary>
    /// PALS returns IsFacility = 0 on facility search rows (branch offices included), so the
    /// requested mode decides the classification; person rows must still not be facilities.
    /// </summary>
    internal static PennsylvaniaPalsRow? NormalizeSearchRow(PennsylvaniaPalsRow row, PennsylvaniaPalsMode mode)
    {
        if (string.IsNullOrWhiteSpace(row.LicenseNumber))
            return null;
        if (mode == PennsylvaniaPalsMode.Facility)
            return string.IsNullOrWhiteSpace(row.FacilityName) ? null : row with { IsFacility = 1 };
        return row.IsFacility is null or 0 ? row with { IsFacility = 0 } : null;
    }

    internal static PennsylvaniaPalsRow? FindMismatchedLicenseType(
        string requestedLicenseType, IEnumerable<PennsylvaniaPalsRow> rows) =>
        rows.FirstOrDefault(row => !string.Equals(row.LicenceType?.Trim(), requestedLicenseType.Trim(),
            StringComparison.OrdinalIgnoreCase));

    private static async Task<PennsylvaniaPartitionProgress?> LoadPartitionProgressAsync(
        string path, string partitionKey, CancellationToken ct)
    {
        if (!File.Exists(path)) return null;
        var progress = JsonSerializer.Deserialize<PennsylvaniaPartitionProgress>(
            await File.ReadAllBytesAsync(path, ct), JsonOptions);
        return progress is not null && progress.Partition == partitionKey
            && progress.RetrievedAtUtc >= DateTime.UtcNow.AddDays(-7)
            && progress.ReportedTotal >= 0
            && progress.Rows.Length <= progress.ReportedTotal
            && progress.NextPage >= 1
                ? progress
                : null;
    }

    private static Task SavePartitionProgressAsync(
        string path, PennsylvaniaPartitionProgress progress, CancellationToken ct) =>
        ScrapingCollectorKit.SaveJsonAsync(path, progress, ct);

    private static async Task<PennsylvaniaPartitionCheckpoint?> LoadCheckpointAsync(
        string path, string partitionKey, PennsylvaniaPalsMode mode, DateTimeOffset listingCutoffUtc,
        CancellationToken ct)
    {
        if (!File.Exists(path)) return null;
        var bytes = await File.ReadAllBytesAsync(path, ct);
        if (bytes.Length is <= 0 or > 16 * 1024 * 1024)
            throw new InvalidDataException($"Pennsylvania checkpoint {path} is empty or oversized.");
        var checkpoint = JsonSerializer.Deserialize<PennsylvaniaPartitionCheckpoint>(bytes, JsonOptions)
            ?? throw new InvalidDataException($"Pennsylvania checkpoint {path} is empty.");
        if (checkpoint.RetrievedAtUtc < listingCutoffUtc.UtcDateTime)
            return null;
        if (checkpoint.Partition != partitionKey || checkpoint.Mode != mode || !IsCompleteCheckpoint(checkpoint))
            throw new InvalidDataException($"Pennsylvania checkpoint {path} is invalid.");
        return checkpoint;
    }

    private static bool IsCompleteCheckpoint(PennsylvaniaPartitionCheckpoint checkpoint) =>
        checkpoint.ReportedTotal is >= 0 and < MaximumPartitionRows
        && checkpoint.Rows is not null && checkpoint.Rows.Length == checkpoint.ReportedTotal
        && checkpoint.Rows.All(row => row.IsFacility == (checkpoint.Mode == PennsylvaniaPalsMode.Facility ? 1 : 0));

    /// <summary>Parent partitions that must have been split for a saved child partition to exist.</summary>
    internal static IEnumerable<string> SplitAncestors(string partitionKey)
    {
        var prefixSeparator = partitionKey.LastIndexOf(':');
        var countySeparator = prefixSeparator > 0 ? partitionKey.LastIndexOf(':', prefixSeparator - 1) : -1;
        if (countySeparator <= 0) yield break;
        var typeKey = partitionKey[..countySeparator];
        var county = partitionKey[(countySeparator + 1)..prefixSeparator];
        var prefix = partitionKey[(prefixSeparator + 1)..];
        if (county.Length > 0) yield return $"{typeKey}::";
        for (var length = 0; length < prefix.Length; length++)
            yield return $"{typeKey}:{county}:{prefix[..length]}";
    }

    internal static async Task RestoreSavedRowsAsync(
        string partitionsRoot,
        IDictionary<string, PennsylvaniaPalsRow> allRows,
        IDictionary<string, int> typeTotals,
        ISet<string> splitParents,
        DateTimeOffset listingCutoffUtc,
        CancellationToken ct,
        ISet<string> restoredPartitions,
        Action<string, long, long?> recordProgress, CollectorCheckpointIndex? checkpointIndex = null,
        PennsylvaniaPalsMode? onlyMode = null)
    {
        var heartbeat = new ProgressHeartbeat();
        var restoredBefore = allRows.Count;
        var scopeLabel = onlyMode is { } mode ? $"{mode} " : "";
        recordProgress($"Pennsylvania PALS starting {scopeLabel}listing checkpoint scan: counting saved partitions",
            allRows.Count, null);
        var files = Directory.EnumerateFiles(partitionsRoot, "*.json")
            .Where(path => !path.EndsWith(".progress.json", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var read = 0;
        ReportListingProgress();
        foreach (var checkpointPath in files)
        {
            ct.ThrowIfCancellationRequested();
            if (heartbeat.Due() && read > 0)
                ReportListingProgress();
            var bytes = checkpointIndex is null
                ? await File.ReadAllBytesAsync(checkpointPath, ct)
                : await checkpointIndex.ReadAsync(checkpointPath, ct);
            read++;
            var checkpoint = JsonSerializer.Deserialize<PennsylvaniaPartitionCheckpoint>(bytes, JsonOptions);
            if (checkpoint is null || checkpoint.Rows is null
                || (onlyMode is not null && checkpoint.Mode != onlyMode)
                || checkpoint.RetrievedAtUtc < listingCutoffUtc.UtcDateTime
                || checkpoint.ReportedTotal != checkpoint.Rows.Length)
                continue;
            if (bytes.Length <= 16 * 1024 * 1024
                && checkpoint.Partition.StartsWith($"{checkpoint.Mode}:", StringComparison.Ordinal)
                && string.Equals(Path.GetFileName(checkpointPath), CheckpointFileName(checkpoint.Partition),
                    StringComparison.Ordinal)
                && IsCompleteCheckpoint(checkpoint))
                restoredPartitions.Add(checkpoint.Partition);
            foreach (var ancestor in SplitAncestors(checkpoint.Partition))
                splitParents.Add(ancestor);
            foreach (var row in checkpoint.Rows)
            {
                if (allRows.TryAdd(row.LicenseNumber, row))
                    typeTotals[row.LicenceType] =
                        typeTotals.TryGetValue(row.LicenceType, out var count) ? count + 1 : 1;
            }
        }
        recordProgress($"Pennsylvania PALS {scopeLabel}listing checkpoint scan complete: {read:N0}/{files.Length:N0} scanned; "
            + $"{allRows.Count - restoredBefore:N0} distinct credentials restored", allRows.Count, null);

        void ReportListingProgress() =>
            recordProgress($"Pennsylvania PALS indexing saved {scopeLabel}listing partitions: {read:N0}/{files.Length:N0} scanned; "
                + $"{allRows.Count - restoredBefore:N0} distinct credentials restored"
                + (checkpointIndex is null ? "" : $"; {checkpointIndex.CacheHits:N0} read from the index"),
                allRows.Count, null);
    }

    private static Task SaveCheckpointAsync(string path, PennsylvaniaPartitionCheckpoint checkpoint,
        CancellationToken ct) =>
        ScrapingCollectorKit.SaveJsonAsync(path, checkpoint, ct);

    private static async Task SaveTypeProgressAsync(
        string root, IReadOnlyDictionary<string, int> totals, CancellationToken ct)
    {
        var path = Path.Combine(root, "type-totals.json");
        var progress = new PennsylvaniaPalsTypeProgress(
            DateTime.UtcNow,
            totals.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase));
        await ScrapingCollectorKit.SaveJsonAsync(path, progress, ct);
    }

    internal static IReadOnlyList<string> Children(PennsylvaniaPalsPartition partition) =>
        Enumerable.Range(0, 26)
            .Select(index => partition.Prefix + (char)('A' + index))
            .Concat(partition.Mode == PennsylvaniaPalsMode.Facility
                ? Enumerable.Range(0, 10).Select(index => partition.Prefix + index)
                : Array.Empty<string>())
            .ToArray();

    internal static bool ShouldSplitCountyPartition(PennsylvaniaPalsPartition partition, int reportedTotal) =>
        !string.IsNullOrWhiteSpace(partition.County)
        && partition.Prefix.Length < MaximumPrefixLength
        && reportedTotal >= MinimumRowsBeforePrefixSplit;

    private static string CheckpointFileName(string partitionKey) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(partitionKey))).ToLowerInvariant() + ".json";

    private static void EnqueueFirst(
        Queue<PennsylvaniaPalsPartition> queue, PennsylvaniaPalsPartition partition)
    {
        var current = queue.ToArray();
        queue.Clear();
        queue.Enqueue(partition);
        foreach (var value in current) queue.Enqueue(value);
    }

    private static void EnqueueSplit(Queue<PennsylvaniaPalsPartition> queue,
        PennsylvaniaPalsPartition partition, bool byCounty, IReadOnlyList<string> counties)
    {
        if (byCounty)
            foreach (var county in counties.Reverse())
                EnqueueFirst(queue, partition with { County = county });
        else
            foreach (var child in Children(partition).Reverse())
                EnqueueFirst(queue, partition with { Prefix = child });
    }

    private static async Task<PennsylvaniaPartitionSplit?> LoadSplitAsync(
        string path, string partitionKey, CancellationToken ct)
    {
        if (!File.Exists(path)) return null;
        try
        {
            var split = JsonSerializer.Deserialize<PennsylvaniaPartitionSplit>(
                await File.ReadAllBytesAsync(path, ct), JsonOptions);
            return split?.Partition == partitionKey ? split : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task SaveSplitAsync(string path, string partitionKey, int reportedTotal,
        bool byCounty, CancellationToken ct) =>
        await ScrapingCollectorKit.SaveJsonAsync(path,
            new PennsylvaniaPartitionSplit(partitionKey, reportedTotal, byCounty, DateTime.UtcNow), ct);

    private sealed record PennsylvaniaPartitionSplit(
        string Partition, int ReportedTotal, bool ByCounty, DateTime DecidedAtUtc);

    private sealed record PennsylvaniaPartitionCheckpoint(
        string Partition,
        PennsylvaniaPalsMode Mode,
        int ReportedTotal,
        DateTime RetrievedAtUtc,
        PennsylvaniaPalsRow[] Rows);

    private sealed record PennsylvaniaPartitionProgress(
        string Partition,
        int ReportedTotal,
        DateTime RetrievedAtUtc,
        PennsylvaniaPalsRow[] Rows,
        int NextPage);
}

public enum PennsylvaniaPalsMode
{
    Person,
    Facility
}

internal sealed record PennsylvaniaPalsPartition(
    PennsylvaniaPalsMode Mode,
    string LicenseTypeName,
    string LicenseTypeValue,
    string County,
    string Prefix)
{
    public string Key => $"{Mode}:{LicenseTypeName}:{County}:{Prefix}";
}

internal sealed record PennsylvaniaPalsOption(string Name, string Value);

internal sealed record PennsylvaniaPalsScope(
    IReadOnlyList<string> Counties,
    IReadOnlyList<PennsylvaniaPalsOption> LicenseTypes);

public sealed record PennsylvaniaPalsTypeProgress(
    DateTime UpdatedAtUtc,
    Dictionary<string, int> Totals);

internal sealed record PennsylvaniaPalsPage(int ReportedTotal, IReadOnlyList<PennsylvaniaPalsRow> Rows);

internal sealed record PennsylvaniaPalsDetailEvidence(
    string LicenseNumber, JsonElement? Content, string? Error);

// ListingBaselineUtc lets a long or seeded campaign keep listing checkpoints older than the default
// seven-day window; the next update campaign starts a fresh marker and refreshes them.
internal sealed record PennsylvaniaActiveCapture(
    DateTimeOffset StartedAtUtc, DateTimeOffset? ListingBaselineUtc = null, bool FacilitiesFirst = false);

// A single license's HTTP 500 is deferred immediately; distinct licenses failing back to back point
// to a stale server-side session rather than bad records.
internal sealed class PennsylvaniaDetailServerErrorException(string message) : Exception(message);

internal sealed class PennsylvaniaServerErrorStreak
{
    private string? lastFailedLicense;
    private int distinctFailures;

    internal bool RecordFailure(string licenseNumber)
    {
        if (!string.Equals(lastFailedLicense, licenseNumber, StringComparison.OrdinalIgnoreCase))
            distinctFailures++;
        lastFailedLicense = licenseNumber;
        if (distinctFailures < 2) return false;
        distinctFailures = 0;
        lastFailedLicense = null;
        return true;
    }

    internal void RecordSuccess()
    {
        distinctFailures = 0;
        lastFailedLicense = null;
    }
}

internal sealed class PennsylvaniaDetailCircuitBreaker
{
    internal static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(10);
    private readonly Queue<DateTimeOffset> serverErrors = new();

    internal bool RecordServerError(DateTimeOffset now)
    {
        while (serverErrors.TryPeek(out var oldest) && now - oldest > Window)
            serverErrors.Dequeue();
        serverErrors.Enqueue(now);
        return serverErrors.Count >= 5;
    }

    internal void Reset() => serverErrors.Clear();

    internal static BulkRosterSourceException Pause(string reason) =>
        new($"Pennsylvania PALS collection paused: the detail check after cooldown failed ({reason}). "
            + "Completed checkpoints are retained. Resume manually once PALS is healthy.",
            HttpStatusCode.ServiceUnavailable, retryAfterUtc: null, stopRetryingCurrentRun: true);
}

internal sealed class PennsylvaniaPalsCollectorSession(
    IPlaywright playwright,
    string profileRoot,
    Action<string, long, long?> report,
    EgressIpRotator? egressIpRotator) : IAsyncDisposable
{
    private static readonly int[] PacingLevelsMs = [900, 1_800, 3_600, 7_000, 12_000];
    private const string SearchUrl = "https://www.pals.pa.gov/#!/page/search";
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    private CollectorBrowser? browser;
    private IPage? page;
    private int pacingLevel;
    private int consecutiveSuccessfulRequests;
    private readonly RotationResponseProbe rotationProbe = new();
    private readonly PennsylvaniaDetailCircuitBreaker detailCircuitBreaker = new();
    private readonly PennsylvaniaServerErrorStreak detailServerErrorStreak = new();
    private PennsylvaniaPalsRow? lastSuccessfulListing;

    private async Task ResetDetailSessionAsync()
    {
        await ClearSiteSessionAsync();
        await CloseBrowserAsync();
    }

    private void ReportRotationOutcome(string outcome)
    {
        if (rotationProbe.Complete(outcome) is { } message)
            report($"Pennsylvania PALS {message}", 0, null);
    }

    public async Task<PennsylvaniaPalsScope> DiscoverScopeAsync(
        PennsylvaniaPalsMode mode, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await EnsureOpenAsync(ct);
                // Mode switches re-render the form, so selection runs inside recovery.
                return await ReadScopeAsync(mode);
            }
            catch (PennsylvaniaPalsAccessException error) when (!ct.IsCancellationRequested && attempt < 6)
            {
                if (error.Rotate)
                {
                    ReportRotationOutcome($"blocked again (HTTP {(int)error.StatusCode.GetValueOrDefault()})");
                    throw PauseForAccessBlock(error);
                }
                report($"{error.Message} ({attempt}/6)", 0, null);
                await RecoverAsync(false, attempt, false, ct);
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(180, 15 * attempt)), ct);
            }
            catch (Exception error) when (!ct.IsCancellationRequested && attempt < 6
                && error is PlaywrightException or TimeoutException or IOException or InvalidDataException)
            {
                report($"Pennsylvania PALS {mode} scope recovery: {error.Message} ({attempt}/6)", 0, null);
                await RecoverAsync(false, attempt,
                    IsRepeatedConnectionRefusal(error, attempt), ct);
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(60, 10 * attempt)), ct);
            }
        }
    }

    private async Task<PennsylvaniaPalsScope> ReadScopeAsync(PennsylvaniaPalsMode mode)
    {
        var current = page ?? throw new InvalidOperationException("Pennsylvania browser is not open.");
        PennsylvaniaPalsOption[] licenseTypes;
        for (var selection = 1; ; selection++)
        {
            await SelectBoardAndModeAsync(current, mode);
            await SelectPennsylvaniaAsync(current);
            var licenseTypeJson = await current.Locator("#selLicenseType option").EvaluateAllAsync<string>(
                """
                options => JSON.stringify(options.filter(option => option.value && option.text.trim())
                    .map(option => ({ name: option.text.trim(), value: option.value })))
                """);
            licenseTypes = JsonSerializer.Deserialize<PennsylvaniaPalsOption[]>(licenseTypeJson, JsonOptions)
                ?? throw new InvalidDataException("Pennsylvania PALS returned no license type options.");
            if (HasExpectedLicenseTypes(mode, licenseTypes))
                break;
            if (selection == 2)
                throw new InvalidDataException(
                    $"Pennsylvania PALS showed {licenseTypes.Length:N0} license types, "
                    + $"but they did not match {mode} mode after reselecting the board.");
            report($"Pennsylvania PALS displayed the wrong or incomplete {mode} license types; "
                + "reselecting the State Real Estate Commission on the same form", 0, null);
        }
        var counties = (await current.Locator("#selFaclityCounty option").AllTextContentsAsync())
            .Where(value => value != "Select County").ToArray();
        if (counties.Length != 67)
            throw new InvalidDataException(
                $"Pennsylvania PALS did not expose the expected 67 counties for {mode} mode.");
        report($"Pennsylvania PALS discovered {counties.Length:N0} counties and "
            + $"{licenseTypes.Length:N0} {mode} license types", 0, null);
        return new(counties, licenseTypes);
    }

    internal static bool HasExpectedLicenseTypes(
        PennsylvaniaPalsMode mode, IReadOnlyList<PennsylvaniaPalsOption> options)
    {
        // The Facility radio can be checked while PALS still supplies the Person dropdown.
        var hasBranchOffices = options.Any(option =>
            option.Name.Equals("Branch Office", StringComparison.OrdinalIgnoreCase));
        var hasSalespersons = options.Any(option =>
            option.Name.Equals("Real Estate Salesperson-Standard", StringComparison.OrdinalIgnoreCase));
        return mode == PennsylvaniaPalsMode.Facility
            ? hasBranchOffices && !hasSalespersons
            : hasSalespersons && !hasBranchOffices;
    }

    public async Task<PennsylvaniaPalsPage> ReadPageAsync(PennsylvaniaPalsPartition partition,
        int pageNumber, CancellationToken ct)
    {
        for (var attempt = 1; attempt <= 6; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await WaitForPacingAsync(ct);
                await EnsureOpenAsync(ct);
                var result = await SubmitAsync(partition, pageNumber, ct);
                RecordSuccessfulRequest();
                ReportRotationOutcome("accepted");
                return result;
            }
            catch (PennsylvaniaPalsAccessException error) when (!ct.IsCancellationRequested)
            {
                if (error.Rotate)
                {
                    ReportRotationOutcome($"blocked again (HTTP {(int)error.StatusCode.GetValueOrDefault()})");
                    throw PauseForAccessBlock(error);
                }
                report($"{error.Message} ({attempt}/6)", 0, null);
                if (attempt == 6) throw;
                await RecoverAsync(false, attempt, false, ct);
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(180, 15 * attempt)), ct);
            }
            catch (PennsylvaniaPalsResponseException error) when (!ct.IsCancellationRequested)
            {
                ReportRotationOutcome("returned a null/interstitial search response");
                IncreasePacing("PALS null/interstitial response");
                if (attempt == 6) throw;
                if (ShouldReloadFormAfterNullResponse(attempt))
                {
                    report($"{error.Message} Reloading a fresh PALS search form before retrying the same "
                        + $"partition ({attempt}/6)", 0, null);
                    await ReloadSearchFormAsync(ct);
                }
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(30, 3 * attempt)), ct);
            }
            catch (Exception error) when (!ct.IsCancellationRequested
                && error is PlaywrightException or TimeoutException or IOException or JsonException
                    or InvalidDataException or HttpRequestException)
            {
                ReportRotationOutcome($"failed with {error.GetType().Name}");
                IncreasePacing("PALS transport failure");
                report($"Pennsylvania PALS request recovery: {error.Message} ({attempt}/6)", 0, null);
                if (attempt == 6) throw;
                await RecoverAsync(false, attempt,
                    IsRepeatedConnectionRefusal(error, attempt), ct);
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(60, 5 * attempt)), ct);
            }
        }
        throw new InvalidOperationException("Pennsylvania PALS request recovery did not produce a response.");
    }

    internal static int NextPacingLevel(int current, bool success)
    {
        if (!success) return Math.Min(PacingLevelsMs.Length - 1, current + 1);
        return Math.Max(0, current - 1);
    }

    // A first null may be a transient hiccup; repeated nulls usually mean the page's search state went stale.
    internal static bool ShouldReloadFormAfterNullResponse(int failedAttempt) => failedAttempt >= 2;

    private async Task ReloadSearchFormAsync(CancellationToken ct)
    {
        if (page is not { IsClosed: false } current)
            return;
        try
        {
            await current.GotoAsync(SearchUrl, new PageGotoOptions
            {
                WaitUntil = WaitUntilState.DOMContentLoaded,
                Timeout = 30_000
            });
            await WaitForSearchFormAsync(ct);
        }
        catch (Exception error) when (!ct.IsCancellationRequested
            && error is PlaywrightException or TimeoutException or IOException
                or PennsylvaniaPalsAccessException)
        {
            report($"Pennsylvania PALS fresh search form did not load ({error.Message}); "
                + "the collector browser will reopen on the next attempt", 0, null);
            await CloseBrowserAsync();
        }
    }

    private async Task WaitForPacingAsync(CancellationToken ct)
    {
        if (pacingLevel > 0)
            await Task.Delay(PacingLevelsMs[pacingLevel], ct);
    }

    private void IncreasePacing(string reason)
    {
        consecutiveSuccessfulRequests = 0;
        var previous = pacingLevel;
        pacingLevel = NextPacingLevel(pacingLevel, false);
        if (pacingLevel != previous)
            report($"Pennsylvania PALS adaptive pacing increased to "
                + $"{PacingLevelsMs[pacingLevel] / 1000d:N1}s after {reason}", 0, null);
    }

    private void RecordSuccessfulRequest()
    {
        consecutiveSuccessfulRequests++;
        if (consecutiveSuccessfulRequests < 3 || pacingLevel == 0)
            return;
        pacingLevel = NextPacingLevel(pacingLevel, true);
        consecutiveSuccessfulRequests = 0;
        report($"Pennsylvania PALS adaptive pacing decreased to "
            + $"{PacingLevelsMs[pacingLevel] / 1000d:N1}s after consecutive successful requests", 0, null);
    }

    public async Task<JsonElement> ReadDetailAsync(PennsylvaniaPalsRow listing, CancellationToken ct)
    {
        var probing = false;
        PennsylvaniaPalsRow? probeTarget = null;
        for (var attempt = 1; attempt <= 6 || probing; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var target = probing ? probeTarget ?? listing : listing;
            try
            {
                await WaitForPacingAsync(ct);
                await EnsureOpenAsync(ct);
                var current = page ?? throw new InvalidOperationException("Pennsylvania browser is not open.");
                var raw = await current.EvaluateAsync<string>(
                    """
                    async input => {
                      const controller = new AbortController();
                      const timeout = setTimeout(() => controller.abort(), 180000);
                      try {
                        const response = await fetch('/api/SearchLoggedIn/GetPersonOrFacilityDetails', {
                          method: 'POST',
                          credentials: 'include',
                          headers: { 'Content-Type': 'application/json', Accept: 'application/json' },
                          body: JSON.stringify(input),
                          signal: controller.signal
                        });
                        return JSON.stringify({ status: response.status, body: await response.text() });
                      } finally { clearTimeout(timeout); }
                    }
                    """,
                    new
                    {
                        PersonId = target.PersonId?.ToString(
                            System.Globalization.CultureInfo.InvariantCulture) ?? "",
                        LicenseNumber = target.LicenseNumber,
                        IsFacility = (target.IsFacility == 1 ? 1 : 0).ToString(
                            System.Globalization.CultureInfo.InvariantCulture),
                        LicenseId = target.LicenseId?.ToString(
                            System.Globalization.CultureInfo.InvariantCulture) ?? ""
                    }).WaitAsync(TimeSpan.FromSeconds(200), ct);
                using var envelope = JsonDocument.Parse(raw);
                var status = envelope.RootElement.GetProperty("status").GetInt32();
                var body = envelope.RootElement.GetProperty("body").GetString() ?? string.Empty;
                if (status is 403 or 429)
                    throw new PennsylvaniaPalsAccessException(
                        $"Pennsylvania PALS detail returned HTTP {status}.",
                        true, (HttpStatusCode)status);
                if (ScrapingCollectorKit.IsSiteUnavailablePage(body))
                    throw UnavailablePageBlock();
                if (ScrapingCollectorKit.IsVerificationChallenge(body)
                    || ScrapingCollectorKit.IsVerificationChallenge(
                        await ReadBodyTextAsync(current, ct)))
                {
                    report("Pennsylvania PALS verification is visible; complete it in the collector browser. "
                        + "The current detail will resume afterward.", 0, null);
                    await WaitForSearchFormAsync(ct);
                    throw new PennsylvaniaPalsAccessException(
                        "Pennsylvania PALS requested normal human verification before detail retrieval.",
                        false, HttpStatusCode.TooManyRequests);
                }
                if (status < 200 || status >= 300)
                {
                    if (probing)
                        throw PennsylvaniaDetailCircuitBreaker.Pause($"HTTP {status}");
                    if (status == 500 && detailCircuitBreaker.RecordServerError(DateTimeOffset.UtcNow))
                    {
                        probeTarget = lastSuccessfulListing;
                        report("Pennsylvania PALS detail recovery: 5 HTTP 500 responses within 10 minutes; "
                            + "cooling down for 5 minutes, then checking once with a fresh browser session"
                            + (probeTarget is null ? "" : $" and previously working license {probeTarget.LicenseNumber}")
                            + ". Checkpoints are retained.", 0, null);
                        await Task.Delay(PennsylvaniaDetailCircuitBreaker.Cooldown, ct);
                        await ResetDetailSessionAsync();
                        probing = true;
                        continue;
                    }
                    if (status == 500 && attempt == 1)
                    {
                        report($"Pennsylvania PALS detail HTTP 500 for {listing.LicenseNumber}; "
                            + "retrying the same request once", 0, null);
                        await Task.Delay(TimeSpan.FromSeconds(3), ct);
                        continue;
                    }
                    if (status == 500)
                    {
                        ReportRotationOutcome("failed with HTTP 500");
                        IncreasePacing("PALS detail HTTP 500");
                        if (detailServerErrorStreak.RecordFailure(listing.LicenseNumber))
                        {
                            report("Pennsylvania PALS detail recovery: consecutive licenses returned HTTP 500; "
                                + "opening a fresh browser session before the next license", 0, null);
                            await ResetDetailSessionAsync();
                        }
                        throw new PennsylvaniaDetailServerErrorException(
                            $"Pennsylvania PALS detail returned HTTP 500 for {listing.LicenseNumber}: "
                            + body[..Math.Min(180, body.Length)]);
                    }
                    if (status >= 500)
                        throw new InvalidDataException(
                            $"Pennsylvania PALS detail returned HTTP {status} for {listing.LicenseNumber}: "
                            + body[..Math.Min(180, body.Length)]);
                    throw new HttpRequestException($"Pennsylvania PALS detail returned HTTP {status}: "
                        + body[..Math.Min(180, body.Length)], null, (HttpStatusCode)status);
                }
                using var detail = JsonDocument.Parse(body);
                detailServerErrorStreak.RecordSuccess();
                if (probing)
                {
                    detailCircuitBreaker.Reset();
                    report("Pennsylvania PALS detail recovery: the cooldown check succeeded; resuming details.",
                        0, null);
                    if (!ReferenceEquals(target, listing))
                    {
                        // The known-good license proved the source healthy; give the current license one
                        // more request (attempt > 1 skips the quick retry, so another 500 defers it).
                        probing = false;
                        RecordSuccessfulRequest();
                        continue;
                    }
                }
                lastSuccessfulListing = listing;
                RecordSuccessfulRequest();
                ReportRotationOutcome("accepted");
                return detail.RootElement.Clone();
            }
            catch (PennsylvaniaPalsAccessException error) when (!ct.IsCancellationRequested)
            {
                if (error.Rotate)
                {
                    ReportRotationOutcome($"blocked again (HTTP {(int)error.StatusCode.GetValueOrDefault()})");
                    throw PauseForAccessBlock(error);
                }
                if (probing)
                    throw PennsylvaniaDetailCircuitBreaker.Pause(error.Message);
                report($"{error.Message} ({attempt}/6)", 0, null);
                if (attempt == 6) throw;
                await RecoverAsync(false, attempt, false, ct);
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(180, 15 * attempt)), ct);
            }
            catch (Exception error) when (!ct.IsCancellationRequested
                && error is PlaywrightException or TimeoutException or IOException or JsonException
                    or InvalidDataException or HttpRequestException)
            {
                if (probing)
                    throw PennsylvaniaDetailCircuitBreaker.Pause(error.Message);
                ReportRotationOutcome($"failed with {error.GetType().Name}");
                IncreasePacing("PALS detail failure");
                if (error is InvalidDataException)
                    throw;
                report($"Pennsylvania PALS detail recovery: {error.Message} ({attempt}/6)", 0, null);
                if (attempt == 6) throw;
                await RecoverAsync(false, attempt,
                    IsRepeatedConnectionRefusal(error, attempt), ct);
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(60, 5 * attempt)), ct);
            }
        }
        throw new InvalidOperationException("Pennsylvania PALS detail recovery did not produce a response.");
    }

    private async Task<PennsylvaniaPalsPage> SubmitAsync(PennsylvaniaPalsPartition partition,
        int pageNumber, CancellationToken ct)
    {
        var current = page ?? throw new InvalidOperationException("Pennsylvania browser is not open.");
        var licenseTypeId = TryLicenseTypeId(partition.LicenseTypeValue);
        var raw = await current.EvaluateAsync<string>(
            """
            async input => {
              const $http = angular.element(document.body).injector().get('$http');
              try {
                const response = await $http.post('api/Search/SearchForPersonOrFacilty', {
                  OptPersonFacility: input.mode,
                  ProfessionID: 27,
                  LicenseTypeId: input.licenseTypeId,
                  LastName: input.mode === 'Person' ? input.prefix : '',
                  FirstName: '',
                  MiddleName: '',
                  LicenseNumber: '',
                  City: '',
                  FacilityName: input.mode === 'Facility' ? input.prefix : '',
                  FacilityStreetAddress: '',
                  State: 'PA',
                  zipcode: '',
                  Country: 'United States',
                  County: input.county || null,
                  IsFacility: input.mode === 'Facility' ? 1 : 0,
                  PersonId: null,
                  PageNo: input.pageNumber,
                  RecaptchaResponse:
                    document.querySelector('#g-recaptcha-response')?.value || ''
                });
                return JSON.stringify({
                  status: response.status,
                  body: typeof response.data === 'string'
                    ? response.data
                    : JSON.stringify(response.data)
                });
              } catch (error) {
                return JSON.stringify({
                  status: error?.status || 0,
                  body: typeof error?.data === 'string'
                    ? error.data
                    : JSON.stringify(error?.data ?? null)
                });
              }
            }
            """,
            new
            {
                mode = partition.Mode == PennsylvaniaPalsMode.Person ? "Person" : "Facility",
                licenseTypeId,
                prefix = partition.Prefix,
                county = partition.County,
                pageNumber
            }).WaitAsync(TimeSpan.FromSeconds(200), ct);
        using var responseJson = JsonDocument.Parse(raw);
        var responseStatus = responseJson.RootElement.GetProperty("status").GetInt32();
        var body = responseJson.RootElement.GetProperty("body").GetString() ?? string.Empty;
        if (responseStatus is 403 or 429)
            throw new PennsylvaniaPalsAccessException(
                $"Pennsylvania PALS returned HTTP {responseStatus}; checking whether host egress must change.",
                true, (HttpStatusCode)responseStatus);
        if (ScrapingCollectorKit.IsSiteUnavailablePage(body))
            throw UnavailablePageBlock();
        if (ScrapingCollectorKit.IsVerificationChallenge(body)
            || ScrapingCollectorKit.IsVerificationChallenge(
                await ReadBodyTextAsync(current, ct)))
        {
            report("Pennsylvania PALS verification is visible; complete it in the collector browser. "
                + "The current partition will resume afterward.", 0, null);
            await WaitForSearchFormAsync(ct);
            throw new PennsylvaniaPalsAccessException(
                "Pennsylvania PALS requested normal human verification; reopening the same partition.",
                false, HttpStatusCode.TooManyRequests);
        }
        if (responseStatus < 200 || responseStatus >= 300)
            throw new HttpRequestException($"Pennsylvania PALS returned HTTP {responseStatus}: "
                + body[..Math.Min(180, body.Length)], null, (HttpStatusCode)responseStatus);

        JsonElement parsedElement;
        try
        {
            using var parsedDocument = JsonDocument.Parse(body);
            parsedElement = parsedDocument.RootElement.Clone();
        }
        catch (JsonException error)
        {
            throw new PennsylvaniaPalsResponseException(
                $"Pennsylvania PALS search returned a non-JSON body: {body[..Math.Min(180, body.Length)]}",
                error);
        }
        if (parsedElement.ValueKind != JsonValueKind.Array)
            throw new PennsylvaniaPalsResponseException(
                $"Pennsylvania PALS search returned {parsedElement.ValueKind} instead of an array: "
                + body[..Math.Min(180, body.Length)]);
        var parsed = parsedElement.Deserialize<PennsylvaniaPalsRow[]>(JsonOptions)
            ?? throw new PennsylvaniaPalsResponseException(
                "Pennsylvania PALS search returned no JSON array.");
        var total = parsed.FirstOrDefault()?.TotalRecords ?? 0;
        if (total < parsed.Length || parsed.Any(row => row.TotalRecords != total))
            throw new InvalidDataException("Pennsylvania PALS page contains an inconsistent reported total.");
        if (PennsylvaniaPalsBulkRosterProvider.FindMismatchedLicenseType(
                partition.LicenseTypeName, parsed) is { } mismatch)
            throw new InvalidDataException(
                $"Pennsylvania PALS returned {mismatch.LicenceType} license {mismatch.LicenseNumber} for a "
                + $"{partition.LicenseTypeName} search; the page was not saved.");
        return new PennsylvaniaPalsPage(total, parsed);
    }

    private static int? TryLicenseTypeId(string value)
    {
        var separator = value.LastIndexOf(':');
        return int.TryParse(separator >= 0 ? value[(separator + 1)..] : value,
            System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out var id) ? id : null;
    }

    private static async Task SelectBoardAndModeAsync(IPage current, PennsylvaniaPalsMode mode)
    {
        await current.Locator(mode == PennsylvaniaPalsMode.Person
            ? "#optionsRadios2" : "#optionsRadios1").CheckAsync();
        await current.Locator("#selBoardOrCommission").SelectOptionAsync("");
        await current.Locator("#selBoardOrCommission").SelectOptionAsync(
            new SelectOptionValue { Label = "State Real Estate Commission" });
        await Task.Delay(TimeSpan.FromMilliseconds(500));
    }

    private static async Task SelectPennsylvaniaAsync(IPage current)
    {
        await current.Locator("#selFacCountry").SelectOptionAsync(
            new SelectOptionValue { Label = "United States" });
        await current.Locator("select#selfacilitystate").SelectOptionAsync(
            new SelectOptionValue { Label = "PA" });
        await current.Locator("#selFaclityCounty option").Nth(1).WaitForAsync(
            new LocatorWaitForOptions { State = WaitForSelectorState.Attached, Timeout = 15_000 });
    }

    private async Task EnsureOpenAsync(CancellationToken ct)
    {
        if (page is { IsClosed: false } && browser is not null
            && page.Context.Browser is not { IsConnected: false })
        {
            if (!await page.Locator("#selBoardOrCommission").IsVisibleAsync())
                await WaitForSearchFormAsync(ct);
            return;
        }
        await CloseBrowserAsync();
        browser = await CollectorBrowser.OpenAsync(playwright, profileRoot, ct, SearchUrl);
        page = browser.Context.Pages.FirstOrDefault(value => !value.IsClosed
                && value.Url.StartsWith("https://www.pals.pa.gov/", StringComparison.OrdinalIgnoreCase))
            ?? browser.Context.Pages.FirstOrDefault(value => !value.IsClosed)
            ?? await browser.Context.NewPageAsync();
        try
        {
            await page.GotoAsync(SearchUrl, new PageGotoOptions
            {
                WaitUntil = WaitUntilState.DOMContentLoaded,
                Timeout = 30_000
            });
        }
        catch (PlaywrightException) when (!ct.IsCancellationRequested)
        {
            var body = string.Empty;
            try { body = await ReadBodyTextAsync(page, ct); }
            catch (Exception error) when (error is PlaywrightException or TimeoutException) { }
            if (ScrapingCollectorKit.IsSiteUnavailablePage(body)) throw UnavailablePageBlock();
            throw;
        }
        await WaitForSearchFormAsync(ct);
    }

    // A one-off dropped connection is retried normally; repeated drops are treated as a client block.
    internal static bool IsRepeatedConnectionRefusal(Exception error, int attempt) =>
        attempt >= 2
        && (ScrapingCollectorKit.IsConnectionRefusal(error.Message)
            || ScrapingCollectorKit.IsRedirectLoop(error.Message)
            || error.Message.Contains("HTTP -1", StringComparison.Ordinal));

    private static PennsylvaniaPalsAccessException UnavailablePageBlock() => new(
        "Pennsylvania PALS served its maintenance page to the collector; clearing the PALS session "
        + "and changing host egress.", true, HttpStatusCode.ServiceUnavailable);

    private async Task WaitForSearchFormAsync(CancellationToken ct)
    {
        var current = page ?? throw new InvalidOperationException("Pennsylvania browser is not open.");
        var waitSeconds = 0;
        var reloads = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var candidates = browser?.Context.Pages
                .Where(candidate => !candidate.IsClosed)
                .OrderByDescending(candidate => candidate.Url.Contains(
                    "pals.pa.gov/#!/page/search", StringComparison.OrdinalIgnoreCase))
                .ToArray() ?? [];
            foreach (var candidate in candidates)
            {
                if (!await candidate.Locator("#selBoardOrCommission").IsVisibleAsync())
                    continue;
                page = candidate;
                return;
            }
            var body = await ReadBodyTextAsync(current, ct);
            if (ScrapingCollectorKit.IsSiteUnavailablePage(body))
                throw UnavailablePageBlock();
            var verificationVisible = ScrapingCollectorKit.IsVerificationChallenge(body);
            report(verificationVisible
                ? "Pennsylvania PALS normal verification is visible; complete it in the collector browser"
                : "Pennsylvania PALS collector browser is waiting for the public search form", 0, null);
            if (!verificationVisible && ShouldReloadSearchPage(body, waitSeconds))
            {
                if (reloads >= 2)
                {
                    throw new TimeoutException(
                        "Pennsylvania PALS search form did not render after reloading and replacing its tab; "
                        + "the browser session and checkpoints are retained.");
                }
                if (reloads == 1)
                {
                    report("Pennsylvania PALS search form did not render after reload; "
                        + "opening a replacement tab in the same collector browser", 0, null);
                    var stale = current;
                    current = await (browser ?? throw new IOException(
                        "Pennsylvania collector browser disconnected.")).Context.NewPageAsync();
                    page = current;
                    await stale.CloseAsync();
                }
                else
                {
                    report("Pennsylvania PALS public search form did not render; reloading the same page",
                        0, null);
                }
                await current.GotoAsync(SearchUrl, new PageGotoOptions
                {
                    WaitUntil = WaitUntilState.DOMContentLoaded,
                    Timeout = 30_000
                });
                reloads++;
                waitSeconds = 0;
                continue;
            }
            await Task.Delay(TimeSpan.FromSeconds(15), ct);
            if (!verificationVisible)
                waitSeconds += 15;
        }
    }

    internal static bool ShouldReloadSearchPage(string body, int waitSeconds) =>
        waitSeconds >= 60
        && !ScrapingCollectorKit.IsVerificationChallenge(body);

    private static async Task<string> ReadBodyTextAsync(IPage page, CancellationToken ct) =>
        await page.Locator("body").InnerTextAsync().WaitAsync(TimeSpan.FromSeconds(30), ct);

    private async Task RecoverAsync(
        bool accessBlock, int attempt, bool repeatedConnectionFailure, CancellationToken ct)
    {
        if (!ShouldResetSession(accessBlock, attempt, repeatedConnectionFailure))
            return;
        var rotate = ShouldRotateEgress(accessBlock, attempt, repeatedConnectionFailure);
        await ClearSiteSessionAsync();
        await CloseBrowserAsync();
        if (rotate && egressIpRotator is not null)
        {
            try
            {
                var changed = await egressIpRotator.TryRotateAsync(
                    ct, "Pennsylvania PALS access block");
                if (changed)
                    rotationProbe.Start();
                report(changed
                    ? "Pennsylvania PALS host egress IP changed; reopening the collector browser"
                    : "Pennsylvania PALS host egress IP rotation was unavailable; using bounded recovery",
                    0, null);
            }
            catch (Exception error) when (error is HttpRequestException or IOException
                or InvalidOperationException or OperationCanceledException)
            {
                report($"Pennsylvania PALS host egress IP rotation failed: {error.Message}", 0, null);
            }
        }
    }

    internal static bool ShouldResetSession(
        bool accessBlock, int failedAttempt, bool repeatedConnectionFailure) =>
        !accessBlock && repeatedConnectionFailure && failedAttempt >= 4;

    internal static bool ShouldRotateEgress(
        bool accessBlock, int attempt, bool repeatedConnectionFailure) =>
        !accessBlock && repeatedConnectionFailure && attempt >= 4;

    internal static BulkRosterSourceException PauseForAccessBlock(
        PennsylvaniaPalsAccessException error)
    {
        var status = error.StatusCode ?? HttpStatusCode.Forbidden;
        return new($"Pennsylvania PALS access block (HTTP {(int)status}); collection paused without "
                + "automatic IP rotation. All completed checkpoints are retained. Resume manually after "
                + "PALS access is available.",
            status, DateTimeOffset.UtcNow.AddMinutes(15), stopRetryingCurrentRun: true);
    }

    // A block or maintenance response can be pinned to cookies or cached pages in the persistent profile.
    private async Task ClearSiteSessionAsync()
    {
        if (browser is null) return;
        try
        {
            await browser.Context.ClearCookiesAsync();
            if (page is { IsClosed: false } current)
            {
                var cdp = await browser.Context.NewCDPSessionAsync(current);
                await cdp.SendAsync("Network.clearBrowserCache");
                await cdp.SendAsync("Storage.clearDataForOrigin", new Dictionary<string, object>
                {
                    ["origin"] = "https://www.pals.pa.gov",
                    ["storageTypes"] = "all"
                });
            }
            report("Pennsylvania PALS cookies, cache, and site storage were cleared", 0, null);
        }
        catch (PlaywrightException error)
        {
            report($"Pennsylvania PALS session cleanup was incomplete: {error.Message}", 0, null);
        }
    }

    private async Task CloseBrowserAsync()
    {
        if (browser is not null) await browser.DisposeAsync();
        browser = null;
        page = null;
    }

    public async ValueTask DisposeAsync() => await CloseBrowserAsync();
}

internal sealed class PennsylvaniaPalsAccessException(
    string message, bool rotate, HttpStatusCode statusCode)
    : BulkRosterSourceException(message, statusCode, DateTimeOffset.UtcNow.AddSeconds(15))
{
    public bool Rotate { get; } = rotate;
}

internal sealed class PennsylvaniaPalsResponseException(
    string message, Exception? innerException = null)
    : IOException(message, innerException);

/// <summary>Times the first source response after a successful egress IP rotation, reporting it once.</summary>
internal sealed class RotationResponseProbe(TimeProvider? clock = null)
{
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private DateTimeOffset? startedAt;

    public void Start() => startedAt = time.GetUtcNow();

    public string? Complete(string outcome)
    {
        if (startedAt is not { } started) return null;
        startedAt = null;
        return $"first response after IP rotation {outcome} in {(time.GetUtcNow() - started).TotalSeconds:N0}s";
    }
}

public sealed class PennsylvaniaBulkCollectionOptions : FloridaBulkCollectionOptions;

public sealed class PennsylvaniaBulkCollectionService(
    IServiceScopeFactory scopes, IHttpClientFactory clients, IHostApplicationLifetime lifetime,
    IWebHostEnvironment environment, IOptions<PennsylvaniaBulkCollectionOptions> options,
    ILogger<PennsylvaniaBulkCollectionService> logger,
    EgressIpRotator egressIpRotator,
    LicenseTypeSelection? typeSelection = null,
    BulkCollectionScheduleStore? schedules = null)
    : BulkCollectionService(scopes, clients, lifetime, environment, options.Value, logger,
        new PennsylvaniaPalsBulkRosterProvider(Path.Combine(environment.ContentRootPath,
            string.IsNullOrWhiteSpace(options.Value.ArchiveDirectory)
                ? Path.Combine("App_Data", "pennsylvania-pals-bulk")
                : options.Value.ArchiveDirectory, "checkpoints"), egressIpRotator,
            () => typeSelection?.Selected("Pennsylvania", PennsylvaniaPalsBulkRosterProvider.TypeCatalog)), schedules);
