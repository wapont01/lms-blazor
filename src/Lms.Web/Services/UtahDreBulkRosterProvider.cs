using System.Net;
using System.Text.RegularExpressions;
using Lms.Application.Services;

namespace Lms.Web.Services;

public sealed class UtahDreBulkRosterProvider : IBulkRosterProvider, IBulkRosterFileDownloader
{
    public string State => UtahDreBulkImportService.State;
    public string ArchiveFolder => "utah-dre-bulk";
    public string ParserVersion => UtahDreBulkImportService.ParserVersion;
    public string Layout => "Utah public summary CSVs; all published real-estate statuses; instructors retained as source evidence; explicit current affiliations only";
    public IReadOnlyList<FloridaBulkFileDefinition> Files => UtahDreBulkImportService.Definitions;
    public string? RowCountUrl => null;
    public Task<long?> GetPublishedRowsAsync(IHttpClientFactory clients, CancellationToken ct) => Task.FromResult<long?>(null);
    public Task<long> CheckFileAsync(string path, FloridaBulkFileDefinition file, CancellationToken ct, Action<long>? progress = null)
    {
        if (!Files.Contains(file)) throw new InvalidDataException("Unknown Utah summary.");
        return Task.FromResult((long)UtahDreBulkImportService.ReadRecords(path, file.Name, ct, progress).Count);
    }
    public Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateAsync(string root, CancellationToken ct,
        Action<string, long, long>? progress) => UtahDreBulkImportService.ValidateArchiveAsync(root, ct, progress);
    public Task<Guid> ImportAsync(IServiceProvider services, string root, CancellationToken ct,
        Action<string, long, long>? progress, Action<long>? staged) =>
        services.GetRequiredService<UtahDreBulkImportService>().ImportArchiveAsync(root, ct, progress, staged);

    public async Task<BulkRosterDownloadResult> DownloadFileAsync(HttpClient client, string path,
        FloridaBulkFileDefinition file, CancellationToken ct, Action<long, long?> progress)
    {
        if (!Files.Contains(file)) throw new InvalidDataException("Unknown Utah summary.");
        var url = UtahDreBulkImportService.SourcePage;
        using var page = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        CollectionRequestRecovery.EnsureSuccess(page, "Utah");
        if (page.RequestMessage?.RequestUri?.AbsoluteUri != url)
            throw new InvalidDataException("Utah summary form redirected away from the official URL.");
        var html = await ReadFormAsync(page, ct);
        var forms = Regex.Matches(html, "<form\\b[^>]*>(.*?)</form>",
            RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(2));
        var button = file.Name == UtahDreBulkImportService.IndividualsFile ? "7700N" : "7700Y";
        var label = file.Name == UtahDreBulkImportService.IndividualsFile
            ? "Download Real Estate Agents and Brokers Summary" : "Download Real Estate Company Summary";
        var form = forms.SingleOrDefault(f => f.Value.Contains($"name=\"{button}\"", StringComparison.Ordinal));
        if (form is null || !form.Value.Contains($"value=\"{label}\"", StringComparison.Ordinal)
            || !form.Value.Contains("method=\"post\"", StringComparison.OrdinalIgnoreCase)
            || !form.Value.Contains("action=\"/rer/relv/search.html\"", StringComparison.Ordinal))
            throw new InvalidDataException("Utah public summary form changed.");
        var token = Regex.Match(form.Value, "<input\\b[^>]*name=\"_csrf\"[^>]*value=\"([^\"]+)\"[^>]*>",
            RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2));
        if (!token.Success) throw new InvalidDataException("Utah summary form is missing its CSRF token.");
        var cookies = new CookieContainer();
        var uri = new Uri(url);
        if (page.Headers.TryGetValues("Set-Cookie", out var values))
            foreach (var value in values) cookies.SetCookies(uri, value);
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.Referrer = uri;
        var cookieHeader = cookies.GetCookieHeader(uri);
        if (cookieHeader.Length > 0) request.Headers.Add("Cookie", cookieHeader);
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["_csrf"] = WebUtility.HtmlDecode(token.Groups[1].Value), [button] = label
        });
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        CollectionRequestRecovery.EnsureSuccess(response, "Utah");
        if (response.RequestMessage?.RequestUri?.AbsoluteUri != url)
            throw new InvalidDataException("Utah summary download redirected away from the official URL.");
        var disposition = response.Content.Headers.ContentDisposition;
        if (disposition?.DispositionType != "attachment"
            || (disposition.FileNameStar ?? disposition.FileName)?.Trim('"') != file.Name
            || response.Content.Headers.ContentType?.MediaType is not ("application/vnd.ms-excel" or "text/csv" or "application/csv"))
            throw new InvalidDataException("Utah did not return the expected public summary attachment.");
        var expected = response.Content.Headers.ContentLength;
        if (expected > UtahDreBulkImportService.MaxFileBytes) throw new InvalidDataException("Utah summary exceeds 64 MiB.");
        long bytes = 0;
        await using (var destination = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
        await using (var source = await response.Content.ReadAsStreamAsync(ct))
        {
            var buffer = new byte[81920];
            var lastReport = DateTime.UtcNow;
            int read;
            while ((read = await source.ReadAsync(buffer, ct)) > 0)
            {
                bytes += read;
                if (bytes > UtahDreBulkImportService.MaxFileBytes) throw new InvalidDataException("Utah summary exceeds 64 MiB.");
                await destination.WriteAsync(buffer.AsMemory(0, read), ct);
                if (DateTime.UtcNow - lastReport >= TimeSpan.FromSeconds(1))
                {
                    progress(bytes, expected);
                    lastReport = DateTime.UtcNow;
                }
            }
        }
        if (expected is { } length && length != bytes) throw new InvalidDataException("Incomplete Utah summary download.");
        await CheckFileAsync(path, file, ct);
        progress(bytes, expected);
        return new(bytes, response.Content.Headers.LastModified, response.Headers.ETag?.ToString());
    }

    private static async Task<string> ReadFormAsync(HttpResponseMessage response, CancellationToken ct)
    {
        const int max = 2 * 1024 * 1024;
        if (response.Content.Headers.ContentLength > max) throw new InvalidDataException("Utah summary form exceeds 2 MiB.");
        await using var source = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var block = new byte[81920];
        int read;
        while ((read = await source.ReadAsync(block, ct)) > 0)
        {
            if (buffer.Length + read > max) throw new InvalidDataException("Utah summary form exceeds 2 MiB.");
            buffer.Write(block, 0, read);
        }
        return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
    }
}
