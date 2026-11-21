using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Lms.Application.Services;

namespace Lms.Web.Services;

/// <summary>Ohio generates its no-fee real-estate roster through an ASP.NET form and returns a CSV export.</summary>
public sealed class OhioBulkRosterProvider : IBulkRosterProvider, IBulkRosterFileDownloader
{
    private const string Origin = "https://elicense3.com.ohio.gov";
    private const string CredentialSelectName =
        "ctl00$MainContentPlaceHolder$ucSearchCriteria140$lbMultipleCredentialTypePrefix";
    private const string RosterCheckboxName = "ctl00$MainContentPlaceHolder$ckbRoster0";
    private const string ContinueButtonName = "ctl00$MainContentPlaceHolder$btnRosterContinue";
    private const long MaxPageBytes = 2L * 1024 * 1024;
    private static readonly IReadOnlyDictionary<string, string> CredentialOptions = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["Associate Broker (BRKA)"] = "78",
        ["Branch Office (BBB)"] = "12",
        ["Broker (BRK)"] = "3",
        ["Real Estate Company (REC)"] = "44",
        ["Management Level Broker (BRKM)"] = "79",
        ["Management Level Salesperson (SALM)"] = "77",
        ["Principal Broker (BRKP)"] = "81",
        ["Salesperson (SAL)"] = "11",
        ["Sole Proprietor (SOLE)"] = "61"
    };

    public string State => OhioBulkImportService.State;
    public string ArchiveFolder => "ohio-commerce-bulk";
    public string ParserVersion => OhioBulkImportService.ParserVersion;
    public string Layout => "Ohio eLicense no-fee roster CSV; nine real-estate credential types, all published statuses, and complete source rows retained";
    public IReadOnlyList<FloridaBulkFileDefinition> Files => OhioBulkImportService.Definitions;
    public string? RowCountUrl => null;
    public Task<long?> GetPublishedRowsAsync(IHttpClientFactory clients, CancellationToken ct) => Task.FromResult<long?>(null);

    public Task<long> CheckFileAsync(string path, FloridaBulkFileDefinition file, CancellationToken ct,
        Action<long>? progress = null)
    {
        if (file != Files[0]) throw new InvalidDataException("Unknown Ohio Department of Commerce roster file.");
        return Task.FromResult(OhioBulkImportService.CheckFile(path, ct, progress));
    }

    public Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateAsync(string root, CancellationToken ct,
        Action<string, long, long>? progress) =>
        OhioBulkImportService.ValidateArchiveAsync(root, ct, progress);

    public Task<Guid> ImportAsync(IServiceProvider services, string root, CancellationToken ct,
        Action<string, long, long>? progress, Action<long>? staged) =>
        services.GetRequiredService<OhioBulkImportService>().ImportArchiveAsync(root, ct, progress, staged);

    public async Task<BulkRosterDownloadResult> DownloadFileAsync(HttpClient client, string path,
        FloridaBulkFileDefinition file, CancellationToken ct, Action<long, long?> progress)
    {
        if (file != Files[0]) throw new InvalidDataException("Unknown Ohio Department of Commerce roster file.");
        var cookies = new Dictionary<string, string>(StringComparer.Ordinal);
        var formPage = await ReadPageAsync(await SendAsync(client, HttpMethod.Get, OhioBulkImportService.SourcePage,
            null, null, cookies, ct), OhioBulkImportService.SourcePage, ct);
        var fields = BuildSelection(formPage);
        using var formContent = new FormUrlEncodedContent(fields);
        using var posted = await SendAsync(client, HttpMethod.Post, OhioBulkImportService.SourcePage,
            formContent, OhioBulkImportService.SourcePage, cookies, ct);
        var downloads = await ReadDownloadPageAsync(client, posted, cookies, ct);
        var (rosterId, publishedRows) = FindReadyRoster(downloads);

        var downloadUrl = $"{OhioBulkImportService.DownloadUrl}?Idnt={rosterId}&Type=Comma";
        using var response = await SendAsync(client, HttpMethod.Get, downloadUrl, null,
            OhioBulkImportService.DownloadPage, cookies, ct);
        CollectionRequestRecovery.EnsureSuccess(response, "Ohio");
        if (response.StatusCode != HttpStatusCode.OK)
            throw new HttpRequestException($"Ohio roster download returned {(int)response.StatusCode}.", null, response.StatusCode);
        if (response.Content.Headers.ContentType?.MediaType is not ("text/csv" or "application/csv" or "application/octet-stream"))
            throw new InvalidDataException("Ohio returned an unexpected roster content type.");
        var expectedBytes = response.Content.Headers.ContentLength;
        if (expectedBytes > OhioBulkImportService.MaxFileBytes)
            throw new InvalidDataException("Ohio roster exceeds the 200 MiB safety limit.");
        long bytes = 0;
        await using (var destination = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
        await using (var source = await response.Content.ReadAsStreamAsync(ct))
        {
            var buffer = new byte[81920];
            int read;
            while ((read = await source.ReadAsync(buffer, ct)) > 0)
            {
                bytes += read;
                if (bytes > OhioBulkImportService.MaxFileBytes)
                    throw new InvalidDataException("Ohio roster exceeds the 200 MiB safety limit.");
                await destination.WriteAsync(buffer.AsMemory(0, read), ct);
                progress(bytes, expectedBytes);
            }
        }
        if (expectedBytes is { } length && length != bytes)
            throw new InvalidDataException("Incomplete Ohio roster download.");
        var actualRows = await CheckFileAsync(path, file, ct);
        if (actualRows != publishedRows)
            throw new InvalidDataException($"Ohio generated roster count ({publishedRows}) does not match the CSV row count ({actualRows}).");
        return new(bytes, response.Content.Headers.LastModified, response.Headers.ETag?.ToString());
    }

    private static List<KeyValuePair<string, string>> BuildSelection(string html)
    {
        var form = Regex.Match(html, "<form\\b[^>]*>(.*?)</form>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        if (!form.Success) throw new InvalidDataException("Ohio roster generator did not return its selection form.");
        var body = form.Groups[1].Value;
        var fields = new List<KeyValuePair<string, string>>();
        foreach (Match input in Regex.Matches(body, "<input\\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Singleline))
        {
            var tag = input.Value;
            var type = Attribute(tag, "type");
            if (!string.Equals(type, "hidden", StringComparison.OrdinalIgnoreCase)) continue;
            var name = Attribute(tag, "name");
            if (name is null) continue;
            fields.Add(new(name, Attribute(tag, "value") ?? ""));
        }

        if (!Regex.IsMatch(body,
                "<input\\b(?=[^>]*\\btype=\"checkbox\")(?=[^>]*\\bname=\"" + Regex.Escape(RosterCheckboxName)
                + "\")[^>]*>\\s*</span>\\s*" + Regex.Escape(OhioBulkImportService.RosterName)
                + "\\s*\\(No Fee Required\\)", RegexOptions.IgnoreCase | RegexOptions.Singleline))
            throw new InvalidDataException("Ohio no longer offers the expected free real-estate roster.");

        var selector = Regex.Match(body, "<select\\b[^>]*\\bname=\"" + Regex.Escape(CredentialSelectName)
            + "\"[^>]*>(.*?)</select>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        if (!selector.Success) throw new InvalidDataException("Ohio roster generator changed its credential selector.");
        var offered = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match option in Regex.Matches(selector.Groups[1].Value,
                     "<option\\b[^>]*\\bvalue=\"([^\"]*)\"[^>]*>(.*?)</option>",
                     RegexOptions.IgnoreCase | RegexOptions.Singleline))
            offered[WebUtility.HtmlDecode(option.Groups[2].Value).Trim()] = WebUtility.HtmlDecode(option.Groups[1].Value);
        foreach (var credential in CredentialOptions)
            if (!offered.TryGetValue(credential.Key, out var value) || value != credential.Value)
                throw new InvalidDataException($"Ohio credential option changed or disappeared: {credential.Key}.");

        fields.Add(new(RosterCheckboxName, "on"));
        foreach (var value in CredentialOptions.Values)
            fields.Add(new(CredentialSelectName, value));
        fields.Add(new(ContinueButtonName, "Continue"));
        return fields;
    }

    private static async Task<string> ReadDownloadPageAsync(HttpClient client, HttpResponseMessage response,
        Dictionary<string, string> cookies, CancellationToken ct)
    {
        if (response.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.Found or HttpStatusCode.SeeOther
            or HttpStatusCode.MovedPermanently or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
        {
            var target = response.Headers.Location is { } location
                ? new Uri(new Uri(OhioBulkImportService.SourcePage), location).AbsoluteUri : null;
            response.Dispose();
            if (target != OhioBulkImportService.DownloadPage)
                throw new InvalidDataException("Ohio roster selection redirected away from its download list.");
            return await ReadPageAsync(await SendAsync(client, HttpMethod.Get, target, null,
                OhioBulkImportService.SourcePage, cookies, ct), target, ct);
        }
        return await ReadPageAsync(response, OhioBulkImportService.DownloadPage, ct);
    }

    private static (string Id, long Rows) FindReadyRoster(string html)
    {
        var rows = new List<(string Id, long Count)>();
        foreach (Match row in Regex.Matches(html, "<tr\\b[^>]*>.*?</tr>", RegexOptions.IgnoreCase | RegexOptions.Singleline))
        {
            var text = WebUtility.HtmlDecode(Regex.Replace(row.Value, "<[^>]+>", " "));
            if (!text.Contains(OhioBulkImportService.RosterName, StringComparison.Ordinal)
                || !text.Contains("Ready for Download", StringComparison.OrdinalIgnoreCase))
                continue;
            var id = Regex.Match(row.Value, "\\bRosterIdnt=\"(\\d+)\"", RegexOptions.IgnoreCase);
            var count = Regex.Match(text, "(\\d+)\\s+records found", RegexOptions.IgnoreCase);
            if (id.Success && count.Success && long.TryParse(count.Groups[1].Value, NumberStyles.None,
                    CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
                rows.Add((id.Groups[1].Value, parsed));
        }
        return rows.Count == 1 ? rows[0]
            : throw new InvalidDataException("Ohio download list omitted or ambiguously listed the generated real-estate roster.");
    }

    private static string? Attribute(string tag, string name)
    {
        var match = Regex.Match(tag, "\\b" + Regex.Escape(name) + "=\"([^\"]*)\"", RegexOptions.IgnoreCase);
        return match.Success ? WebUtility.HtmlDecode(match.Groups[1].Value) : null;
    }

    private static async Task<string> ReadPageAsync(HttpResponseMessage response, string expectedUrl, CancellationToken ct)
    {
        using (response)
        {
            CollectionRequestRecovery.EnsureSuccess(response, "Ohio");
            if (response.StatusCode != HttpStatusCode.OK)
                throw new HttpRequestException($"Ohio page {expectedUrl} returned {(int)response.StatusCode}.", null, response.StatusCode);
            var html = await response.Content.ReadAsStringAsync(ct);
            return html.Length > MaxPageBytes
                ? throw new InvalidDataException("Ohio roster page exceeded the 2 MiB safety limit.")
                : html;
        }
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string url,
        HttpContent? content, string? referrer, Dictionary<string, string> cookies, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
            || uri.Host != "elicense3.com.ohio.gov" || uri.AbsolutePath is not ("/Lookup/GenerateRoster.aspx"
                or "/Lookup/DownloadRoster.aspx" or "/Lookup/FileDownload.aspx"))
            throw new InvalidDataException("Ohio roster request left the allowlisted host or path.");
        using var request = new HttpRequestMessage(method, uri) { Content = content };
        if (referrer is not null) request.Headers.Referrer = new Uri(referrer);
        if (cookies.Count > 0)
            request.Headers.Add("Cookie", string.Join("; ", cookies.Select(cookie => cookie.Key + "=" + cookie.Value)));
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.RequestMessage?.RequestUri?.GetLeftPart(UriPartial.Path) != uri.GetLeftPart(UriPartial.Path))
        {
            response.Dispose();
            throw new InvalidDataException("Ohio roster request redirected away from its allowlisted URL.");
        }
        if (response.Headers.TryGetValues("Set-Cookie", out var values))
            foreach (var value in values)
            {
                var pair = value.Split(';', 2)[0];
                var separator = pair.IndexOf('=');
                if (separator > 0) cookies[pair[..separator].Trim()] = pair[(separator + 1)..].Trim();
            }
        return response;
    }
}
