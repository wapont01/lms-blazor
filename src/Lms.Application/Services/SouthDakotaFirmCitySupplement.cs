using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Lms.Application.Services;

public sealed record SouthDakotaFirmCityEvidence(string City, int Page, string ResponseSha256, string Html, DateTimeOffset RetrievedAtUtc);
public sealed record SouthDakotaFirmCityRow(string SourceId, string Name, string Address, string City,
    string AddressState, string Phone, string Number, string RenewalYear, DateOnly? Issued);

public sealed record SouthDakotaFirmCitySupplement(DateTimeOffset AcquiredAtUtc,
    string[] CompletedCities, string[] FailedCities, SouthDakotaFirmCityEvidence[] Rows)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? CityFailures { get; init; }
    public const string MetadataType = "SDREC firm city metadata";
    public const string EvidenceType = "SDREC firm city row";
    public const string UnpublishedStatus = "Not published";
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [JsonIgnore]
    public string Hash => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(this))));

    public static SouthDakotaFirmCityRow ParseRow(string html)
    {
        var cells = Regex.Matches(html, @"<td\b[^>]*>([\s\S]*?)</td>", RegexOptions.None, RegexTimeout)
            .Select(m => WebUtility.HtmlDecode(Regex.Replace(m.Groups[1].Value, "<[^>]*>", "", RegexOptions.None, RegexTimeout))
                .Replace('\u00a0', ' ').Trim()).ToArray();
        if (cells.Length != 9 || cells[0].Length is 0 or > 20 || !cells[0].All(char.IsAsciiDigit)
            || cells[1].Length is 0 or > 200 || cells[2].Length > 500 || cells[3].Length > 160
            || cells[4].Length > 2 || cells[5].Length > 80 || cells[6].Length > 40
            || string.Join(", ", new[] { cells[2], cells[3], cells[4] }.Where(v => v.Length > 0)).Length > 500
            || cells[7].Length is 0 or > 4 || !cells[7].All(char.IsAsciiDigit))
            throw new InvalidDataException("Invalid South Dakota firm source fields.");
        DateOnly? issued = null;
        if (cells[8].Length > 0)
        {
            if (!DateOnly.TryParseExact(cells[8], ["M/d/yyyy", "MM/dd/yyyy", "MM/d/yyyy", "M/dd/yyyy"],
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                throw new InvalidDataException("Invalid South Dakota firm issue date.");
            issued = date;
        }
        return new(cells[0], cells[1], cells[2], cells[3], cells[4], cells[5], cells[6], cells[7], issued);
    }

    public IReadOnlyList<SouthDakotaFirmCityRow> ValidatedFirms()
    {
        if (AcquiredAtUtc == default || CompletedCities is null || FailedCities is null || Rows is null
            || CompletedCities.Length == 0 || CompletedCities.Length + FailedCities.Length > 10_000
            || CompletedCities.Concat(FailedCities).Any(string.IsNullOrWhiteSpace)
            || CompletedCities.Concat(FailedCities).Distinct(StringComparer.Ordinal).Count()
                != CompletedCities.Length + FailedCities.Length || Rows.Length > 100_000)
            throw new InvalidDataException("Invalid South Dakota firm city coverage.");
        if (CityFailures is not null && (CityFailures.Count != FailedCities.Length
            || FailedCities.Any(city => !CityFailures.TryGetValue(city, out var error) || string.IsNullOrWhiteSpace(error))))
            throw new InvalidDataException("Invalid firm city failure details.");
        var cities = CompletedCities.Concat(FailedCities).ToHashSet(StringComparer.Ordinal);
        foreach (var row in Rows)
            if (row is null || !cities.Contains(row.City) || row.Page < 0 || row.RetrievedAtUtc == default
                || row.ResponseSha256 is null || !Regex.IsMatch(row.ResponseSha256, "^[a-fA-F0-9]{64}$", RegexOptions.None, RegexTimeout)
                || row.Html is null || row.Html.Length > 16_384)
                throw new InvalidDataException("Invalid South Dakota firm row provenance.");
        return Rows.Select(r => ParseRow(r.Html))
            .Where(r => r.Number.Length > 0 && r.Number.All(char.IsAsciiDigit) && r.Number.Any(c => c != '0'))
            .GroupBy(r => r.Number, StringComparer.Ordinal)
            .Where(g => g.Select(r => (r.SourceId, r.Name, r.Issued)).Distinct().Count() == 1)
            .Select(g => g.First()).ToList();
    }

    public static SouthDakotaFirmCitySupplement ReadArchive(string root, CancellationToken ct = default)
    {
        var options = ReadJson<CityOptions>(Path.Combine(root, "city-options.json"));
        if (options.SourceUrl != SouthDakotaSdrecBulkImportService.FirmSourcePage || options.Cities is null
            || options.Cities.Length is 0 or > 10_000 || options.Cities.Distinct(StringComparer.Ordinal).Count() != options.Cities.Length)
            throw new InvalidDataException("Invalid South Dakota firm city options.");
        var initial = ReadResponse(Path.Combine(root, "initial-form.html.gz"), options.Sha256);
        var select = Regex.Match(initial, "<select\\b[^>]*name=\"ctl00\\$ContentPlaceHolder1\\$ddlCity\"[^>]*>([\\s\\S]*?)</select>",
            RegexOptions.None, RegexTimeout);
        var cities = Regex.Matches(select.Groups[1].Value, "<option\\b[^>]*value=\"([^\"]*)\"",
            RegexOptions.None, RegexTimeout).Select(m => WebUtility.HtmlDecode(m.Groups[1].Value))
            .Where(v => v.Length > 0).ToArray();
        if (!select.Success || !cities.SequenceEqual(options.Cities))
            throw new InvalidDataException("Firm city options disagree with the original source form.");
        var completed = new List<string>();
        var failed = new List<string>();
        var rows = new List<SouthDakotaFirmCityEvidence>();
        var acquired = options.RetrievedAtUtc;
        foreach (var (city, index) in cities.Select((city, index) => (city, index)))
        {
            ct.ThrowIfCancellationRequested();
            var directory = Path.Combine(root, "cities", index.ToString("D4", CultureInfo.InvariantCulture));
            var capture = ReadJson<CityCapture>(Path.Combine(directory, "capture.json"));
            if (capture.City != city || capture.FirmNameFilter != "" || capture.Pages is null
                || capture.Pages.Length > 1_000 || capture.State is not ("Completed" or "Failed")
                || capture.FinishedAtUtc < options.RetrievedAtUtc)
                throw new InvalidDataException("Invalid South Dakota city query capture.");
            if (capture.FinishedAtUtc > acquired) acquired = capture.FinishedAtUtc;
            if (capture.State == "Completed")
            {
                if (capture.Pages.Length == 0) throw new InvalidDataException("Missing completed city pages.");
                completed.Add(city);
            }
            else
            {
                if (string.IsNullOrWhiteSpace(capture.Error)) throw new InvalidDataException("Missing city failure reason.");
                failed.Add(city);
            }
            foreach (var (page, position) in capture.Pages.Select((page, position) => (page, position)))
            {
                if (page.Index != position || page.ResponseFile != $"page-{position:D4}.html.gz"
                    || page.RowsHtml is null || page.RowsHtml.Length > 25)
                    throw new InvalidDataException("Missing or reordered South Dakota firm city page.");
                var response = ReadResponse(Path.Combine(directory, page.ResponseFile), page.Sha256);
                var sourceRows = Regex.Matches(response, "<tr class=\"rg(?:Alt)?Row\"[^>]*>[\\s\\S]*?</tr>",
                    RegexOptions.None, RegexTimeout).Select(m => m.Value).ToArray();
                if (!sourceRows.SequenceEqual(page.RowsHtml)
                    || sourceRows.Length == 0 && !response.Contains("rgNoRecords", StringComparison.Ordinal))
                    throw new InvalidDataException("South Dakota firm rows disagree with original response.");
                var count = Regex.Match(response, @"<strong>(\d+)</strong> items in <strong>(\d+)</strong> pages",
                    RegexOptions.None, RegexTimeout);
                var pageIndex = Regex.Match(response, "_currentPageIndex\":(\\d+)", RegexOptions.None, RegexTimeout);
                if (sourceRows.Length > 0 && (!pageIndex.Success
                    || int.Parse(pageIndex.Groups[1].Value, CultureInfo.InvariantCulture) != position))
                    throw new InvalidDataException("Invalid South Dakota firm source page index.");
                var total = count.Success ? int.Parse(count.Groups[1].Value, CultureInfo.InvariantCulture) : sourceRows.Length;
                var pageCount = count.Success ? int.Parse(count.Groups[2].Value, CultureInfo.InvariantCulture) : sourceRows.Length == 0 ? 0 : 1;
                if (page.ReportedRows != total || page.ReportedPages != pageCount
                    || sourceRows.Length != Math.Min(25, total - position * 25)
                    || capture.State == "Completed" && position + 1 == capture.Pages.Length
                        && pageCount > capture.Pages.Length)
                    throw new InvalidDataException("Incomplete South Dakota firm city pagination.");
                rows.AddRange(sourceRows.Select(html =>
                    new SouthDakotaFirmCityEvidence(city, position, page.Sha256, html, page.RetrievedAtUtc)));
            }
        }
        var supplement = new SouthDakotaFirmCitySupplement(acquired, completed.ToArray(), failed.ToArray(), rows.ToArray());
        if (supplement.ValidatedFirms().Count == 0) throw new InvalidDataException("No unambiguous firm licenses in city capture.");
        return supplement;
    }

    private static T ReadJson<T>(string path)
    {
        if (new FileInfo(path).Length > 8 * 1024 * 1024) throw new InvalidDataException("Firm query metadata exceeds 8 MiB.");
        using var stream = File.OpenRead(path);
        return JsonSerializer.Deserialize<T>(stream, JsonOptions) ?? throw new InvalidDataException("Missing firm query metadata.");
    }

    private static string ReadResponse(string path, string expectedHash)
    {
        using var input = File.OpenRead(path);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        var block = new byte[81920];
        int read;
        while ((read = gzip.Read(block)) > 0)
        {
            if (output.Length + read > 2 * 1024 * 1024) throw new InvalidDataException("Firm response exceeds 2 MiB.");
            output.Write(block, 0, read);
        }
        var bytes = output.ToArray();
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), expectedHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("South Dakota firm response integrity verification failed.");
        return Encoding.UTF8.GetString(bytes);
    }

    private sealed record CityOptions(string SourceUrl, DateTimeOffset RetrievedAtUtc, string[] Cities, string Sha256);
    private sealed record CityCapture(string City, string FirmNameFilter, string State, string? Error, DateTimeOffset FinishedAtUtc, CityPage[] Pages);
    private sealed record CityPage(int Index, int ReportedRows, int ReportedPages, string Sha256, string ResponseFile,
        DateTimeOffset RetrievedAtUtc, string[] RowsHtml);
}
