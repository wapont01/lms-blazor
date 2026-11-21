using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lms.Application.Services;
using Lms.Web.Services;
using Xunit;

namespace Lms.Web.UITests.Tests;

public sealed class SouthDakotaFirmCityCollectorTests
{
    [Fact]
    public async Task ProviderDownloadsIndividualsAndCityFirmsIntoItsOneStandardExportFile()
    {
        using var fixture = new Fixture();
        using var handler = new CombinedHandler(fixture.Handler);
        using var client = new HttpClient(handler);
        var provider = new SouthDakotaSdrecBulkRosterProvider(fixture.Root);
        var path = Path.Combine(fixture.Root, SouthDakotaSdrecBulkImportService.FileName);
        Directory.CreateDirectory(fixture.Root);
        var result = await provider.DownloadFileAsync(client, path, Assert.Single(provider.Files),
            CancellationToken.None, (_, _) => { });
        var capture = SouthDakotaSdrecBulkImportService.ReadCapture(path);
        Assert.Equal(52, capture.TotalRows);
        Assert.Equal(26, capture.FirmCities!.ToSupplement().ValidatedFirms().Count);
        Assert.Equal(new FileInfo(path).Length, result.Bytes);
        Assert.False(File.Exists(path + ".progress.json"));
    }

    private sealed class CombinedHandler : HttpMessageHandler
    {
        private readonly HttpMessageInvoker individuals = new(new SouthDakotaBulkRosterProviderTests.RosterHandler());
        private readonly HttpMessageInvoker firms;
        public CombinedHandler(HttpMessageHandler handler) => firms = new(handler, disposeHandler: false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            (request.RequestUri!.AbsoluteUri == SouthDakotaSdrecBulkImportService.SourcePage ? individuals : firms)
                .SendAsync(request, ct);
        protected override void Dispose(bool disposing)
        {
            if (disposing) { individuals.Dispose(); firms.Dispose(); }
            base.Dispose(disposing);
        }
    }

    internal static async Task<SouthDakotaFirmCityCapture> SuccessfulCaptureAsync()
    {
        using var fixture = new Fixture();
        fixture.Handler.FailCity = false;
        return await fixture.CollectAsync();
    }

    [Fact]
    public async Task CityOnlyTraversalPreservesEmptyFailuresPagesAndRetriesOnlyFailedCities()
    {
        using var fixture = new Fixture();
        var first = await fixture.CollectAsync();
        var supplement = first.ToSupplement();
        Assert.Equal(new[] { "Pierre", "Empty" }, supplement.CompletedCities);
        Assert.Equal(new[] { "Sioux Falls" }, supplement.FailedCities);
        Assert.Contains("HTTP 500", supplement.CityFailures!["Sioux Falls"]);
        Assert.Equal(26, supplement.ValidatedFirms().Count);
        Assert.Equal(2, first.Queries[0].Pages.Length);
        Assert.Empty(first.Queries[1].Pages.SelectMany((p, index) =>
            SouthDakotaFirmCityCapture.ParsePage(p.Read(), "Empty", index).RowsHtml));
        Assert.Contains("linc", first.Queries[2].ErrorResponse!.Read());
        var queries = fixture.Handler.Posts.ToDictionary(p => p.Key, p => p.Value);
        fixture.Handler.FailCity = false;
        var retry = await fixture.CollectAsync();
        Assert.Equal(queries["Pierre"], fixture.Handler.Posts["Pierre"]);
        Assert.Equal(queries["Empty"], fixture.Handler.Posts["Empty"]);
        Assert.Equal(queries["Sioux Falls"] + 1, fixture.Handler.Posts["Sioux Falls"]);
        Assert.Empty(retry.ToSupplement().FailedCities);
        Assert.Equal(first.Queries[0], retry.Queries[0] with { Pages = first.Queries[0].Pages });
        Assert.Equal(first.Queries[0].Pages[0].RetrievedAtUtc, retry.Queries[0].Pages[0].RetrievedAtUtc);
        Assert.Contains(fixture.Messages, message => message.Contains("Resuming 2 verified city", StringComparison.Ordinal));
        // All-success checkpoints are not represented as a fresh acquisition on a later run.
        await fixture.CollectAsync();
        Assert.True(fixture.Handler.Posts["Pierre"] > queries["Pierre"]);
    }

    [Theory]
    [InlineData("selected")]
    [InlineData("name")]
    [InlineData("schema")]
    [InlineData("empty")]
    [InlineData("page")]
    [InlineData("next")]
    public async Task ChangedSchemaOrPaginationFailsWithoutClaimingCompleteCoverage(string mode)
    {
        using var fixture = new Fixture();
        fixture.Handler.Mode = mode;
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.CollectAsync());
        Assert.Empty(Directory.GetFiles(fixture.Root, "completed.json", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExpiredOrChangedCityListStartsNewRunWithoutDeletingEvidence(bool changed)
    {
        using var fixture = new Fixture();
        await fixture.CollectAsync();
        var path = Path.Combine(fixture.Root, "checkpoint.json");
        var saved = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        var run = saved["RunId"]!.GetValue<string>();
        if (changed) fixture.Handler.AddCity = true;
        else
        {
            saved["Capture"]!["StartedAtUtc"] = DateTimeOffset.UtcNow.AddDays(-2);
            await File.WriteAllTextAsync(path, saved.ToJsonString());
        }
        var before = fixture.Handler.Posts["Pierre"];
        await fixture.CollectAsync();
        var next = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        Assert.NotEqual(run, next["RunId"]!.GetValue<string>());
        Assert.True(Directory.Exists(Path.Combine(fixture.Root, run)));
        Assert.True(fixture.Handler.Posts["Pierre"] > before);
    }

    [Fact]
    public async Task TamperedSavedResponseIsRejectedRatherThanTrustedOrSilentlyReplaced()
    {
        using var fixture = new Fixture();
        await fixture.CollectAsync();
        var file = Directory.GetFiles(fixture.Root, "0000.json", SearchOption.AllDirectories).Single();
        var saved = JsonNode.Parse(await File.ReadAllTextAsync(file))!;
        saved["Pages"]![0]!["Sha256"] = new string('0', 64);
        await File.WriteAllTextAsync(file, saved.ToJsonString());
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.CollectAsync());
        Assert.Equal(2, fixture.Handler.Posts["Pierre"]);
    }

    [Fact]
    public async Task CancelledTraversalResumesOnlyCompletedVerifiedCities()
    {
        using var fixture = new Fixture();
        using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.CollectAsync(cancellation.Token,
            (_, completed, _) => { if (completed >= 2) cancellation.Cancel(); }));
        var saved = Directory.GetFiles(fixture.Root, "*.json", SearchOption.AllDirectories)
            .Where(p => Path.GetFileName(p) != "checkpoint.json")
            .Select(p => JsonSerializer.Deserialize<SouthDakotaFirmCityQuery>(File.ReadAllText(p))!)
            .Where(q => q.Error is null).ToArray();
        Assert.NotEmpty(saved);
        var previous = fixture.Handler.Posts.ToDictionary(p => p.Key, p => p.Value);
        await fixture.CollectAsync();
        foreach (var query in saved) Assert.Equal(previous[query.City], fixture.Handler.Posts[query.City]);
    }

    [Fact]
    public async Task SourceRateLimitAbortsWithDeadlineAndRetainsErrorResponse()
    {
        using var fixture = new Fixture();
        fixture.Handler.Mode = "rate";
        var error = await Assert.ThrowsAnyAsync<BulkRosterSourceException>(() => fixture.CollectAsync());
        Assert.Equal(HttpStatusCode.TooManyRequests, error.StatusCode);
        Assert.True(error.RetryAfterUtc > DateTimeOffset.UtcNow.AddHours(1));
        var files = Directory.GetFiles(fixture.Root, "*.json", SearchOption.AllDirectories)
            .Where(p => Path.GetFileName(p) != "checkpoint.json");
        Assert.Contains(files, p => File.ReadAllText(p).Contains("GzipBase64", StringComparison.Ordinal));
    }

    [Fact]
    public async Task BundledCaptureValidatesForStandardFileExportAndReimport()
    {
        using var fixture = new Fixture();
        var cities = await fixture.CollectAsync();
        var capture = SouthDakotaBulkRosterProviderTests.Capture() with { FirmCities = cities };
        var path = Path.Combine(fixture.Root, SouthDakotaSdrecBulkImportService.FileName);
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(capture));
        var reread = SouthDakotaSdrecBulkImportService.ReadCapture(path);
        Assert.Equal(cities.ToSupplement().Hash, reread.FirmCities!.ToSupplement().Hash);
        var changed = reread with { FirmCities = cities with { Queries = cities.Queries[..^1] } };
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(changed));
        Assert.Throws<InvalidDataException>(() => SouthDakotaSdrecBulkImportService.ReadCapture(path));
    }

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), $"sd-city-app-{Guid.NewGuid():N}");
        public Handler Handler { get; } = new();
        private readonly HttpClient client;
        public List<string> Messages { get; } = [];
        public Fixture() => client = new HttpClient(Handler);
        public Task<SouthDakotaFirmCityCapture> CollectAsync(CancellationToken ct = default,
            Action<string, long, long?>? report = null) =>
            new SouthDakotaFirmCityCollector(Root).CollectAsync(client, ct, (message, completed, total) =>
            {
                Messages.Add(message);
                report?.Invoke(message, completed, total);
            });
        public void Dispose()
        {
            client.Dispose();
            if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
        }
    }

    private sealed class Handler : HttpMessageHandler
    {
        public ConcurrentDictionary<string, int> Posts { get; } = new(StringComparer.Ordinal);
        public bool FailCity { get; set; } = true;
        public bool AddCity { get; set; }
        public string? Mode { get; set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Assert.Equal(SouthDakotaSdrecBulkImportService.FirmSourcePage, request.RequestUri!.AbsoluteUri);
            Assert.True(request.Headers.ConnectionClose);
            var city = "";
            var next = false;
            if (request.Method == HttpMethod.Post)
            {
                var fields = (await request.Content!.ReadAsStringAsync(ct)).Split('&')
                    .Select(pair => pair.Split('=', 2)).ToDictionary(pair => WebUtility.UrlDecode(pair[0]),
                        pair => WebUtility.UrlDecode(pair[1]));
                Assert.Equal("", fields["ctl00$ContentPlaceHolder1$txtFirmName"]);
                Assert.Equal("state&value", fields["__VIEWSTATE"]);
                Assert.Contains("SESSION=sample", Assert.Single(request.Headers.GetValues("Cookie")));
                city = fields["ctl00$ContentPlaceHolder1$ddlCity"];
                next = fields.ContainsKey("next");
                if (!next) Assert.Equal("Search ", fields["ctl00$ContentPlaceHolder1$btnSearch"]);
                Posts.AddOrUpdate(city, 1, (_, count) => count + 1);
                if (city == "Sioux Falls" && FailCity || Mode == "rate")
                {
                    var error = new HttpResponseMessage(Mode == "rate" ? HttpStatusCode.TooManyRequests : HttpStatusCode.InternalServerError)
                    {
                        RequestMessage = request, Content = new StringContent("Conversion failed for nvarchar 'linc'.")
                    };
                    if (Mode == "rate") error.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromHours(2));
                    return error;
                }
            }
            var html = Form(Mode == "selected" ? "Wrong City" : city);
            if (city.Length > 0)
            {
                var page = next ? 1 : 0;
                var rows = city == "Empty" || city == "Extra" ? 0 : city == "Pierre" ? next ? 1 : 25 : 1;
                html += $"<th>{(Mode == "schema" ? "Changed" : "FirmNum")}</th>_currentPageIndex\":{(Mode == "page" && next ? 0 : page)}";
                if (city == "Pierre") html += "<strong>26</strong> items in <strong>2</strong> pages";
                if (rows == 0 && Mode != "empty") html += "<tr class=\"rgNoRecords\"></tr>";
                for (var index = 0; index < rows; index++)
                {
                    var number = (next ? 26 : index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
                    html += $"<tr class=\"rgRow\"><td>{number}</td><td>Firm {number}</td><td>1 Main</td><td>{city}</td>"
                        + $"<td>SD</td><td></td><td>{number}</td><td>2027</td><td>1/2/2020</td></tr>";
                }
                if (city == "Pierre" && !next && Mode != "next")
                    html += "<input type=\"submit\" name=\"next\" title=\"Next Page\" value=\" \" />";
            }
            if (Mode == "name") html = html.Replace("maxlength=\"50\"", "value=\"Unwanted name\"", StringComparison.Ordinal);
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request, Content = new StringContent(html, Encoding.UTF8, "text/html")
            };
            response.Headers.Add("Set-Cookie", "SESSION=sample; Path=/; Secure");
            return response;
        }

        private string Form(string city)
        {
            var options = new[] { "", "Pierre", "Empty", "Sioux Falls" }.Concat(AddCity ? ["Extra"] : [])
                .Select(value => $"<option {(value == city ? "selected=\"selected\"" : "")} value=\"{value}\">{value}</option>");
            if (city == "Wrong City") options = options.Append("<option selected=\"selected\" value=\"Wrong City\">Wrong City</option>");
            return "<input type=\"hidden\" name=\"__VIEWSTATE\" value=\"state&amp;value\" />"
                + "<input type=\"hidden\" name=\"__EVENTVALIDATION\" value=\"validation\" />"
                + "<input name=\"ctl00$ContentPlaceHolder1$txtFirmName\" type=\"text\" maxlength=\"50\" />"
                + "<select name=\"ctl00$ContentPlaceHolder1$ddlCity\">" + string.Join("", options) + "</select>";
        }
    }
}
