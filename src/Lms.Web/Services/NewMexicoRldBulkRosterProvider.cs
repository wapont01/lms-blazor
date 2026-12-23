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

public sealed class NewMexicoRldBulkRosterProvider(string? checkpointRoot = null)
    : IBulkRosterProvider, IBulkRosterFileDownloader, IBulkRosterCheckpointProvider
{
    public BulkRosterResumePolicy ResumePolicy => new(
        TimeSpan.FromHours(24), true,
        "Saved categories are accepted for 24 hours only after live result revalidation.");
    private const string Endpoint = "https://nmrldlpi.my.site.com/bcd/s/sfsites/aura";
    private sealed record CategoryCheckpoint(string Category, long Bytes, string Sha256, DateTime RetrievedAtUtc);
    public string State => NewMexicoRldCapture.State;
    public string ArchiveFolder => "new-mexico-rld-bulk";
    public string ParserVersion => NewMexicoRldCapture.ParserVersion;
    public string Layout => "Repeated all-status public search responses; ambiguous authorizations held for review; completeness unverified";
    public IReadOnlyList<FloridaBulkFileDefinition> Files => NewMexicoRldCapture.Definitions;
    public string? RowCountUrl => null;
    public TimeSpan DownloadTimeout => TimeSpan.FromMinutes(30);
    public Task<long?> GetPublishedRowsAsync(IHttpClientFactory clients, CancellationToken ct) => Task.FromResult<long?>(null);

    public async Task<long> CheckFileAsync(string path, FloridaBulkFileDefinition file, CancellationToken ct,
        Action<long>? progress = null)
    {
        var archive = await NewMexicoRldCapture.ValidateAsync(path, ct);
        progress?.Invoke(archive.Rows.Count);
        return archive.Rows.Count;
    }

    public Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateAsync(string root, CancellationToken ct,
        Action<string, long, long>? progress) => NewMexicoRldCapture.ValidateBulkArchiveAsync(root, ct, progress);

    public async Task<Guid> ImportAsync(IServiceProvider services, string root, CancellationToken ct,
        Action<string, long, long>? progress, Action<long>? staged)
    {
        await NewMexicoRldCapture.ValidateBulkArchiveAsync(root, ct, progress);
        return await services.GetRequiredService<NewMexicoRldCapture>().ImportAsync(
            FloridaBulkImportService.ArchiveFile(root, NewMexicoRldCapture.CaptureFileName), ct, staged);
    }

    public Task<BulkRosterDownloadResult> DownloadFileAsync(HttpClient client, string path,
        FloridaBulkFileDefinition file, CancellationToken ct, Action<long, long?> progress) =>
        DownloadFileAsync(client, path, file, ct, progress, (_, _, _) => { });

    public async Task<BulkRosterDownloadResult> DownloadFileAsync(HttpClient client, string path,
        FloridaBulkFileDefinition file, CancellationToken ct, Action<long, long?> progress,
        Action<string, long, long?> recordProgress)
    {
        if (file != Files[0]) throw new InvalidDataException("Unknown New Mexico capture file.");
        if (File.Exists(path)) throw new IOException("New Mexico capture output already exists.");
        if (client.DefaultRequestHeaders.Authorization is not null || client.DefaultRequestHeaders.Contains("Cookie"))
            throw new InvalidDataException("New Mexico collection requires an anonymous public-lookup client.");
        FileStream? lease = null;
        if (checkpointRoot is not null)
        {
            Directory.CreateDirectory(checkpointRoot);
            lease = new FileStream(Path.Combine(checkpointRoot, "collection.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        await using var checkpointLease = lease;
        string? checkpointSession = null;
        if (checkpointRoot is not null)
        {
            checkpointSession = Directory.EnumerateDirectories(checkpointRoot)
                .Where(folder => File.Exists(Path.Combine(folder, "session.json"))
                    && !File.Exists(Path.Combine(folder, "complete.json"))
                    && !File.Exists(Path.Combine(folder, "drift.json"))
                    && File.GetCreationTimeUtc(Path.Combine(folder, "session.json")) >= DateTime.UtcNow.AddHours(-24))
                .OrderByDescending(folder => File.GetCreationTimeUtc(Path.Combine(folder, "session.json")))
                .FirstOrDefault();
            if (checkpointSession is null)
            {
                checkpointSession = Path.Combine(checkpointRoot, Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(checkpointSession);
                await File.WriteAllTextAsync(Path.Combine(checkpointSession, "session.json"),
                    JsonSerializer.Serialize(new { parser = ParserVersion, startedAtUtc = DateTime.UtcNow }), ct);
            }
            else recordProgress("Resuming New Mexico checkpoints; saved categories are rechecked against the source", 0, null);
        }
        var evidence = Path.Combine(Path.GetDirectoryName(path)!, "new-mexico-captures", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(evidence);
        recordProgress("Opening New Mexico public search", 0, null);
        var html = await ReadAsync(client, NewMexicoRldCapture.SourcePage, null,
            Path.Combine(evidence, "search.html"), 4 * 1024 * 1024, ct, recordProgress);
        var context = Bootstrap(Encoding.UTF8.GetString(html));
        var entries = new List<NewMexicoCaptureEntry>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        long count = 0;
        long received = 0;
        foreach (var (category, licenseType) in NewMexicoRldCapture.Categories)
        {
            byte[]? first = null;
            var checkpointFile = checkpointSession is null ? null : Path.Combine(checkpointSession, category + ".json");
            var metadataFile = checkpointFile + ".metadata";
            var resumed = checkpointFile is not null && File.Exists(metadataFile);
            if (resumed)
            {
                if (new FileInfo(metadataFile).Length is <= 0 or > 16384
                    || !File.Exists(checkpointFile) || new FileInfo(checkpointFile).Length is <= 0 or > 100 * 1024 * 1024)
                    throw new InvalidDataException("New Mexico category checkpoint is missing or oversized.");
                var checkpoint = JsonSerializer.Deserialize<CategoryCheckpoint>(await File.ReadAllBytesAsync(metadataFile, ct))
                    ?? throw new InvalidDataException("New Mexico category checkpoint metadata is empty.");
                first = await File.ReadAllBytesAsync(checkpointFile!, ct);
                if (checkpoint.Category != category || checkpoint.Bytes != first.Length
                    || checkpoint.Sha256 != Convert.ToHexString(SHA256.HashData(first))
                    || checkpoint.RetrievedAtUtc < DateTime.UtcNow.AddHours(-24)
                    || checkpoint.RetrievedAtUtc > DateTime.UtcNow.AddMinutes(5))
                    throw new InvalidDataException("New Mexico checkpoint identity, age or integrity is invalid.");
                NewMexicoRldCapture.ReadResponse(first, licenseType);
                var primaryName = $"{category}-primary.json";
                await File.WriteAllBytesAsync(Path.Combine(evidence, primaryName), first, ct);
                entries.Add(new(category, primaryName, first.Length, checkpoint.Sha256));
                received += first.Length;
                recordProgress($"{licenseType}: rechecking saved category", count, null);
            }
            foreach (var suffix in new[] { "primary", "repeat" })
            {
                if (resumed && suffix == "primary") continue;
                ct.ThrowIfCancellationRequested();
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
                var name = $"{category}-{suffix}.json";
                recordProgress($"{licenseType}: {suffix} search", count, null);
                var bytes = await ReadAsync(client, Endpoint, Request(context, licenseType),
                    Path.Combine(evidence, name), 100 * 1024 * 1024, ct, recordProgress);
                received += bytes.Length;
                if (received > 512L * 1024 * 1024)
                    throw new InvalidDataException("New Mexico collected evidence exceeds its size limit.");
                entries.Add(new(category, name, bytes.Length, Convert.ToHexString(SHA256.HashData(bytes))));
                if (first is null) first = bytes;
                else
                {
                    JsonElement[] verified;
                    if (resumed) NewMexicoRldCapture.ReadResponse(bytes, licenseType);
                    try { verified = NewMexicoRldCapture.VerifyRepeat(first, bytes, licenseType); }
                    catch (InvalidDataException) when (resumed)
                    {
                        await File.WriteAllTextAsync(Path.Combine(checkpointSession!, "drift.json"),
                            JsonSerializer.Serialize(new { category, observedAtUtc = DateTime.UtcNow }), ct);
                        throw new InvalidDataException("New Mexico category changed during checkpoint revalidation; saved evidence retained and the next run will start a new capture.");
                    }
                    foreach (var row in verified)
                    {
                        var id = row.GetProperty("Id").GetString()!;
                        if (!ids.Add(id)) throw new InvalidDataException("New Mexico authorization appears in multiple categories.");
                    }
                    count += verified.Length;
                    if (checkpointFile is not null && !resumed)
                    {
                        var checkpoint = new CategoryCheckpoint(category, first.Length,
                            Convert.ToHexString(SHA256.HashData(first)), DateTime.UtcNow);
                        await File.WriteAllBytesAsync(checkpointFile + ".tmp", first, ct);
                        await ScrapingCollectorKit.ReplaceAtomicallyAsync(checkpointFile + ".tmp", checkpointFile, ct);
                        await ScrapingCollectorKit.SaveJsonAsync(metadataFile, checkpoint, ct);
                    }
                    recordProgress($"{licenseType}: repeated query verified", count, null);
                }
            }
        }
        var manifest = new NewMexicoCaptureManifest(DateTime.UtcNow, entries.ToArray());
        await File.WriteAllTextAsync(Path.Combine(evidence, "manifest.json"), JsonSerializer.Serialize(manifest), ct);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var zip = ZipFile.Open(temporary, ZipArchiveMode.Create))
            {
                zip.CreateEntryFromFile(Path.Combine(evidence, "manifest.json"), "manifest.json");
                foreach (var entry in entries)
                {
                    ct.ThrowIfCancellationRequested();
                    zip.CreateEntryFromFile(Path.Combine(evidence, entry.File), entry.File);
                }
            }
            var archive = await NewMexicoRldCapture.ValidateAsync(temporary, ct);
            if (archive.Rows.Count != count) throw new InvalidDataException("New Mexico package count changed.");
            File.Move(temporary, path);
            if (checkpointSession is not null)
                await File.WriteAllTextAsync(Path.Combine(checkpointSession, "complete.json"),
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

    internal static JsonObject Bootstrap(string html)
    {
        var match = Regex.Match(html, "<script\\b[^>]*src=\"([^\"]*/resources\\.js\\?[^\"]+)\"",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
        if (!match.Success) throw new InvalidDataException("New Mexico public search bootstrap was not found.");
        var resource = new Uri(new Uri(NewMexicoRldCapture.SourcePage), WebUtility.HtmlDecode(match.Groups[1].Value));
        const string prefix = "/bcd/s/sfsites/l/";
        if (resource.Scheme != Uri.UriSchemeHttps || resource.Host != "nmrldlpi.my.site.com"
            || !resource.AbsolutePath.StartsWith(prefix, StringComparison.Ordinal))
            throw new InvalidDataException("New Mexico search bootstrap is not on the official endpoint.");
        var encoded = resource.AbsolutePath[prefix.Length..];
        var slash = encoded.LastIndexOf('/');
        if (slash < 0) throw new InvalidDataException("New Mexico bootstrap context is missing.");
        var bootstrap = JsonNode.Parse(Uri.UnescapeDataString(encoded[..slash])) as JsonObject
            ?? throw new InvalidDataException("New Mexico bootstrap context is invalid.");
        if (bootstrap["app"]?.GetValue<string>() != "siteforce:communityApp"
            || string.IsNullOrEmpty(bootstrap["fwuid"]?.GetValue<string>()) || bootstrap["loaded"] is null)
            throw new InvalidDataException("New Mexico bootstrap context is incomplete.");
        return new JsonObject
        {
            ["mode"] = "PROD", ["fwuid"] = bootstrap["fwuid"]!.DeepClone(), ["app"] = bootstrap["app"]!.DeepClone(),
            ["loaded"] = bootstrap["loaded"]!.DeepClone(), ["dn"] = new JsonArray(), ["globals"] = new JsonObject(),
            ["uad"] = true
        };
    }

    private static FormUrlEncodedContent Request(JsonObject context, string licenseType)
    {
        var parameters = new Dictionary<string, string>
        {
            ["professionValue"] = "New Mexico Real Estate Commission", ["licenseTypeValue"] = licenseType,
            ["licenseHolderNameValue"] = "", ["licenseNumberValue"] = "", ["licenseStatusValue"] = "",
            ["cityValue"] = "", ["countyValue"] = "", ["stateValue"] = "", ["zipCodeValue"] = ""
        };
        var message = new
        {
            actions = new[] { new
            {
                id = "1;a", descriptor = "aura://ApexActionController/ACTION$execute", callingDescriptor = "UNKNOWN",
                @params = new { @namespace = "", classname = "RLDLicenseSearchController", method = "onSearch",
                    @params = parameters, cacheable = false, isContinuation = false }
            } }
        };
        return new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["message"] = JsonSerializer.Serialize(message), ["aura.context"] = context.ToJsonString(),
            ["aura.pageURI"] = "/bcd/s/rld-public-search", ["aura.token"] = "null"
        });
    }

    private static async Task<byte[]> ReadAsync(HttpClient client, string url, FormUrlEncodedContent? body,
        string path, int limit, CancellationToken ct, Action<string, long, long?> report)
    {
        var form = body is null ? null : await body.ReadAsByteArrayAsync(ct);
        body?.Dispose();
        var recovery = new CollectionRequestRecovery(message => report($"New Mexico: {message}", 0, null));
        for (var attempt = 1; ; attempt++)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(90));
            TimeSpan? retryAfter = null;
            try
            {
                using var request = new HttpRequestMessage(form is null ? HttpMethod.Get : HttpMethod.Post, url);
                request.Headers.Referrer = new Uri(NewMexicoRldCapture.SourcePage);
                request.Headers.UserAgent.ParseAdd("Mozilla/5.0");
                if (form is not null)
                {
                    request.Content = new ByteArrayContent(form);
                    request.Content.Headers.ContentType = new("application/x-www-form-urlencoded");
                }
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if (response.RequestMessage?.RequestUri?.AbsoluteUri != url)
                    throw new InvalidDataException("New Mexico lookup redirected away from its official endpoint.");
                if (response.Content.Headers.ContentLength > limit)
                    throw new InvalidDataException("New Mexico response exceeds its size limit.");
                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
                using var content = new MemoryStream();
                var buffer = new byte[81920];
                int read;
                while ((read = await stream.ReadAsync(buffer, timeout.Token)) > 0)
                {
                    if (content.Length + read > limit) throw new InvalidDataException("New Mexico response exceeds its size limit.");
                    await content.WriteAsync(buffer.AsMemory(0, read), timeout.Token);
                }
                var bytes = content.ToArray();
                var savedPath = attempt == 1 && response.IsSuccessStatusCode ? path : path + $".attempt-{attempt}";
                await File.WriteAllBytesAsync(savedPath, bytes, ct);
                if (!response.IsSuccessStatusCode && response.Headers.RetryAfter is { } retry)
                {
                    retryAfter = retry.Delta ?? retry.Date - DateTimeOffset.UtcNow;
                    if (retryAfter > TimeSpan.FromHours(1))
                        throw new BulkRosterSourceException("New Mexico requests a longer wait; collection stopped.",
                            response.StatusCode, DateTimeOffset.UtcNow.Add(retryAfter.Value));
                }
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength is { } length && bytes.Length != length)
                    throw new HttpRequestException("Incomplete New Mexico response.");
                if (savedPath != path) await File.WriteAllBytesAsync(path, bytes, ct);
                return bytes;
            }
            catch (Exception ex) when (CollectionRequestRecovery.IsRecoverable(ex, ct))
            {
                if (!await recovery.WaitToRetryAsync(ex, ct, retryAfter)) throw;
            }
        }
    }
}

public sealed class NewMexicoBulkCollectionOptions : FloridaBulkCollectionOptions;

public sealed class NewMexicoBulkCollectionService(IServiceScopeFactory scopes, IHttpClientFactory clients,
    IHostApplicationLifetime lifetime, IWebHostEnvironment environment, IOptions<NewMexicoBulkCollectionOptions> options,
    ILogger<NewMexicoBulkCollectionService> logger, BulkCollectionScheduleStore? schedules = null)
    : BulkCollectionService(scopes, clients, lifetime, environment, options.Value, logger,
        new NewMexicoRldBulkRosterProvider(Path.Combine(environment.ContentRootPath,
            string.IsNullOrWhiteSpace(options.Value.ArchiveDirectory)
                ? Path.Combine("App_Data", "new-mexico-rld-bulk") : options.Value.ArchiveDirectory, "checkpoints")), schedules);
