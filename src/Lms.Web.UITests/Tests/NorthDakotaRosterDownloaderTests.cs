using System.Net;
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
        var session = new DirectorySession();
        await using var collection = fixture.NewNorthDakotaCollection(session);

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
        await using var collection = fixture.NewNorthDakotaCollection(new DirectorySession());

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
        Assert.Equal(0, fixture.Handler.Calls);
    }

    [Fact]
    public async Task InvalidAutomaticCaptureRetainsTheLastPublishedRosterAndArchive()
    {
        await using var fixture = await FloridaBulkTestFixture.CreateAsync(false);
        var session = new DirectorySession();
        await using var collection = fixture.NewNorthDakotaCollection(session);
        await collection.CollectAsync();
        var completed = await collection.GetStatusAsync();
        var export = await collection.GetExportPathAsync(NorthDakotaNdrecBulkImportService.FileName);
        session.Fault = "page";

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
    public async Task WaitsForVerificationThenReadsEveryPageAndDetailAndRechecksResults()
    {
        using var fixture = new Fixture();
        var session = new DirectorySession();
        var updates = new List<(string Phase, long Rows, long? Total)>();

        var result = await fixture.Download(session, (phase, rows, total) => updates.Add((phase, rows, total)));

        Assert.Equal(21, NorthDakotaNdrecBulkImportService.CheckFile(fixture.Output));
        Assert.Equal(new FileInfo(fixture.Output).Length, result.Bytes);
        Assert.Equal(1, session.SearchCalls);
        Assert.Equal(21, session.DetailCalls.Count);
        Assert.Equal(4, session.PageCalls);
        Assert.True(BulkRosterHumanVerification.IsRequiredMessage(updates[1].Phase));
        Assert.Contains(updates, update => update.Phase == "Retrieving license details" && update.Rows == 21 && update.Total == 21);
        Assert.False(File.Exists(fixture.Checkpoint));
        var types = JsonSerializer.Deserialize<CollectorTypeTotals>(await File.ReadAllTextAsync(
            ScrapingCollectorKit.TypeTotalsPath(Path.GetDirectoryName(fixture.Checkpoint)!)))!;
        Assert.Equal(21, types.Totals.Values.Sum());
        Assert.Equal(21, types.Collected!.Values.Sum());
        Assert.All(types.Totals, total => Assert.Equal(total.Value, types.Collected[total.Key]));
        var capture = JsonSerializer.Deserialize<NorthDakotaNdrecCapture>(await File.ReadAllTextAsync(fixture.Output))!;
        var first = capture.Records[0];
        Assert.Equal("MN", first.AddressState);
        Assert.Equal("Realty & Co", first.Company);
        Assert.Equal("Inactive", capture.Records[20].Status);
        Assert.Equal("1 Main St Fargo, ND 58102", first.Address);
        Assert.Equal("01/02/2020", first.IssuedDate);
        Assert.Equal("12/31/2026", first.ExpirationDate);
        Assert.Equal("701-555-0100", first.Phone);
        Assert.Equal("agent@example.test", first.Email);
        Assert.Null(first.Dba);
    }

    [Fact]
    public async Task ExpiredVerificationAsksAgainAndResumesWithoutRefetchingSavedDetails()
    {
        using var fixture = new Fixture();
        var session = new DirectorySession { ExpireAtDetail = 5 };
        var phases = new List<string>();

        await fixture.Download(session, (phase, _, _) => phases.Add(phase));

        Assert.Equal(2, session.SearchCalls);
        Assert.Equal(2, session.DetailCalls.Count(index => index == 5));
        Assert.Equal(1, session.DetailCalls.Count(index => index == 4));
        Assert.Equal(2, phases.Count(BulkRosterHumanVerification.IsRequiredMessage));
        Assert.Contains(phases, phase => phase.StartsWith("Verification accepted; resuming"));
        Assert.Equal(21, NorthDakotaNdrecBulkImportService.CheckFile(fixture.Output));
    }

    [Fact]
    public async Task ReverificationWithDifferentTotalRejectsTheCampaign()
    {
        using var fixture = new Fixture();
        var session = new DirectorySession { ExpireAtDetail = 5, TotalAfterReverification = 22 };

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Download(session));

        Assert.Contains("total changed", error.Message);
        Assert.False(File.Exists(fixture.Output));
    }

    [Fact]
    public async Task FailedRunResumesDetailsOnlyAfterFreshResultIdentityVerification()
    {
        using var fixture = new Fixture();
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            fixture.Download(new DirectorySession { FailDetail = 2 }));
        Assert.False(File.Exists(fixture.Output));
        var saved = JsonSerializer.Deserialize<NorthDakotaNdrecBulkRosterProvider.Checkpoint>(
            await File.ReadAllTextAsync(fixture.Checkpoint))!;
        Assert.Equal(2, saved.Details.Count);
        saved.Details.RemoveAt(1);
        await File.WriteAllTextAsync(fixture.Checkpoint, JsonSerializer.Serialize(saved));

        var resumed = new DirectorySession();
        await fixture.Download(resumed);

        Assert.Equal(20, resumed.DetailCalls.Count);
        Assert.DoesNotContain(0, resumed.DetailCalls);
        Assert.Contains(1, resumed.DetailCalls);
        Assert.Equal(21, NorthDakotaNdrecBulkImportService.CheckFile(fixture.Output));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChangedOrExpiredCheckpointIsNotReused(bool changed)
    {
        using var fixture = new Fixture();
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            fixture.Download(new DirectorySession { FailDetail = 2 }));
        if (!changed)
        {
            var checkpoint = JsonSerializer.Deserialize<NorthDakotaNdrecBulkRosterProvider.Checkpoint>(
                await File.ReadAllTextAsync(fixture.Checkpoint))!;
            await File.WriteAllTextAsync(fixture.Checkpoint, JsonSerializer.Serialize(checkpoint with
            {
                AcquiredAtUtc = DateTimeOffset.UtcNow.AddDays(-2)
            }));
        }
        var resumed = new DirectorySession { Changed = changed };
        await fixture.Download(resumed);
        Assert.Equal(21, resumed.DetailCalls.Count);
    }

    [Theory]
    [InlineData("page")]
    [InlineData("drift")]
    [InlineData("type")]
    public async Task RejectsMissingPagesDriftAndUnsupportedLicenseTypes(string fault)
    {
        using var fixture = new Fixture();
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Download(new DirectorySession { Fault = fault }));
        Assert.False(File.Exists(fixture.Output));
    }

    [Theory]
    [InlineData("detail")]
    [InlineData("bad-detail-date")]
    public async Task CampaignRetainsSparseCheckpointAndRevalidatesBeforeResumingGap(string fault)
    {
        using var fixture = new Fixture();
        var bad = new DirectorySession { Fault = fault };
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Download(bad));
        Assert.Contains("1 unresolved", error.Message);
        // Three bounded attempts in the main pass plus three in the end-of-run retry pass; a license mismatch also
        // retries the same record after reloading its results page.
        Assert.Equal(fault == "detail" ? 12 : 6, bad.DetailCalls.Count(index => index == 0));
        Assert.Contains(20, bad.DetailCalls);
        Assert.False(File.Exists(fixture.Output));
        var checkpoint = JsonSerializer.Deserialize<NorthDakotaNdrecBulkRosterProvider.Checkpoint>(
            await File.ReadAllTextAsync(fixture.Checkpoint))!;
        Assert.Equal(Enumerable.Range(1, 20), checkpoint.Details.Select(detail => detail.Index));
        var gap = Assert.Single(Directory.GetFiles(fixture.Checkpoint + ".unresolved", "*.json"));

        var good = new DirectorySession();
        await fixture.Download(good);
        Assert.Equal(new[] { 0 }, good.DetailCalls);
        Assert.Equal(21, NorthDakotaNdrecBulkImportService.CheckFile(fixture.Output));
        Assert.False(File.Exists(gap));
    }

    [Fact]
    public async Task EmptyDetailAnswerMeansExpiredSearchSessionAndAsksForVerificationInsteadOfDeferring()
    {
        using var fixture = new Fixture();
        var session = new DirectorySession { EmptyAtDetail = 7 };
        await fixture.Download(session);
        Assert.Equal(2, session.SearchCalls);
        Assert.Equal(2, session.DetailCalls.Count(index => index == 7));
        var gaps = fixture.Checkpoint + ".unresolved";
        Assert.False(Directory.Exists(gaps) && Directory.GetFiles(gaps, "*.json").Length > 0);
    }

    [Fact]
    public async Task UsesResultPositionWhenListedRecordNumbersSkipAheadOnLaterPages()
    {
        using var fixture = new Fixture();
        var session = new DirectorySession { SkippedRecordNumbers = true };
        await fixture.Download(session);
        Assert.Equal(Enumerable.Range(0, 21), session.DetailCalls);
    }

    [Fact]
    public async Task RetriesTransientRequestAndReportsRetryWithoutRestartingDetails()
    {
        using var fixture = new Fixture();
        var session = new DirectorySession { TransientFailure = true };
        var phases = new List<string>();
        await fixture.Download(session, (phase, _, _) => phases.Add(phase));
        Assert.Equal(2, session.DetailCalls.Count(index => index == 2));
        Assert.Contains(phases, phase => phase.Contains("Request failed:") && phase.Contains("attempt 2/3"));
    }

    [Fact]
    public async Task CancellationSavesCheckpointWithoutPublishingPartialFile()
    {
        using var fixture = new Fixture();
        using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Download(new DirectorySession(),
            (phase, rows, _) => { if (phase == "Retrieving license details" && rows == 2) cancellation.Cancel(); },
            cancellation.Token));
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
        public Fixture() => Directory.CreateDirectory(root);

        public async Task<BulkRosterDownloadResult> Download(DirectorySession session,
            Action<string, long, long?>? report = null, CancellationToken ct = default)
        {
            var provider = new NorthDakotaNdrecBulkRosterProvider(Checkpoint, sessions: _ =>
                Task.FromResult<INorthDakotaNdrecSession>(session));
            using var client = new HttpClient();
            return await provider.DownloadFileAsync(client, Output, provider.Files[0], ct, (_, _) => { },
                report ?? ((_, _, _) => { }));
        }

        public void Dispose() => Directory.Delete(root, true);
    }

    private sealed class DirectorySession : INorthDakotaNdrecSession
    {
        public int? FailDetail { get; init; }
        public int? ExpireAtDetail { get; set; }
        public int? TotalAfterReverification { get; init; }
        public string? Fault { get; set; }
        public bool Changed { get; init; }
        public bool TransientFailure { get; set; }
        public bool SkippedRecordNumbers { get; init; }
        public int? EmptyAtDetail { get; set; }
        public int SearchCalls { get; private set; }
        public int PageCalls { get; private set; }
        public List<int> DetailCalls { get; } = [];

        public Task<int> SearchAsync(Action<string> report, CancellationToken ct)
        {
            SearchCalls++;
            report(NorthDakotaNdrecBulkRosterProvider.VerificationMessage);
            return Task.FromResult(SearchCalls > 1 && TotalAfterReverification is { } total ? total : 21);
        }

        public Task<string> PageAsync(int pageNumber, int pageSize, CancellationToken ct)
        {
            Assert.Equal(20, pageSize);
            PageCalls++;
            var count = pageNumber == 1 ? 20 : 1;
            if (Fault == "page" && pageNumber == 2) count = 0;
            var records = Enumerable.Range(0, count).Select(i =>
            {
                var index = (pageNumber - 1) * 20 + i;
                var name = Changed || Fault == "drift" && PageCalls >= 3 ? "Changed" : "Example";
                return new Dictionary<string, object>
                {
                    ["recordNumber"] = SkippedRecordNumbers ? index + (pageNumber - 1) * 20 : index, ["name"] = $"{name} {index}",
                    ["type"] = Fault == "type" && index == 3 ? "Auctioneer" : "Salesperson",
                    ["lic"] = index + 100, ["company"] = "Realty &amp; Co", ["firm"] = "456",
                    ["city"] = "Fargo", ["state"] = "MN"
                };
            });
            return Task.FromResult(JsonSerializer.Serialize(new { records }));
        }

        public Task<string> DetailAsync(string recordNumber, CancellationToken ct)
        {
            var row = int.Parse(recordNumber);
            DetailCalls.Add(row);
            if (row == FailDetail)
                throw new HttpRequestException("Bad request", null, HttpStatusCode.BadRequest);
            if (row == ExpireAtDetail)
            {
                ExpireAtDetail = null;
                throw new NorthDakotaNdrecVerificationRequired("North Dakota session returned HTTP 401.");
            }
            if (row == EmptyAtDetail)
            {
                EmptyAtDetail = null;
                return Task.FromResult("""{"records":[]}""");
            }
            if (row == 2 && TransientFailure)
            {
                TransientFailure = false;
                throw new HttpRequestException("Unavailable", null, HttpStatusCode.ServiceUnavailable);
            }
            var license = Fault == "detail" && row == 0 ? 99999 : row + 100;
            var renewal = Fault == "bad-detail-date" && row == 0 ? "invalid" : "2026";
            var status = row == 20 ? "Inactive" : "Active";
            return Task.FromResult(JsonSerializer.Serialize(new
            {
                records = new[]
                {
                    new
                    {
                        name = $"Example {row}", address = "1 Main St", city = "Fargo", state = "ND", zip = "58102",
                        phone = "701-555-0100", email = "agent@example.test", lic = license.ToString(),
                        stat = status, statDisplay = status, dba = "", iss = "1/2/2020", ren = renewal
                    }
                }
            }));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
