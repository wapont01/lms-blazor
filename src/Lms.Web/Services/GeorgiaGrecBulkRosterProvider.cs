using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lms.Application.Services;
using Microsoft.Extensions.Options;

namespace Lms.Web.Services;

public sealed class GeorgiaGrecBulkRosterProvider(string checkpointRoot,
    Func<IReadOnlySet<string>?>? selectedTypes = null)
    : IBulkRosterProvider, IBulkRosterFileDownloader, IBulkRosterCheckpointProvider
{
    public static IReadOnlyList<LicenseTypeDefinition> TypeCatalog { get; } =
    [
        new("SLSP", LicenseTypeDefinition.RealEstate, false, "Salesperson (SLSP)"),
        new("BRKR", LicenseTypeDefinition.RealEstate, false, "Broker (BRKR)"),
        new("CAM", LicenseTypeDefinition.RealEstate, false, "Community Association Manager (CAM)"),
        new("BKFM", LicenseTypeDefinition.RealEstate, true, "Brokerage firm (BKFM)"),
    ];
    public IReadOnlyList<LicenseTypeDefinition> Types => TypeCatalog;
    public string? TypeNote => "GREC is searched by license-number prefix for individuals and firms together, so every type is "
        + "collected and unselected types are left out when the roster is built (held for review).";
    public BulkRosterResumePolicy ResumePolicy => new(
        TimeSpan.FromHours(72), true,
        "Recent completed queries are reused only after their scopes are rechecked and capped partitions remain explicit gaps.");
    public bool SupportsDownload => true;
    public TimeSpan DownloadTimeout => TimeSpan.FromHours(24);
    public string State => GeorgiaGrecRosterImportService.State;
    public string ArchiveFolder => "georgia-grec-bulk";
    public string ParserVersion => GeorgiaGrecRosterImportService.ParserVersion;
    public string Layout => "GREC public numeric-prefix traversal; individuals then firms; all returned statuses; 50-result cap and short-number coverage limitation";
    public IReadOnlyList<FloridaBulkFileDefinition> Files => GeorgiaGrecRosterImportService.Definitions;
    public string? RowCountUrl => null;
    public Task<long?> GetPublishedRowsAsync(IHttpClientFactory clients, CancellationToken ct) => Task.FromResult<long?>(null);
    public async Task<long> CheckFileAsync(string path, FloridaBulkFileDefinition file, CancellationToken ct,
        Action<long>? progress = null)
    {
        var archive = await GeorgiaGrecRosterImportService.ValidateAsync(path, ct);
        progress?.Invoke(archive.Rows.Count);
        return archive.Rows.Count;
    }
    public Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateAsync(string root, CancellationToken ct,
        Action<string, long, long>? progress) => GeorgiaGrecRosterImportService.ValidateBulkArchiveAsync(root, ct, progress);
    public Task<Guid> ImportAsync(IServiceProvider services, string root, CancellationToken ct,
        Action<string, long, long>? progress, Action<long>? staged) =>
        services.GetRequiredService<GeorgiaGrecRosterImportService>().ImportBulkArchiveAsync(
            root, ct, progress, staged, selectedTypes?.Invoke());
    public Task<BulkRosterDownloadResult> DownloadFileAsync(HttpClient client, string path,
        FloridaBulkFileDefinition file, CancellationToken ct, Action<long, long?> progress) =>
        DownloadFileAsync(client, path, file, ct, progress, (_, _, _) => { });

    public async Task<BulkRosterDownloadResult> DownloadFileAsync(HttpClient client, string path,
        FloridaBulkFileDefinition file, CancellationToken ct, Action<long, long?> progress,
        Action<string, long, long?> recordProgress)
    {
        if (file != Files[0] || File.Exists(path))
            throw new InvalidDataException("Unknown or existing Georgia collection output.");
        if (client.DefaultRequestHeaders.Authorization is not null || client.DefaultRequestHeaders.Contains("Cookie"))
            throw new InvalidDataException("Georgia collection requires an anonymous public session.");
        Directory.CreateDirectory(checkpointRoot);
        await using var lease = new FileStream(Path.Combine(checkpointRoot, "collection.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var session = Directory.EnumerateDirectories(checkpointRoot)
            .Where(directory => Directory.GetCreationTimeUtc(directory) >= DateTime.UtcNow.AddHours(-72)
                && !File.Exists(Path.Combine(directory, "complete.json")))
            .OrderByDescending(Directory.GetCreationTimeUtc).FirstOrDefault()
            ?? Path.Combine(checkpointRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(session);
        var evidence = new List<GeorgiaRosterEvidence>();
        var identities = new HashSet<string>(StringComparer.Ordinal);
        var currentIndex = new Dictionary<string, string>(StringComparer.Ordinal);
        var previousIndex = await ScrapingCollectorKit.LoadListingIndexAsync(
            checkpointRoot, "georgia-roster", ct);
        var timer = Stopwatch.StartNew();
        long received = 0;
        long retained = 0;
        var freshRequests = 0;
        using var checkpointIndex = new CollectorCheckpointIndex(checkpointRoot,
            message => recordProgress($"Georgia: {message}", identities.Count, null));
        var initial = await RequestAsync(client, null, ct, recordProgress);
        var token = Token(initial);
        foreach (var kind in new[] { "RE-PR", "Company" })
        {
            var pending = new Stack<string>();
            var scopeQueryCount = 0;
            var reused = 0;
            var heartbeat = new ProgressHeartbeat();
            var scopeName = kind == "RE-PR" ? "Individuals" : "Firms";
            recordProgress($"Georgia {scopeName}: starting listing checkpoint walk", identities.Count, null);
            for (var root = 99; root >= 10; root--)
                pending.Push(root.ToString(System.Globalization.CultureInfo.InvariantCulture));
            while (pending.TryPop(out var prefix))
            {
                ct.ThrowIfCancellationRequested();
                if (evidence.Count >= 99999)
                    throw new InvalidDataException("Georgia exceeded 99,999 prefix queries; checkpoints retained.");
                var name = kind + "-" + prefix + ".json";
                var checkpoint = Path.Combine(session, name);
                GeorgiaRosterQuery query;
                var cached = false;
                if (File.Exists(checkpoint))
                {
                    if (new FileInfo(checkpoint).Length > 8 * 1024 * 1024)
                        throw new InvalidDataException("Georgia checkpoint exceeds its size limit.");
                    query = JsonSerializer.Deserialize<GeorgiaRosterQuery>(
                        await checkpointIndex.ReadAsync(checkpoint, ct), GeorgiaGrecRosterImportService.JsonOptions)
                        ?? throw new InvalidDataException("Missing Georgia checkpoint.");
                    if (query.Kind != kind || query.Prefix != prefix)
                        throw new InvalidDataException("Georgia checkpoint query identity differs.");
                    ValidateQuery(query);
                    cached = query.RetrievedAtUtc >= DateTime.UtcNow.AddHours(-72);
                }
                else query = null!;
                if (!cached)
                {
                    var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(checkpointRoot))!);
                    if (drive.AvailableFreeSpace < 5L * 1024 * 1024 * 1024)
                        throw new IOException("Less than 5 GiB free; Georgia collection stopped with checkpoints retained.");
                    var form = new Dictionary<string, string>
                    {
                        ["__RequestVerificationToken"] = token, ["EntityType"] = kind,
                        ["FirmType"] = kind == "Company" ? "RE-FM" : "", ["SchoolType"] = "",
                        ["InstructorType"] = "", ["Name"] = "", ["LastName"] = "", ["City"] = "",
                        ["AuthorizationNumber"] = prefix, ["submit"] = "Search"
                    };
                    var html = await RequestAsync(client, form, ct, recordProgress);
                    token = Token(html);
                    var bytes = Encoding.UTF8.GetBytes(html);
                    query = new(kind, prefix, DateTime.UtcNow, html, Convert.ToHexString(SHA256.HashData(bytes)), bytes.Length);
                    ValidateQuery(query);
                    await ScrapingCollectorKit.SaveJsonAsync(checkpoint, query, ct,
                        GeorgiaGrecRosterImportService.JsonOptions);
                    received += bytes.Length;
                    freshRequests++;
                    await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
                }
                var rows = GeorgiaGrecRosterImportService.Parse(kind, prefix, query.Html);
                foreach (var row in rows)
                {
                    var identity = kind + ":" + row.Fields[kind == "RE-PR" ? 1 : 2];
                    identities.Add(identity);
                    currentIndex[identity] = ScrapingCollectorKit.ListingFingerprint(
                        row, GeorgiaGrecRosterImportService.JsonOptions);
                }
                retained += query.Bytes;
                if (retained > 8L * 1024 * 1024 * 1024)
                    throw new InvalidDataException("Georgia expanded response evidence exceeds 8 GiB; checkpoints retained.");
                evidence.Add(new(kind, prefix, query.RetrievedAtUtc, $"queries/{kind}-{prefix}.html",
                    query.Sha256, query.Bytes));
                scopeQueryCount++;
                if (cached) reused++;
                if (rows.Length == 50)
                {
                    if (prefix.Length >= 8)
                        throw new InvalidDataException("Georgia terminal prefix remains truncated; capture cannot publish.");
                    foreach (var digit in "9876543210") pending.Push(prefix + digit);
                }
                if (heartbeat.Due() || pending.Count == 0)
                {
                    if (received > 0) progress(received, null);
                    var rate = freshRequests == 0 ? "" : $"; {timer.Elapsed.TotalSeconds / freshRequests:F2}s/new query";
                    recordProgress($"{scopeName}: lookup page {scopeQueryCount:N0} complete (prefix {prefix}); "
                        + $"{pending.Count:N0} prefixes queued; total pages unknown until traversal completes. "
                        + $"{reused:N0} checkpoints reused; "
                        + $"{identities.Count:N0} unique credentials observed{rate}.", identities.Count, null);
                }
            }
        }
        var delta = ScrapingCollectorKit.CompareListingIndexes(previousIndex, currentIndex);
        recordProgress($"Georgia update complete; {delta.Added:N0} new, {delta.Changed:N0} changed, "
            + $"{delta.Unchanged:N0} unchanged, {delta.Removed:N0} removed", identities.Count, identities.Count);
        var temporaryPath = path + ".tmp";
        recordProgress($"All {evidence.Count:N0} lookup pages captured; compressing verified response evidence.",
            identities.Count, null);
        try
        {
            await using (var output = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
                {
                    var manifestEntry = archive.CreateEntry(GeorgiaGrecRosterImportService.FileName, CompressionLevel.Optimal);
                    await using (var manifestStream = manifestEntry.Open())
                        await JsonSerializer.SerializeAsync(manifestStream,
                            new GeorgiaRosterZipCapture(GeorgiaGrecRosterImportService.SourcePage, true, evidence.ToArray()),
                            GeorgiaGrecRosterImportService.JsonOptions, ct);
                    foreach (var item in evidence)
                    {
                        ct.ThrowIfCancellationRequested();
                        var checkpoint = Path.Combine(session, item.Kind + "-" + item.Prefix + ".json");
                        await using var checkpointStream = File.OpenRead(checkpoint);
                        var query = await JsonSerializer.DeserializeAsync<GeorgiaRosterQuery>(checkpointStream,
                            GeorgiaGrecRosterImportService.JsonOptions, ct)
                            ?? throw new InvalidDataException("Georgia checkpoint is missing while writing the archive.");
                        ValidateQuery(query);
                        if (query.Sha256 != item.Sha256 || query.Bytes != item.Bytes || query.RetrievedAtUtc != item.RetrievedAtUtc)
                            throw new InvalidDataException("Georgia checkpoint changed while writing the archive.");
                        var entry = archive.CreateEntry(item.File, CompressionLevel.Optimal);
                        await using var entryStream = entry.Open();
                        var html = Encoding.UTF8.GetBytes(query.Html);
                        await entryStream.WriteAsync(html, ct);
                    }
                }
            }
            if (new FileInfo(temporaryPath).Length > 512L * 1024 * 1024)
                throw new InvalidDataException("Georgia compressed capture exceeds 512 MiB.");
            File.Move(temporaryPath, path);
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
        await File.WriteAllTextAsync(Path.Combine(session, "complete.json"),
            JsonSerializer.Serialize(new { completedAtUtc = DateTime.UtcNow }), ct);
        await ScrapingCollectorKit.SaveListingIndexAsync(
            checkpointRoot, "georgia-roster", currentIndex, ct);
        return new(new FileInfo(path).Length, null, null);
    }

    private static void ValidateQuery(GeorgiaRosterQuery query)
    {
        if (query.Html is null || query.Sha256 is null || query.Prefix is null
            || query.Kind is not ("RE-PR" or "Company") || query.Prefix.Length is < 2 or > 8
            || query.Prefix[0] == '0'
            || !query.Prefix.All(char.IsAsciiDigit))
            throw new InvalidDataException("Georgia checkpoint query is invalid.");
        var bytes = Encoding.UTF8.GetBytes(query.Html);
        if (query.RetrievedAtUtc == default || query.RetrievedAtUtc > DateTime.UtcNow.AddMinutes(5)
            || bytes.Length != query.Bytes || bytes.Length > 4 * 1024 * 1024
            || !Convert.ToHexString(SHA256.HashData(bytes)).Equals(query.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Georgia checkpoint integrity differs.");
        GeorgiaGrecRosterImportService.Parse(query.Kind, query.Prefix, query.Html);
    }

    private static string Token(string html)
    {
        var match = Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"",
            RegexOptions.None, TimeSpan.FromSeconds(3));
        if (!match.Success) throw new InvalidDataException("Georgia form token missing or human verification required. Collection stopped.");
        return WebUtility.HtmlDecode(match.Groups[1].Value);
    }

    private static async Task<string> RequestAsync(HttpClient client, Dictionary<string, string>? form,
        CancellationToken ct, Action<string, long, long?> recordProgress)
    {
        var recovery = new CollectionRequestRecovery(message => recordProgress($"Georgia: {message}", 0, null));
        while (true)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            try
            {
                using var request = new HttpRequestMessage(form is null ? HttpMethod.Get : HttpMethod.Post,
                    GeorgiaGrecRosterImportService.SourcePage);
                if (form is not null) request.Content = new FormUrlEncodedContent(form);
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if (response.RequestMessage?.RequestUri?.AbsoluteUri != GeorgiaGrecRosterImportService.SourcePage
                    || (int)response.StatusCode is >= 300 and < 400)
                    throw new InvalidDataException("Georgia redirected or requires human intervention. No challenge bypass.");
                CollectionRequestRecovery.EnsureSuccess(response, "Georgia");
                if (response.Content.Headers.ContentType?.MediaType != "text/html")
                    throw new InvalidDataException("Georgia response is not public HTML.");
                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
                using var buffer = new MemoryStream();
                var block = new byte[81920];
                int count;
                while ((count = await stream.ReadAsync(block, timeout.Token)) > 0)
                {
                    if (buffer.Length + count > 4 * 1024 * 1024)
                        throw new InvalidDataException("Georgia response exceeds 4 MiB.");
                    await buffer.WriteAsync(block.AsMemory(0, count), timeout.Token);
                }
                return new UTF8Encoding(false, true).GetString(buffer.ToArray());
            }
            catch (Exception error) when (CollectionRequestRecovery.IsRecoverable(error, ct))
            {
                if (!await recovery.WaitToRetryAsync(error, ct)) throw;
            }
        }
    }
}

public sealed class GeorgiaBulkCollectionOptions : FloridaBulkCollectionOptions
{
    public GeorgiaBulkCollectionOptions() => WeeklyEnabled = false;
}

public sealed class GeorgiaBulkCollectionService(IServiceScopeFactory scopes, IHttpClientFactory clients,
    IHostApplicationLifetime lifetime, IWebHostEnvironment environment, IOptions<GeorgiaBulkCollectionOptions> options,
    ILogger<GeorgiaBulkCollectionService> logger, BulkCollectionScheduleStore? schedules = null,
    LicenseTypeSelection? typeSelection = null)
    : BulkCollectionService(scopes, clients, lifetime, environment, options.Value, logger,
        new GeorgiaGrecBulkRosterProvider(Path.Combine(environment.ContentRootPath,
            string.IsNullOrWhiteSpace(options.Value.ArchiveDirectory)
                ? Path.Combine("App_Data", "georgia-grec-bulk") : options.Value.ArchiveDirectory, "checkpoints"),
            () => typeSelection?.Selected("Georgia", GeorgiaGrecBulkRosterProvider.TypeCatalog)), schedules);
