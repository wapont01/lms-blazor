using System.Net;
using System.Text;
using System.Text.Json;
using Lms.Application.Data;
using Lms.Application.Services;
using Lms.Domain.Entities;
using Lms.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lms.Web.UITests.Tests;

public sealed class NorthDakotaRosterDownloaderTests
{
    [Fact]
    public async Task AutomaticCollectionHoldsLargeDropAndIdenticalRetryCannotPublishIt()
    {
        await using var fixture = await FloridaBulkTestFixture.CreateAsync(false);
        Guid baselineId;
        await using (var scope = fixture.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var baseline = new RegulatoryDataSnapshot
            {
                State = "North Dakota", ParserVersion = NorthDakotaNdrecBulkImportService.ParserVersion,
                SourceName = "Previous complete roster", Status = RegulatorySnapshotStatuses.Approved,
                ActivatedAtUtc = DateTime.UtcNow
            };
            baselineId = baseline.Id;
            db.RegulatoryDataSnapshots.Add(baseline);
            db.RegulatoryLicensees.AddRange(Enumerable.Range(1, 24).Select(i => new RegulatoryLicensee
            {
                Snapshot = baseline, State = "North Dakota", LicenseNumber = i.ToString(), Name = $"Licensee {i}"
            }));
            await db.SaveChangesAsync();
        }
        using var handler = new DirectoryHandler();
        await using var collection = fixture.NewNorthDakotaCollection(handler);

        await collection.CollectAsync();

        var held = await collection.GetStatusAsync();
        Assert.Equal("NeedsReview", held.State);
        Assert.Equal(baselineId, held.SnapshotId);
        Assert.Contains("12.5%", held.ReviewMessage);
        await collection.CollectAsync();
        var retry = await collection.GetStatusAsync();
        Assert.Equal("NeedsReview", retry.State);
        await using var finalScope = fixture.Services.CreateAsyncScope();
        var finalDb = finalScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.Equal(baselineId, (await RegulatoryRoster.Published(finalDb.RegulatoryDataSnapshots).FirstAsync()).Id);
        Assert.All(await finalDb.RegulatoryDataSnapshots.Where(s => s.Id != baselineId).ToListAsync(),
            snapshot => Assert.Equal(RegulatorySnapshotStatuses.PendingReview, snapshot.Status));
    }

    [Fact]
    public async Task AutoCollectionArchivesValidatesAndPublishesWithoutASeparateCaptureScript()
    {
        await using var fixture = await FloridaBulkTestFixture.CreateAsync(false);
        using var handler = new DirectoryHandler();
        await using var collection = fixture.NewNorthDakotaCollection(handler);

        await collection.CollectAsync();

        var status = await collection.GetStatusAsync();
        Assert.Equal("Completed", status.State);
        Assert.Equal(21, Assert.Single(status.Files).Rows);
        Assert.Equal("Downloaded and validated", status.Files[0].State);
        Assert.NotNull(await collection.GetExportPathAsync("manifest.json"));
        Assert.NotNull(await collection.GetExportPathAsync(NorthDakotaNdrecBulkImportService.FileName));
        await using var scope = fixture.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.Equal(status.SnapshotId, (await RegulatoryRoster.Published(db.RegulatoryDataSnapshots).SingleAsync()).Id);
        Assert.Equal(21, await db.RegulatorySourceRecords.CountAsync());
        Assert.Equal(21, await db.RegulatoryLicensees.CountAsync());
        Assert.Equal(21, await db.RegulatoryFirmLicenseeAffiliations.CountAsync());
    }

    [Fact]
    public async Task InvalidAutomaticCaptureRetainsTheLastPublishedRosterAndArchive()
    {
        await using var fixture = await FloridaBulkTestFixture.CreateAsync(false);
        using var handler = new DirectoryHandler();
        await using var collection = fixture.NewNorthDakotaCollection(handler);
        await collection.CollectAsync();
        var completed = await collection.GetStatusAsync();
        var export = await collection.GetExportPathAsync(NorthDakotaNdrecBulkImportService.FileName);
        handler.Fault = "detail";

        await Assert.ThrowsAsync<InvalidDataException>(() => collection.CollectAsync());

        var failed = await collection.GetStatusAsync();
        Assert.Equal("Failed", failed.State);
        Assert.Equal(completed.SnapshotId, failed.SnapshotId);
        Assert.Equal(export, await collection.GetExportPathAsync(NorthDakotaNdrecBulkImportService.FileName));
        await using var scope = fixture.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.Equal(1, await db.RegulatoryDataSnapshots.CountAsync());
        Assert.Equal(21, await db.RegulatoryLicensees.CountAsync());
    }

    [Fact]
    public async Task DownloadsEveryPageAndDetailWithCookiesAndRechecksResults()
    {
        using var fixture = new Fixture();
        using var handler = new DirectoryHandler();
        using var client = new HttpClient(handler);
        var updates = new List<(string Phase, long Rows, long? Total)>();
        var provider = fixture.Provider;

        var result = await provider.DownloadFileAsync(client, fixture.Output, provider.Files[0], CancellationToken.None,
            (_, _) => { }, (phase, rows, total) => updates.Add((phase, rows, total)));

        Assert.Equal(21, NorthDakotaNdrecBulkImportService.CheckFile(fixture.Output));
        Assert.Equal(new FileInfo(fixture.Output).Length, result.Bytes);
        Assert.Equal(21, handler.DetailCalls.Count);
        Assert.Equal(5, handler.ResultCalls);
        Assert.Contains(updates, update => update.Phase == "Retrieving license details" && update.Rows == 21 && update.Total == 21);
        Assert.False(File.Exists(fixture.Checkpoint));
        var capture = JsonSerializer.Deserialize<NorthDakotaNdrecCapture>(await File.ReadAllTextAsync(fixture.Output))!;
        Assert.Equal("MN", capture.Records[0].AddressState);
        Assert.Equal("Inactive", capture.Records[20].Status);
        Assert.Equal("1 Main St Fargo, ND 58102", capture.Records[0].Address);
    }

    [Fact]
    public async Task FailedRunResumesDetailsOnlyAfterFreshResultIdentityVerification()
    {
        using var fixture = new Fixture();
        using (var handler = new DirectoryHandler { FailDetail = 2 })
        using (var client = new HttpClient(handler))
        {
            await Assert.ThrowsAsync<HttpRequestException>(() => fixture.Provider.DownloadFileAsync(client,
                fixture.Output, fixture.Provider.Files[0], CancellationToken.None, (_, _) => { }));
        }
        Assert.False(File.Exists(fixture.Output));
        var saved = JsonSerializer.Deserialize<NorthDakotaNdrecBulkRosterProvider.Checkpoint>(
            await File.ReadAllTextAsync(fixture.Checkpoint))!;
        Assert.Equal(2, saved.Details.Count);
        saved.Details.RemoveAt(1);
        await File.WriteAllTextAsync(fixture.Checkpoint, JsonSerializer.Serialize(saved));

        using var resumedHandler = new DirectoryHandler();
        using var resumedClient = new HttpClient(resumedHandler);
        var restarted = new NorthDakotaNdrecBulkRosterProvider(fixture.Checkpoint);
        await restarted.DownloadFileAsync(resumedClient, fixture.Output, restarted.Files[0], CancellationToken.None, (_, _) => { });

        Assert.Equal(20, resumedHandler.DetailCalls.Count);
        Assert.DoesNotContain(0, resumedHandler.DetailCalls);
        Assert.Contains(1, resumedHandler.DetailCalls);
        Assert.Equal(21, NorthDakotaNdrecBulkImportService.CheckFile(fixture.Output));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChangedOrExpiredCheckpointIsNotReused(bool changed)
    {
        using var fixture = new Fixture();
        using (var handler = new DirectoryHandler { FailDetail = 2 })
        using (var client = new HttpClient(handler))
            await Assert.ThrowsAsync<HttpRequestException>(() => fixture.Provider.DownloadFileAsync(client,
                fixture.Output, fixture.Provider.Files[0], CancellationToken.None, (_, _) => { }));
        if (!changed)
        {
            var checkpoint = JsonSerializer.Deserialize<NorthDakotaNdrecBulkRosterProvider.Checkpoint>(
                await File.ReadAllTextAsync(fixture.Checkpoint))!;
            await File.WriteAllTextAsync(fixture.Checkpoint, JsonSerializer.Serialize(checkpoint with
            {
                AcquiredAtUtc = DateTimeOffset.UtcNow.AddDays(-2)
            }));
        }
        using var resumedHandler = new DirectoryHandler { Changed = changed };
        using var resumedClient = new HttpClient(resumedHandler);
        await fixture.Provider.DownloadFileAsync(resumedClient, fixture.Output, fixture.Provider.Files[0],
            CancellationToken.None, (_, _) => { });
        Assert.Equal(21, resumedHandler.DetailCalls.Count);
    }

    [Theory]
    [InlineData("page")]
    [InlineData("detail")]
    [InlineData("drift")]
    [InlineData("redirect")]
    public async Task RejectsMissingPagesWrongDetailsDriftAndExternalRedirects(string fault)
    {
        using var fixture = new Fixture();
        using var handler = new DirectoryHandler { Fault = fault };
        using var client = new HttpClient(handler);
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Provider.DownloadFileAsync(client,
            fixture.Output, fixture.Provider.Files[0], CancellationToken.None, (_, _) => { }));
        Assert.False(File.Exists(fixture.Output));
    }

    [Fact]
    public async Task ReportsPermanentRedirectLocationWithoutFollowingIt()
    {
        using var fixture = new Fixture();
        using var handler = new DirectoryHandler { Fault = "moved" };
        using var client = new HttpClient(handler);

        var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            fixture.Provider.DownloadFileAsync(client, fixture.Output, fixture.Provider.Files[0],
                CancellationToken.None, (_, _) => { }));

        Assert.Equal(HttpStatusCode.MovedPermanently, error.StatusCode);
        Assert.Contains("/directory/", error.Message);
        Assert.Contains("/directory-v2/", error.Message);
        Assert.Equal(0, handler.ResultCalls);
        Assert.False(File.Exists(fixture.Output));
    }

    [Theory]
    [InlineData("detail")]
    [InlineData("bad-detail-date")]
    public async Task CampaignRetainsSparseCheckpointAndRevalidatesBeforeResumingGap(string fault)
    {
        using var fixture = new Fixture();
        using var bad = new DirectoryHandler { Fault = fault };
        using var client = new HttpClient(bad);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Provider.DownloadFileAsync(
            client, fixture.Output, fixture.Provider.Files[0], default, (_, _) => { }));
        Assert.Contains("1 unresolved", error.Message);
        // Three bounded attempts in the main pass plus three in the end-of-run retry pass.
        Assert.Equal(6, bad.DetailCalls.Count(index => index == 0));
        Assert.Contains(20, bad.DetailCalls);
        Assert.False(File.Exists(fixture.Output));
        var checkpoint = JsonSerializer.Deserialize<NorthDakotaNdrecBulkRosterProvider.Checkpoint>(
            await File.ReadAllTextAsync(fixture.Checkpoint))!;
        Assert.Equal(Enumerable.Range(1, 20), checkpoint.Details.Select(detail => detail.Index));
        var gap = Assert.Single(Directory.GetFiles(fixture.Checkpoint + ".unresolved", "*.json"));

        using var good = new DirectoryHandler();
        using var resumed = new HttpClient(good);
        await fixture.Provider.DownloadFileAsync(resumed, fixture.Output, fixture.Provider.Files[0], default, (_, _) => { });
        Assert.Equal(new[] { 0 }, good.DetailCalls);
        Assert.Equal(21, NorthDakotaNdrecBulkImportService.CheckFile(fixture.Output));
        Assert.False(File.Exists(gap));
    }

    [Fact]
    public async Task RetriesTransientRequestAndReportsRetryWithoutRestartingDetails()
    {
        using var fixture = new Fixture();
        using var handler = new DirectoryHandler { TransientFailure = true };
        using var client = new HttpClient(handler);
        var phases = new List<string>();
        await fixture.Provider.DownloadFileAsync(client, fixture.Output, fixture.Provider.Files[0],
            CancellationToken.None, (_, _) => { }, (phase, _, _) => phases.Add(phase));
        Assert.Equal(2, handler.DetailCalls.Count(index => index == 2));
        Assert.Contains(phases, phase => phase.Contains("Request failed:") && phase.Contains("attempt 2/3"));
    }

    [Fact]
    public async Task CancellationSavesCheckpointWithoutPublishingPartialFile()
    {
        using var fixture = new Fixture();
        using var cancellation = new CancellationTokenSource();
        using var handler = new DirectoryHandler();
        using var client = new HttpClient(handler);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Provider.DownloadFileAsync(client,
            fixture.Output, fixture.Provider.Files[0], cancellation.Token, (_, _) => { },
            (phase, rows, _) => { if (phase == "Retrieving license details" && rows == 2) cancellation.Cancel(); }));
        Assert.False(File.Exists(fixture.Output));
        var checkpoint = JsonSerializer.Deserialize<NorthDakotaNdrecBulkRosterProvider.Checkpoint>(
            await File.ReadAllTextAsync(fixture.Checkpoint))!;
        Assert.Equal(2, checkpoint.Details.Count);
        Assert.Equal(2, checkpoint.CombinedFingerprints!.Count);
        Assert.All(checkpoint.CombinedFingerprints.Values, fingerprint =>
            Assert.Equal(64, fingerprint.Length));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "ndrec-downloader-" + Guid.NewGuid().ToString("N"));
        public string Output => Path.Combine(root, NorthDakotaNdrecBulkImportService.FileName);
        public string Checkpoint => Path.Combine(root, "checkpoint.json");
        public NorthDakotaNdrecBulkRosterProvider Provider => new(Checkpoint);
        public Fixture() => Directory.CreateDirectory(root);
        public void Dispose() => Directory.Delete(root, true);
    }

    private sealed class DirectoryHandler : HttpMessageHandler
    {
        public int? FailDetail { get; init; }
        public string? Fault { get; set; }
        public bool Changed { get; init; }
        public bool TransientFailure { get; set; }
        public int ResultCalls { get; private set; }
        public List<int> DetailCalls { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = await RespondAsync(request, ct);
            response.RequestMessage = request;
            return response;
        }

        private async Task<HttpResponseMessage> RespondAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("services.realestatend.org", request.RequestUri!.Host);
            var path = request.RequestUri.AbsolutePath;
            if (path == "/directory/")
            {
                var response = Html("<html>Directory</html>");
                if (Fault == "moved")
                {
                    response.StatusCode = HttpStatusCode.MovedPermanently;
                    response.Headers.Location = new Uri("/directory-v2/", UriKind.Relative);
                    return response;
                }
                response.Headers.Add("Set-Cookie", "session=example; path=/; secure");
                return response;
            }
            Assert.Contains("session=example", request.Headers.GetValues("Cookie"));
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            if (path == "/directory/index.asp")
            {
                Assert.Contains("inputLastName=%25%25", body);
                Assert.Contains("inputState=&", body);
                var response = new HttpResponseMessage(HttpStatusCode.Found);
                response.Headers.Location = new Uri(Fault == "redirect" ? "https://example.com/" : "/directory/results/", UriKind.RelativeOrAbsolute);
                return response;
            }
            if (path == "/directory/results/")
            {
                ResultCalls++;
                var number = body == "start=2" ? 2 : 1;
                var count = number == 1 ? 20 : 1;
                if (Fault == "page" && number == 2) count = 0;
                var table = "<table><tr><th>Name</th><th>License Type</th><th>License #</th><th>Company</th><th>Firm #</th><th>City</th><th>State</th></tr>";
                for (var i = 0; i < count; i++)
                {
                    var index = (number - 1) * 20 + i;
                    var name = Changed || Fault == "drift" && ResultCalls >= 4 ? "Changed" : "Example";
                    table += $"<tr><td><a href=\"javascript:details('{index}');\">{name} {index}</a></td><td>Salesperson</td><td>{index + 100}</td><td>Realty &amp; Co</td><td>456</td><td>Fargo</td><td>MN</td></tr>";
                }
                return Html(table + $"</table>Page {number} of 2");
            }
            Assert.Equal("/directory/details/", path);
            var row = int.Parse(body.Split('=')[1]);
            DetailCalls.Add(row);
            if (row == FailDetail) return new HttpResponseMessage(HttpStatusCode.BadRequest);
            if (row == 2 && TransientFailure)
            {
                TransientFailure = false;
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }
            var license = Fault == "detail" && row == 0 ? 99999 : row + 100;
            var expiration = Fault == "bad-detail-date" && row == 0 ? "invalid" : "12/31/2026";
            return Html("<table><tr><td>1 Main St<br>Fargo, ND 58102</td><td>Phone</td></tr></table>"
                + "<table><tr><th>License #</th><th>Status</th><th>Date Issued</th><th>Expiration Date</th></tr>"
                + $"<tr><td>{license}</td><td>{(row == 20 ? "Inactive" : "Active")}</td><td>1/2/2020</td><td>{expiration}</td></tr></table>");
        }
        private static HttpResponseMessage Html(string html) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(html, Encoding.UTF8, "text/html")
        };
    }
}
