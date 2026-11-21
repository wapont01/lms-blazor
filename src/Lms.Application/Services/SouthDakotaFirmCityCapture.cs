using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Lms.Application.Services;

public sealed record SouthDakotaFirmResponse(string GzipBase64, string Sha256, DateTimeOffset RetrievedAtUtc)
{
    public static SouthDakotaFirmResponse Create(byte[] bytes)
    {
        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.Optimal, leaveOpen: true)) gzip.Write(bytes);
        return new(Convert.ToBase64String(buffer.ToArray()), Convert.ToHexString(SHA256.HashData(bytes)), DateTimeOffset.UtcNow);
    }

    public string Read()
    {
        if (GzipBase64 is null || GzipBase64.Length > 3 * 1024 * 1024 || RetrievedAtUtc == default)
            throw new InvalidDataException("Invalid South Dakota firm response evidence.");
        byte[] compressed;
        try { compressed = Convert.FromBase64String(GzipBase64); }
        catch (FormatException ex) { throw new InvalidDataException("Invalid compressed firm response.", ex); }
        using var input = new MemoryStream(compressed);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = gzip.Read(buffer)) > 0)
        {
            if (output.Length + read > 2 * 1024 * 1024) throw new InvalidDataException("Firm response exceeds 2 MiB.");
            output.Write(buffer, 0, read);
        }
        var bytes = output.ToArray();
        if (!string.Equals(Sha256, Convert.ToHexString(SHA256.HashData(bytes)), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("South Dakota firm response hash mismatch.");
        return Encoding.UTF8.GetString(bytes);
    }
}

public sealed record SouthDakotaFirmCityPage(int Index, int TotalRows, int PageCount, string[] RowsHtml);
public sealed record SouthDakotaFirmCityQuery(string City, string FirmNameFilter, DateTimeOffset FinishedAtUtc,
    string? Error, SouthDakotaFirmResponse[] Pages, SouthDakotaFirmResponse? ErrorResponse = null);

public sealed record SouthDakotaFirmCityCapture(DateTimeOffset StartedAtUtc, SouthDakotaFirmResponse InitialForm,
    string[] Cities, SouthDakotaFirmCityQuery[] Queries)
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);
    private static Match Match(string html, string pattern) => Regex.Match(html, pattern, RegexOptions.None, RegexTimeout);

    public static string[] CityOptions(string html)
    {
        var select = Match(html, "<select\\b[^>]*name=\"ctl00\\$ContentPlaceHolder1\\$ddlCity\"[^>]*>([\\s\\S]*?)</select>");
        var cities = Regex.Matches(select.Groups[1].Value, "<option\\b[^>]*value=\"([^\"]*)\"",
            RegexOptions.None, RegexTimeout).Select(m => WebUtility.HtmlDecode(m.Groups[1].Value))
            .Where(value => value.Length > 0).ToArray();
        if (!select.Success || cities.Length is 0 or > 10_000 || cities.Any(string.IsNullOrWhiteSpace)
            || cities.Distinct(StringComparer.Ordinal).Count() != cities.Length)
            throw new InvalidDataException("Invalid South Dakota firm city options.");
        return cities;
    }

    public static SouthDakotaFirmCityPage ParsePage(string html, string city, int index)
    {
        // A successful HTTP response alone does not establish that the submitted filter was applied.
        var selected = Match(html, "<option\\b[^>]*value=\"([^\"]*)\"[^>]*selected=\"selected\"[^>]*>");
        if (!selected.Success)
            selected = Match(html, "<option\\b[^>]*selected=\"selected\"[^>]*value=\"([^\"]*)\"[^>]*>");
        var name = Match(html, "<input\\b[^>]*name=\"ctl00\\$ContentPlaceHolder1\\$txtFirmName\"[^>]*>");
        var nameValue = Match(name.Value, "\\bvalue=\"([^\"]*)\"");
        if (!selected.Success || WebUtility.HtmlDecode(selected.Groups[1].Value) != city || !name.Success
            || nameValue.Success && nameValue.Groups[1].Value.Length != 0
            || !html.Contains(">FirmNum</th>", StringComparison.Ordinal))
            throw new InvalidDataException("Firm roster did not confirm the requested city-only filter.");
        var rows = Regex.Matches(html, "<tr class=\"rg(?:Alt)?Row\"[^>]*>[\\s\\S]*?</tr>",
            RegexOptions.None, RegexTimeout).Select(m => m.Value).ToArray();
        var current = Match(html, "_currentPageIndex\":(\\d+)");
        var count = Match(html, @"<strong>(\d+)</strong> items in <strong>(\d+)</strong> pages");
        var total = count.Success ? int.Parse(count.Groups[1].Value, CultureInfo.InvariantCulture) : rows.Length;
        var pages = count.Success ? int.Parse(count.Groups[2].Value, CultureInfo.InvariantCulture) : rows.Length == 0 ? 0 : 1;
        if (index < 0 || total is < 0 or > 100_000 || pages != (total + 24) / 25
            || rows.Length != Math.Min(25, total - index * 25)
            || rows.Length == 0 && (index != 0 || !html.Contains("rgNoRecords", StringComparison.Ordinal))
            || rows.Length > 0 && (!current.Success || int.Parse(current.Groups[1].Value, CultureInfo.InvariantCulture) != index)
            || !count.Success && html.Contains("title=\"Next Page\"", StringComparison.Ordinal))
            throw new InvalidDataException("Incomplete South Dakota firm city page.");
        foreach (var row in rows) SouthDakotaFirmCitySupplement.ParseRow(row);
        return new(index, total, pages, rows);
    }

    public void ValidateQuery(SouthDakotaFirmCityQuery query)
    {
        if (query is null || !Cities.Contains(query.City, StringComparer.Ordinal) || query.FirmNameFilter != ""
            || query.FinishedAtUtc < StartedAtUtc || query.Pages is null || query.Pages.Length > 4_000
            || query.Error is not null && string.IsNullOrWhiteSpace(query.Error)
            || query.Error is null && query.Pages.Length == 0)
            throw new InvalidDataException("Invalid firm city query coverage.");
        for (var index = 0; index < query.Pages.Length; index++)
        {
            var response = query.Pages[index] ?? throw new InvalidDataException("Missing firm response.");
            var page = ParsePage(response.Read(), query.City, index);
            if (response.RetrievedAtUtc < StartedAtUtc || response.RetrievedAtUtc > query.FinishedAtUtc
                || index + 1 < query.Pages.Length && index + 1 >= page.PageCount
                || query.Error is null && index + 1 == query.Pages.Length && page.PageCount > query.Pages.Length)
                throw new InvalidDataException("Missing or unexpected firm city pages.");
        }
        if (query.ErrorResponse is not null)
        {
            if (query.Error is null) throw new InvalidDataException("Unexpected firm city error evidence.");
            query.ErrorResponse.Read();
        }
    }

    public SouthDakotaFirmCitySupplement ToSupplement()
    {
        if (StartedAtUtc == default || InitialForm is null || Cities is null || Queries is null
            || Queries.Any(q => q is null) || !CityOptions(InitialForm.Read()).SequenceEqual(Cities)
            || Queries.Length != Cities.Length || !Queries.Select(q => q.City).SequenceEqual(Cities))
            throw new InvalidDataException("Missing or reordered South Dakota firm city queries.");
        var rows = new List<SouthDakotaFirmCityEvidence>();
        foreach (var query in Queries)
        {
            ValidateQuery(query);
            foreach (var (response, index) in query.Pages.Select((response, index) => (response, index)))
                rows.AddRange(ParsePage(response.Read(), query.City, index).RowsHtml.Select(html =>
                    new SouthDakotaFirmCityEvidence(query.City, index, response.Sha256, html, response.RetrievedAtUtc)));
        }
        var supplement = new SouthDakotaFirmCitySupplement(Queries.Max(q => q.FinishedAtUtc),
            Queries.Where(q => q.Error is null).Select(q => q.City).ToArray(),
            Queries.Where(q => q.Error is not null).Select(q => q.City).ToArray(), rows.ToArray())
        {
            CityFailures = Queries.Where(q => q.Error is not null).ToDictionary(q => q.City, q => q.Error!)
        };
        supplement.ValidatedFirms();
        return supplement;
    }
}
