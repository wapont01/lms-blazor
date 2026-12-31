using System.Text.Json;
using Lms.Application.Services;
using Microsoft.Extensions.Options;

namespace Lms.Web.Services;

public sealed class CollectionControlCenterOptions
{
    public int MaximumConcurrentCollectors { get; set; } = 3;
    public int MaximumConcurrentBrowserCollectors { get; set; } = 1;
    public long MinimumFreeSpaceBytes { get; set; } = 1L * 1024 * 1024 * 1024;
}

public sealed record CollectionQueueItem(
    string State, DateTime QueuedAtUtc, bool BrowserCollector, string RequestedBy);

public sealed record CollectionControlCenterHistory(
    string State, string Outcome, DateTime StartedAtUtc, DateTime FinishedAtUtc, long Records,
    int Recoveries, int DeferredDetails, string? Error, Guid? SnapshotId,
    IReadOnlyList<string>? ConcurrentStates = null,
    int PeakConcurrentCollectors = 1,
    int PeakConcurrentBrowserCollectors = 1,
    bool IpRotationIsolationEnabled = true,
    double? RecordsPerHour = null,
    IReadOnlyList<CollectionCampaignSample>? ProgressSamples = null,
    CollectionRunDiagnostics? Diagnostics = null);

public sealed record CollectionCampaignSample(
    DateTime AtUtc, long Records, int Recoveries, int DeferredDetails,
    int ConcurrentCollectors);

public sealed record CollectionControlCenterRow(
    string State,
    FloridaBulkCollectionStatus Status,
    bool SupportsDownload,
    bool BrowserCollector,
    string CollectorType,
    string CollectorDescription,
    BulkRosterHumanVerificationPolicy? HumanVerification,
    bool HumanVerificationRequired,
    bool IpRotationSensitive,
    string Category,
    long CurrentRows,
    long ExpectedRows,
    double? Percent,
    double? RecordsPerHour,
    TimeSpan? EstimatedRemaining,
    int? QueuePosition,
    string? VerificationPhase = null,
    TimeSpan? VerificationWait = null,
    string? TypeScope = null);

public sealed record CollectionControlCenterSnapshot(
    DateTime RefreshedAtUtc,
    IReadOnlyList<CollectionControlCenterRow> Rows,
    IReadOnlyList<CollectionQueueItem> Queue,
    IReadOnlyList<CollectionControlCenterHistory> History,
    IReadOnlyList<CollectionScheduleRecommendation> Recommendations,
    long? FreeSpaceBytes,
    long? DiskCapacityBytes,
    CollectionPowerSummary Power,
    bool IpRotationIsolationEnabled,
    string? Warning);

public sealed record CollectionPowerSummary(
    int ActiveCollections, int ProtectedCollections, string PowerSource, string? Error);

public sealed record CollectionScheduleRecommendation(
    string State, string Strategy, int Priority, int EvidenceRuns,
    double? RecordsPerHour, double RecoveryRate, double DeferRate, string Reason);

public readonly record struct CollectionProgressMetrics(
    long CurrentRows, long ExpectedRows, double? Percent, double? RecordsPerHour,
    TimeSpan? EstimatedRemaining);

public sealed class CollectionControlCenterService(
    IEnumerable<BulkCollectionService> collections,
    CollectionQueueCoordinator coordinator,
    CollectionPowerSettings power,
    IWebHostEnvironment environment,
    ILogger<CollectionControlCenterService> logger)
{
    private static readonly HashSet<string> BrowserStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "Maryland", "Minnesota", "Nebraska", "New Jersey", "Oklahoma", "Pennsylvania", "Wisconsin"
    };
    private static readonly HashSet<string> IpRotationSensitiveStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "New Jersey", "Pennsylvania"
    };

    private readonly Dictionary<string, BulkCollectionService> byState = collections
        .GroupBy(collection => collection.State, StringComparer.OrdinalIgnoreCase)
        .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ProgressSample> samples = new(StringComparer.OrdinalIgnoreCase);
    private readonly object sync = new();

    public event Func<CollectionControlCenterSnapshot, Task>? Changed;

    public async Task<CollectionControlCenterSnapshot> RefreshAsync(CancellationToken ct = default)
    {
        var queue = coordinator.GetQueue();
        var statuses = await Task.WhenAll(byState.Values.Select(async collection =>
        {
            try
            {
                return new StatusResult(collection, await collection.GetStatusAsync(ct), null);
            }
            catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException)
            {
                logger.LogWarning(error, "Could not refresh {State} for the collection dashboard", collection.State);
                return new StatusResult(collection,
                    new("Unavailable", error.Message, null, null, null, null, []), error.Message);
            }
        }));
        var rows = statuses.Select(result => BuildRow(result.Collection, result.Status, queue)).ToList();
        var (free, capacity) = Disk();
        var powerStatus = power.Status;
        var history = coordinator.History();
        var snapshot = new CollectionControlCenterSnapshot(
            DateTime.UtcNow, rows, queue, history, BuildRecommendations(rows, history),
            free, capacity,
            new(powerStatus.Active, powerStatus.Protected, PowerSource(), powerStatus.Error),
            coordinator.IpRotationIsolationEnabled,
            string.Join("; ", statuses.Select(result => result.Error).Where(error => error is not null)));
        var callbacks = Changed;
        if (callbacks is not null)
            await callbacks(snapshot);
        return snapshot;
    }

    internal static IReadOnlyList<CollectionScheduleRecommendation> BuildRecommendations(
        IReadOnlyList<CollectionControlCenterRow> rows,
        IReadOnlyList<CollectionControlCenterHistory> history)
    {
        return rows.Select(row =>
        {
            var runs = history.Where(item =>
                item.State.Equals(row.State, StringComparison.OrdinalIgnoreCase)).ToArray();
            var completed = runs.Where(item => item.Outcome is "Completed" or "NeedsReview").ToArray();
            var throughput = completed.Where(item => item.RecordsPerHour is > 0)
                .Select(item => item.RecordsPerHour!.Value).DefaultIfEmpty().Average();
            var recoveryRate = completed.Length == 0 ? 0
                : completed.Average(item => (double)item.Recoveries / Math.Max(1, item.Records));
            var deferRate = completed.Length == 0 ? 0
                : completed.Average(item => (double)item.DeferredDetails / Math.Max(1, item.Records));
            var solo = row.IpRotationSensitive
                || recoveryRate >= 0.01
                || deferRate >= 0.01;
            var evidence = completed.Length > 0 ? completed.Length : runs.Length;
            var priority = solo ? 0 : (evidence > 0 ? 1 : 2);
            var reason = row.IpRotationSensitive
                ? "IP rotation is exclusive"
                : recoveryRate >= 0.01 || deferRate >= 0.01
                    ? "Recovery or defer rate is high"
                    : evidence < 2
                        ? "Limited campaign evidence"
                        : "Low observed interference risk";
            return new CollectionScheduleRecommendation(
                row.State, solo ? "Solo" : "Parallel candidate", priority, evidence,
                throughput > 0 ? throughput : null, recoveryRate, deferRate, reason);
        })
        .OrderBy(item => item.Priority)
        .ThenByDescending(item => item.RecordsPerHour ?? 0)
        .ThenBy(item => item.State, StringComparer.OrdinalIgnoreCase)
        .ToArray();
    }

    public Task QueueAsync(string state, string requestedBy, CancellationToken ct = default) =>
        coordinator.EnqueueAsync(Require(state), requestedBy, ct);

    public Task QueueManyAsync(IEnumerable<string> states, string requestedBy, CancellationToken ct = default) =>
        coordinator.EnqueueManyAsync(states.Select(Require), requestedBy, ct);

    public Task RemoveQueuedAsync(string state, CancellationToken ct = default) =>
        coordinator.RemoveAsync(Require(state).State, ct);

    public Task MoveQueuedAsync(string state, int position, CancellationToken ct = default) =>
        coordinator.MoveAsync(Require(state).State, position, ct);

    public Task SetIpRotationIsolationAsync(bool enabled, CancellationToken ct = default) =>
        coordinator.SetIpRotationIsolationAsync(enabled, ct);

    public Task CancelAsync(string state, CancellationToken ct = default) =>
        Require(state).CancelCollectionAsync(ct);

    public Task CancelManyAsync(IEnumerable<string> states, CancellationToken ct = default) =>
        Task.WhenAll(states.Select(state => CancelAsync(state, ct)));

    public CollectionControlCenterSnapshot? Last { get; private set; }

    private BulkCollectionService Require(string state) =>
        byState.TryGetValue(state, out var collection)
            ? collection
            : throw new ArgumentException($"Unknown collection state '{state}'.", nameof(state));

    private CollectionControlCenterRow BuildRow(
        BulkCollectionService collection, FloridaBulkCollectionStatus status,
        IReadOnlyList<CollectionQueueItem> queue)
    {
        var now = DateTime.UtcNow;
        var previousRows = 0L;
        var previousAt = status.StartedAtUtc ?? now;
        lock (sync)
        {
            if (samples.TryGetValue(collection.State, out var previous)
                && now > previous.At)
            {
                previousRows = previous.Rows;
                previousAt = previous.At;
            }
            samples[collection.State] = new(now,
                status.Files.Sum(file => Math.Max(0, file.Rows)));
        }
        var metrics = CalculateProgress(status, previousRows, previousAt, now);
        var position = queue.Select((item, index) => (item, index))
            .FirstOrDefault(pair => pair.item.State == collection.State);
        var queuePosition = position.item is null ? (int?)null : position.index + 1;
        var worker = DescribeWorker(collection);
        var verificationRequired = IsHumanVerificationRequired(status);
        var verificationStarted = status.VerificationStartedAtUtc ?? status.LastProgressAtUtc;
        return new(
            collection.State, status, collection.SupportsDownload, IsBrowser(collection.State),
            worker.Type, worker.Description, collection.HumanVerification,
            verificationRequired, IsIpRotationSensitive(collection.State), Category(status),
            metrics.CurrentRows, metrics.ExpectedRows, metrics.Percent,
            metrics.RecordsPerHour, metrics.EstimatedRemaining, queuePosition,
            verificationRequired ? BulkRosterHumanVerification.Phase(verificationStarted, now) : null,
            verificationRequired && verificationStarted is not null
                ? now - verificationStarted.Value
                : null,
            collection.TypeScope);
    }

    internal static CollectionProgressMetrics CalculateProgress(
        FloridaBulkCollectionStatus status, long previousRows, DateTime previousAt, DateTime now)
    {
        var current = status.Files.Sum(file => Math.Max(0, file.Rows));
        var expected = status.Files.Sum(file => Math.Max(0, file.ExpectedRows ?? 0));
        var hours = (now - previousAt).TotalHours;
        double? rate = hours > 0 && current >= previousRows
            ? (current - previousRows) / hours
            : null;
        if (rate is null && status.StartedAtUtc is { } started
            && (now - started).TotalHours > 0 && current > 0)
            rate = current / (now - started).TotalHours;
        double? percent = expected > 0
            ? Math.Clamp(current * 100d / expected, 0, 100)
            : null;
        TimeSpan? remaining = expected > 0 && current < expected && rate is > 0
            ? TimeSpan.FromHours((expected - current) / rate.Value)
            : null;
        return new(current, expected, percent, rate, remaining);
    }

    private (long? Free, long? Capacity) Disk()
    {
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(environment.ContentRootPath))!);
            return (drive.AvailableFreeSpace, drive.TotalSize);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            logger.LogWarning(error, "Cannot read collection dashboard disk capacity.");
            return (null, null);
        }
    }

    private static string Category(FloridaBulkCollectionStatus status) => status.State switch
    {
        "Downloading" or "Validating" or "Importing" or "Running" or "Collecting" or "Stopping" => "Running",
        "NeedsReview" => "Needs review",
        "Failed" or "Interrupted" => "Needs attention",
        "Cancelled" => "Cancelled",
        "Completed" => "Completed",
        _ => "Idle"
    };

    private string PowerSource()
    {
        try { return power.PowerSource; }
        catch (Exception error) when (error is IOException or InvalidDataException or System.ComponentModel.Win32Exception)
        {
            return $"Unavailable: {error.Message}";
        }
    }

    internal static bool IsBrowser(string state) => BrowserStates.Contains(state);
    internal static bool IsIpRotationSensitive(string state) => IpRotationSensitiveStates.Contains(state);

    internal static bool CanRunAlongside(string candidateState, IEnumerable<string> runningStates)
    {
        var active = runningStates.ToArray();
        if (IsIpRotationSensitive(candidateState))
            return active.Length == 0;
        return active.All(state => !IsIpRotationSensitive(state));
    }

    internal static bool IsHumanVerificationRequired(FloridaBulkCollectionStatus status)
    {
        if (status.State is not ("Downloading" or "Validating" or "Importing" or "Running"
            or "Collecting" or "Stopping"))
            return false;
        return BulkRosterHumanVerification.IsRequiredMessage(status.CurrentProgress);
    }

    internal static CollectionWorkerDescription DescribeWorker(BulkCollectionService collection) =>
        DescribeWorker(collection.SupportsDownload, IsBrowser(collection.State),
            collection.IsDirectHttpCollector);

    internal static CollectionWorkerDescription DescribeWorker(
        bool supportsDownload, bool browserCollector, bool directHttpCollector)
    {
        if (!supportsDownload)
            return new("Manual file import",
                "An administrator supplies regulator files for validation and import.");
        if (browserCollector)
            return new("Headed browser collector",
                "Runs in a visible browser session and may require human verification.");
        if (directHttpCollector)
            return new("HTTP / API collector",
                "Requests regulator web pages or APIs directly with retries and checkpoints.");
        return new("Official file download",
            "Downloads regulator-published files for validation and import.");
    }

    internal sealed record CollectionWorkerDescription(string Type, string Description);

    private readonly record struct ProgressSample(DateTime At, long Rows);
    private sealed record StatusResult(
        BulkCollectionService Collection, FloridaBulkCollectionStatus Status, string? Error);
}

public sealed class CollectionQueueCoordinator(
    IWebHostEnvironment environment,
    IEnumerable<BulkCollectionService> collections,
    IOptions<CollectionControlCenterOptions> options,
    ILogger<CollectionQueueCoordinator> logger) : BackgroundService
{
    private readonly string queuePath = Path.Combine(
        environment.ContentRootPath, "App_Data", "collection-control-queue.json");
    private readonly string historyPath = Path.Combine(
        environment.ContentRootPath, "App_Data", "collection-control-history.json");
    private readonly string schedulerPath = Path.Combine(
        environment.ContentRootPath, "App_Data", "collection-control-scheduler.json");
    private readonly Dictionary<string, BulkCollectionService> byState = collections
        .GroupBy(collection => collection.State, StringComparer.OrdinalIgnoreCase)
        .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly List<CollectionQueueItem> queue = [];
    private readonly List<CollectionControlCenterHistory> history = [];
    private readonly Dictionary<string, string> terminalStates = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CollectionRunObservation> runObservations =
        new(StringComparer.OrdinalIgnoreCase);
    private volatile bool ipRotationIsolationEnabled = true;

    public bool IpRotationIsolationEnabled => ipRotationIsolationEnabled;

    public IReadOnlyList<CollectionQueueItem> GetQueue()
    {
        lock (queue) return queue.ToArray();
    }

    public IReadOnlyList<CollectionControlCenterHistory> History()
    {
        lock (history) return history.OrderByDescending(item => item.FinishedAtUtc).Take(100).ToArray();
    }

    public async Task EnqueueAsync(BulkCollectionService collection, string requestedBy, CancellationToken ct)
    {
        await EnqueueManyAsync([collection], requestedBy, ct);
    }

    public async Task EnqueueManyAsync(
        IEnumerable<BulkCollectionService> selected, string requestedBy, CancellationToken ct)
    {
        var values = selected.GroupBy(collection => collection.State, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First()).ToArray();
        await gate.WaitAsync(ct);
        try
        {
            foreach (var collection in values)
            {
                if (!collection.SupportsDownload)
                    throw new InvalidOperationException(
                        $"{collection.State} cannot be auto-collected. Use its manual import workflow.");
                if (!queue.Any(item => item.State == collection.State))
                    queue.Add(new(collection.State, DateTime.UtcNow,
                        CollectionControlCenterService.IsBrowser(collection.State), requestedBy));
            }
            await SaveQueueAsync(ct);
        }
        finally { gate.Release(); }
    }

    public async Task RemoveAsync(string state, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            queue.RemoveAll(item => item.State == state);
            await SaveQueueAsync(ct);
        }
        finally { gate.Release(); }
    }

    public async Task MoveAsync(string state, int oneBasedPosition, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            var current = queue.FindIndex(item => item.State == state);
            if (current < 0) return;
            var target = Math.Clamp(oneBasedPosition - 1, 0, queue.Count - 1);
            var item = queue[current];
            queue.RemoveAt(current);
            queue.Insert(target, item);
            await SaveQueueAsync(ct);
        }
        finally { gate.Release(); }
    }

    public async Task SetIpRotationIsolationAsync(bool enabled, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            ipRotationIsolationEnabled = enabled;
            await SaveSchedulerAsync(ct);
        }
        finally { gate.Release(); }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await LoadAsync(stoppingToken);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try { await TickAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception error)
            {
                logger.LogError(error, "Collection queue coordination failed; the next tick will retry.");
            }
        }
    }

    private async Task TickAsync(CancellationToken ct)
    {
        var statuses = await ReadStatusesAsync(ct);
        await RecordTransitionsAsync(statuses, ct);
        if (queue.Count == 0) return;
        var running = statuses.Values.Where(IsRunning).Count();
        var browserRunning = statuses.Where(pair => IsRunning(pair.Value)
            && CollectionControlCenterService.IsBrowser(pair.Key)).Count();
        var runningStates = statuses.Where(pair => IsRunning(pair.Value))
            .Select(pair => pair.Key)
            .ToArray();
        var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(environment.ContentRootPath))!);
        if (drive.AvailableFreeSpace < options.Value.MinimumFreeSpaceBytes)
            return;

        await gate.WaitAsync(ct);
        try
        {
            foreach (var item in queue.ToArray())
            {
                if (running >= options.Value.MaximumConcurrentCollectors) break;
                if (item.BrowserCollector
                    && browserRunning >= options.Value.MaximumConcurrentBrowserCollectors)
                    continue;
                if (ipRotationIsolationEnabled
                    && !CollectionControlCenterService.CanRunAlongside(item.State, runningStates))
                    continue;
                if (!statuses.TryGetValue(item.State, out var status)
                    || IsRunning(status))
                    continue;
                var collection = byState[item.State];
                await collection.StartAsync(ct);
                queue.Remove(item);
                await SaveQueueAsync(ct);
                running++;
                if (item.BrowserCollector) browserRunning++;
                runningStates = runningStates.Append(item.State).ToArray();
            }
        }
        finally { gate.Release(); }
    }

    private async Task<Dictionary<string, FloridaBulkCollectionStatus>> ReadStatusesAsync(CancellationToken ct)
    {
        var pairs = await Task.WhenAll(byState.Values.Select(async collection =>
            new KeyValuePair<string, FloridaBulkCollectionStatus>(
                collection.State, await collection.GetStatusAsync(ct))));
        return pairs.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
    }

    private async Task RecordTransitionsAsync(
        IReadOnlyDictionary<string, FloridaBulkCollectionStatus> statuses, CancellationToken ct)
    {
        var changed = false;
        var runningStates = statuses.Where(pair => IsRunning(pair.Value))
            .Select(pair => pair.Key)
            .ToArray();
        var browserRunning = runningStates.Count(CollectionControlCenterService.IsBrowser);
        foreach (var state in runningStates)
        {
            var startedAt = statuses[state].StartedAtUtc;
            if (!runObservations.TryGetValue(state, out var observation)
                || observation.StartedAtUtc != startedAt)
            {
                observation = new(startedAt, runningStates.ToList());
                runObservations[state] = observation;
            }
            observation.ConcurrentStates.UnionWith(runningStates);
            observation.PeakConcurrentCollectors =
                Math.Max(observation.PeakConcurrentCollectors, runningStates.Length);
            observation.PeakConcurrentBrowserCollectors =
                Math.Max(observation.PeakConcurrentBrowserCollectors, browserRunning);
            observation.IpRotationIsolationEnabled &=
                ipRotationIsolationEnabled;
            observation.RecordSample(statuses[state], runningStates.Length);
        }
        foreach (var (state, status) in statuses)
        {
            var isTerminal = status.State is "Completed" or "NeedsReview" or "Cancelled" or "Failed";
            var signature = isTerminal
                ? $"{status.State}:{status.FinishedAtUtc:o}:{status.SnapshotId}"
                : "";
            if (isTerminal && signature.Length > 0
                && (!terminalStates.TryGetValue(state, out var prior) || prior != signature)
                && status.StartedAtUtc is { } started)
            {
                runObservations.TryGetValue(state, out var observation);
                var finished = status.FinishedAtUtc ?? DateTime.UtcNow;
                var records = status.Files.Sum(file => Math.Max(0, file.Rows));
                var durationHours = Math.Max((finished - started).TotalHours, 0);
                lock (history)
                    history.Insert(0, new(
                        state, status.State, started, finished,
                        records,
                        status.RecoveryCount, status.DeferredCount, status.Error,
                        status.SnapshotId ?? status.ReviewSnapshotId,
                        observation?.ConcurrentStates.Where(peer =>
                            !peer.Equals(state, StringComparison.OrdinalIgnoreCase))
                            .OrderBy(peer => peer, StringComparer.OrdinalIgnoreCase).ToArray(),
                        observation?.PeakConcurrentCollectors ?? 1,
                        observation?.PeakConcurrentBrowserCollectors ?? 1,
                        observation?.IpRotationIsolationEnabled ?? ipRotationIsolationEnabled,
                        durationHours > 0 ? records / durationHours : null,
                        observation?.Samples.ToArray(),
                        status.Diagnostics));
                runObservations.Remove(state);
                terminalStates[state] = signature;
                changed = true;
            }
        }
        if (changed) await SaveHistoryAsync(ct);
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(queuePath)!);
        if (File.Exists(queuePath))
        {
            await using var stream = File.OpenRead(queuePath);
            var saved = await JsonSerializer.DeserializeAsync<List<CollectionQueueItem>>(
                stream, cancellationToken: ct) ?? [];
            queue.AddRange(saved.Where(item => byState.ContainsKey(item.State)));
        }
        if (File.Exists(historyPath))
        {
            await using var stream = File.OpenRead(historyPath);
            var saved = await JsonSerializer.DeserializeAsync<List<CollectionControlCenterHistory>>(
                stream, cancellationToken: ct) ?? [];
            history.AddRange(saved.Take(100));
        }
        if (File.Exists(schedulerPath))
        {
            await using var stream = File.OpenRead(schedulerPath);
            var saved = await JsonSerializer.DeserializeAsync<CollectionSchedulerSettings>(
                stream, cancellationToken: ct);
            if (saved is not null)
                ipRotationIsolationEnabled = saved.IpRotationIsolationEnabled;
        }
    }

    private async Task SaveQueueAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(queuePath)!);
        var temporary = queuePath + ".tmp";
        await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(queue), ct);
        File.Move(temporary, queuePath, true);
    }

    private async Task SaveHistoryAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(historyPath)!);
        var temporary = historyPath + ".tmp";
        lock (history)
            File.WriteAllText(temporary, JsonSerializer.Serialize(history.Take(100)));
        File.Move(temporary, historyPath, true);
        await Task.CompletedTask;
    }

    private async Task SaveSchedulerAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(schedulerPath)!);
        var temporary = schedulerPath + ".tmp";
        await File.WriteAllTextAsync(temporary,
            JsonSerializer.Serialize(new CollectionSchedulerSettings(ipRotationIsolationEnabled)), ct);
        File.Move(temporary, schedulerPath, true);
    }

    private sealed record CollectionSchedulerSettings(bool IpRotationIsolationEnabled);

    private sealed class CollectionRunObservation(
        DateTime? startedAtUtc, IEnumerable<string> initialStates)
    {
        public DateTime? StartedAtUtc { get; } = startedAtUtc;
        public HashSet<string> ConcurrentStates { get; } =
            new(initialStates, StringComparer.OrdinalIgnoreCase);
        public int PeakConcurrentCollectors { get; set; } = 1;
        public int PeakConcurrentBrowserCollectors { get; set; } = 1;
        public bool IpRotationIsolationEnabled { get; set; } = true;
        public List<CollectionCampaignSample> Samples { get; } = [];
        private DateTime? lastSampleAtUtc;

        public void RecordSample(FloridaBulkCollectionStatus status, int concurrentCollectors)
        {
            var now = DateTime.UtcNow;
            if (lastSampleAtUtc is { } previous
                && now - previous < TimeSpan.FromSeconds(30))
                return;
            lastSampleAtUtc = now;
            Samples.Add(new(
                now,
                status.Files.Sum(file => Math.Max(0, file.Rows)),
                status.RecoveryCount,
                status.DeferredCount,
                concurrentCollectors));
        }
    }

    private static bool IsRunning(FloridaBulkCollectionStatus status) =>
        status.State is "Downloading" or "Validating" or "Importing" or "Running" or "Collecting" or "Stopping";
}
