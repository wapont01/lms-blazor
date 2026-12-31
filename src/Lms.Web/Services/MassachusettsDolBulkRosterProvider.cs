using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Lms.Application.Services;
using Microsoft.Extensions.Options;

namespace Lms.Web.Services;

/// <summary>
/// Live eLIPSE collector. Search rows already carry every field the "View License" dialog shows
/// (discipline, restrictions, Broker of Record), so each saved row is the listing and its detail.
/// </summary>
public sealed class MassachusettsDolBulkRosterProvider(string? checkpointRoot = null)
    : IBulkRosterProvider, IBulkRosterFileDownloader, IBulkRosterCheckpointProvider
{
    private const string Host = "https://occupationallicensingandpermitting.mass.gov";
    private const string Endpoint = Host + "/madol/s/sfsites/aura?r=1&aura.ApexAction.execute=1";
    private static readonly TimeSpan Pacing = TimeSpan.FromMilliseconds(1500);
    private sealed record QueryCheckpoint(MassachusettsDolQuery Query, DateTime RetrievedAtUtc);

    public BulkRosterResumePolicy ResumePolicy => new(TimeSpan.FromHours(24), false,
        "Saved searches from the same campaign are reused for 24 hours; only unfinished searches are requested again.");
    public string State => MassachusettsDolLiveCapture.State;
    public string ArchiveFolder => "massachusetts-dol-bulk";
    public string ParserVersion => MassachusettsDolLiveCapture.ParserVersion;
    public string Layout => "Live eLIPSE public search; every real-estate license type and status, individuals and firms "
        + "with Broker of Record links; number-range partitions under the 5,000-row cap; exact short numbers swept and reported";
    public IReadOnlyList<FloridaBulkFileDefinition> Files => MassachusettsDolLiveCapture.Definitions;
    public string? RowCountUrl => null;
    public TimeSpan DownloadTimeout => TimeSpan.FromHours(6);
    public Task<long?> GetPublishedRowsAsync(IHttpClientFactory clients, CancellationToken ct) => Task.FromResult<long?>(null);

    public async Task<long> CheckFileAsync(string path, FloridaBulkFileDefinition file, CancellationToken ct,
        Action<long>? progress = null)
    {
        var archive = await MassachusettsDolLiveCapture.ValidateAsync(path, ct);
        progress?.Invoke(archive.Records.Count);
        return archive.Records.Count;
    }

    public Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateAsync(string root, CancellationToken ct,
        Action<string, long, long>? progress) => MassachusettsDolLiveCapture.ValidateBulkArchiveAsync(root, ct, progress);

    public async Task<Guid> ImportAsync(IServiceProvider services, string root, CancellationToken ct,
        Action<string, long, long>? progress, Action<long>? staged)
    {
        await MassachusettsDolLiveCapture.ValidateBulkArchiveAsync(root, ct, progress);
        return await services.GetRequiredService<MassachusettsDolLiveCapture>().ImportAsync(
            FloridaBulkImportService.ArchiveFile(root, MassachusettsDolLiveCapture.CaptureFileName), ct, staged);
    }

    public Task<BulkRosterDownloadResult> DownloadFileAsync(HttpClient client, string path,
        FloridaBulkFileDefinition file, CancellationToken ct, Action<long, long?> progress) =>
        DownloadFileAsync(client, path, file, ct, progress, (_, _, _) => { });

    public async Task<BulkRosterDownloadResult> DownloadFileAsync(HttpClient client, string path,
        FloridaBulkFileDefinition file, CancellationToken ct, Action<long, long?> progress,
        Action<string, long, long?> recordProgress)
    {
        if (file != Files[0]) throw new InvalidDataException("Unknown Massachusetts capture file.");
        if (File.Exists(path)) throw new IOException("Massachusetts capture output already exists.");
        if (client.DefaultRequestHeaders.Authorization is not null || client.DefaultRequestHeaders.Contains("Cookie"))
            throw new InvalidDataException("Massachusetts collection requires an anonymous public-lookup client.");
        FileStream? lease = null;
        string? session = null;
        if (checkpointRoot is not null)
        {
            Directory.CreateDirectory(checkpointRoot);
            lease = new FileStream(Path.Combine(checkpointRoot, "collection.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            session = Directory.EnumerateDirectories(checkpointRoot)
                .Where(folder => File.Exists(Path.Combine(folder, "session.json"))
                    && !File.Exists(Path.Combine(folder, "complete.json"))
                    && File.GetCreationTimeUtc(Path.Combine(folder, "session.json")) >= DateTime.UtcNow.AddHours(-24))
                .OrderByDescending(folder => File.GetCreationTimeUtc(Path.Combine(folder, "session.json")))
                .FirstOrDefault();
            if (session is null)
            {
                session = Path.Combine(checkpointRoot, Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(session);
                await File.WriteAllTextAsync(Path.Combine(session, "session.json"),
                    JsonSerializer.Serialize(new { parser = ParserVersion, startedAtUtc = DateTime.UtcNow }), ct);
            }
            else recordProgress("Resuming Massachusetts campaign; saved searches are reused", 0, null);
        }
        await using var checkpointLease = lease;
        var evidence = Path.Combine(Path.GetDirectoryName(path)!, "massachusetts-captures", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(evidence);
        var run = new Run(client, evidence, session, recordProgress, ct)
        {
            TotalsRoot = checkpointRoot is null ? null : Path.GetDirectoryName(Path.GetFullPath(checkpointRoot))
        };
        var archiveRoot = run.TotalsRoot;
        var gaps = new List<MassachusettsDolGap>();
        foreach (var licenseType in MassachusettsDolLiveCapture.Types.Keys)
        {
            var capped = new List<string>();
            var pending = new Stack<string>([""]);
            while (pending.TryPop(out var node))
            {
                var (query, _) = await run.QueryAsync(licenseType, node, null, null);
                if (!query.Capped) continue;
                if (node.Length > 0) capped.Add(node);
                if (node.Length >= 6) throw new InvalidDataException($"{licenseType} stays capped at six digits.");
                foreach (var child in MassachusettsDolLiveCapture.Children(node).Reverse()) pending.Push(child);
            }
            foreach (var node in capped.OrderBy(node => node.Length).ThenBy(node => node, StringComparer.Ordinal))
                gaps.Add(await SweepAsync(run, licenseType, node));
            if (archiveRoot is not null)
                await ScrapingCollectorKit.SaveTypeTotalsAsync(archiveRoot, run.Rows.Values, row => row.Type,
                    run.Rows.Values, ct);
        }

        var manifest = new MassachusettsDolManifest(DateTime.UtcNow, run.Queries.ToArray(), gaps.ToArray());
        await File.WriteAllTextAsync(Path.Combine(evidence, "manifest.json"), JsonSerializer.Serialize(manifest), ct);
        recordProgress("Packaging Massachusetts capture", run.Rows.Count, null);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var zip = ZipFile.Open(temporary, ZipArchiveMode.Create))
            {
                zip.CreateEntryFromFile(Path.Combine(evidence, "manifest.json"), "manifest.json");
                foreach (var query in run.Queries.Where(query => query.File is not null))
                {
                    ct.ThrowIfCancellationRequested();
                    zip.CreateEntryFromFile(Path.Combine(evidence, query.File!), query.File!);
                }
            }
            var archive = await MassachusettsDolLiveCapture.ValidateAsync(temporary, ct);
            if (archive.Records.Count != run.Rows.Count)
                throw new InvalidDataException("Massachusetts package count differs from collected rows.");
            File.Move(temporary, path);
            if (session is not null)
                await File.WriteAllTextAsync(Path.Combine(session, "complete.json"),
                    JsonSerializer.Serialize(new { completedAtUtc = DateTime.UtcNow }), CancellationToken.None);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
        var length = new FileInfo(path).Length;
        progress(length, length);
        return new(length, null, null);
    }

    private static async Task<MassachusettsDolGap> SweepAsync(Run run, string licenseType, string node)
    {
        var suffixes = run.Rows.Values.Where(row => row.Type == licenseType)
            .Select(row => Regex.Match(row.Number, "-RE-[A-Z]+$", RegexOptions.None, TimeSpan.FromSeconds(1)).Value)
            .Where(suffix => suffix.Length > 0).ToHashSet(StringComparer.Ordinal);
        var found = new SortedSet<string>(StringComparer.Ordinal);
        var filters = MassachusettsDolLiveCapture.SweepFilters(licenseType).ToArray();
        var queries = 0;
        foreach (var (field, value) in filters)
        {
            // Stop once every suffix this type uses has its exact short number.
            if (suffixes.Count > 0 && suffixes.All(suffix => found.Contains(node + suffix))) break;
            queries++;
            run.Report($"{licenseType}: short-number sweep {node}-RE-* ({queries}/{filters.Length}, {found.Count} found)");
            var (_, numbers) = await run.QueryAsync(licenseType, node, field, value);
            found.UnionWith(numbers);
        }
        return new(licenseType, node, found.ToArray(), queries,
            found.Count > 0 ? MassachusettsDolLiveCapture.GapFound : MassachusettsDolLiveCapture.GapUnresolved);
    }

    private sealed class Run(HttpClient client, string evidence, string? session,
        Action<string, long, long?> report, CancellationToken ct)
    {
        private readonly ProgressHeartbeat heartbeat = new();
        private JsonObject? context;
        private DateTime lastRequestUtc = DateTime.MinValue;
        private DateTime lastTotalsUtc = DateTime.MinValue;
        public string? TotalsRoot { get; init; }
        public List<MassachusettsDolQuery> Queries { get; } = [];
        public Dictionary<string, (string Type, string Number)> Rows { get; } = new(StringComparer.Ordinal);

        public void Report(string message) => report(message, Rows.Count, null);

        // Search rows already carry the full detail, so listed and collected counts are the same rows.
        private async Task SaveRunningTotalsAsync()
        {
            if (TotalsRoot is null || DateTime.UtcNow - lastTotalsUtc < TimeSpan.FromSeconds(10)) return;
            lastTotalsUtc = DateTime.UtcNow;
            await ScrapingCollectorKit.SaveTypeTotalsAsync(TotalsRoot, Rows.Values, row => row.Type, Rows.Values, ct);
        }

        public async Task<(MassachusettsDolQuery Query, string[] GapNumbers)> QueryAsync(string licenseType,
            string node, string? field, string? value)
        {
            ct.ThrowIfCancellationRequested();
            var key = MassachusettsDolLiveCapture.QueryKey(licenseType, node, field, value);
            var fileName = key.Replace('/', '_') + ".json";
            var label = $"{licenseType}: " + (node.Length == 0 ? "all numbers" : $"numbers ending {node}-RE-*")
                + (field is null ? "" : $" with {field} '{value}'");
            byte[]? bytes = null;
            MassachusettsDolQuery? query = null;
            var metadata = session is null ? null : Path.Combine(session, fileName + ".meta");
            if (metadata is not null && await ScrapingCollectorKit.LoadJsonAsync<QueryCheckpoint>(metadata, ct)
                    is { } saved && saved.Query.Key == key)
            {
                query = saved.Query;
                if (query.File is not null)
                {
                    var savedFile = Path.Combine(session!, fileName);
                    bytes = File.Exists(savedFile) ? await File.ReadAllBytesAsync(savedFile, ct) : null;
                    if (bytes is null || bytes.LongLength != query.Bytes
                        || Convert.ToHexString(SHA256.HashData(bytes)) != query.Sha256)
                        (query, bytes) = (null, null);
                }
                if (query is not null && heartbeat.Due())
                    report($"Checking saved search: {label}", Rows.Count, null);
            }
            JsonElement[] rows;
            if (query is null)
            {
                report($"Searching {label}", Rows.Count, null);
                (bytes, rows) = await FetchAsync(licenseType, node, field, value);
                var capped = rows.Length == MassachusettsDolLiveCapture.ResultCap;
                var keep = field is null ? !capped
                    : rows.Any(row => MassachusettsDolLiveCapture.IsGapNumber(Number(row), node));
                query = new(key, licenseType, node, field, value, rows.Length, capped, keep ? fileName : null,
                    keep ? bytes.LongLength : 0, keep ? Convert.ToHexString(SHA256.HashData(bytes)) : null);
                if (session is not null)
                {
                    if (keep) await File.WriteAllBytesAsync(Path.Combine(session, fileName), bytes, ct);
                    await ScrapingCollectorKit.SaveJsonAsync(metadata!, new QueryCheckpoint(query, DateTime.UtcNow), ct);
                }
            }
            else rows = bytes is null ? [] : MassachusettsDolLiveCapture.ReadResponse(bytes, licenseType, node);

            Queries.Add(query);
            if (query.File is null) return (query, []);
            await File.WriteAllBytesAsync(Path.Combine(evidence, fileName), bytes!, ct);
            var gapNumbers = new List<string>();
            foreach (var row in rows)
            {
                var number = Number(row);
                if (field is not null)
                {
                    if (!MassachusettsDolLiveCapture.IsGapNumber(number, node)) continue;
                    gapNumbers.Add(number);
                }
                Rows.TryAdd(row.GetProperty("Id").GetString()!, (licenseType, number));
            }
            await SaveRunningTotalsAsync();
            if (field is null) report($"{label}: {rows.Length:N0} rows saved", Rows.Count, null);
            return (query, gapNumbers.ToArray());
        }

        private async Task<(byte[] Bytes, JsonElement[] Rows)> FetchAsync(string licenseType, string node,
            string? field, string? value)
        {
            for (var attempt = 1; ; attempt++)
            {
                if (context is null)
                {
                    var html = await ReadAsync(Host + "/madol/s/license-search-page", null, 4 * 1024 * 1024);
                    context = Bootstrap(Encoding.UTF8.GetString(html));
                }
                var wait = lastRequestUtc + Pacing - DateTime.UtcNow;
                if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);
                lastRequestUtc = DateTime.UtcNow;
                var bytes = await ReadAsync(Endpoint, Request(context, licenseType, node, field, value), 64 * 1024 * 1024);
                try
                {
                    return (bytes, MassachusettsDolLiveCapture.ReadResponse(bytes, licenseType, node));
                }
                catch (Exception ex) when (ex is InvalidDataException or JsonException && attempt < 3)
                {
                    // A stale Aura context returns a framework error; reopen the public page once more.
                    context = null;
                    report($"Massachusetts search was refused ({ex.Message}); reopening the public search page", Rows.Count, null);
                }
            }
        }

        private async Task<byte[]> ReadAsync(string url, byte[]? form, int limit)
        {
            var recovery = new CollectionRequestRecovery(message => report($"Massachusetts: {message}", Rows.Count, null));
            while (true)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(180));
                try
                {
                    using var request = new HttpRequestMessage(form is null ? HttpMethod.Get : HttpMethod.Post, url);
                    request.Headers.Referrer = new Uri(MassachusettsDolLiveCapture.SourcePage);
                    request.Headers.UserAgent.ParseAdd("Mozilla/5.0");
                    if (form is not null)
                    {
                        request.Content = new ByteArrayContent(form);
                        request.Content.Headers.ContentType = new("application/x-www-form-urlencoded");
                    }
                    using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                    if (response.RequestMessage?.RequestUri?.AbsoluteUri != new Uri(url).AbsoluteUri)
                        throw new InvalidDataException("Massachusetts lookup redirected away from its official endpoint.");
                    CollectionRequestRecovery.EnsureSuccess(response, "Massachusetts eLIPSE");
                    if (response.Content.Headers.ContentLength > limit)
                        throw new InvalidDataException("Massachusetts response exceeds its size limit.");
                    await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
                    using var content = new MemoryStream();
                    var buffer = new byte[81920];
                    int read;
                    while ((read = await stream.ReadAsync(buffer, timeout.Token)) > 0)
                    {
                        if (content.Length + read > limit) throw new InvalidDataException("Massachusetts response exceeds its size limit.");
                        await content.WriteAsync(buffer.AsMemory(0, read), timeout.Token);
                    }
                    if (response.Content.Headers.ContentLength is { } length && content.Length != length)
                        throw new HttpRequestException("Incomplete Massachusetts response.");
                    return content.ToArray();
                }
                catch (Exception ex) when (CollectionRequestRecovery.IsRecoverable(ex, ct))
                {
                    if (!await recovery.WaitToRetryAsync(ex, ct)) throw;
                }
            }
        }

        private static string Number(JsonElement row) =>
            row.TryGetProperty("License_Number__c", out var value) ? (value.GetString() ?? "").Trim().ToUpperInvariant() : "";
    }

    internal static JsonObject Bootstrap(string html)
    {
        var match = Regex.Match(html, "<script\\b[^>]*src=\"([^\"]*/resources\\.js\\?[^\"]+)\"",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
        if (!match.Success) throw new InvalidDataException("Massachusetts public search bootstrap was not found.");
        var resource = new Uri(new Uri(MassachusettsDolLiveCapture.SourcePage), WebUtility.HtmlDecode(match.Groups[1].Value));
        const string prefix = "/madol/s/sfsites/l/";
        if (resource.Scheme != Uri.UriSchemeHttps || resource.Host != new Uri(Host).Host
            || !resource.AbsolutePath.StartsWith(prefix, StringComparison.Ordinal))
            throw new InvalidDataException("Massachusetts search bootstrap is not on the official endpoint.");
        var encoded = resource.AbsolutePath[prefix.Length..];
        var slash = encoded.LastIndexOf('/');
        if (slash < 0) throw new InvalidDataException("Massachusetts bootstrap context is missing.");
        var bootstrap = JsonNode.Parse(Uri.UnescapeDataString(encoded[..slash])) as JsonObject
            ?? throw new InvalidDataException("Massachusetts bootstrap context is invalid.");
        if (bootstrap["app"]?.GetValue<string>() != "siteforce:communityApp"
            || string.IsNullOrEmpty(bootstrap["fwuid"]?.GetValue<string>()) || bootstrap["loaded"] is null)
            throw new InvalidDataException("Massachusetts bootstrap context is incomplete.");
        return new JsonObject
        {
            ["mode"] = "PROD", ["fwuid"] = bootstrap["fwuid"]!.DeepClone(), ["app"] = bootstrap["app"]!.DeepClone(),
            ["loaded"] = bootstrap["loaded"]!.DeepClone(), ["dn"] = new JsonArray(), ["globals"] = new JsonObject(),
            ["uad"] = true
        };
    }

    internal static byte[] Request(JsonObject context, string licenseType, string node, string? field, string? value)
    {
        var message = new
        {
            actions = new[] { new
            {
                id = "1;a", descriptor = "aura://ApexActionController/ACTION$execute", callingDescriptor = "UNKNOWN",
                @params = new
                {
                    @namespace = "", classname = "LicenseSearchController", method = "getLicenseLookupData",
                    @params = new { searchFields = JsonSerializer.Serialize(
                        MassachusettsDolLiveCapture.SearchFields(licenseType, node, field, value)) },
                    cacheable = false, isContinuation = false
                }
            } }
        };
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["message"] = JsonSerializer.Serialize(message), ["aura.context"] = context.ToJsonString(),
            ["aura.pageURI"] = "/madol/s/license-search-page", ["aura.token"] = "null"
        });
        return content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
    }
}

public sealed class MassachusettsBulkCollectionOptions : FloridaBulkCollectionOptions;

public sealed class MassachusettsBulkCollectionService(
    IServiceScopeFactory scopes, IHttpClientFactory clients, IHostApplicationLifetime lifetime,
    IWebHostEnvironment environment, IOptions<MassachusettsBulkCollectionOptions> options,
    ILogger<MassachusettsBulkCollectionService> logger, BulkCollectionScheduleStore? schedules = null)
    : BulkCollectionService(scopes, clients, lifetime, environment, options.Value, logger,
        new MassachusettsDolBulkRosterProvider(Path.Combine(environment.ContentRootPath,
            string.IsNullOrWhiteSpace(options.Value.ArchiveDirectory)
                ? Path.Combine("App_Data", "massachusetts-dol-bulk") : options.Value.ArchiveDirectory, "checkpoints")),
        schedules);
