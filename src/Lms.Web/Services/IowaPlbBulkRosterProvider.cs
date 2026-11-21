using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Lms.Application.Services;

namespace Lms.Web.Services;

public sealed class IowaPlbBulkRosterProvider : IBulkRosterProvider, IBulkRosterFileDownloader
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);
    public string State => IowaPlbBulkImportService.State;
    public string ArchiveFolder => "iowa-plb-bulk";
    public string ParserVersion => IowaPlbBulkImportService.ParserVersion;
    public string Layout => "Official statewide Real Estate Commission Active A-K and L-Z exports; ten headers, eleven data cells with final empty cell; conflicting identities retained as evidence only";
    public IReadOnlyList<FloridaBulkFileDefinition> Files => IowaPlbBulkImportService.Definitions;
    public string? RowCountUrl => null;
    public Task<long?> GetPublishedRowsAsync(IHttpClientFactory clients, CancellationToken ct) => Task.FromResult<long?>(null);
    public Task<long> CheckFileAsync(string path, FloridaBulkFileDefinition file, CancellationToken ct, Action<long>? progress = null)
    {
        if (!Files.Contains(file)) throw new InvalidDataException("Unknown Iowa export.");
        return Task.FromResult((long)IowaPlbBulkImportService.ReadRecords(path, ct, progress).Count);
    }
    public Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateAsync(string root, CancellationToken ct,
        Action<string, long, long>? progress) => IowaPlbBulkImportService.ValidateArchiveAsync(root, ct, progress);
    public Task<Guid> ImportAsync(IServiceProvider services, string root, CancellationToken ct,
        Action<string, long, long>? progress, Action<long>? staged) =>
        services.GetRequiredService<IowaPlbBulkImportService>().ImportArchiveAsync(root, ct, progress, staged);

    public async Task<BulkRosterDownloadResult> DownloadFileAsync(HttpClient client, string path,
        FloridaBulkFileDefinition file, CancellationToken ct, Action<long, long?> progress)
    {
        if (!Files.Contains(file)) throw new InvalidDataException("Unknown Iowa export.");
        var source = new Uri(IowaPlbBulkImportService.SourcePage);
        var cookies = new CookieContainer();
        using var formResponse = await SendAsync(client, source, null, cookies, ct);
        var form = await ReadPageAsync(formResponse, ct);
        var fields = HiddenFields(form);
        var boardName = SelectName(form, "licenseBoard", "Real Estate Commission");
        var statusName = SelectName(form, "licenseStatus", "Active");
        var group = file.Name == IowaPlbBulkImportService.AkFile ? "A-K" : "L-Z";
        var groupName = SelectName(form, "lastNameGroup", group);
        var search = Regex.Matches(form, "<input\\b[^>]*>", RegexOptions.IgnoreCase, RegexTimeout)
            .Select(m => m.Value).FirstOrDefault(tag => Attribute(tag, "type") == "submit"
                && Attribute(tag, "value") == "Search");
        var searchName = search is null ? null : Attribute(search, "name");
        if (searchName is null) throw new InvalidDataException("Iowa roster search button changed.");
        fields[boardName] = "Real Estate Commission";
        fields[statusName] = "Active";
        fields[groupName] = group;
        fields[searchName] = "Search";
        using var resultsResponse = await SendAsync(client, source, fields, cookies, ct);
        var results = await ReadPageAsync(resultsResponse, ct);
        var count = Regex.Match(results, @"Viewing\s+1-\d+\s+of\s+(\d+)", RegexOptions.IgnoreCase, RegexTimeout);
        if (!count.Success || !long.TryParse(count.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var expectedRows)
            || expectedRows <= 0 || expectedRows > 200_000)
            throw new InvalidDataException("Iowa roster did not report a supported complete result count.");
        var download = Regex.Match(results, "<a\\b[^>]*onclick=\"([^\"]+)\"[^>]*>\\s*Download Results\\s*</a>",
            RegexOptions.IgnoreCase, RegexTimeout);
        var command = Regex.Match(WebUtility.HtmlDecode(download.Groups[1].Value),
            @"jsfcljs\([^,]+,'([^',]+),\1'", RegexOptions.None, RegexTimeout);
        if (!download.Success || !command.Success) throw new InvalidDataException("Iowa Download Results action changed.");
        var downloadFields = HiddenFields(results);
        downloadFields[command.Groups[1].Value] = command.Groups[1].Value;
        using var redirectResponse = await SendAsync(client, source, downloadFields, cookies, ct);
        var redirectPage = await ReadPageAsync(redirectResponse, ct);
        var redirect = Regex.Match(redirectPage, @"window\.location\.replace\('([^']+)'\)",
            RegexOptions.None, RegexTimeout);
        if (!redirect.Success || !Uri.TryCreate(source, WebUtility.HtmlDecode(redirect.Groups[1].Value), out var target)
            || target.Scheme != source.Scheme || target.Host != source.Host || target.Port != source.Port
            || target.AbsolutePath != "/downloadsearchresults" || target.Fragment.Length != 0
            || !target.Query.StartsWith("?Query=", StringComparison.Ordinal))
            throw new InvalidDataException("Iowa export did not return its official download URL.");
        using var response = await SendAsync(client, target, null, cookies, ct);
        var disposition = response.Content.Headers.ContentDisposition;
        var filename = (disposition?.FileNameStar ?? disposition?.FileName)?.Trim('"');
        var attachment = disposition?.DispositionType == "attachment";
        // Iowa publishes an unquoted filename containing spaces, which the typed header parser rejects.
        if (disposition is null && response.Content.Headers.TryGetValues("Content-Disposition", out var rawDispositions))
        {
            var raw = rawDispositions.ToArray();
            var match = raw.Length == 1 ? Regex.Match(raw[0],
                @"\Aattachment;\s*filename=(Iowa_PLB_Export \d{4}_\d{2}_\d{2}-\d{2}_\d{2}_\d{2}\.csv)\z",
                RegexOptions.None, RegexTimeout) : Match.Empty;
            attachment = match.Success;
            filename = match.Success ? match.Groups[1].Value : null;
        }
        if (!attachment || filename is null
            || !filename.StartsWith("Iowa_PLB_Export ", StringComparison.Ordinal) || !filename.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)
            || response.Content.Headers.ContentType?.MediaType is not ("application/octet-stream" or "text/csv"))
            throw new InvalidDataException("Iowa did not return the expected official CSV attachment.");
        var expectedBytes = response.Content.Headers.ContentLength;
        if (expectedBytes > IowaPlbBulkImportService.MaxFileBytes) throw new InvalidDataException("Iowa export exceeds 64 MiB.");
        long bytes = 0;
        await using (var destination = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
        await using (var stream = await response.Content.ReadAsStreamAsync(ct))
        {
            var buffer = new byte[81920];
            var lastReport = DateTime.UtcNow;
            int read;
            while ((read = await stream.ReadAsync(buffer, ct)) > 0)
            {
                bytes += read;
                if (bytes > IowaPlbBulkImportService.MaxFileBytes) throw new InvalidDataException("Iowa export exceeds 64 MiB.");
                await destination.WriteAsync(buffer.AsMemory(0, read), ct);
                if (DateTime.UtcNow - lastReport >= TimeSpan.FromSeconds(1))
                {
                    progress(bytes, expectedBytes);
                    lastReport = DateTime.UtcNow;
                }
            }
        }
        if (expectedBytes is { } length && length != bytes) throw new InvalidDataException("Incomplete Iowa export download.");
        if (await CheckFileAsync(path, file, ct) != expectedRows)
            throw new InvalidDataException("Iowa export row count differs from the official search total; retry after source changes settle.");
        progress(bytes, expectedBytes);
        return new(bytes, response.Content.Headers.LastModified, response.Headers.ETag?.ToString());
    }

    private static Dictionary<string, string> HiddenFields(string html)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match input in Regex.Matches(html, "<input\\b[^>]*>", RegexOptions.IgnoreCase, RegexTimeout))
        {
            if (Attribute(input.Value, "type") != "hidden") continue;
            var name = Attribute(input.Value, "name");
            if (name is not null) fields.Add(name, Attribute(input.Value, "value") ?? "");
        }
        if (!fields.ContainsKey("com.salesforce.visualforce.ViewState")
            || !fields.ContainsKey("com.salesforce.visualforce.ViewStateMAC"))
            throw new InvalidDataException("Iowa public form is missing its session state.");
        return fields;
    }
    private static string SelectName(string html, string suffix, string option)
    {
        foreach (Match select in Regex.Matches(html, "<select\\b[^>]*>(.*?)</select>",
            RegexOptions.IgnoreCase | RegexOptions.Singleline, RegexTimeout))
        {
            var name = Attribute(select.Value[..select.Value.IndexOf('>')], "name");
            if (name is null || !name.EndsWith(":" + suffix, StringComparison.Ordinal)) continue;
            if (!select.Groups[1].Value.Contains($"value=\"{option}\"", StringComparison.Ordinal))
                throw new InvalidDataException("Iowa roster filter options changed.");
            return name;
        }
        throw new InvalidDataException("Iowa roster filter changed.");
    }
    private static string? Attribute(string tag, string name)
    {
        var match = Regex.Match(tag, @"\b" + name + "=\"([^\"]*)\"", RegexOptions.IgnoreCase, RegexTimeout);
        return match.Success ? WebUtility.HtmlDecode(match.Groups[1].Value) : null;
    }
    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, Uri url,
        Dictionary<string, string>? fields, CookieContainer cookies, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(fields is null ? HttpMethod.Get : HttpMethod.Post, url);
        request.Headers.Referrer = new Uri(IowaPlbBulkImportService.SourcePage);
        var cookie = cookies.GetCookieHeader(url);
        if (cookie.Length > 0) request.Headers.Add("Cookie", cookie);
        if (fields is not null) request.Content = new FormUrlEncodedContent(fields);
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        try
        {
            CollectionRequestRecovery.EnsureSuccess(response, "Iowa");
            if (response.RequestMessage?.RequestUri != url)
                throw new InvalidDataException("Iowa roster request redirected away from its official URL.");
            if (response.Headers.TryGetValues("Set-Cookie", out var values))
                foreach (var value in values) cookies.SetCookies(url, value);
            return response;
        }
        catch { response.Dispose(); throw; }
    }
    private static async Task<string> ReadPageAsync(HttpResponseMessage response, CancellationToken ct)
    {
        const int max = 2 * 1024 * 1024;
        if (response.Content.Headers.ContentLength > max) throw new InvalidDataException("Iowa roster page exceeds 2 MiB.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var block = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(block, ct)) > 0)
        {
            if (buffer.Length + read > max) throw new InvalidDataException("Iowa roster page exceeds 2 MiB.");
            buffer.Write(block, 0, read);
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }
}
