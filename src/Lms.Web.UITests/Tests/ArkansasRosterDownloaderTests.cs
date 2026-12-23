using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lms.Application.Data;
using Lms.Application.Services;
using Lms.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lms.Web.UITests.Tests;

public sealed class ArkansasRosterDownloaderTests
{
    [Fact]
    public async Task CampaignContinuesPastRejectedDetailAndResumesOnlyTheGap()
    {
        using var fixture = new Fixture();
        using var bad = new SourceHandler { UniqueRows = 3, Fault = "first-detail-empty" };
        using var client = new HttpClient(bad);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Provider.DownloadFileAsync(
            client, fixture.Output, fixture.Provider.Files[0], default, (_, _) => { }));
        Assert.Contains("1 unresolved", error.Message);
        // Three bounded attempts in the main pass plus three in the end-of-run retry pass.
        Assert.Equal(8, bad.DetailCalls);
        Assert.False(File.Exists(fixture.Output));
        var gap = Assert.Single(Directory.GetFiles(fixture.Root, "*.json", SearchOption.AllDirectories)
            .Where(file => Path.GetFileName(Path.GetDirectoryName(file)) == "unresolved").ToArray());
        var entry = await File.ReadAllTextAsync(gap);
        Assert.Contains("SA00000001", entry);
        Assert.DoesNotContain("excluded-test-value", entry);

        using var good = new SourceHandler { UniqueRows = 3 };
        using var resumed = new HttpClient(good);
        await fixture.Provider.DownloadFileAsync(resumed, fixture.Output, fixture.Provider.Files[0], default, (_, _) => { });
        Assert.Equal(1, good.DetailCalls);
        Assert.Equal(3, ArkansasArecBulkImportService.CheckFile(fixture.Output));
        Assert.False(File.Exists(gap));
    }

    [Theory]
    [InlineData("timeout-once")]
    [InlineData("network-once")]
    [InlineData("http408-once")]
    public async Task TransientRequestFailureRetriesTheSameDetailWithoutRestartingTheRoster(string fault)
    {
        using var fixture = new Fixture();
        using var handler = new SourceHandler { Fault = fault };
        using var client = new HttpClient(handler);
        await fixture.Provider.DownloadFileAsync(client, fixture.Output, fixture.Provider.Files[0],
            CancellationToken.None, (_, _) => { });
        Assert.Equal(2, handler.DetailCalls);
        Assert.Equal(2, handler.ListingCalls);
        Assert.Equal(1, ArkansasArecBulkImportService.CheckFile(fixture.Output));
    }

    [Fact]
    public async Task RepeatedTimeoutReportsTheFailingRequestAndSchedulesCancellableRecovery()
    {
        using var fixture = new Fixture();
        using var handler = new SourceHandler { Fault = "timeout-always" };
        using var client = new HttpClient(handler);
        using var stop = new CancellationTokenSource();
        var messages = new List<string>();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            fixture.Provider.DownloadFileAsync(client, fixture.Output, fixture.Provider.Files[0],
                stop.Token, (_, _) => { }, (message, _, _) =>
                {
                    messages.Add(message);
                    if (message.Contains("recovery scheduled", StringComparison.Ordinal)) stop.Cancel();
                }));
        Assert.Contains(messages, message => message.Contains("timed out after 60 seconds")
            && message.Contains("value=SA00000001"));
        Assert.Contains(messages, message => message.Contains("recovery scheduled in 120s"));
        Assert.Equal(3, handler.DetailCalls);
        Assert.Equal(1, handler.ListingCalls);
        Assert.False(File.Exists(fixture.Output));
    }

    [Fact]
    public async Task CallerCancellationDuringRequestIsNotRetriedOrRelabeledAsTimeout()
    {
        using var fixture = new Fixture();
        using var cancelled = new CancellationTokenSource();
        using var handler = new SourceHandler { CancelRequest = cancelled };
        using var client = new HttpClient(handler);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            fixture.Provider.DownloadFileAsync(client, fixture.Output, fixture.Provider.Files[0],
                cancelled.Token, (_, _) => { }));
        Assert.Equal(1, handler.DetailCalls);
        Assert.False(File.Exists(fixture.Output));
    }

    [Fact]
    public async Task AdminCollectionArchivesPublishesDetailsAndLeavesSchedulingDisabled()
    {
        await using var fixture = await FloridaBulkTestFixture.CreateAsync(false);
        using var handler = new SourceHandler { UniqueRows = 3 };
        await using var collection = fixture.NewArkansasCollection(handler);
        Assert.True(collection.SupportsDownload);
        await collection.CollectAsync();
        var status = await collection.GetStatusAsync();
        Assert.Equal("Completed", status.State);
        Assert.Null(status.NextRunAtUtc);
        Assert.Equal(3, Assert.Single(status.Files).Rows);
        Assert.NotNull(await collection.GetExportPathAsync(ArkansasArecBulkImportService.FileName));
        Assert.NotNull(await collection.GetExportPathAsync("manifest.json"));
        await using var scope = fixture.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.Equal(3, await db.RegulatorySourceRecords.CountAsync());
        Assert.Equal(3, await db.RegulatoryLicensees.CountAsync());
        Assert.Equal(status.SnapshotId, (await RegulatoryRoster.Published(db.RegulatoryDataSnapshots).SingleAsync()).Id);
    }

    [Fact]
    public async Task CapturesEveryProfessionalDetailDeduplicatesAndExcludesHiddenPersonalFields()
    {
        using var fixture = new Fixture();
        using var handler = new SourceHandler { DuplicateRows = 1001 };
        using var client = new HttpClient(handler);
        var updates = new List<(string Phase, long Rows, long? Total)>();

        await fixture.Provider.DownloadFileAsync(client, fixture.Output, fixture.Provider.Files[0],
            CancellationToken.None, (_, _) => { }, (phase, rows, total) => updates.Add((phase, rows, total)));

        Assert.Equal(1001, ArkansasArecBulkImportService.CheckFile(fixture.Output));
        Assert.Equal(1, handler.DetailCalls);
        Assert.Equal(new[] { 0, 1000, 0, 1000 }, handler.Offsets.ToArray());
        var capture = JsonSerializer.Deserialize<ArkansasArecCapture>(await File.ReadAllTextAsync(fixture.Output))!;
        var detail = capture.Records![0].Detail!;
        Assert.Equal("5015550100", detail.FirmPhone);
        Assert.Equal("AR", detail.AddressState);
        Assert.Equal("Y", detail.SafetyCourse);
        Assert.Equal("N", detail.RequiredTopic);
        Assert.Equal("PB00000010", detail.PrincipalBroker);
        Assert.Equal(64, detail.ResponseSha256!.Length);
        Assert.Contains(updates, update => update.Phase == "All license details captured and validated"
            && update.Rows == 1 && update.Total == 1);
        foreach (var path in Directory.EnumerateFiles(fixture.Root, "*", SearchOption.AllDirectories))
        {
            var text = await File.ReadAllTextAsync(path);
            Assert.DoesNotContain("\"dob\"", text);
            Assert.DoesNotContain("\"indphone\"", text);
            Assert.DoesNotContain("\"indaddress1\"", text);
        }
    }

    [Fact]
    public async Task CancellationPreservesCompletedDetailsAndRestartRevalidatesListingsBeforeReuse()
    {
        using var fixture = new Fixture();
        using var cancelled = new CancellationTokenSource();
        using (var handler = new SourceHandler { UniqueRows = 3 })
        using (var client = new HttpClient(handler))
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                fixture.Provider.DownloadFileAsync(client, fixture.Output, fixture.Provider.Files[0], cancelled.Token,
                    (_, _) => { }, (phase, count, _) =>
                    {
                        if (phase == "Retrieving and saving license details" && count == 2) cancelled.Cancel();
                    }));
        }
        Assert.False(File.Exists(fixture.Output));
        Assert.Equal(2, Directory.GetFiles(fixture.Cache, "*.json")
            .Count(file => !Path.GetFileName(file).StartsWith("combined-campaign-", StringComparison.Ordinal)));
        using var resumedHandler = new SourceHandler { UniqueRows = 3 };
        using var resumedClient = new HttpClient(resumedHandler);
        await fixture.Provider.DownloadFileAsync(resumedClient, fixture.Output, fixture.Provider.Files[0],
            CancellationToken.None, (_, _) => { });
        Assert.Equal(1, resumedHandler.DetailCalls);
        Assert.Equal(2, resumedHandler.ListingCalls);
        Assert.Equal(3, ArkansasArecBulkImportService.CheckFile(fixture.Output));
    }

    [Fact]
    public async Task ChangedListingInvalidatesOnlyAffectedSavedDetail()
    {
        using var fixture = new Fixture();
        using (var handler = new SourceHandler { UniqueRows = 3 })
        using (var client = new HttpClient(handler))
            await fixture.Provider.DownloadFileAsync(client, fixture.Output, fixture.Provider.Files[0],
                CancellationToken.None, (_, _) => { });
        File.Delete(fixture.Output);
        using var changed = new SourceHandler { UniqueRows = 3, ChangedName = true };
        using var changedClient = new HttpClient(changed);
        await fixture.Provider.DownloadFileAsync(changedClient, fixture.Output, fixture.Provider.Files[0],
            CancellationToken.None, (_, _) => { });
        Assert.Equal(1, changed.DetailCalls);
    }

    [Fact]
    public async Task LegacyValidDetailsAreMigratedWithoutBeingRecollected()
    {
        using var fixture = new Fixture();
        using (var handler = new SourceHandler())
        using (var client = new HttpClient(handler))
            await fixture.Provider.DownloadFileAsync(client, fixture.Output, fixture.Provider.Files[0],
                CancellationToken.None, (_, _) => { });
        var checkpointPath = Assert.Single(Directory.GetFiles(fixture.Cache, "*.json"));
        var captured = JsonSerializer.Deserialize<ArkansasArecCapture>(
            await File.ReadAllTextAsync(fixture.Output))!;
        var legacy = captured.Records!.Single() with
        {
            Detail = captured.Records[0].Detail! with
            {
                RetrievedAtUtc = DateTimeOffset.UtcNow.AddHours(-73)
            }
        };
        await File.WriteAllTextAsync(checkpointPath, JsonSerializer.Serialize(legacy));
        File.Delete(fixture.Output);
        using var fresh = new SourceHandler();
        using var freshClient = new HttpClient(fresh);
        await fixture.Provider.DownloadFileAsync(freshClient, fixture.Output, fixture.Provider.Files[0],
            CancellationToken.None, (_, _) => { });
        Assert.Equal(0, fresh.DetailCalls);
        var migrated = JsonDocument.Parse(await File.ReadAllTextAsync(checkpointPath)).RootElement;
        Assert.True(migrated.TryGetProperty("CombinedFingerprint", out _));
        Assert.False(migrated.TryGetProperty("ListingFingerprint", out _));
    }

    [Theory]
    [InlineData("identity")]
    [InlineData("schema")]
    [InlineData("filtered")]
    [InlineData("changed")]
    public async Task InvalidOrChangedSourceCannotProduceACompleteRoster(string fault)
    {
        using var fixture = new Fixture();
        using var handler = new SourceHandler { Fault = fault };
        using var client = new HttpClient(handler);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            fixture.Provider.DownloadFileAsync(client, fixture.Output, fixture.Provider.Files[0],
                CancellationToken.None, (_, _) => { }));
        Assert.False(File.Exists(fixture.Output));
    }

    [Fact]
    public async Task SourceLongRetryAfterStopsRequestsWithoutDroppingCompletedCheckpoints()
    {
        using var fixture = new Fixture();
        using var handler = new SourceHandler { Fault = "rate-limit" };
        using var client = new HttpClient(handler);
        var exception = await Assert.ThrowsAsync<BulkRosterSourceException>(() =>
            fixture.Provider.DownloadFileAsync(client, fixture.Output, fixture.Provider.Files[0],
                CancellationToken.None, (_, _) => { }));
        Assert.Equal(HttpStatusCode.TooManyRequests, exception.StatusCode);
        Assert.NotNull(exception.RetryAfterUtc);
        Assert.Equal(1, handler.DetailCalls);
        Assert.False(File.Exists(fixture.Output));
    }

    [Fact]
    public async Task EnrichedImportPreservesAllSourceRowsAndMapsReportedDatesIdempotently()
    {
        using var fixture = new Fixture();
        using var handler = new SourceHandler { DuplicateRows = 2 };
        using var client = new HttpClient(handler);
        await fixture.Provider.DownloadFileAsync(client, fixture.Output, fixture.Provider.Files[0],
            CancellationToken.None, (_, _) => { });
        var bytes = await File.ReadAllBytesAsync(fixture.Output);
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "manifest.json"), JsonSerializer.Serialize(new[]
        {
            new FloridaBulkManifestEntry(ArkansasArecBulkImportService.FileName, 2, bytes.Length,
                Convert.ToHexString(SHA256.HashData(bytes)), ArkansasArecBulkImportService.SourcePage,
                DateTimeOffset.UtcNow, "test", new() { ["10"] = 2 })
        }));
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var importer = new ArkansasArecBulkImportService(db);
        var id = await importer.ImportArchiveAsync(fixture.Root);
        Assert.Equal(id, await importer.ImportArchiveAsync(fixture.Root));
        Assert.Equal(2, await db.RegulatorySourceRecords.CountAsync());
        var person = await db.RegulatoryLicensees.SingleAsync();
        Assert.Equal(new DateOnly(2020, 1, 1), person.LicenseIssuedDate);
        Assert.Equal(new DateOnly(2010, 1, 1), person.OriginalLicenseDate);
        Assert.Empty(await db.RegulatoryFirms.ToListAsync());
        var directory = new RegulatoryDirectoryService(db, new AuditLogService(db));
        var summary = Assert.Single(await directory.GetApprovedLicenseesAsync("Arkansas"));
        Assert.Equal("5015550100", summary.ArkansasRecord!.Detail!.FirmPhone);
        Assert.Equal("N", summary.ArkansasRecord.Detail.RequiredTopic);

        var partial = JsonSerializer.Deserialize<ArkansasArecCapture>(Encoding.UTF8.GetString(bytes))!;
        partial.Records![0] = partial.Records[0] with { Detail = null };
        await File.WriteAllTextAsync(fixture.Output, JsonSerializer.Serialize(partial));
        Assert.Throws<InvalidDataException>(() => ArkansasArecBulkImportService.CheckFile(fixture.Output));
    }

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "arkansas-details-test-" + Guid.NewGuid().ToString("N"));
        public string Cache => Path.Combine(Root, "details");
        public string Output => Path.Combine(Root, ArkansasArecBulkImportService.FileName);
        public ArkansasArecBulkRosterProvider Provider => new(Cache);
        public Fixture() => Directory.CreateDirectory(Root);
        public void Dispose() => Directory.Delete(Root, recursive: true);
    }

    private sealed class SourceHandler : HttpMessageHandler
    {
        public int DuplicateRows { get; init; } = 1;
        public int UniqueRows { get; init; } = 1;
        public string? Fault { get; init; }
        public bool ChangedName { get; init; }
        public CancellationTokenSource? CancelRequest { get; init; }
        public int DetailCalls;
        public int ListingCalls;
        public ConcurrentQueue<int> Offsets { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Assert.Equal("labor.arkansas.gov", uri.Host);
            Assert.Contains("LmsRosterCollector/1.0", request.Headers.UserAgent.ToString());
            Assert.DoesNotContain("valid_status", uri.Query);
            object payload;
            if (uri.AbsolutePath.EndsWith("/all", StringComparison.Ordinal))
            {
                var call = Interlocked.Increment(ref ListingCalls);
                var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query);
                foreach (var column in new[] { "fullname", "status", "company", "address1", "city", "zip", "accrued_ce", "is_ce_filed", "expiration_date" })
                    Assert.Contains(column, query.Where(pair => pair.Key.StartsWith("columns[", StringComparison.Ordinal))
                        .Select(pair => pair.Value.ToString()));
                var offset = int.Parse(query["start"].ToString());
                Offsets.Enqueue(offset);
                var rows = Enumerable.Range(1, UniqueRows).SelectMany(index => Enumerable.Repeat(
                    new ArkansasArecRecord($"SA{index:D8}", ChangedName && index == 1 ? "CHANGED NAME" : $"EXAMPLE {index}",
                        Fault == "changed" && call > 1 ? "Inactive" : "Active", "2027-12-31", "EXAMPLE REALTY",
                        "1 MAIN ST", "LITTLE ROCK", "72201", "7", "Yes"), DuplicateRows)).ToList();
                payload = new { recordsTotal = rows.Count, recordsFiltered = Fault == "filtered" ? rows.Count - 1 : rows.Count,
                    data = rows.Skip(offset).Take(1000).ToList() };
            }
            else
            {
                var call = Interlocked.Increment(ref DetailCalls);
                if (CancelRequest is { } cancelled)
                {
                    cancelled.Cancel();
                    cancellationToken.ThrowIfCancellationRequested();
                }
                if (Fault == "timeout-always" || Fault == "timeout-once" && call == 1)
                    throw new TaskCanceledException("Simulated source request timeout.");
                if (Fault == "network-once" && call == 1)
                    throw new HttpRequestException("Simulated transient connection failure.");
                if (Fault == "http408-once" && call == 1)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.RequestTimeout) { RequestMessage = request });
                if (Fault == "rate-limit")
                {
                    var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { RequestMessage = request };
                    limited.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromHours(2));
                    return Task.FromResult(limited);
                }
                var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query);
                if (Fault == "first-detail-empty" && query["value"].ToString() == "SA00000001")
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        RequestMessage = request, Content = new StringContent("", Encoding.UTF8, "application/json")
                    });
                var fields = new Dictionary<string, object?>
                {
                    ["license_num"] = Fault == "identity" ? "SA99999999" : query["value"].ToString(),
                    ["fullname"] = "EXAMPLE LICENSEE", ["status"] = "Active", ["company"] = "EXAMPLE REALTY",
                    ["address1"] = "1 MAIN ST", ["address2"] = "", ["city"] = "LITTLE ROCK",
                    ["state"] = "AR", ["zip"] = "72201", ["phone"] = "5015550100",
                    ["s_course"] = "Y", ["required_topic"] = "N", ["accrued_ce"] = "7", ["required_ce"] = "7",
                    ["is_ce_filed"] = "Yes", ["pbroker"] = "PB00000010", ["canrenew"] = "N",
                    ["issue_date"] = "2020-01-01", ["first_license_date"] = "2010-01-01",
                    ["expiration_date"] = "2027-12-31", ["dob"] = "excluded-test-value",
                    ["indphone"] = "excluded-test-value", ["indaddress1"] = "excluded-test-value"
                };
                if (Fault == "schema") fields.Remove("s_course");
                payload = fields;
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            });
        }
    }
}
