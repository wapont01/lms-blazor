using System.Net;
using System.Text;
using System.Text.Json;
using Lms.Application.Services;
using Lms.Web.Services;
using Xunit;

namespace Lms.Web.UITests.Tests;

public sealed class SouthDakotaBulkRosterProviderTests
{
    [Fact]
    public async Task DownloadsTwoCompletePassesAndRetainsDuplicateObservations()
    {
        using var handler = new RosterHandler();
        using var client = new HttpClient(handler);
        var provider = new SouthDakotaSdrecBulkRosterProvider(null);
        var path = Path.Combine(Path.GetTempPath(), $"sd-download-{Guid.NewGuid():N}.json");
        var byteReports = 0;
        var rowReports = new List<long>();
        try
        {
            var result = await provider.DownloadFileAsync(client, path, provider.Files[0], CancellationToken.None,
                (_, _) => byteReports++, (_, rows, _) => rowReports.Add(rows));
            var capture = SouthDakotaSdrecBulkImportService.ReadCapture(path);
            Assert.Equal(52, capture.TotalRows);
            Assert.Equal(4, capture.Pages.Length);
            Assert.Equal(2, capture.Passes);
            Assert.Equal(6, handler.Calls);
            Assert.Equal(26, capture.Pages.SelectMany(p => p.RowsHtml).Select(SouthDakotaSdrecBulkImportService.ParseRow)
                .Select(r => r.Number).Distinct().Count());
            Assert.Equal(new FileInfo(path).Length, result.Bytes);
            Assert.Equal(1, byteReports);
            Assert.Equal(new long[] { 25, 26, 51, 52 }, rowReports);
        }

        finally { File.Delete(path); }
    }

    [Fact]
    public async Task TransientNetworkFailureRetriesSameFormAndReportsFailure()
    {
        using var handler = new RosterHandler("network");
        using var client = new HttpClient(handler);
        var provider = new SouthDakotaSdrecBulkRosterProvider(null);
        var path = Path.Combine(Path.GetTempPath(), $"sd-retry-{Guid.NewGuid():N}.json");
        var updates = new List<string>();
        try
        {
            await provider.DownloadFileAsync(client, path, provider.Files[0], CancellationToken.None,
                (_, _) => { }, (message, _, _) => updates.Add(message));
            Assert.Equal(52, SouthDakotaSdrecBulkImportService.ReadCapture(path).TotalRows);
            Assert.Contains(updates, message => message.Contains("Request failed:", StringComparison.Ordinal)
                && message.Contains("attempt 2/3", StringComparison.Ordinal));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("form")]
    [InlineData("count")]
    [InlineData("page")]
    [InlineData("next")]
    [InlineData("redirect")]
    public async Task RejectsChangedSourceWithoutPublishingIncompleteCapture(string failure)
    {
        using var handler = new RosterHandler(failure);
        using var client = new HttpClient(handler);
        var provider = new SouthDakotaSdrecBulkRosterProvider(null);
        var path = Path.Combine(Path.GetTempPath(), $"sd-invalid-{Guid.NewGuid():N}.json");
        try
        {
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                provider.DownloadFileAsync(client, path, provider.Files[0], CancellationToken.None, (_, _) => { }));
            Assert.False(File.Exists(path));
        }
        finally { File.Delete(path); File.Delete(path + ".progress.json"); }
    }

    [Fact]
    public async Task ChangingTotalsAndShiftedRowsAreUnionedRatherThanDiscarded()
    {
        using var handler = new RosterHandler("growth");
        using var client = new HttpClient(handler);
        var provider = new SouthDakotaSdrecBulkRosterProvider(null);
        var path = Path.Combine(Path.GetTempPath(), $"sd-growth-{Guid.NewGuid():N}.json");
        try
        {
            await provider.DownloadFileAsync(client, path, provider.Files[0], CancellationToken.None, (_, _) => { });
            var capture = SouthDakotaSdrecBulkImportService.ReadCapture(path);
            Assert.Equal(54, capture.TotalRows);
            Assert.Equal(new[] { 26, 27, 27, 27 }, capture.Pages.Select(p => p.TotalRows));
            Assert.Equal(27, capture.Pages.SelectMany(p => p.RowsHtml).Select(SouthDakotaSdrecBulkImportService.ParseRow)
                .Select(r => r.Number).Distinct().Count());
            Assert.False(File.Exists(path + ".progress.json"));
        }
        finally { File.Delete(path); File.Delete(path + ".progress.json"); }
    }

    internal static string Row(int i) =>
        $"<tr class=\"rgRow\"><td>{i}</td><td>Person {i}</td><td>Broker Associate</td><td>Active</td><td>Pierre</td><td>SD</td><td>Office</td><td></td><td>{i}</td><td>2027</td><td>1/2/2020</td></tr>";
    internal static SouthDakotaSdrecCapture Capture() =>
        new(SouthDakotaSdrecBulkImportService.SourcePage, DateTimeOffset.UtcNow, 25, 26,
            [new(0, 26, 2, Enumerable.Range(1, 25).Select(Row).ToArray()), new(1, 26, 2, [Row(26)])]);
    internal sealed class RosterHandler(string? failure = null) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        private bool networkFailed;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (failure == "network" && !networkFailed)
            {
                networkFailed = true;
                throw new HttpRequestException("Temporary source connection closed");
            }
            Calls++;
            Assert.True(request.Headers.ConnectionClose);
            var form = """
                <input type="hidden" name="__VIEWSTATE" value="state&amp;value" />
                <input type="hidden" name="__EVENTVALIDATION" value="validation" />
                <input type="text" name="ctl00$ContentPlaceHolder1$txtName" value="" />
                <select name="ctl00$ContentPlaceHolder1$ddlCity"></select>
                <select name="ctl00$ContentPlaceHolder1$ddlLicenseType"></select>
                <input type="submit" name="ctl00$ContentPlaceHolder1$btnSearch" value="Search" />
                """;
            if (failure == "form") form = form.Replace("__VIEWSTATE", "changed", StringComparison.Ordinal);
            if (request.Method == HttpMethod.Post)
            {
                var body = await request.Content!.ReadAsStringAsync(ct);
                Assert.Contains("ctl00%24ContentPlaceHolder1%24ddlCity=", body);
                Assert.Contains("ctl00%24ContentPlaceHolder1%24ddlLicenseType=", body);
                Assert.Contains("__VIEWSTATE=state%26value", body);
                Assert.Contains("SESSION=sample", Assert.Single(request.Headers.GetValues("Cookie")));
                var next = body.Contains("next=+", StringComparison.Ordinal);
                if (Calls is 3 or 6) Assert.Contains("next=+", body);
                else Assert.Contains("ctl00%24ContentPlaceHolder1%24btnSearch=Search", body);
                var page = next ? 1 : 0;
                var count = (failure == "count" && page == 1) || (failure == "growth" && Calls >= 3) ? 27 : 26;
                form += $"_currentPageIndex\":{(failure == "page" && page == 1 ? 0 : page)}"
                    + $"><th>LicenseeID</th><strong>{count}</strong> items in <strong>2</strong> pages"
                    + string.Join("", page == 0 ? Enumerable.Range(1, 25).Select(Row)
                        : failure == "growth" ? [Row(26), Row(27)] : [Row(26)]);
                if (failure != "next") form += """<input type="submit" name="next" value=" " title="Next Page" />""";
            }
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = failure == "redirect" ? new(HttpMethod.Get, "https://example.invalid/") : request,
                Content = new StringContent(form, Encoding.UTF8, "text/html")
            };
            response.Headers.Add("Set-Cookie", "SESSION=sample; Path=/; Secure");
            return response;
        }
    }
}
