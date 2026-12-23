using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lms.Application.Services;

namespace Lms.Web.Services;

public sealed class SouthDakotaSdrecBulkRosterProvider(string? firmCheckpointRoot)
    : IBulkRosterProvider, IBulkRosterFileDownloader, IBulkRosterCheckpointProvider
{
    public BulkRosterResumePolicy ResumePolicy => new(
        TimeSpan.FromHours(24), true,
        "Completed cities are resumed for 24 hours only after the official city sequence and saved evidence are revalidated.");
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);
    public string State => SouthDakotaSdrecBulkImportService.State;
    public string ArchiveFolder => "south-dakota-sdrec-bulk";
    public string ParserVersion => SouthDakotaSdrecBulkImportService.ParserVersion;
    public string Layout => "Two unfiltered individual passes plus every listed firm city with Firm Name blank. Original responses, failed-city errors and 24-hour city-level checkpoints retained; no name matching or inferred affiliations. Legacy individual-only imports preserve prior reviewed firms.";
    public IReadOnlyList<FloridaBulkFileDefinition> Files => SouthDakotaSdrecBulkImportService.Definitions;
    public string? RowCountUrl => null;
    public TimeSpan DownloadTimeout => TimeSpan.FromMinutes(90);
    public Task<long?> GetPublishedRowsAsync(IHttpClientFactory clients, CancellationToken ct) => Task.FromResult<long?>(null);
    public Task<long> CheckFileAsync(string path, FloridaBulkFileDefinition file, CancellationToken ct, Action<long>? progress = null)
    {
        if (file != Files[0]) throw new InvalidDataException("Unknown South Dakota roster file.");
        var capture = SouthDakotaSdrecBulkImportService.ReadCapture(path, ct);
        progress?.Invoke(capture.TotalRows);
        return Task.FromResult((long)capture.TotalRows);
    }
    public Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateAsync(string root, CancellationToken ct,
        Action<string, long, long>? progress) => SouthDakotaSdrecBulkImportService.ValidateArchiveAsync(root, ct, progress);
    public Task<Guid> ImportAsync(IServiceProvider services, string root, CancellationToken ct,
        Action<string, long, long>? progress, Action<long>? staged) =>
        services.GetRequiredService<SouthDakotaSdrecBulkImportService>().ImportArchiveAsync(root, ct, progress, staged);
    public Task<BulkRosterDownloadResult> DownloadFileAsync(HttpClient client, string path,
        FloridaBulkFileDefinition file, CancellationToken ct, Action<long, long?> progress) =>
        DownloadFileAsync(client, path, file, ct, progress, (_, _, _) => { });

    public async Task<BulkRosterDownloadResult> DownloadFileAsync(HttpClient client, string path,
        FloridaBulkFileDefinition file, CancellationToken ct, Action<long, long?> progress,
        Action<string, long, long?> recordProgress)
    {
        if (file != Files[0]) throw new InvalidDataException("Unknown South Dakota roster file.");
        var cookies = new CookieContainer();
        var pages = new List<SouthDakotaSdrecPage>();
        var acquired = DateTimeOffset.UtcNow;
        var seen = new HashSet<(string Number, string Type)>();
        for (var pass = 1; pass <= 2; pass++)
        {
            var fields = Fields(await ReadAsync(null));
            fields["ctl00$ContentPlaceHolder1$btnSearch"] = "Search";
            var html = await ReadAsync(fields);
            for (var index = 0; ; index++)
            {
                var page = SouthDakotaSdrecBulkImportService.ParsePage(html, index) with { Pass = pass };
                if (page.TotalRows is <= 0 or > 100_000 || page.PageCount != (page.TotalRows + 24) / 25
                    || index >= page.PageCount || page.RowsHtml.Length != Math.Min(25, page.TotalRows - index * 25))
                    throw new InvalidDataException("South Dakota roster returned an incomplete or unsupported page.");
                foreach (var rowHtml in page.RowsHtml)
                {
                    var row = SouthDakotaSdrecBulkImportService.ParseRow(rowHtml);
                    seen.Add((row.Number, SouthDakotaSdrecBulkImportService.CredentialType(row.Type)));
                }
                pages.Add(page);
                recordProgress($"Pass {pass}/2, page {index + 1:N0}/{page.PageCount:N0}; {seen.Count:N0} unique credentials captured",
                    pages.Sum(p => p.RowsHtml.Length), null);
                if (index % 10 == 0 || index + 1 == page.PageCount)
                    await File.WriteAllTextAsync(path + ".progress.json",
                        JsonSerializer.Serialize(new { acquired, completedPasses = pass - 1, pages }), ct);
                if (index + 1 == page.PageCount) break;
                fields = Fields(html);
                var next = Regex.Matches(html, "<input\\b[^>]*>", RegexOptions.IgnoreCase, RegexTimeout)
                    .Select(m => m.Value).SingleOrDefault(tag => Attribute(tag, "title") == "Next Page");
                var name = next is null ? null : Attribute(next, "name");
                if (name is null) throw new InvalidDataException("South Dakota official Next Page action changed.");
                fields[name] = Attribute(next!, "value") ?? "";
                await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
                html = await ReadAsync(fields);
            }
        }
        var capture = new SouthDakotaSdrecCapture(SouthDakotaSdrecBulkImportService.SourcePage, acquired, 25,
            pages.Sum(p => p.RowsHtml.Length), pages.ToArray(), 2);
        if (firmCheckpointRoot is not null)
            capture = capture with { FirmCities = await new SouthDakotaFirmCityCollector(firmCheckpointRoot)
                .CollectAsync(client, ct, (message, _, _) => recordProgress(message, capture.TotalRows, null)) };
        await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            await JsonSerializer.SerializeAsync(output, capture, cancellationToken: ct);
        await CheckFileAsync(path, file, ct);
        File.Delete(path + ".progress.json");
        var bytes = new FileInfo(path).Length;
        progress(bytes, bytes);
        return new(bytes, null, null);

        async Task<string> ReadAsync(Dictionary<string, string>? body)
        {
            var recovery = new CollectionRequestRecovery(message =>
                recordProgress(message, pages.Sum(p => p.RowsHtml.Length), null));
            while (true)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(60));
                try { return await ReadAttemptAsync(body, timeout.Token); }
                catch (Exception ex) when (CollectionRequestRecovery.IsRecoverable(ex, ct))
                {
                    if (!await recovery.WaitToRetryAsync(ex, ct)) throw;
                }
            }
        }

        async Task<string> ReadAttemptAsync(Dictionary<string, string>? body, CancellationToken requestCt)
        {
            var source = new Uri(SouthDakotaSdrecBulkImportService.SourcePage);
            using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, source);
            request.Headers.ConnectionClose = true;
            var cookie = cookies.GetCookieHeader(source);
            if (cookie.Length > 0) request.Headers.Add("Cookie", cookie);
            if (body is not null) request.Content = new FormUrlEncodedContent(body);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, requestCt);
            CollectionRequestRecovery.EnsureSuccess(response, "South Dakota");
            if (response.RequestMessage?.RequestUri != source)
                throw new InvalidDataException("South Dakota roster redirected away from its official source.");
            if (response.Headers.TryGetValues("Set-Cookie", out var values))
                foreach (var value in values) cookies.SetCookies(source, value);
            const int limit = 2 * 1024 * 1024;
            if (response.Content.Headers.ContentLength > limit) throw new InvalidDataException("South Dakota roster page exceeds 2 MiB.");
            await using var stream = await response.Content.ReadAsStreamAsync(requestCt);
            using var buffer = new MemoryStream();
            var block = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(block, requestCt)) > 0)
            {
                if (buffer.Length + read > limit) throw new InvalidDataException("South Dakota roster page exceeds 2 MiB.");
                await buffer.WriteAsync(block.AsMemory(0, read), requestCt);
            }
            return Encoding.UTF8.GetString(buffer.ToArray());
        }
    }

    private static Dictionary<string, string> Fields(string html)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match match in Regex.Matches(html, "<input\\b[^>]*>", RegexOptions.IgnoreCase, RegexTimeout))
        {
            var type = Attribute(match.Value, "type");
            var name = Attribute(match.Value, "name");
            if (name is not null && type is "hidden" or "text") fields.Add(name, Attribute(match.Value, "value") ?? "");
        }
        if (!fields.TryGetValue("__VIEWSTATE", out var state) || state.Length == 0
            || !fields.TryGetValue("__EVENTVALIDATION", out var validation) || validation.Length == 0
            || !html.Contains("name=\"ctl00$ContentPlaceHolder1$ddlCity\"", StringComparison.Ordinal)
            || !html.Contains("name=\"ctl00$ContentPlaceHolder1$ddlLicenseType\"", StringComparison.Ordinal)
            || !html.Contains("name=\"ctl00$ContentPlaceHolder1$btnSearch\"", StringComparison.Ordinal))
            throw new InvalidDataException("South Dakota public search form changed.");
        fields["__EVENTTARGET"] = "";
        fields["__EVENTARGUMENT"] = "";
        fields["ctl00$ContentPlaceHolder1$txtName"] = "";
        fields["ctl00$ContentPlaceHolder1$txtFirmName"] = "";
        fields["ctl00$ContentPlaceHolder1$ddlCity"] = "";
        fields["ctl00$ContentPlaceHolder1$ddlLicenseType"] = "";
        return fields;
    }
    private static string? Attribute(string tag, string name)
    {
        var match = Regex.Match(tag, @"\b" + name + "=\"([^\"]*)\"", RegexOptions.IgnoreCase, RegexTimeout);
        return match.Success ? WebUtility.HtmlDecode(match.Groups[1].Value) : null;
    }
}
