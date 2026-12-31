using System.Buffers;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Lms.Application.Services;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;

namespace Lms.Web.Services;

/// <summary>
/// The administrator's normal reCAPTCHA completion in the collector browser. Each token is spent on exactly one
/// search verification, just as pressing the site's Search button would spend it.
/// </summary>
public interface IWashingtonDolVerifier : IAsyncDisposable
{
    Task<string> TokenAsync(Action<string> report, CancellationToken ct);
    Task ResetAsync();
}

/// <summary>
/// Live Washington DOL license lookup collector: one admin-completed reCAPTCHA per license-type search, the site's own
/// 10,000-row "Next Set" paging, then every license's detail, endorsements, assumed names and associations, and the
/// detail of every branch office those associations name. Details are saved in append-only parts so a stopped
/// campaign resumes without refetching anything already verified.
/// </summary>
public sealed class WashingtonDolBulkRosterProvider(string? checkpointRoot = null, string? detailGapDirectory = null,
    Func<string, CancellationToken, Task<IWashingtonDolVerifier>>? verifiers = null)
    : IBulkRosterProvider, IBulkRosterFileDownloader, IBulkRosterCheckpointProvider
{
    public const string VerificationMessage =
        "Washington: complete the normal verification (\"I'm not a robot\") on the license lookup in the collector "
        + "browser; do not press Search. Collection resumes automatically";
    private const string Host = "https://professions.dol.wa.gov";
    private const string Controller = "apex://Polaris_LicenseLookupController/ACTION$";
    private const int LicensesPerRequest = 4;
    private const int PartRecords = 200;
    private static readonly TimeSpan Pacing = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan PartInterval = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan SessionWindow = TimeSpan.FromDays(7);

    public BulkRosterResumePolicy ResumePolicy => new(SessionWindow, true,
        "Saved result sets and verified detail parts from the same campaign are reused for 7 days; only missing details "
        + "are requested again.");
    public BulkRosterHumanVerificationPolicy HumanVerification => new(
        "Washington DOL requires its normal reCAPTCHA before each license-type search (five at the start of a campaign).",
        BulkRosterHumanVerification.StandardWaitPolicy, BulkRosterHumanVerification.StandardResumePolicy);
    public TimeSpan DownloadTimeout => Timeout.InfiniteTimeSpan;
    public string State => WashingtonDolLiveCapture.State;
    public string ArchiveFolder => "washington-dol-bulk";
    public string ParserVersion => WashingtonDolLiveCapture.ParserVersion;
    public string Layout => "Live DOL license lookup; brokers, managing brokers, instructors, firms and schools in every "
        + "status with full details and associations, plus every associated branch office";
    public IReadOnlyList<FloridaBulkFileDefinition> Files => WashingtonDolLiveCapture.Definitions;
    public string? RowCountUrl => null;
    public Task<long?> GetPublishedRowsAsync(IHttpClientFactory clients, CancellationToken ct) => Task.FromResult<long?>(null);

    public async Task<long> CheckFileAsync(string path, FloridaBulkFileDefinition file, CancellationToken ct,
        Action<long>? progress = null)
    {
        var archive = await WashingtonDolLiveCapture.ValidateAsync(path, ct);
        progress?.Invoke(archive.Records.Count);
        return archive.Records.Count;
    }

    public Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateAsync(string root, CancellationToken ct,
        Action<string, long, long>? progress) => WashingtonDolLiveCapture.ValidateBulkArchiveAsync(root, ct, progress);

    public async Task<Guid> ImportAsync(IServiceProvider services, string root, CancellationToken ct,
        Action<string, long, long>? progress, Action<long>? staged)
    {
        await WashingtonDolLiveCapture.ValidateBulkArchiveAsync(root, ct, progress);
        return await services.GetRequiredService<WashingtonDolLiveCapture>().ImportAsync(
            FloridaBulkImportService.ArchiveFile(root, WashingtonDolLiveCapture.CaptureFileName), ct, staged);
    }

    public Task<BulkRosterDownloadResult> DownloadFileAsync(HttpClient client, string path,
        FloridaBulkFileDefinition file, CancellationToken ct, Action<long, long?> progress) =>
        DownloadFileAsync(client, path, file, ct, progress, (_, _, _) => { });

    public async Task<BulkRosterDownloadResult> DownloadFileAsync(HttpClient client, string path,
        FloridaBulkFileDefinition file, CancellationToken ct, Action<long, long?> progress,
        Action<string, long, long?> recordProgress)
    {
        if (file != Files[0]) throw new InvalidDataException("Unknown Washington capture file.");
        if (File.Exists(path)) throw new IOException("Washington capture output already exists.");
        if (client.DefaultRequestHeaders.Authorization is not null || client.DefaultRequestHeaders.Contains("Cookie"))
            throw new InvalidDataException("Washington collection requires an anonymous public-lookup client.");
        var root = checkpointRoot ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, "washington-captures");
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
        else recordProgress("Resuming Washington campaign; saved result sets and details are reused", 0, null);

        var run = new Run(client, session, recordProgress, ct)
        {
            TotalsRoot = checkpointRoot is null ? null : Path.GetDirectoryName(Path.GetFullPath(checkpointRoot)),
            Gaps = new CampaignDetailGaps(detailGapDirectory ?? Path.Combine(session, "unresolved")),
            OpenVerifier = token => (verifiers ?? WashingtonDolBrowserVerifier.OpenAsync)(
                Path.Combine(root, "browser-profile"), token)
        };
        await using (run)
        {
            var sets = new List<WashingtonDolSet>();
            await run.ShowTypesAsync();
            foreach (var (licenseType, _) in WashingtonDolLiveCapture.Searches)
                sets.AddRange(await run.SearchAsync(licenseType));
            await run.CloseVerifierAsync();
            await run.CollectDetailsAsync(sets);

            var manifest = new WashingtonDolManifest(DateTime.UtcNow, sets.ToArray(), [], await run.DeferredAsync());
            run.Report("Packaging Washington capture");
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var zip = ZipFile.Open(temporary, ZipArchiveMode.Create))
                {
                    var parts = new List<WashingtonDolDetailPart>();
                    foreach (var part in run.PartFiles())
                    {
                        ct.ThrowIfCancellationRequested();
                        var bytes = await File.ReadAllBytesAsync(part, ct);
                        var records = Encoding.UTF8.GetString(bytes).Split('\n').Count(line => line.Length > 0);
                        var name = WashingtonDolLiveCapture.PartFile(parts.Count + 1);
                        parts.Add(new(name, records, bytes.LongLength, Convert.ToHexString(SHA256.HashData(bytes))));
                        await using var entry = zip.CreateEntry(name).Open();
                        await entry.WriteAsync(bytes, ct);
                    }
                    foreach (var set in sets)
                        zip.CreateEntryFromFile(Path.Combine(session, set.File), set.File);
                    manifest = manifest with { Details = parts.ToArray() };
                    await using var stream = zip.CreateEntry("manifest.json").Open();
                    await JsonSerializer.SerializeAsync(stream, manifest, cancellationToken: ct);
                }
                run.Report("Validating the packaged Washington capture");
                var archive = await WashingtonDolLiveCapture.ValidateAsync(temporary, ct);
                if (archive.Records.Count != run.ExpectedRecords)
                    throw new InvalidDataException(
                        $"Washington package holds {archive.Records.Count:N0} records; expected {run.ExpectedRecords:N0}.");
                File.Move(temporary, path);
                await File.WriteAllTextAsync(Path.Combine(session, "complete.json"),
                    JsonSerializer.Serialize(new { completedAtUtc = DateTime.UtcNow }), CancellationToken.None);
                run.Report($"Washington capture complete: {archive.Records.Count:N0} records, "
                    + $"{manifest.Deferred.Length:N0} detail(s) deferred for review");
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

    private sealed record Item(string UniqueId, string Kind, string? Listing, string Name);

    private sealed class Run(HttpClient client, string session, Action<string, long, long?> report, CancellationToken ct)
        : IAsyncDisposable
    {
        private readonly Dictionary<string, (string Type, string Hash)> listings = new(StringComparer.Ordinal);
        private readonly HashSet<string> done = new(StringComparer.Ordinal);
        private readonly Dictionary<string, WashingtonDolLink> branches = new(StringComparer.Ordinal);
        private readonly HashSet<string> deferred = new(StringComparer.Ordinal);
        private readonly List<string> buffer = [];
        private IWashingtonDolVerifier? verifier;
        private JsonObject? context;
        private DateTime lastRequestUtc = DateTime.MinValue;
        private DateTime lastFlushUtc = DateTime.UtcNow;
        private DateTime lastTotalsUtc = DateTime.MinValue;
        private int request;
        private int nextPart = 1;
        private long completed;
        private long? total;
        public string? TotalsRoot { get; init; }
        public required CampaignDetailGaps Gaps { get; init; }
        public required Func<CancellationToken, Task<IWashingtonDolVerifier>> OpenVerifier { get; init; }
        public int ExpectedRecords => listings.Count + branches.Count;
        private string Details => Path.Combine(session, "details");

        public void Report(string message) => report(message, completed, total);

        public IEnumerable<string> PartFiles() => Directory.Exists(Details)
            ? Directory.EnumerateFiles(Details, "part-*.jsonl").Order(StringComparer.Ordinal) : [];

        public async Task<WashingtonDolDeferred[]> DeferredAsync()
        {
            var reasons = (await Gaps.ReadAsync(ct))
                .GroupBy(gap => gap.License, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First().Reason, StringComparer.Ordinal);
            return deferred.Order(StringComparer.Ordinal).Select(unique => new WashingtonDolDeferred(unique,
                listings.ContainsKey(unique) ? WashingtonDolLiveCapture.LicenseLine : WashingtonDolLiveCapture.BranchLine,
                reasons.GetValueOrDefault(unique) ?? "Detail was not returned after repeated attempts.")).ToArray();
        }

        public async Task CloseVerifierAsync()
        {
            if (verifier is not null) await verifier.DisposeAsync();
            verifier = null;
        }

        public async ValueTask DisposeAsync()
        {
            try { await FlushAsync(CancellationToken.None); }
            finally { await CloseVerifierAsync(); }
        }

        public async Task<List<WashingtonDolSet>> SearchAsync(string licenseType)
        {
            var sets = new List<WashingtonDolSet>();
            while (true)
            {
                var index = sets.Count + 1;
                var file = WashingtonDolLiveCapture.SetFile(licenseType, index);
                var saved = await ScrapingCollectorKit.LoadJsonAsync<WashingtonDolSet>(
                    Path.Combine(session, file + ".meta"), ct);
                if (saved is null || !await ReusableAsync(saved, licenseType, index,
                        sets.Count == 0 ? "" : sets[^1].LastRecordId)) break;
                sets.Add(saved);
                await SaveSearchTotalsAsync(licenseType, sets);
                if (!saved.HasMore)
                {
                    Report($"{licenseType}: reusing {sets.Sum(set => set.Rows):N0} saved results in {sets.Count:N0} set(s)");
                    return sets;
                }
            }

            var verified = false;
            var refusals = 0;
            while (true)
            {
                var index = sets.Count + 1;
                var cursor = sets.Count == 0 ? "" : sets[^1].LastRecordId;
                if (!verified)
                {
                    await VerifyAsync(licenseType);
                    verified = true;
                }
                Report($"Searching {licenseType}: result set {index:N0} ({sets.Sum(set => set.Rows):N0} results saved)");
                byte[] bytes;
                (bool HasMore, string LastRecordId, JsonElement[] Rows) result;
                try
                {
                    bytes = await PostAsync([(WashingtonDolLiveCapture.SearchMethod(licenseType),
                        WashingtonDolLiveCapture.SearchParams(licenseType, cursor))]);
                    result = WashingtonDolLiveCapture.ReadSet(bytes, licenseType);
                }
                catch (Exception ex) when (ex is InvalidDataException or JsonException)
                {
                    if (++refusals > 3)
                        throw new InvalidDataException($"Washington {licenseType} result set {index} was refused: {ex.Message}");
                    // The site expects a fresh verification for a refused search; ask again rather than guessing.
                    context = null;
                    verified = false;
                    Report($"Washington {licenseType} search was refused ({ex.Message}); requesting verification again");
                    continue;
                }
                refusals = 0;
                var file = WashingtonDolLiveCapture.SetFile(licenseType, index);
                var target = Path.Combine(session, file);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                var temporary = target + ".tmp";
                await File.WriteAllBytesAsync(temporary, bytes, ct);
                await ScrapingCollectorKit.ReplaceAtomicallyAsync(temporary, target, ct);
                var set = new WashingtonDolSet(licenseType, index, cursor, result.LastRecordId, result.HasMore,
                    result.Rows.Length, file, bytes.LongLength, Convert.ToHexString(SHA256.HashData(bytes)));
                await ScrapingCollectorKit.SaveJsonAsync(target + ".meta", set, ct);
                sets.Add(set);
                await SaveSearchTotalsAsync(licenseType, sets);
                Report($"{licenseType}: result set {index:N0} saved ({result.Rows.Length:N0} results)");
                if (!set.HasMore) return sets;
            }
        }

        private async Task<bool> ReusableAsync(WashingtonDolSet set, string licenseType, int index, string cursor)
        {
            var path = Path.Combine(session, set.File);
            if (set.LicenseType != licenseType || set.Index != index || set.Cursor != cursor
                || set.File != WashingtonDolLiveCapture.SetFile(licenseType, index) || !File.Exists(path)) return false;
            var bytes = await File.ReadAllBytesAsync(path, ct);
            if (bytes.LongLength != set.Bytes || Convert.ToHexString(SHA256.HashData(bytes)) != set.Sha256) return false;
            try
            {
                var (hasMore, last, rows) = WashingtonDolLiveCapture.ReadSet(bytes, licenseType);
                return hasMore == set.HasMore && last == set.LastRecordId && rows.Length == set.Rows;
            }
            catch (Exception ex) when (ex is InvalidDataException or JsonException) { return false; }
        }

        private async Task VerifyAsync(string licenseType)
        {
            verifier ??= await OpenVerifier(ct);
            while (true)
            {
                var token = await verifier.TokenAsync(message => Report($"{licenseType} search: {message}"), ct);
                var response = await PostAsync([("getCaptchaMethod", new Dictionary<string, object>
                {
                    ["recaptchaResponse"] = token
                })]);
                // A token is single-use; clear it so the next search waits for a fresh completion.
                await verifier.ResetAsync();
                var (state, value, _) = Actions(response).Values.Single();
                if (state == "SUCCESS" && value is not null
                    && JsonSerializer.Deserialize<string>(value) is { } answer
                    && answer.Equals("Success", StringComparison.OrdinalIgnoreCase))
                {
                    Report($"{licenseType}: verification accepted");
                    return;
                }
                Report($"{licenseType}: verification was not accepted; complete the normal verification again "
                    + "in the collector browser (do not press Search)");
            }
        }

        public async Task CollectDetailsAsync(IReadOnlyList<WashingtonDolSet> sets)
        {
            foreach (var set in sets)
            {
                var bytes = await File.ReadAllBytesAsync(Path.Combine(session, set.File), ct);
                foreach (var row in WashingtonDolLiveCapture.ReadSet(bytes, set.LicenseType).Rows)
                    listings.TryAdd(WashingtonDolLiveCapture.Text(row, "License_Unique_Id__c"),
                        (set.LicenseType, WashingtonDolLiveCapture.Hash(row.GetRawText())));
            }
            total = listings.Count;
            await LoadPartsAsync();
            await SaveTotalsAsync(force: true);

            var progress = ScrapingCollectorKit.TrackDetailIndex("Washington", listings.Count);
            Report(progress.StartingMessage());
            var batch = new List<Item>(LicensesPerRequest);
            foreach (var set in sets)
            {
                var bytes = await File.ReadAllBytesAsync(Path.Combine(session, set.File), ct);
                foreach (var row in WashingtonDolLiveCapture.ReadSet(bytes, set.LicenseType).Rows)
                {
                    ct.ThrowIfCancellationRequested();
                    var unique = WashingtonDolLiveCapture.Text(row, "License_Unique_Id__c");
                    if (done.Contains(unique) || batch.Any(item => item.UniqueId == unique))
                    {
                        if (progress.MarkReused()) Report(progress.Message(done.Count, deferred.Count));
                        continue;
                    }
                    batch.Add(new(unique, WashingtonDolLiveCapture.LicenseLine, row.GetRawText(),
                        WashingtonDolLiveCapture.Text(row, "License_Printable_Name__c")));
                    if (batch.Count < LicensesPerRequest) continue;
                    await FetchBatchAsync(batch, progress);
                    batch.Clear();
                }
            }
            if (batch.Count > 0) await FetchBatchAsync(batch, progress);
            batch.Clear();
            Report(progress.CompleteMessage(done.Count, deferred.Count));

            var branchProgress = ScrapingCollectorKit.TrackDetailIndex("Washington branch offices", branches.Count);
            total = listings.Count + branches.Count;
            Report(branchProgress.StartingMessage());
            foreach (var link in branches.Values.OrderBy(link => link.UniqueId, StringComparer.Ordinal).ToList())
            {
                if (done.Contains(link.UniqueId))
                {
                    if (branchProgress.MarkReused()) Report(branchProgress.Message(done.Count, deferred.Count));
                    continue;
                }
                batch.Add(new(link.UniqueId, WashingtonDolLiveCapture.BranchLine, null, link.Name));
                if (batch.Count < LicensesPerRequest) continue;
                await FetchBatchAsync(batch, branchProgress);
                batch.Clear();
            }
            if (batch.Count > 0) await FetchBatchAsync(batch, branchProgress);
            batch.Clear();

            if (deferred.Count > 0)
            {
                Report($"Washington end-of-run retry for {deferred.Count:N0} deferred detail(s)");
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
                var retry = ScrapingCollectorKit.TrackDetailIndex("Washington deferred retry", deferred.Count);
                foreach (var unique in deferred.Order(StringComparer.Ordinal).ToList())
                {
                    var item = listings.ContainsKey(unique)
                        ? await ListingItemAsync(sets, unique)
                        : new Item(unique, WashingtonDolLiveCapture.BranchLine, null, branches[unique].Name);
                    if (item is null) continue;
                    try
                    {
                        Accept(item, (await FetchAsync([item]))[unique]);
                        deferred.Remove(unique);
                        Gaps.Resolve(unique);
                        retry.MarkFetched();
                    }
                    catch (RejectedCampaignDetail error)
                    {
                        await Gaps.DeferAsync(unique, error.Message, ct, item.Name, 4);
                        retry.MarkSkipped();
                    }
                    if (retry.ReportDue()) Report(retry.Message(done.Count, deferred.Count));
                }
            }
            await FlushAsync(ct);
            await SaveTotalsAsync(force: true);
        }

        private async Task<Item?> ListingItemAsync(IReadOnlyList<WashingtonDolSet> sets, string unique)
        {
            foreach (var set in sets.Where(set => set.LicenseType == listings[unique].Type))
            {
                var bytes = await File.ReadAllBytesAsync(Path.Combine(session, set.File), ct);
                var row = WashingtonDolLiveCapture.ReadSet(bytes, set.LicenseType).Rows
                    .FirstOrDefault(row => WashingtonDolLiveCapture.Text(row, "License_Unique_Id__c") == unique);
                if (row.ValueKind == JsonValueKind.Object)
                    return new(unique, WashingtonDolLiveCapture.LicenseLine, row.GetRawText(),
                        WashingtonDolLiveCapture.Text(row, "License_Printable_Name__c"));
            }
            return null;
        }

        private async Task LoadPartsAsync()
        {
            var files = PartFiles().ToList();
            if (files.Count == 0) return;
            var heartbeat = new ProgressHeartbeat();
            var dropped = 0;
            for (var index = 0; index < files.Count; index++)
            {
                ct.ThrowIfCancellationRequested();
                if (heartbeat.Due())
                    Report($"Washington indexing saved detail parts: {index:N0}/{files.Count:N0} parts, "
                        + $"{done.Count:N0} verified details; live lookups start after indexing");
                var number = Regex.Match(Path.GetFileName(files[index]), @"\d+", RegexOptions.None, TimeSpan.FromSeconds(1));
                if (number.Success) nextPart = Math.Max(nextPart, int.Parse(number.Value, CultureInfo.InvariantCulture) + 1);
                var records = new List<WashingtonDolRecord>();
                try
                {
                    foreach (var line in await File.ReadAllLinesAsync(files[index], ct))
                        if (line.Length > 0)
                            records.Add(WashingtonDolLiveCapture.ParseLine(line,
                                unique => listings.TryGetValue(unique, out var listing) ? listing.Hash : null));
                    if (records.Any(record => done.Contains(record.UniqueId)
                            || record.Kind != WashingtonDolLiveCapture.Branch && !listings.ContainsKey(record.UniqueId)))
                        throw new InvalidDataException("Saved detail part repeats a license or no longer matches the results.");
                }
                catch (Exception ex) when (ex is InvalidDataException or JsonException or DecoderFallbackException)
                {
                    // Only this part is discarded; its licenses are requested again.
                    File.Delete(files[index]);
                    dropped++;
                    continue;
                }
                foreach (var record in records) Remember(record);
            }
            Report($"Washington indexed {done.Count:N0} saved details"
                + (dropped > 0 ? $"; {dropped:N0} unreadable part(s) will be collected again" : ""));
        }

        private void Remember(WashingtonDolRecord record)
        {
            done.Add(record.UniqueId);
            Gaps.Resolve(record.UniqueId);
            foreach (var link in WashingtonDolLiveCapture.BranchLinks(record)) branches.TryAdd(link.UniqueId, link);
            completed = done.Count;
        }

        private async Task FetchBatchAsync(List<Item> batch, DetailIndexProgress progress)
        {
            var results = await FetchAsync(batch);
            foreach (var item in batch)
            {
                var accepted = false;
                try
                {
                    Accept(item, results[item.UniqueId]);
                    accepted = true;
                }
                catch (RejectedCampaignDetail)
                {
                    var payload = await Gaps.TryDetailAsync(item.UniqueId, async () =>
                    {
                        var single = await FetchAsync([item]);
                        Accept(item, single[item.UniqueId]);
                        return "";
                    }, Report, ct, item.Name);
                    accepted = payload is not null;
                }
                if (accepted)
                {
                    deferred.Remove(item.UniqueId);
                    Gaps.Resolve(item.UniqueId);
                }
                else deferred.Add(item.UniqueId);
                progress.MarkFetched();
            }
            if (buffer.Count >= PartRecords || DateTime.UtcNow - lastFlushUtc >= PartInterval) await FlushAsync(ct);
            await SaveTotalsAsync(force: false);
            Report(progress.Message(done.Count, deferred.Count));
        }

        // Validates exactly as the importer will, then buffers the line for the next part file.
        private void Accept(Item item, Result result)
        {
            if (result.Error is not null) throw new RejectedCampaignDetail(result.Error);
            var line = WashingtonDolLiveCapture.DetailLine(item.UniqueId, item.Kind, item.Listing, result.Payload!);
            WashingtonDolRecord record;
            try
            {
                record = WashingtonDolLiveCapture.ParseLine(line,
                    unique => listings.TryGetValue(unique, out var listing) ? listing.Hash : null);
            }
            catch (Exception ex) when (ex is InvalidDataException or JsonException)
            {
                throw new RejectedCampaignDetail(ex.Message);
            }
            if (done.Contains(record.UniqueId)) return;
            buffer.Add(line);
            Remember(record);
        }

        private async Task FlushAsync(CancellationToken token)
        {
            lastFlushUtc = DateTime.UtcNow;
            if (buffer.Count == 0) return;
            Directory.CreateDirectory(Details);
            var target = Path.Combine(Details, $"part-{nextPart.ToString("D6", CultureInfo.InvariantCulture)}.jsonl");
            var temporary = target + ".tmp";
            await File.WriteAllTextAsync(temporary, string.Join('\n', buffer) + "\n", new UTF8Encoding(false), token);
            await ScrapingCollectorKit.ReplaceAtomicallyAsync(temporary, target, token);
            nextPart++;
            buffer.Clear();
        }

        private async Task SaveTotalsAsync(bool force)
        {
            if (TotalsRoot is null || !force && DateTime.UtcNow - lastTotalsUtc < TimeSpan.FromSeconds(60)) return;
            lastTotalsUtc = DateTime.UtcNow;
            var rows = listings.Select(pair => (Unique: pair.Key, pair.Value.Type))
                .Concat(branches.Keys.Select(unique => (Unique: unique, Type: WashingtonDolLiveCapture.BranchType)))
                .ToList();
            var totals = new Dictionary<string, int>(searched, StringComparer.OrdinalIgnoreCase);
            foreach (var group in rows.GroupBy(row => row.Type, StringComparer.OrdinalIgnoreCase))
                totals[group.Key] = group.Count();
            await WriteTotalsAsync(totals, rows.Where(row => done.Contains(row.Unique))
                .GroupBy(row => row.Type, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase));
        }

        private readonly Dictionary<string, int> searched = WashingtonDolLiveCapture.Searches
            .ToDictionary(search => search.LicenseType, _ => 0, StringComparer.OrdinalIgnoreCase);

        /// <summary>Lists every searched type and branch offices from the start so the admin sees each search advance.</summary>
        private Task SaveSearchTotalsAsync(string licenseType, IEnumerable<WashingtonDolSet> sets)
        {
            searched[licenseType] = sets.Sum(set => set.Rows);
            return WriteTotalsAsync(new(searched, StringComparer.OrdinalIgnoreCase), null);
        }

        public Task ShowTypesAsync() => WriteTotalsAsync(new(searched, StringComparer.OrdinalIgnoreCase), null);

        private Task WriteTotalsAsync(Dictionary<string, int> totals, Dictionary<string, int>? collected)
        {
            if (TotalsRoot is null) return Task.CompletedTask;
            totals.TryAdd(WashingtonDolLiveCapture.BranchType, 0);
            collected ??= totals.Keys.ToDictionary(type => type, _ => 0, StringComparer.OrdinalIgnoreCase);
            return ScrapingCollectorKit.SaveJsonAsync(ScrapingCollectorKit.TypeTotalsPath(TotalsRoot),
                new CollectorTypeTotals(DateTime.UtcNow, totals, collected), ct);
        }

        private sealed record Result(string? Payload, string? Error);

        private async Task<Dictionary<string, Result>> FetchAsync(IReadOnlyList<Item> items)
        {
            var calls = new List<(string Method, Dictionary<string, object> Params)>();
            foreach (var item in items)
            {
                var branch = item.Kind == WashingtonDolLiveCapture.BranchLine;
                var individual = !branch
                    && WashingtonDolLiveCapture.KindOf(listings[item.UniqueId].Type) == WashingtonDolLiveCapture.Individual;
                calls.Add((individual ? "professionalDetailsShow" : "bussinessDetailsShow", new() { ["licenseNumber"] = item.UniqueId }));
                calls.Add(("fetchEndorsmentDetails", new() { ["licenseNumber"] = item.UniqueId }));
                calls.Add(("fetchAssumeDetails", new() { ["licenseNumber"] = item.UniqueId }));
                if (branch) continue;
                calls.Add(("associatedLicenses", new() { ["licenseId"] = item.UniqueId }));
                calls.Add(("getRelatedChildLicDetails", new() { ["licNumber"] = item.UniqueId }));
            }
            var answers = InOrder(Actions(await PostAsync(calls)), calls.Count);

            var results = new Dictionary<string, Result>(StringComparer.Ordinal);
            var parents = new List<(Item Item, string Related)>();
            var position = 0;
            var values = new Dictionary<string, string?[]>(StringComparer.Ordinal);
            foreach (var item in items)
            {
                var count = item.Kind == WashingtonDolLiveCapture.BranchLine ? 3 : 5;
                var slice = answers.Skip(position).Take(count).ToArray();
                position += count;
                var failed = slice.FirstOrDefault(answer => answer.State != "SUCCESS" || answer.Value is null);
                if (failed.State is not null)
                {
                    results[item.UniqueId] = new(null, $"Washington detail request failed: {Shorten(failed.Error)}");
                    continue;
                }
                values[item.UniqueId] = slice.Select(answer => answer.Value).ToArray();
                if (count == 3) continue;
                try
                {
                    using var detail = JsonDocument.Parse(slice[0].Value!);
                    var related = WashingtonDolLiveCapture.Text(
                        WashingtonDolLiveCapture.DetailObject(detail.RootElement), "Related_License_Unique_Id__c");
                    if (related.Length > 0 && related != "null-null") parents.Add((item, related));
                }
                catch (Exception ex) when (ex is InvalidDataException or JsonException)
                {
                    results[item.UniqueId] = new(null, ex.Message);
                    values.Remove(item.UniqueId);
                }
            }
            var parentValues = new Dictionary<string, string>(StringComparer.Ordinal);
            if (parents.Count > 0)
            {
                var parentAnswers = InOrder(Actions(await PostAsync(parents.Select(pair => ("getRelatedParentLicDetails",
                    new Dictionary<string, object> { ["licNumber"] = pair.Related })).ToList())), parents.Count);
                for (var index = 0; index < parents.Count; index++)
                {
                    var unique = parents[index].Item.UniqueId;
                    var answer = parentAnswers[index];
                    if (answer.State == "SUCCESS" && answer.Value is not null) parentValues[unique] = answer.Value;
                    else
                    {
                        results[unique] = new(null, $"Washington parent license request failed: {Shorten(answer.Error)}");
                        values.Remove(unique);
                    }
                }
            }
            foreach (var (unique, parts) in values)
                results[unique] = new(Payload(parts, parentValues.GetValueOrDefault(unique)), null);
            return results;
        }

        private static string Payload(string?[] parts, string? parent)
        {
            var output = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(output))
            {
                writer.WriteStartObject();
                writer.WritePropertyName("detail");
                writer.WriteRawValue(parts[0]!);
                writer.WritePropertyName("endorsements");
                writer.WriteRawValue(parts[1]!);
                writer.WritePropertyName("assumed");
                writer.WriteRawValue(parts[2]!);
                if (parts.Length == 5)
                {
                    writer.WritePropertyName("associations");
                    writer.WriteRawValue(parts[3]!);
                    writer.WritePropertyName("parents");
                    writer.WriteRawValue(parent ?? "null");
                    writer.WritePropertyName("children");
                    writer.WriteRawValue(parts[4]!);
                }
                writer.WriteEndObject();
            }
            return Encoding.UTF8.GetString(output.WrittenSpan);
        }

        private static List<(string State, string? Value, string? Error)> InOrder(
            Dictionary<string, (string State, string? Value, string? Error)> actions, int count) =>
            Enumerable.Range(1, count).Select(index => actions.TryGetValue($"{index};a", out var answer)
                ? answer : ("MISSING", (string?)null, (string?)"The lookup omitted this action.")).ToList();

        private static string Shorten(string? error) =>
            string.IsNullOrWhiteSpace(error) ? "no value returned" : error.Length <= 300 ? error : error[..300];

        private async Task<byte[]> PostAsync(IReadOnlyList<(string Method, Dictionary<string, object> Params)> calls)
        {
            for (var attempt = 1; ; attempt++)
            {
                if (context is null)
                {
                    var html = await ReadAsync(WashingtonDolLiveCapture.SourcePage, null, 4 * 1024 * 1024);
                    context = Bootstrap(Encoding.UTF8.GetString(html));
                }
                var wait = lastRequestUtc + Pacing - DateTime.UtcNow;
                if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);
                lastRequestUtc = DateTime.UtcNow;
                var url = $"{Host}/s/sfsites/aura?r={++request}&other.Polaris_LicenseLookup.{calls[0].Method}=1";
                var bytes = await ReadAsync(url, Request(context, calls), 128 * 1024 * 1024);
                try
                {
                    Actions(bytes);
                    return bytes;
                }
                catch (Exception ex) when (ex is InvalidDataException or JsonException && attempt < 3)
                {
                    // A stale Aura context returns a framework error page; reopen the public page and resend.
                    context = null;
                    Report($"Washington lookup returned a framework error ({ex.Message}); reopening the public lookup");
                }
            }
        }

        private async Task<byte[]> ReadAsync(string url, byte[]? form, int limit)
        {
            var recovery = new CollectionRequestRecovery(message => Report($"Washington: {message}"));
            while (true)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(180));
                try
                {
                    using var message = new HttpRequestMessage(form is null ? HttpMethod.Get : HttpMethod.Post, url);
                    message.Headers.Referrer = new Uri(WashingtonDolLiveCapture.SourcePage);
                    message.Headers.UserAgent.ParseAdd("Mozilla/5.0");
                    if (form is not null)
                    {
                        message.Content = new ByteArrayContent(form);
                        message.Content.Headers.ContentType = new("application/x-www-form-urlencoded");
                    }
                    using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                    if (response.RequestMessage?.RequestUri?.AbsoluteUri != new Uri(url).AbsoluteUri)
                        throw new InvalidDataException("Washington lookup redirected away from its official endpoint.");
                    CollectionRequestRecovery.EnsureSuccess(response, "Washington DOL");
                    if (response.Content.Headers.ContentLength > limit)
                        throw new InvalidDataException("Washington response exceeds its size limit.");
                    await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
                    using var content = new MemoryStream();
                    var chunk = new byte[81920];
                    int read;
                    while ((read = await stream.ReadAsync(chunk, timeout.Token)) > 0)
                    {
                        if (content.Length + read > limit) throw new InvalidDataException("Washington response exceeds its size limit.");
                        await content.WriteAsync(chunk.AsMemory(0, read), timeout.Token);
                    }
                    if (response.Content.Headers.ContentLength is { } length && content.Length != length)
                        throw new HttpRequestException("Incomplete Washington response.");
                    return content.ToArray();
                }
                catch (Exception ex) when (CollectionRequestRecovery.IsRecoverable(ex, ct))
                {
                    if (!await recovery.WaitToRetryAsync(ex, ct)) throw;
                }
            }
        }
    }

    /// <summary>Aura action results in request order: state, raw return value and error text.</summary>
    internal static Dictionary<string, (string State, string? Value, string? Error)> Actions(byte[] bytes)
    {
        using var document = JsonDocument.Parse(bytes);
        if (document.RootElement.ValueKind != JsonValueKind.Object
            || !document.RootElement.TryGetProperty("actions", out var actions) || actions.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Washington lookup response has no actions.");
        var results = new Dictionary<string, (string, string?, string?)>(StringComparer.Ordinal);
        foreach (var action in actions.EnumerateArray())
        {
            var id = WashingtonDolLiveCapture.Text(action, "id");
            var value = action.TryGetProperty("returnValue", out var returned) && returned.ValueKind != JsonValueKind.Null
                ? returned.GetRawText() : null;
            var error = action.TryGetProperty("error", out var failure) && failure.ValueKind == JsonValueKind.Array
                && failure.GetArrayLength() > 0 ? failure.GetRawText() : null;
            if (!results.TryAdd(id, (WashingtonDolLiveCapture.Text(action, "state"), value, error)))
                throw new InvalidDataException("Washington lookup response repeats an action.");
        }
        return results;
    }

    internal static JsonObject Bootstrap(string html)
    {
        var match = Regex.Match(html, "<script\\b[^>]*src=\"([^\"]*/resources\\.js\\?[^\"]+)\"",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
        if (!match.Success) throw new InvalidDataException("Washington license lookup bootstrap was not found.");
        var resource = new Uri(new Uri(WashingtonDolLiveCapture.SourcePage), WebUtility.HtmlDecode(match.Groups[1].Value));
        const string prefix = "/s/sfsites/l/";
        if (resource.Scheme != Uri.UriSchemeHttps || resource.Host != new Uri(Host).Host
            || !resource.AbsolutePath.StartsWith(prefix, StringComparison.Ordinal))
            throw new InvalidDataException("Washington lookup bootstrap is not on the official endpoint.");
        var encoded = resource.AbsolutePath[prefix.Length..];
        var slash = encoded.LastIndexOf('/');
        if (slash < 0) throw new InvalidDataException("Washington bootstrap context is missing.");
        var bootstrap = JsonNode.Parse(Uri.UnescapeDataString(encoded[..slash])) as JsonObject
            ?? throw new InvalidDataException("Washington bootstrap context is invalid.");
        if (bootstrap["app"]?.GetValue<string>() != "siteforce:communityApp"
            || string.IsNullOrEmpty(bootstrap["fwuid"]?.GetValue<string>()) || bootstrap["loaded"] is null)
            throw new InvalidDataException("Washington bootstrap context is incomplete.");
        return new JsonObject
        {
            ["mode"] = "PROD", ["fwuid"] = bootstrap["fwuid"]!.DeepClone(), ["app"] = bootstrap["app"]!.DeepClone(),
            ["loaded"] = bootstrap["loaded"]!.DeepClone(), ["dn"] = new JsonArray(), ["globals"] = new JsonObject(),
            ["uad"] = true
        };
    }

    internal static byte[] Request(JsonObject context, IReadOnlyList<(string Method, Dictionary<string, object> Params)> calls)
    {
        var message = new
        {
            actions = calls.Select((call, index) => new
            {
                id = $"{index + 1};a", descriptor = Controller + call.Method,
                callingDescriptor = "markup://c:License_Lookup", @params = call.Params
            }).ToArray()
        };
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["message"] = JsonSerializer.Serialize(message), ["aura.context"] = context.ToJsonString(),
            ["aura.pageURI"] = "/s/license-lookup", ["aura.token"] = "null"
        });
        return content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
    }
}

/// <summary>Shows the public license lookup in the collector browser and waits for the administrator's reCAPTCHA.</summary>
public sealed class WashingtonDolBrowserVerifier : IWashingtonDolVerifier
{
    // The lookup renders one reCAPTCHA widget per search tab; accept whichever one the administrator completed.
    private const string TokenScript = @"() => {
        if (!window.grecaptcha || !grecaptcha.getResponse) return '';
        for (let id = 0; id < 12; id++) { try { const value = grecaptcha.getResponse(id); if (value) return value; } catch (e) { } }
        return '';
    }";
    private const string ResetScript = @"() => {
        if (!window.grecaptcha || !grecaptcha.reset) return;
        for (let id = 0; id < 12; id++) { try { grecaptcha.reset(id); } catch (e) { } }
    }";
    private readonly IPlaywright playwright;
    private readonly CollectorBrowser browser;
    private IPage page;

    private WashingtonDolBrowserVerifier(IPlaywright playwright, CollectorBrowser browser, IPage page)
    {
        this.playwright = playwright;
        this.browser = browser;
        this.page = page;
    }

    public static async Task<IWashingtonDolVerifier> OpenAsync(string profileRoot, CancellationToken ct)
    {
        var playwright = await Playwright.CreateAsync();
        try
        {
            var browser = await CollectorBrowser.OpenAsync(playwright, profileRoot, ct);
            var page = browser.Context.Pages.FirstOrDefault(value => !value.IsClosed)
                ?? await browser.Context.NewPageAsync();
            return new WashingtonDolBrowserVerifier(playwright, browser, page);
        }
        catch
        {
            playwright.Dispose();
            throw;
        }
    }

    public async Task<string> TokenAsync(Action<string> report, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (page.IsClosed) page = await browser.Context.NewPageAsync();
            if (!page.Url.StartsWith(WashingtonDolLiveCapture.SourcePage, StringComparison.OrdinalIgnoreCase))
                await page.GotoAsync(WashingtonDolLiveCapture.SourcePage, new PageGotoOptions
                {
                    WaitUntil = WaitUntilState.DOMContentLoaded,
                    Timeout = 60_000
                });
            await page.BringToFrontAsync();
            report(WashingtonDolBulkRosterProvider.VerificationMessage);
            while (!page.IsClosed)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var token = await page.EvaluateAsync<string>(TokenScript);
                    if (!string.IsNullOrEmpty(token)) return token;
                }
                catch (PlaywrightException) { }
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
            }
        }
    }

    public async Task ResetAsync()
    {
        try
        {
            if (!page.IsClosed) await page.EvaluateAsync(ResetScript);
        }
        catch (PlaywrightException) { }
    }

    public async ValueTask DisposeAsync()
    {
        try { await browser.DisposeAsync(); }
        finally { playwright.Dispose(); }
    }
}

public sealed class WashingtonBulkCollectionOptions : FloridaBulkCollectionOptions;

public sealed class WashingtonBulkCollectionService(
    IServiceScopeFactory scopes, IHttpClientFactory clients, IHostApplicationLifetime lifetime,
    IWebHostEnvironment environment, IOptions<WashingtonBulkCollectionOptions> options,
    ILogger<WashingtonBulkCollectionService> logger, BulkCollectionScheduleStore? schedules = null,
    Func<string, CancellationToken, Task<IWashingtonDolVerifier>>? verifiers = null)
    : BulkCollectionService(scopes, clients, lifetime, environment, options.Value, logger,
        new WashingtonDolBulkRosterProvider(Path.Combine(environment.ContentRootPath,
            string.IsNullOrWhiteSpace(options.Value.ArchiveDirectory)
                ? Path.Combine("App_Data", "washington-dol-bulk") : options.Value.ArchiveDirectory, "checkpoints"),
            CampaignDetailGaps.DirectoryFor(environment.ContentRootPath, "Washington"), verifiers),
        schedules);
