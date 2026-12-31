using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lms.Application.Services;
using Microsoft.Extensions.Options;

namespace Lms.Web.Services;

/// <summary>Pacing and request-budget settings for the Louisiana collector; tests shrink them.</summary>
public sealed record LouisianaLrecCollectorSettings
{
    public int FirstZip { get; init; } = 70001;
    public int LastZip { get; init; } = 71499;
    public TimeSpan ZipPace { get; init; } = TimeSpan.FromMilliseconds(1200);
    public TimeSpan NearPace { get; init; } = TimeSpan.FromMilliseconds(2500);
    public TimeSpan LimitedPace { get; init; } = TimeSpan.FromMilliseconds(1000);
    /// <summary>
    /// Optional planned rotation budget. LREC's allowance varies by address (about 30-52 account searches or
    /// profiles, whatever the pace), so by default the address is used until LREC first refuses it.
    /// </summary>
    public int? RequestsPerIp { get; init; }
    /// <summary>Observed refusals lasted 35-100 minutes; used when the public IP cannot be rotated.</summary>
    public TimeSpan BlockWait { get; init; } = TimeSpan.FromMinutes(40);
    public TimeSpan RotationBackoff { get; init; } = TimeSpan.FromMinutes(20);
    public TimeSpan RotationRetryWait { get; init; } = TimeSpan.FromMinutes(1);
    public int ClusterGap { get; init; } = 10_000;
    public int ClusterPad { get; init; } = 2_000;
}

/// <summary>
/// Live Louisiana LREC collector: every Louisiana ZIP from the portal's own ZIP lookup, "license near me" searches per
/// ZIP for active licenses, an account-number scan across every account-number cluster for licenses in any status, then
/// each license's public profile and every profile it references. Account searches and profiles are limited per IP, so
/// the collector rotates the public IP when LREC refuses an address and waits out refusals when it cannot rotate.
/// </summary>
public sealed class LouisianaLrecBulkRosterProvider(string? checkpointRoot = null, string? detailGapDirectory = null,
    Func<string, CancellationToken, Task<bool>>? rotate = null, LouisianaLrecCollectorSettings? settings = null,
    Func<TimeSpan, CancellationToken, Task>? delay = null, Func<IReadOnlySet<string>?>? selectedTypes = null)
    : IBulkRosterProvider, IBulkRosterFileDownloader, IBulkRosterCheckpointProvider
{
    public static IReadOnlyList<LicenseTypeDefinition> TypeCatalog { get; } = LouisianaLrecLiveCapture.NearTypes
        .Select(type => new LicenseTypeDefinition(type.AccountType, LicenseTypeDefinition.RealEstate,
            type.AccountType is "Broker Company" or "Time Share Developer")).ToArray();
    public IReadOnlyList<LicenseTypeDefinition> Types => TypeCatalog;
    public string? TypeNote => "LREC's search can't be narrowed by type without losing records, so every type is collected and "
        + "unselected types are left out when the roster is saved; the partial roster is held for review.";
    private static readonly TimeSpan SessionWindow = TimeSpan.FromDays(14);
    private readonly LouisianaLrecCollectorSettings options = settings ?? new();
    private int nearMeOnlyRequested;

    /// <summary>
    /// Makes the next run stop after the ZIP directory and "near me" searches. Those requests are not limited per
    /// IP, so that run never rotates the public IP and can share the machine with other collectors.
    /// </summary>
    public bool NearMeOnlyRequested
    {
        get => Volatile.Read(ref nearMeOnlyRequested) == 1;
        set => Volatile.Write(ref nearMeOnlyRequested, value ? 1 : 0);
    }

    public BulkRosterResumePolicy ResumePolicy => new(SessionWindow, true,
        "Saved ZIP lookups, searches and verified profiles from the same campaign are reused for 14 days; only missing "
        + "searches and profiles are requested again.");
    public TimeSpan DownloadTimeout => Timeout.InfiniteTimeSpan;
    public string State => LouisianaLrecLiveCapture.State;
    public string ArchiveFolder => "louisiana-lrec-bulk";
    public string ParserVersion => LouisianaLrecLiveCapture.ParserVersion;
    public string Layout => "Live LREC public search; active licenses by ZIP plus an account-number scan for every status, "
        + "with each license's profile, sponsor or supervisor and supervision table";
    public IReadOnlyList<FloridaBulkFileDefinition> Files => LouisianaLrecLiveCapture.Definitions;
    public string? RowCountUrl => null;
    public Task<long?> GetPublishedRowsAsync(IHttpClientFactory clients, CancellationToken ct) => Task.FromResult<long?>(null);

    public async Task<long> CheckFileAsync(string path, FloridaBulkFileDefinition file, CancellationToken ct,
        Action<long>? progress = null)
    {
        var archive = await LouisianaLrecLiveCapture.ValidateAsync(path, ct);
        progress?.Invoke(archive.Records.Count);
        return archive.Records.Count;
    }

    public Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateAsync(string root, CancellationToken ct,
        Action<string, long, long>? progress) => LouisianaLrecLiveCapture.ValidateBulkArchiveAsync(root, ct, progress);

    public async Task<Guid> ImportAsync(IServiceProvider services, string root, CancellationToken ct,
        Action<string, long, long>? progress, Action<long>? staged)
    {
        await LouisianaLrecLiveCapture.ValidateBulkArchiveAsync(root, ct, progress);
        return await services.GetRequiredService<LouisianaLrecLiveCapture>().ImportAsync(
            FloridaBulkImportService.ArchiveFile(root, LouisianaLrecLiveCapture.CaptureFileName), ct, staged,
            selectedTypes?.Invoke());
    }

    public Task<BulkRosterDownloadResult> DownloadFileAsync(HttpClient client, string path,
        FloridaBulkFileDefinition file, CancellationToken ct, Action<long, long?> progress) =>
        DownloadFileAsync(client, path, file, ct, progress, (_, _, _) => { });

    public async Task<BulkRosterDownloadResult> DownloadFileAsync(HttpClient client, string path,
        FloridaBulkFileDefinition file, CancellationToken ct, Action<long, long?> progress,
        Action<string, long, long?> recordProgress)
    {
        if (file != Files[0]) throw new InvalidDataException("Unknown Louisiana capture file.");
        if (File.Exists(path)) throw new IOException("Louisiana capture output already exists.");
        if (client.DefaultRequestHeaders.Authorization is not null || client.DefaultRequestHeaders.Contains("Cookie"))
            throw new InvalidDataException("Louisiana collection requires an anonymous public-search client.");
        var root = checkpointRoot ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, "louisiana-captures");
        var nearMeOnly = Interlocked.Exchange(ref nearMeOnlyRequested, 0) == 1;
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
        else recordProgress("Resuming Louisiana campaign; saved searches and profiles are reused", 0, null);

        var run = new Run(client, session, recordProgress, options, nearMeOnly ? null : rotate, delay ?? Task.Delay, ct)
        {
            TotalsRoot = checkpointRoot is null ? null : Path.GetDirectoryName(Path.GetFullPath(checkpointRoot)),
            Gaps = new CampaignDetailGaps(detailGapDirectory ?? Path.Combine(session, "unresolved"))
        };
        await using (run)
        {
            await run.LoadAsync();
            var zips = await run.ZipsAsync();
            await run.NearAsync(zips);
            if (nearMeOnly)
            {
                await run.FlushAsync();
                throw new BulkRosterStageCompleteException(
                    $"Louisiana \"near me\" stage complete: {run.KnownLicenses:N0} licenses saved. Nothing was published. "
                    + "Run Auto Collect when the machine can be dedicated to Louisiana to continue with the account-number "
                    + "scan and profiles (IP rotation).");
            }
            var ranges = await run.PlanAsync();
            await run.NumbersAsync(ranges);
            await run.ProfilesAsync();
            await run.FlushAsync();

            var manifest = new LouisianaLrecManifest(DateTime.UtcNow, zips, ranges, [], [], await run.DeferredAsync());
            run.Report("Packaging Louisiana capture");
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var zip = ZipFile.Open(temporary, ZipArchiveMode.Create))
                {
                    var queries = await PackAsync(zip, run.PartFiles(Run.QueriesFolder), LouisianaLrecLiveCapture.QueryPartFile, ct);
                    var profiles = await PackAsync(zip, run.PartFiles(Run.ProfilesFolder), LouisianaLrecLiveCapture.ProfilePartFile, ct);
                    var education = await PackAsync(zip, run.PartFiles(Run.EducationFolder), LouisianaLrecLiveCapture.EducationPartFile, ct);
                    var history = await PackAsync(zip, run.PartFiles(Run.HistoryFolder), LouisianaLrecLiveCapture.HistoryPartFile, ct);
                    manifest = manifest with { Queries = queries, Profiles = profiles, Education = education, History = history };
                    await using var stream = zip.CreateEntry("manifest.json").Open();
                    await JsonSerializer.SerializeAsync(stream, manifest, cancellationToken: ct);
                }
                run.Report("Validating the packaged Louisiana capture");
                var archive = await LouisianaLrecLiveCapture.ValidateAsync(temporary, ct);
                if (archive.Records.Count != run.ExpectedRecords)
                    throw new InvalidDataException(
                        $"Louisiana package holds {archive.Records.Count:N0} records; expected {run.ExpectedRecords:N0}.");
                File.Move(temporary, path);
                await File.WriteAllTextAsync(Path.Combine(session, "complete.json"),
                    JsonSerializer.Serialize(new { completedAtUtc = DateTime.UtcNow }), CancellationToken.None);
                run.Report($"Louisiana capture complete: {archive.Records.Count:N0} records from {archive.Queries:N0} "
                    + $"searches, {manifest.Deferred.Length:N0} profile(s) deferred for review");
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

    private static async Task<LouisianaLrecPart[]> PackAsync(ZipArchive zip, IEnumerable<string> files,
        Func<int, string> name, CancellationToken ct)
    {
        var parts = new List<LouisianaLrecPart>();
        foreach (var part in files)
        {
            ct.ThrowIfCancellationRequested();
            var bytes = await File.ReadAllBytesAsync(part, ct);
            var records = Encoding.UTF8.GetString(bytes).Split('\n').Count(line => line.Length > 0);
            if (records == 0) continue;
            var entryName = name(parts.Count + 1);
            parts.Add(new(entryName, records, bytes.LongLength, Convert.ToHexString(SHA256.HashData(bytes))));
            await using var entry = zip.CreateEntry(entryName).Open();
            await entry.WriteAsync(bytes, ct);
        }
        return parts.ToArray();
    }

    /// <summary>Inclusive account-number ranges around every cluster of known numbers, padded for unseen neighbours.</summary>
    internal static long[][] Clusters(IEnumerable<long> numbers, int gap, int pad)
    {
        var ranges = new List<long[]>();
        var last = 0L;
        foreach (var number in numbers.Distinct().Order())
        {
            // Padded ranges closer than twice the padding would overlap, so they merge as well.
            if (ranges.Count > 0 && number - last <= Math.Max(gap, 2L * pad)) ranges[^1][1] = number + pad;
            else ranges.Add([Math.Max(1, number - pad), number + pad]);
            last = number;
        }
        return ranges.ToArray();
    }

    private sealed record Plan(long[][] Ranges);

    private sealed class Run(HttpClient client, string session, Action<string, long, long?> report,
        LouisianaLrecCollectorSettings settings, Func<string, CancellationToken, Task<bool>>? rotate,
        Func<TimeSpan, CancellationToken, Task> delay, CancellationToken ct) : IAsyncDisposable
    {
        public const string QueriesFolder = "queries";
        public const string ProfilesFolder = "profiles";
        public const string EducationFolder = "education";
        public const string HistoryFolder = "history";
        private const string PendingType = "Profile pending";
        private const int PartRecords = 200;
        private static readonly TimeSpan PartInterval = TimeSpan.FromSeconds(60);
        private readonly HashSet<string> queries = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> types = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> labels = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> accounts = new(StringComparer.Ordinal);
        private readonly HashSet<string> profiles = new(StringComparer.Ordinal);
        private readonly HashSet<string> deferred = new(StringComparer.Ordinal);
        // Which of its own education/history pages each captured profile links.
        private readonly Dictionary<string, (bool Education, bool History)> extras = new(StringComparer.Ordinal);
        private readonly HashSet<string> educations = new(StringComparer.Ordinal);
        private readonly HashSet<string> histories = new(StringComparer.Ordinal);
        // Pages that kept failing this run; they are requested again on the next run.
        private readonly HashSet<string> extrasFailed = new(StringComparer.Ordinal);
        private readonly List<string> queryBuffer = [];
        private readonly List<string> profileBuffer = [];
        private readonly List<string> educationBuffer = [];
        private readonly List<string> historyBuffer = [];
        private readonly Dictionary<string, int> nextPart = new(StringComparer.Ordinal)
        {
            [QueriesFolder] = 1, [ProfilesFolder] = 1, [EducationFolder] = 1, [HistoryFolder] = 1
        };
        private DateTime lastRequestUtc = DateTime.MinValue;
        private DateTime lastFlushUtc = DateTime.UtcNow;
        private DateTime lastTotalsUtc = DateTime.MinValue;
        private bool plannedRotation = rotate is not null;
        private int budgetUsed;
        private int consecutiveRefusals;
        private long completed;
        private long? total;
        private Stats stats = new(0, 0, 0, 0, null);
        public string? TotalsRoot { get; init; }
        public required CampaignDetailGaps Gaps { get; init; }
        public int ExpectedRecords => profiles.Count + deferred.Count;
        public int KnownLicenses => types.Count;

        private sealed record Stats(long LimitedRequests, long FreeRequests, int Rotations, int Refusals,
            DateTime? LastRotationUtc);

        public void Report(string message) => report(message, completed, total);

        public IEnumerable<string> PartFiles(string folder)
        {
            var directory = Path.Combine(session, folder);
            return Directory.Exists(directory)
                ? Directory.EnumerateFiles(directory, "part-*.jsonl").Order(StringComparer.Ordinal) : [];
        }

        public async Task<LouisianaLrecDeferred[]> DeferredAsync()
        {
            var reasons = (await Gaps.ReadAsync(ct))
                .GroupBy(gap => gap.License, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First().Reason, StringComparer.Ordinal);
            return deferred.Order(StringComparer.Ordinal).Select(key => new LouisianaLrecDeferred(key,
                reasons.GetValueOrDefault(key) ?? "Profile was not returned after repeated attempts.")).ToArray();
        }

        public async ValueTask DisposeAsync()
        {
            await FlushAsync(CancellationToken.None);
            await SaveStatsAsync(CancellationToken.None);
        }

        public async Task LoadAsync()
        {
            stats = await ScrapingCollectorKit.LoadJsonAsync<Stats>(Path.Combine(session, "stats.json"), ct) ?? stats;
            await ShowTypesAsync();
            await LoadPartsAsync(QueriesFolder, line =>
            {
                var (query, html) = LouisianaLrecLiveCapture.ReadQueryLine(line);
                var rows = LouisianaLrecLiveCapture.ParseListing(html, LouisianaLrecLiveCapture.NearAccountType(query));
                return (query, () =>
                {
                    queries.Add(query);
                    foreach (var row in rows) Listed(row);
                });
            }, queries.Contains);
            await LoadPartsAsync(ProfilesFolder, line =>
            {
                var (key, html) = LouisianaLrecLiveCapture.ReadProfileLine(line);
                var record = LouisianaLrecLiveCapture.ParseProfile(key, html);
                var links = LouisianaLrecLiveCapture.Extras(key, html);
                return (key, () =>
                {
                    Remember(record);
                    extras[key] = links;
                });
            }, profiles.Contains);
            await LoadPartsAsync(EducationFolder, line =>
            {
                var (key, html) = LouisianaLrecLiveCapture.ReadProfileLine(line);
                LouisianaLrecLiveCapture.ParseEducation(html);
                return (key, () => educations.Add(key));
            }, educations.Contains);
            await LoadPartsAsync(HistoryFolder, line =>
            {
                var (key, html) = LouisianaLrecLiveCapture.ReadProfileLine(line);
                LouisianaLrecLiveCapture.ParseHistory(html);
                return (key, () => histories.Add(key));
            }, histories.Contains);
            await SaveTotalsAsync(force: true);
        }

        private async Task LoadPartsAsync(string folder, Func<string, (string Id, Action Apply)> read,
            Func<string, bool> known)
        {
            var files = PartFiles(folder).ToList();
            if (files.Count == 0) return;
            var heartbeat = new ProgressHeartbeat();
            var dropped = 0;
            for (var index = 0; index < files.Count; index++)
            {
                ct.ThrowIfCancellationRequested();
                if (heartbeat.Due())
                    Report($"Louisiana indexing saved {folder}: {index:N0}/{files.Count:N0} parts, "
                        + $"{queries.Count:N0} searches and {profiles.Count:N0} profiles verified; live requests start "
                        + "after indexing");
                var number = Regex.Match(Path.GetFileName(files[index]), @"\d+", RegexOptions.None, TimeSpan.FromSeconds(1));
                if (number.Success)
                    nextPart[folder] = Math.Max(nextPart[folder], int.Parse(number.Value, CultureInfo.InvariantCulture) + 1);
                var lines = new List<(string Id, Action Apply)>();
                try
                {
                    foreach (var line in await File.ReadAllLinesAsync(files[index], ct))
                        if (line.Length > 0) lines.Add(read(line));
                    if (lines.Any(line => known(line.Id)) || lines.Select(line => line.Id).Distinct().Count() != lines.Count)
                        throw new InvalidDataException("Saved part repeats a search or profile.");
                }
                catch (Exception ex) when (ex is InvalidDataException or JsonException or DecoderFallbackException
                    or RegexMatchTimeoutException)
                {
                    // Only this part is discarded; its searches or profiles are requested again.
                    File.Delete(files[index]);
                    dropped++;
                    continue;
                }
                foreach (var line in lines) line.Apply();
            }
            Report($"Louisiana indexed {queries.Count:N0} saved searches and {profiles.Count:N0} saved profiles"
                + (dropped > 0 ? $"; {dropped:N0} unreadable part(s) will be collected again" : ""));
        }

        private void Listed(LouisianaLrecListing row)
        {
            var type = row.AccountType is { Length: > 0 } listed ? LouisianaLrecLiveCapture.BaseType(listed) : PendingType;
            if (!types.TryGetValue(row.Key, out var known) || known == PendingType && type != PendingType)
                types[row.Key] = type;
            labels.TryAdd(row.Key, $"{row.Account} {row.Name}".Trim());
            accounts.TryAdd(row.Key, row.Account);
        }

        private void Remember(LouisianaLrecRecord record)
        {
            profiles.Add(record.Key);
            Gaps.Resolve(record.Key);
            deferred.Remove(record.Key);
            types[record.Key] = LouisianaLrecLiveCapture.BaseType(record.AccountType);
            labels[record.Key] = $"{record.Account} {record.Name}".Trim();
            accounts.TryAdd(record.Key, record.Account);
            foreach (var row in record.Supervision) Listed(new(row.Key, row.Account, row.Name, null, false));
            if (record.SupervisorKey is { } supervisor)
                Listed(new(supervisor, "", record.SupervisorName ?? "", null, false));
        }

        public async Task<string[]> ZipsAsync()
        {
            var path = Path.Combine(session, "zips.json");
            var directory = await ScrapingCollectorKit.LoadJsonAsync<SortedDictionary<string, string[]?>>(path, ct)
                ?? new SortedDictionary<string, string[]?>(StringComparer.Ordinal);
            var count = settings.LastZip - settings.FirstZip + 1;
            total = count;
            var heartbeat = new ProgressHeartbeat();
            for (var number = settings.FirstZip; number <= settings.LastZip; number++)
            {
                var zip = number.ToString("D5", CultureInfo.InvariantCulture);
                if (directory.ContainsKey(zip)) continue;
                var body = await SendAsync($"{LouisianaLrecLiveCapture.BaseUrl}/home/__CityStateForZip/{zip}", null,
                    limited: false, settings.ZipPace);
                try
                {
                    using var document = JsonDocument.Parse(body);
                    var value = document.RootElement;
                    directory[zip] = value.TryGetProperty("Success", out var success) && success.ValueKind == JsonValueKind.True
                        ? [value.GetProperty("City").GetString() ?? "", value.GetProperty("StateCode").GetString() ?? ""]
                        : null;
                }
                catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
                {
                    throw new InvalidDataException($"Louisiana ZIP lookup for {zip} returned an unexpected response.", ex);
                }
                completed = directory.Count;
                if (directory.Count % 50 == 0) await ScrapingCollectorKit.SaveJsonAsync(path, directory, ct);
                if (heartbeat.Due())
                    Report($"Louisiana ZIP directory: {directory.Count:N0}/{count:N0} ZIP codes checked, "
                        + $"{directory.Values.Count(Louisiana):N0} in Louisiana");
            }
            await ScrapingCollectorKit.SaveJsonAsync(path, directory, ct);
            var zips = directory.Where(pair => Louisiana(pair.Value)).Select(pair => pair.Key).ToArray();
            if (zips.Length == 0) throw new InvalidDataException("The LREC ZIP lookup returned no Louisiana ZIP codes.");
            Report($"Louisiana ZIP directory complete: {zips.Length:N0} Louisiana ZIP codes");
            return zips;
        }

        private static bool Louisiana(string[]? value) => value is [_, "LA"];

        public async Task NearAsync(string[] zips)
        {
            var plan = LouisianaLrecLiveCapture.ExpectedQueries(zips, []).ToList();
            total = plan.Count;
            completed = plan.Count(queries.Contains);
            var heartbeat = new ProgressHeartbeat();
            foreach (var query in plan)
            {
                if (queries.Contains(query)) continue;
                var parts = query.Split(':');
                var form = new Dictionary<string, string>
                {
                    ["AccountTypeID"] = "20", ["AccountDefinitionIdnt"] = parts[1], ["PostalCode"] = parts[2],
                    ["MaxDistanceToLicense"] = parts[3]
                };
                await QueryAsync(query, $"{LouisianaLrecLiveCapture.BaseUrl}/Public/_FindLicense/", form,
                    limited: false, settings.NearPace);
                completed++;
                if (heartbeat.Due())
                    Report($"Louisiana \"near me\" searches: {completed:N0}/{plan.Count:N0}; "
                        + $"{types.Count:N0} licenses found ({LouisianaLrecLiveCapture.NearAccountType(query)} {parts[2]})");
            }
            Report($"Louisiana \"near me\" searches complete: {plan.Count:N0} searches, {types.Count:N0} licenses found");
        }

        /// <summary>Number ranges are fixed once per campaign so every resumed run declares the same searches.</summary>
        public async Task<long[][]> PlanAsync()
        {
            var path = Path.Combine(session, "plan.json");
            if (await ScrapingCollectorKit.LoadJsonAsync<Plan>(path, ct) is { Ranges.Length: > 0 } saved) return saved.Ranges;
            var numbers = accounts.Values.Select(LouisianaLrecLiveCapture.AccountNumber).OfType<long>().ToList();
            if (numbers.Count == 0) throw new InvalidDataException("Louisiana searches found no account numbers to scan.");
            var ranges = Clusters(numbers, settings.ClusterGap, settings.ClusterPad);
            await ScrapingCollectorKit.SaveJsonAsync(path, new Plan(ranges), ct);
            Report($"Louisiana account-number scan planned: {ranges.Length:N0} clusters, "
                + $"{ranges.Sum(range => range[1] - range[0] + 1):N0} numbers");
            return ranges;
        }

        public async Task NumbersAsync(long[][] ranges)
        {
            var count = ranges.Sum(range => range[1] - range[0] + 1);
            total = count;
            completed = ranges.Sum(range => CountDone(range));
            var startedAt = DateTime.UtcNow;
            var fetched = 0L;
            var startRequests = stats.LimitedRequests;
            var scanRequests = 0L;
            var heartbeat = new ProgressHeartbeat();
            // Licenses already known (e.g. from "near me") also get their profiles during the scan, one per number;
            // profiles saved before education/history were collected are completed the same way.
            var backlog = new Queue<string>(types.Keys.Where(key => !profiles.Contains(key) && !deferred.Contains(key)
                    || MissingExtras(key))
                .OrderBy(key => profiles.Contains(key) ? 0 : 1).ThenBy(key => key, StringComparer.Ordinal));
            foreach (var range in ranges)
                for (var number = range[0]; number <= range[1]; number++)
                {
                    var query = LouisianaLrecLiveCapture.NumberQuery(number);
                    if (queries.Contains(query)) continue;
                    var before = stats.LimitedRequests;
                    var found = await QueryAsync(query, $"{LouisianaLrecLiveCapture.BaseUrl}/Public/_Search/",
                        new Dictionary<string, string>
                        {
                            ["AccountTypeID"] = "20",
                            ["AccountNumber"] = number.ToString(CultureInfo.InvariantCulture)
                        }, limited: true, settings.LimitedPace);
                    // Fetch details as soon as a license is found, so records gain profiles throughout the scan.
                    foreach (var row in found)
                        if (!profiles.Contains(row.Key) && !deferred.Contains(row.Key))
                            await ProfileAsync(row.Key);
                    scanRequests += stats.LimitedRequests - before;
                    while (backlog.TryDequeue(out var pending))
                    {
                        if (!profiles.Contains(pending) && !deferred.Contains(pending)) await ProfileAsync(pending);
                        else if (MissingExtras(pending)) await ExtrasAsync(pending);
                        else continue;
                        break;
                    }
                    completed++;
                    fetched++;
                    if (heartbeat.Due())
                    {
                        var left = ScanTimeLeft(DateTime.UtcNow - startedAt, stats.LimitedRequests - startRequests,
                            scanRequests, fetched, count - completed, backlog);
                        Report($"Louisiana account-number scan: {completed:N0}/{count:N0} account numbers checked "
                            + $"(most numbers are unassigned); {types.Count:N0} licenses found; {profiles.Count:N0} profiles ({educations.Count:N0} education, "
                            + $"{histories.Count:N0} brokerage histories); {stats.Rotations:N0} IP rotations; "
                            + $"about {Hours(left)} left");
                    }
                }
            Report($"Louisiana account-number scan complete: {count:N0} account numbers checked, {types.Count:N0} licenses found");
        }

        /// <summary>
        /// Remaining time from remaining LREC requests, not numbers: a number with no license costs one search, while a
        /// license costs up to three more requests (profile, education, brokerage history).
        /// </summary>
        private TimeSpan ScanTimeLeft(TimeSpan elapsed, long requests, long scanRequests, long fetched, long numbersLeft,
            IEnumerable<string> backlog)
        {
            if (requests <= 0 || fetched <= 0) return TimeSpan.Zero;
            var pending = backlog.Sum(key => !profiles.Contains(key) && !deferred.Contains(key) ? 3L
                : MissingExtras(key) ? 2L : 0L);
            var remaining = (double)scanRequests / fetched * numbersLeft + pending;
            return elapsed / requests * remaining;
        }

        private long CountDone(long[] range)
        {
            var done = 0L;
            for (var number = range[0]; number <= range[1]; number++)
                if (queries.Contains(LouisianaLrecLiveCapture.NumberQuery(number))) done++;
            return done;
        }

        private static string Hours(TimeSpan span) =>
            span.TotalHours >= 1 ? $"{span.TotalHours:N1} h" : $"{Math.Max(1, Math.Ceiling(span.TotalMinutes)):N0} min";

        private async Task<LouisianaLrecListing[]> QueryAsync(string query, string url, Dictionary<string, string> form,
            bool limited, TimeSpan pace)
        {
            for (var attempt = 1; ; attempt++)
            {
                var html = await SendAsync(url, form, limited, pace);
                LouisianaLrecListing[] rows;
                try
                {
                    CampaignDetailGaps.RejectAccessChallenge(html);
                    rows = LouisianaLrecLiveCapture.ParseListing(html, LouisianaLrecLiveCapture.NearAccountType(query));
                }
                catch (Exception ex) when (ex is InvalidDataException or RegexMatchTimeoutException)
                {
                    if (attempt >= 3)
                        throw new InvalidDataException($"Louisiana search {query} kept returning an unexpected page: {ex.Message}");
                    Report($"Louisiana search {query} returned an unexpected page; requesting it again");
                    continue;
                }
                queryBuffer.Add(LouisianaLrecLiveCapture.QueryLine(query, html));
                queries.Add(query);
                foreach (var row in rows) Listed(row);
                await AfterRecordAsync();
                return rows;
            }
        }

        private async Task ProfileAsync(string key)
        {
            var accepted = await Gaps.TryDetailAsync(key, async () =>
            {
                Accept(key, await SendAsync(LouisianaLrecLiveCapture.ProfileUrl(key), null, limited: true,
                    settings.LimitedPace));
                return "";
            }, Report, ct, labels.GetValueOrDefault(key));
            if (accepted is null) deferred.Add(key);
            else await ExtrasAsync(key);
            await AfterRecordAsync();
        }

        private bool MissingExtras(string key) =>
            !extrasFailed.Contains(key) && extras.TryGetValue(key, out var links)
            && (links.Education && !educations.Contains(key) || links.History && !histories.Contains(key));

        /// <summary>The profile's education and supervision/brokerage history pages (both limited per IP).</summary>
        private async Task ExtrasAsync(string key)
        {
            if (!extras.TryGetValue(key, out var links)) return;
            if (links.Education && !educations.Contains(key)
                && await ExtraAsync(key, "education", LouisianaLrecLiveCapture.EducationUrl(key),
                    html => LouisianaLrecLiveCapture.ParseEducation(html), educationBuffer))
                educations.Add(key);
            if (links.History && !histories.Contains(key)
                && await ExtraAsync(key, "brokerage history", LouisianaLrecLiveCapture.HistoryUrl(key),
                    html => LouisianaLrecLiveCapture.ParseHistory(html), historyBuffer))
                histories.Add(key);
            await AfterRecordAsync();
        }

        private async Task<bool> ExtraAsync(string key, string label, string url, Action<string> validate,
            List<string> buffer)
        {
            for (var attempt = 1; ; attempt++)
            {
                var html = await SendAsync(url, null, limited: true, settings.LimitedPace);
                try
                {
                    CampaignDetailGaps.RejectAccessChallenge(html);
                    validate(html);
                    buffer.Add(LouisianaLrecLiveCapture.ProfileLine(key, html));
                    return true;
                }
                catch (Exception ex) when (ex is InvalidDataException or RegexMatchTimeoutException
                    or RejectedCampaignDetail)
                {
                    if (attempt < 3) continue;
                    extrasFailed.Add(key);
                    Report($"Louisiana {label} for {labels.GetValueOrDefault(key) ?? key} kept returning an unexpected "
                        + $"page ({ex.Message}); it is requested again on the next run");
                    return false;
                }
            }
        }

        public async Task ProfilesAsync()
        {
            var round = 0;
            while (true)
            {
                var keys = types.Keys.Order(StringComparer.Ordinal).ToList();
                var missing = keys.Count(key => !profiles.Contains(key) && !deferred.Contains(key));
                if (missing == 0) break;
                round++;
                var label = round == 1 ? "Louisiana profiles" : $"Louisiana referenced profiles (round {round})";
                var progress = ScrapingCollectorKit.TrackDetailIndex(label, round == 1 ? keys.Count : missing);
                total = types.Count;
                Report(progress.StartingMessage());
                foreach (var key in keys)
                {
                    ct.ThrowIfCancellationRequested();
                    if (profiles.Contains(key) || deferred.Contains(key))
                    {
                        if (round == 1 && progress.MarkReused()) Report(progress.Message(profiles.Count, deferred.Count));
                        continue;
                    }
                    await ProfileAsync(key);
                    progress.MarkFetched();
                    if (progress.ReportDue())
                        Report(progress.Message(profiles.Count, deferred.Count) + $"; {stats.Rotations:N0} IP rotations");
                }
                Report(progress.CompleteMessage(profiles.Count, deferred.Count));
            }

            var incomplete = profiles.Where(MissingExtras).Order(StringComparer.Ordinal).ToList();
            if (incomplete.Count > 0)
            {
                var progress = new ProgressHeartbeat();
                Report($"Louisiana education and brokerage history: {incomplete.Count:N0} profiles to complete");
                for (var index = 0; index < incomplete.Count; index++)
                {
                    await ExtrasAsync(incomplete[index]);
                    if (progress.Due())
                        Report($"Louisiana education and brokerage history: {index + 1:N0}/{incomplete.Count:N0} profiles "
                            + $"completed; {stats.Rotations:N0} IP rotations");
                }
            }

            if (deferred.Count > 0)
            {
                Report($"Louisiana end-of-run retry for {deferred.Count:N0} deferred profile(s)");
                await delay(TimeSpan.FromSeconds(30), ct);
                var retry = ScrapingCollectorKit.TrackDetailIndex("Louisiana deferred retry", deferred.Count);
                foreach (var key in deferred.Order(StringComparer.Ordinal).ToList())
                {
                    try
                    {
                        Accept(key, await SendAsync(LouisianaLrecLiveCapture.ProfileUrl(key), null, limited: true,
                            settings.LimitedPace));
                        retry.MarkFetched();
                        await ExtrasAsync(key);
                    }
                    catch (RejectedCampaignDetail error)
                    {
                        await Gaps.DeferAsync(key, error.Message, ct, labels.GetValueOrDefault(key), 4);
                        retry.MarkSkipped();
                    }
                    if (retry.ReportDue()) Report(retry.Message(profiles.Count, deferred.Count));
                }
                if (types.Keys.Any(key => !profiles.Contains(key) && !deferred.Contains(key)))
                    await ProfilesAsync();
            }
            await SaveTotalsAsync(force: true);
        }

        // Validates exactly as the importer will, then buffers the line for the next part file.
        private void Accept(string key, string html)
        {
            LouisianaLrecRecord record;
            try
            {
                CampaignDetailGaps.RejectAccessChallenge(html);
                record = LouisianaLrecLiveCapture.ParseProfile(key, html);
            }
            catch (Exception ex) when (ex is InvalidDataException or RegexMatchTimeoutException)
            {
                throw new RejectedCampaignDetail(ex.Message);
            }
            if (profiles.Contains(key)) return;
            profileBuffer.Add(LouisianaLrecLiveCapture.ProfileLine(key, html));
            Remember(record);
            extras[key] = LouisianaLrecLiveCapture.Extras(key, html);
        }

        private async Task AfterRecordAsync()
        {
            if (queryBuffer.Count + profileBuffer.Count + educationBuffer.Count + historyBuffer.Count >= PartRecords
                || DateTime.UtcNow - lastFlushUtc >= PartInterval)
                await FlushAsync();
            await SaveTotalsAsync(force: false);
        }

        public Task FlushAsync() => FlushAsync(ct);

        private async Task FlushAsync(CancellationToken token)
        {
            lastFlushUtc = DateTime.UtcNow;
            await WritePartAsync(QueriesFolder, queryBuffer, token);
            await WritePartAsync(ProfilesFolder, profileBuffer, token);
            await WritePartAsync(EducationFolder, educationBuffer, token);
            await WritePartAsync(HistoryFolder, historyBuffer, token);
        }

        private async Task WritePartAsync(string folder, List<string> buffer, CancellationToken token)
        {
            if (buffer.Count == 0) return;
            var directory = Path.Combine(session, folder);
            Directory.CreateDirectory(directory);
            var target = Path.Combine(directory, $"part-{nextPart[folder].ToString("D6", CultureInfo.InvariantCulture)}.jsonl");
            var temporary = target + ".tmp";
            await File.WriteAllTextAsync(temporary, string.Join('\n', buffer) + "\n", new UTF8Encoding(false), token);
            await ScrapingCollectorKit.ReplaceAtomicallyAsync(temporary, target, token);
            nextPart[folder]++;
            buffer.Clear();
        }

        private async Task SaveTotalsAsync(bool force)
        {
            if (!force && DateTime.UtcNow - lastTotalsUtc < TimeSpan.FromSeconds(60)) return;
            lastTotalsUtc = DateTime.UtcNow;
            await SaveStatsAsync(ct);
            var totals = InitialTypes();
            foreach (var group in types.GroupBy(pair => pair.Value, StringComparer.OrdinalIgnoreCase))
                totals[group.Key] = group.Count();
            await WriteTotalsAsync(totals, types.Where(pair => profiles.Contains(pair.Key))
                .GroupBy(pair => pair.Value, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase));
        }

        private Task SaveStatsAsync(CancellationToken token) =>
            ScrapingCollectorKit.SaveJsonAsync(Path.Combine(session, "stats.json"), stats, token);

        private static Dictionary<string, int> InitialTypes() => LouisianaLrecLiveCapture.NearTypes
            .ToDictionary(type => type.AccountType, _ => 0, StringComparer.OrdinalIgnoreCase);

        private Task ShowTypesAsync() => WriteTotalsAsync(InitialTypes(), null);

        private Task WriteTotalsAsync(Dictionary<string, int> totals, Dictionary<string, int>? collected)
        {
            if (TotalsRoot is null) return Task.CompletedTask;
            collected ??= totals.Keys.ToDictionary(type => type, _ => 0, StringComparer.OrdinalIgnoreCase);
            return ScrapingCollectorKit.SaveJsonAsync(ScrapingCollectorKit.TypeTotalsPath(TotalsRoot),
                new CollectorTypeTotals(DateTime.UtcNow, totals, collected), ct);
        }

        private async Task<string> SendAsync(string url, IReadOnlyDictionary<string, string>? form, bool limited,
            TimeSpan pace)
        {
            var recovery = new CollectionRequestRecovery(message => Report($"Louisiana: {message}"));
            while (true)
            {
                if (limited && plannedRotation && settings.RequestsPerIp is { } budget && budgetUsed >= budget
                    && !await RotateAsync($"request budget of {budget} reached"))
                    plannedRotation = false;
                var wait = lastRequestUtc + pace - DateTime.UtcNow;
                if (wait > TimeSpan.Zero) await delay(wait, ct);
                lastRequestUtc = DateTime.UtcNow;
                if (limited) budgetUsed++;
                stats = limited ? stats with { LimitedRequests = stats.LimitedRequests + 1 }
                    : stats with { FreeRequests = stats.FreeRequests + 1 };
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(120));
                    using var message = new HttpRequestMessage(form is null ? HttpMethod.Get : HttpMethod.Post, url);
                    message.Headers.Referrer = new Uri(LouisianaLrecLiveCapture.SourcePage);
                    message.Headers.UserAgent.ParseAdd("Mozilla/5.0");
                    message.Headers.Add("X-Requested-With", "XMLHttpRequest");
                    if (form is not null) message.Content = new FormUrlEncodedContent(form);
                    using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead,
                        timeout.Token);
                    if (Refused(response.StatusCode))
                    {
                        await RefusedAsync($"LREC refused the request (HTTP {(int)response.StatusCode})");
                        continue;
                    }
                    CollectionRequestRecovery.EnsureSuccess(response, "Louisiana LREC");
                    const int limit = 32 * 1024 * 1024;
                    if (response.Content.Headers.ContentLength > limit)
                        throw new InvalidDataException("Louisiana response exceeds its size limit.");
                    var bytes = await response.Content.ReadAsByteArrayAsync(timeout.Token);
                    if (bytes.Length > limit) throw new InvalidDataException("Louisiana response exceeds its size limit.");
                    consecutiveRefusals = 0;
                    return Encoding.UTF8.GetString(bytes);
                }
                catch (HttpRequestException ex) when (rotate is not null && HandshakeDropped(ex) && !ct.IsCancellationRequested)
                {
                    await RefusedAsync("LREC dropped the secure connection (address blocked)");
                }
                catch (Exception ex) when (CollectionRequestRecovery.IsRecoverable(ex, ct))
                {
                    if (!await recovery.WaitToRetryAsync(ex, ct)) throw;
                }
            }
        }

        // A heavily used address can be escalated from HTTP 400 to refusing the TLS handshake on portal.lrec.gov only.
        private static bool HandshakeDropped(HttpRequestException ex) =>
            ex.HttpRequestError == HttpRequestError.SecureConnectionError
            || ex.InnerException is System.Security.Authentication.AuthenticationException;

        // LREC answers an address that exceeded its request allowance with HTTP 400; redirects are never expected.
        private static bool Refused(HttpStatusCode status) =>
            status is HttpStatusCode.BadRequest or HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests
            || (int)status is >= 300 and < 400;

        private async Task RefusedAsync(string reason)
        {
            consecutiveRefusals++;
            stats = stats with { Refusals = stats.Refusals + 1 };
            // A fresh address that is refused too was probably used recently; after several, let LREC cool down.
            if (consecutiveRefusals % 5 != 0 && await RotateAsync(reason)) return;
            var cooling = rotate is not null && consecutiveRefusals % 5 == 0;
            if (rotate is not null && !cooling)
            {
                // The rotation itself failed (e.g. the VPN was mid-switch); try again shortly rather than waiting out the block.
                await PauseAsync(settings.RotationRetryWait, $"{reason} and the public IP rotation did not complete");
                return;
            }
            await PauseAsync(cooling ? settings.RotationBackoff : settings.BlockWait,
                cooling ? $"{reason} from {consecutiveRefusals:N0} addresses in a row"
                    : $"{reason} and IP rotation is off for this run");
            budgetUsed = 0;
        }

        private async Task<bool> RotateAsync(string reason)
        {
            if (rotate is null) return false;
            Report($"Louisiana: {reason}; rotating the public IP (rotation {stats.Rotations + 1:N0})");
            await FlushAsync();
            try
            {
                if (!await rotate($"Louisiana LREC {reason}", ct))
                {
                    Report("Louisiana: public IP rotation is unavailable; continuing until LREC refuses this address");
                    return false;
                }
            }
            catch (InvalidOperationException ex)
            {
                Report($"Louisiana: public IP rotation failed ({ex.Message})");
                return false;
            }
            stats = stats with { Rotations = stats.Rotations + 1, LastRotationUtc = DateTime.UtcNow };
            budgetUsed = 0;
            plannedRotation = true;
            await SaveStatsAsync(ct);
            return true;
        }

        private async Task PauseAsync(TimeSpan wait, string reason)
        {
            await FlushAsync();
            var resumeAt = DateTime.Now + wait;
            // Only the first notice names the cause, so the per-minute countdown is not counted as new errors.
            Report($"Louisiana: {reason}; cooling down for {Hours(wait)} (until about {resumeAt:HH:mm}). Saved progress is kept");
            for (var left = wait; left > TimeSpan.Zero; left -= TimeSpan.FromMinutes(1))
            {
                if (left != wait)
                    Report($"Louisiana: waiting for LREC to accept requests again; continues in {Hours(left)} "
                        + $"(about {resumeAt:HH:mm}). Saved progress is kept");
                await delay(left < TimeSpan.FromMinutes(1) ? left : TimeSpan.FromMinutes(1), ct);
            }
        }
    }
}

public sealed class LouisianaBulkCollectionOptions : FloridaBulkCollectionOptions;

public sealed class LouisianaBulkCollectionService(
    IServiceScopeFactory scopes, IHttpClientFactory clients, IHostApplicationLifetime lifetime,
    IWebHostEnvironment environment, IOptions<LouisianaBulkCollectionOptions> options,
    ILogger<LouisianaBulkCollectionService> logger, EgressIpRotator egressIpRotator,
    LicenseTypeSelection? typeSelection = null,
    BulkCollectionScheduleStore? schedules = null)
    : BulkCollectionService(scopes, clients, lifetime, environment, options.Value, logger,
        new LouisianaLrecBulkRosterProvider(Path.Combine(environment.ContentRootPath,
                string.IsNullOrWhiteSpace(options.Value.ArchiveDirectory)
                    ? Path.Combine("App_Data", "louisiana-lrec-bulk") : options.Value.ArchiveDirectory, "checkpoints"),
            CampaignDetailGaps.DirectoryFor(environment.ContentRootPath, "Louisiana"),
            (reason, ct) => egressIpRotator.TryRotateAsync(ct, reason, TimeSpan.Zero),
            selectedTypes: () => typeSelection?.Selected("Louisiana", LouisianaLrecBulkRosterProvider.TypeCatalog)),
        schedules)
{
    /// <summary>Starts a run limited to the ZIP directory and "near me" searches, which never rotates the public IP.</summary>
    public Task StartNearMeOnlyAsync(CancellationToken cancellationToken = default) =>
        StartStageAsync(nearMeOnly: true, cancellationToken);

    /// <summary>Starts the full run, clearing any "near me" request that did not reach the collector.</summary>
    public Task StartFullAsync(CancellationToken cancellationToken = default) =>
        StartStageAsync(nearMeOnly: false, cancellationToken);

    private async Task StartStageAsync(bool nearMeOnly, CancellationToken cancellationToken)
    {
        var provider = (LouisianaLrecBulkRosterProvider)Provider;
        provider.NearMeOnlyRequested = nearMeOnly;
        try { await StartAsync(cancellationToken); }
        catch
        {
            provider.NearMeOnlyRequested = false;
            throw;
        }
    }
}
