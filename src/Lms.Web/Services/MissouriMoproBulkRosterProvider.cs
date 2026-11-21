using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lms.Application.Services;

namespace Lms.Web.Services;

public sealed class MissouriMoproBulkRosterProvider : IBulkRosterProvider, IBulkRosterFileDownloader
{
    public string State => MissouriMoproBulkImportService.State;
    public string ArchiveFolder => "missouri-mopro-bulk";
    public string ParserVersion => MissouriMoproBulkImportService.ParserVersion;
    public string Layout => "Twelve original MO PRO Active ZIPs; statewide individuals cross-checked against categories; firms named by exact-license published relationships; unresolved firms evidence only; no inferred affiliations";
    public IReadOnlyList<FloridaBulkFileDefinition> Files => MissouriMoproBulkImportService.Definitions;
    public string? RowCountUrl => null;
    public Task<long?> GetPublishedRowsAsync(IHttpClientFactory clients, CancellationToken ct) => Task.FromResult<long?>(null);
    public Task<long> CheckFileAsync(string path, FloridaBulkFileDefinition file, CancellationToken ct, Action<long>? progress = null) =>
        Task.FromResult((long)MissouriMoproBulkImportService.ReadRecords(path, file.Name, ct, progress).Count);
    public Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateAsync(string root, CancellationToken ct,
        Action<string, long, long>? progress) => MissouriMoproBulkImportService.ValidateArchiveAsync(root, ct, progress);
    public Task<Guid> ImportAsync(IServiceProvider services, string root, CancellationToken ct,
        Action<string, long, long>? progress, Action<long>? staged) =>
        services.GetRequiredService<MissouriMoproBulkImportService>().ImportArchiveAsync(root, ct, progress, staged);

    public async Task<BulkRosterDownloadResult> DownloadFileAsync(HttpClient client, string path,
        FloridaBulkFileDefinition file, CancellationToken ct, Action<long, long?> progress)
    {
        if (!Files.Contains(file)) throw new InvalidDataException("Unknown Missouri export.");
        var source = new Uri(MissouriMoproBulkImportService.SourcePage);
        var cookies = new CookieContainer();
        using var page = await SendAsync(source, null);
        var html = Encoding.UTF8.GetString(await ReadAsync(page, 4 * 1024 * 1024));
        var scripts = Regex.Matches(html, "<script\\b[^>]*src=\"([^\"]+)\"", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2))
            .Select(m => WebUtility.HtmlDecode(m.Groups[1].Value)).ToArray();
        var resource = scripts.SingleOrDefault(value => value.Contains("/resources.js?", StringComparison.Ordinal))
            ?? throw new InvalidDataException("Missouri public workflow bootstrap changed.");
        if (!Uri.TryCreate(source, resource, out var resourceUrl) || resourceUrl.Host != source.Host
            || resourceUrl.Scheme != "https" || !resourceUrl.AbsolutePath.StartsWith("/license/s/sfsites/l/", StringComparison.Ordinal))
            throw new InvalidDataException("Unexpected Missouri workflow bootstrap URL.");
        var encoded = resourceUrl.AbsolutePath["/license/s/sfsites/l/".Length..];
        using var bootstrap = JsonDocument.Parse(Uri.UnescapeDataString(encoded[..encoded.LastIndexOf('/')]));
        var context = new
        {
            mode = "PROD", fwuid = bootstrap.RootElement.GetProperty("fwuid").GetString(),
            app = "siteforce:communityApp", loaded = bootstrap.RootElement.GetProperty("loaded").Clone(),
            dn = Array.Empty<string>(), globals = new { }, uad = true
        };
        var message = new
        {
            actions = new[]
            {
                new
                {
                    id = "1;a", descriptor = "aura://ApexActionController/ACTION$execute", callingDescriptor = "UNKNOWN",
                    @params = new
                    {
                        @namespace = "", classname = "MODPR_LicenseSearchDownloadController",
                        method = "getFilesForSelectedBoard",
                        @params = new { jsonData = JsonSerializer.Serialize(new { selectedBoard = "Real Estate" }) },
                        cacheable = false, isContinuation = false
                    }
                }
            }
        };
        using var listingResponse = await SendAsync(new Uri(source, "/license/s/sfsites/aura"), new()
        {
            ["message"] = JsonSerializer.Serialize(message), ["aura.context"] = JsonSerializer.Serialize(context),
            ["aura.pageURI"] = "/license/s/license-downloads", ["aura.token"] = "null"
        });
        var listingBytes = await ReadAsync(listingResponse, 1024 * 1024);
        // Retain the source-issued URLs and current bootstrap for each original ZIP.
        await File.WriteAllBytesAsync(path + ".listing.json", listingBytes, ct);
        await File.WriteAllTextAsync(path + ".source.html", html, ct);
        var target = DownloadUrl(Encoding.UTF8.GetString(listingBytes), file.Name);
        using var response = await SendAsync(target, null);
        var bytes = await ReadAsync(response, MissouriMoproBulkImportService.MaxFileBytes);
        if (bytes.Length < 22 || bytes[0] != 'P' || bytes[1] != 'K')
            throw new InvalidDataException("Missouri download did not return an original ZIP.");
        await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            await output.WriteAsync(bytes, ct);
        await CheckFileAsync(path, file, ct);
        progress(bytes.Length, bytes.Length);
        return new(bytes.Length, response.Content.Headers.LastModified, response.Headers.ETag?.ToString());

        async Task<HttpResponseMessage> SendAsync(Uri uri, Dictionary<string, string>? body)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(90));
            using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, uri);
            request.Headers.ConnectionClose = true;
            var cookie = cookies.GetCookieHeader(uri);
            if (cookie.Length > 0) request.Headers.Add("Cookie", cookie);
            if (body is not null) request.Content = new FormUrlEncodedContent(body);
            var result = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            try
            {
                if (result.RequestMessage?.RequestUri != uri)
                    throw new InvalidDataException("Missouri request redirected outside its verified workflow.");
                if (result.Headers.TryGetValues("Set-Cookie", out var values))
                    foreach (var value in values) cookies.SetCookies(uri, value);
                if (!result.IsSuccessStatusCode)
                {
                    var retry = result.Headers.RetryAfter;
                    var after = retry?.Date ?? (retry?.Delta is { } delta ? DateTimeOffset.UtcNow.Add(delta) : (DateTimeOffset?)null);
                    throw new BulkRosterSourceException($"Missouri official source returned HTTP {(int)result.StatusCode}.",
                        result.StatusCode, after);
                }
                return result;
            }
            catch { result.Dispose(); throw; }
        }

        async Task<byte[]> ReadAsync(HttpResponseMessage response, int limit)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(90));
            if (response.Content.Headers.ContentLength > limit) throw new InvalidDataException("Missouri response exceeds safety limit.");
            await using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var output = new MemoryStream();
            var buffer = new byte[81920];
            int read;
            while ((read = await input.ReadAsync(buffer, timeout.Token)) > 0)
            {
                if (output.Length + read > limit) throw new InvalidDataException("Missouri response exceeds safety limit.");
                output.Write(buffer, 0, read);
            }
            if (response.Content.Headers.ContentLength is { } expected && output.Length != expected)
                throw new HttpRequestException("Missouri source transfer was truncated.");
            return output.ToArray();
        }
    }

    public static Uri DownloadUrl(string json, string file)
    {
        using var document = JsonDocument.Parse(json);
        var actions = document.RootElement.GetProperty("actions");
        if (actions.GetArrayLength() != 1 || actions[0].GetProperty("state").GetString() != "SUCCESS")
            throw new InvalidDataException("Missouri official file listing failed.");
        var rows = actions[0].GetProperty("returnValue").GetProperty("returnValue").EnumerateArray().ToArray();
        var expected = MissouriMoproBulkImportService.Definitions.Select(d => d.Name.ToUpperInvariant()).ToHashSet(StringComparer.Ordinal);
        if (rows.Length != expected.Count || rows.Select(r => r.GetProperty("fileName").GetString()).Distinct().Count() != expected.Count
            || rows.Any(r => !expected.Contains(r.GetProperty("fileName").GetString()!)))
            throw new InvalidDataException("Missouri official file set changed.");
        var row = rows.Single(r => string.Equals(r.GetProperty("fileName").GetString(), file, StringComparison.OrdinalIgnoreCase));
        if (!Uri.TryCreate(row.GetProperty("fileUrl").GetString(), UriKind.Absolute, out var uri)
            || uri.Scheme != "https" || uri.Host != "modpr.file.force.com" || !uri.IsDefaultPort
            || uri.AbsolutePath != "/sfc/dist/version/download/" || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
            throw new InvalidDataException("Missouri returned an untrusted file distribution URL.");
        return uri;
    }
}
