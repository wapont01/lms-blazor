using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lms.Application.Data;
using Lms.Application.Services;
using Lms.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lms.Web.UITests.Tests;

public sealed class TennesseeCollectorTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InterruptedCaptureRechecksCheckpointAndRejectsDrift(bool drift)
    {
        var root = Path.Combine(Path.GetTempPath(), "tennessee-resume-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var checkpoints = Path.Combine(root, "checkpoints");
            var path = Path.Combine(root, TennesseeVerifyImportService.CaptureFileName);
            using var initialHandler = new LookupHandler();
            using var initialClient = new HttpClient(initialHandler) { Timeout = Timeout.InfiniteTimeSpan };
            using var cancellation = new CancellationTokenSource();
            var provider = new TennesseeVerifyBulkRosterProvider(checkpoints);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.DownloadFileAsync(
                initialClient, path, provider.Files[0], cancellation.Token, (_, _) => { },
                (phase, _, _) =>
                {
                    if (phase.StartsWith("individuals: page 1/", StringComparison.Ordinal)) cancellation.Cancel();
                }));
            Assert.False(File.Exists(path));
            provider = new TennesseeVerifyBulkRosterProvider(checkpoints);
            using var resumedHandler = new LookupHandler { DriftFirstPage = drift };
            using var resumedClient = new HttpClient(resumedHandler) { Timeout = Timeout.InfiniteTimeSpan };
            var phases = new List<string>();
            var resumed = provider.DownloadFileAsync(resumedClient, path, provider.Files[0], default, (_, _) => { },
                (phase, _, _) => phases.Add(phase));
            if (drift)
            {
                var error = await Assert.ThrowsAsync<InvalidDataException>(() => resumed);
                Assert.Contains("pagination changed", error.Message);
                Assert.False(File.Exists(path));
                Assert.Equal(new[] { ("individuals", 0) }, resumedHandler.Pages);
                Assert.Single(Directory.GetFiles(checkpoints, "drift.json", SearchOption.AllDirectories));
                using var freshHandler = new LookupHandler();
                using var freshClient = new HttpClient(freshHandler) { Timeout = Timeout.InfiniteTimeSpan };
                await provider.DownloadFileAsync(freshClient, path, provider.Files[0], default, (_, _) => { });
                Assert.Equal(2, Directory.GetDirectories(checkpoints).Length);
            }
            else
            {
                await resumed;
                Assert.Contains(phases, phase => phase.Contains("saved page 1 revalidated"));
            }
            Assert.Equal(52, (await TennesseeVerifyImportService.ValidateAsync(path)).Rows.Count);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task CorruptCheckpointFailsClosedBeforeUsingTheSavedPage()
    {
        var root = Path.Combine(Path.GetTempPath(), "tennessee-corrupt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var checkpoints = Path.Combine(root, "checkpoints");
            var path = Path.Combine(root, TennesseeVerifyImportService.CaptureFileName);
            var provider = new TennesseeVerifyBulkRosterProvider(checkpoints);
            using var handler = new LookupHandler();
            using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            using var cancellation = new CancellationTokenSource();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.DownloadFileAsync(
                client, path, provider.Files[0], cancellation.Token, (_, _) => { },
                (phase, _, _) =>
                {
                    if (phase.StartsWith("individuals: page 1/", StringComparison.Ordinal)) cancellation.Cancel();
                }));
            var saved = Assert.Single(Directory.GetFiles(checkpoints, "000000.json", SearchOption.AllDirectories));
            await File.AppendAllTextAsync(saved, " ");
            var before = handler.Pages.Count;
            var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
                provider.DownloadFileAsync(client, path, provider.Files[0], default, (_, _) => { }));
            Assert.Contains("integrity", error.Message);
            Assert.Equal(before, handler.Pages.Count);
            Assert.False(File.Exists(path));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task CoordinatorPreventsOverlapAndCancellationPreservesPublishedRosterAndExports()
    {
        await using var fixture = await FloridaBulkTestFixture.CreateAsync(false);
        using var handler = new LookupHandler();
        await using var collection = fixture.NewTennesseeCollection(handler);
        await collection.CollectAsync();
        var previous = await collection.GetStatusAsync();
        Assert.Equal("Completed", previous.State);
        Assert.NotNull(previous.SnapshotId);
        Assert.Null(previous.NextRunAtUtc);
        var export = await collection.GetExportPathAsync(TennesseeVerifyImportService.CaptureFileName);
        var exportedBytes = await File.ReadAllBytesAsync(export!);
        handler.BlockNextRequest();
        await collection.StartAsync();
        try
        {
            await handler.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Assert.ThrowsAsync<InvalidOperationException>(() => collection.StartAsync());
            await Assert.ThrowsAsync<InvalidOperationException>(() => collection.ImportFilesAsync(
                [new(TennesseeVerifyImportService.CaptureFileName, TennesseeVerifyImportService.CaptureFileName,
                    exportedBytes.Length, () => File.OpenRead(export!))], DateTimeOffset.UtcNow));
        }
        finally
        {
            await collection.CancelCollectionAsync();
        }
        var cancelled = await collection.GetStatusAsync();
        Assert.Equal("Cancelled", cancelled.State);
        Assert.Contains("No partial snapshot", cancelled.Error);
        Assert.NotNull(cancelled.AttemptArchive);
        Assert.True(Directory.Exists(Path.Combine(fixture.Root, "tennessee-stored", cancelled.AttemptArchive!)));
        Assert.Equal(export, await collection.GetExportPathAsync(TennesseeVerifyImportService.CaptureFileName));
        Assert.Equal(exportedBytes, await File.ReadAllBytesAsync(export!));
        await using var scope = fixture.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.Equal(previous.SnapshotId, (await RegulatoryRoster.Published(db.RegulatoryDataSnapshots).SingleAsync()).Id);
        Assert.Equal(52, await db.RegulatorySourceRecords.CountAsync(r => r.SnapshotId == previous.SnapshotId));
        await using var restarted = fixture.NewTennesseeCollection(handler);
        Assert.Equal("Cancelled", (await restarted.GetStatusAsync()).State);
        Assert.Equal(export, await restarted.GetExportPathAsync(TennesseeVerifyImportService.CaptureFileName));
    }

    [Fact]
    public async Task CollectsExactPaginatedQueriesIndividualsBeforeFirmsAndPackagesValidatedEvidence()
    {
        using var handler = new LookupHandler();
        await WithCollectorAsync(handler, async (provider, client, path) =>
        {
            var result = await provider.DownloadFileAsync(client, path, provider.Files[0], default, (_, _) => { });
            var capture = await TennesseeVerifyImportService.ValidateAsync(path);
            Assert.Equal(52, capture.Rows.Count);
            Assert.Equal(4, capture.Segments.Count);
            Assert.Equal(new FileInfo(path).Length, result.Bytes);
            Assert.Equal(new[] { ("individuals", 0), ("individuals", 50), ("acquisition-agents", 0),
                ("vls-agents", 0), ("firms", 0) }, handler.Pages);
            Assert.True(File.Exists(Path.Combine(Directory.GetDirectories(
                Path.Combine(Path.GetDirectoryName(path)!, "tennessee-captures")).Single(), "configuration.json")));
        });
    }

    [Theory]
    [InlineData("challenge")]
    [InlineData("forbidden")]
    [InlineData("filters")]
    [InlineData("population")]
    [InlineData("duplicate")]
    [InlineData("configuration")]
    [InlineData("retry-after")]
    public async Task InvalidOrChallengedAcquisitionNeverProducesAnImportablePackage(string failure)
    {
        using var handler = new LookupHandler(failure);
        await WithCollectorAsync(handler, async (provider, client, path) =>
        {
            await Assert.ThrowsAnyAsync<Exception>(() =>
                provider.DownloadFileAsync(client, path, provider.Files[0], default, (_, _) => { }));
            Assert.False(File.Exists(path));
            Assert.DoesNotContain(handler.Pages, page => page.Segment == "firms");
            Assert.Equal(1, handler.ConfigurationRequests);
            if (failure is "challenge" or "forbidden" or "retry-after")
                Assert.Single(handler.Pages);
        });
    }

    [Fact]
    public async Task InvalidCredentialIsDeferredWhileRemainingSegmentsContinue()
    {
        var root = Path.Combine(Path.GetTempPath(), "tennessee-invalid-card-" + Guid.NewGuid().ToString("N"));
        var gaps = Path.Combine(root, "gaps");
        Directory.CreateDirectory(root);
        try
        {
            using var handler = new LookupHandler("invalid-card");
            using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            var provider = new TennesseeVerifyBulkRosterProvider(Path.Combine(root, "checkpoints"), gaps);
            var path = Path.Combine(root, TennesseeVerifyImportService.CaptureFileName);

            await provider.DownloadFileAsync(client, path, provider.Files[0], default, (_, _) => { });

            Assert.Contains(handler.Pages, page => page.Segment == "firms");
            Assert.True(File.Exists(path));
            var archive = await TennesseeVerifyImportService.ValidateAsync(path);
            Assert.Equal(51, archive.Rows.Count);
            var unresolved = Assert.Single(await new CampaignDetailGaps(gaps).ReadAsync(default));
            Assert.StartsWith("C", unresolved.License);
            Assert.Contains("Invalid Tennessee credential card", unresolved.Reason);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task TransientRequestBurstSchedulesCancellableRecoveryWithoutPublishing()
    {
        using var handler = new LookupHandler("transient");
        await WithCollectorAsync(handler, async (provider, client, path) =>
        {
            using var stop = new CancellationTokenSource();
            var scheduled = false;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                provider.DownloadFileAsync(client, path, provider.Files[0], stop.Token, (_, _) => { },
                    (message, _, _) =>
                    {
                        if (!message.Contains("recovery scheduled in 120s", StringComparison.Ordinal)) return;
                        scheduled = true;
                        stop.Cancel();
                    }));
            Assert.True(scheduled);
            Assert.Equal(3, handler.Pages.Count);
            Assert.False(File.Exists(path));
        });
    }

    [Fact]
    public async Task WrongLicenseTypeRowIsRetriedAndNeverSavedAsThePage()
    {
        using var handler = new LookupHandler("type-mismatch");
        await WithCollectorAsync(handler, async (provider, client, path) =>
        {
            var phases = new List<string>();
            await provider.DownloadFileAsync(client, path, provider.Files[0], default, (_, _) => { },
                (phase, _, _) => phases.Add(phase));

            Assert.Contains(phases, phase => phase.Contains("Real Estate Firms credential C50")
                && phase.Contains("the page was not saved"));
            Assert.Equal(new[] { ("individuals", 0), ("individuals", 50), ("individuals", 0),
                ("individuals", 50), ("acquisition-agents", 0), ("vls-agents", 0), ("firms", 0) }, handler.Pages);
            var archive = await TennesseeVerifyImportService.ValidateAsync(path);
            Assert.Equal(52, archive.Rows.Count);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PaginationRetryRevalidatesThePreviousPageAndStopsOnDrift(bool drift)
    {
        using var handler = new LookupHandler(drift ? "recover-drift" : "recover-page");
        await WithCollectorAsync(handler, async (provider, client, path) =>
        {
            var phases = new List<string>();
            var task = provider.DownloadFileAsync(client, path, provider.Files[0], default, (_, _) => { },
                (phase, _, _) => phases.Add(phase));
            if (drift)
            {
                var error = await Assert.ThrowsAsync<InvalidDataException>(() => task);
                Assert.Contains("pagination changed", error.Message);
                Assert.False(File.Exists(path));
                Assert.Equal(new[] { ("individuals", 0), ("individuals", 50), ("individuals", 0) }, handler.Pages);
            }
            else
            {
                await task;
                Assert.Equal(52, (await TennesseeVerifyImportService.ValidateAsync(path)).Rows.Count);
                Assert.Equal(new[] { ("individuals", 0), ("individuals", 50), ("individuals", 0),
                    ("individuals", 50), ("acquisition-agents", 0), ("vls-agents", 0), ("firms", 0) }, handler.Pages);
            }
            Assert.Contains(phases, phase => phase.Contains("rechecking page"));
            var evidence = Directory.GetDirectories(Path.Combine(Path.GetDirectoryName(path)!, "tennessee-captures")).Single();
            Assert.True(File.Exists(Path.Combine(evidence, "individuals", "revalidation-000050-attempt-02.json")));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationStopsRequestsOrPackagingAndRetainsEvidence(bool packaging)
    {
        using var handler = new LookupHandler(packaging ? null : "block");
        using var cancellation = new CancellationTokenSource();
        await WithCollectorAsync(handler, async (provider, client, path) =>
        {
            var task = provider.DownloadFileAsync(client, path, provider.Files[0], cancellation.Token, (_, _) => { },
                (phase, _, _) =>
                {
                    if (packaging && phase.StartsWith("Validating and packaging", StringComparison.Ordinal))
                        cancellation.Cancel();
                });
            if (!packaging)
            {
                await handler.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
                cancellation.Cancel();
            }
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
            Assert.False(File.Exists(path));
            Assert.NotEmpty(Directory.GetDirectories(Path.Combine(Path.GetDirectoryName(path)!, "tennessee-captures")));
            if (!packaging) Assert.Single(handler.Pages);
        });
    }

    private static async Task WithCollectorAsync(LookupHandler handler,
        Func<TennesseeVerifyBulkRosterProvider, HttpClient, string, Task> action)
    {
        var root = Path.Combine(Path.GetTempPath(), "tennessee-collector-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            await action(new TennesseeVerifyBulkRosterProvider(), client,
                Path.Combine(root, TennesseeVerifyImportService.CaptureFileName));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class LookupHandler(string? failure = null) : HttpMessageHandler
    {
        private bool failedPage;
        public bool DriftFirstPage { get; set; }
        public List<(string Segment, int Start)> Pages { get; } = [];
        public int ConfigurationRequests { get; private set; }
        public TaskCompletionSource Blocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void BlockNextRequest() => failure = "block";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Null(request.Headers.Authorization);
            Assert.False(request.Headers.Contains("Cookie"));
            if (request.Method == HttpMethod.Get)
            {
                Assert.Equal(TennesseeVerifyImportService.SearchEndpoint + "/configuration", request.RequestUri!.AbsoluteUri);
                ConfigurationRequests++;
                return Reply(request, Configuration());
            }
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(TennesseeVerifyImportService.SearchEndpoint, request.RequestUri!.AbsoluteUri);
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
            Assert.Equal("true", body["highlight"]!.GetValue<string>());
            Assert.Equal("credential", body["type"]!.GetValue<string>());
            Assert.Equal(50, body["rows"]!.GetValue<int>());
            Assert.NotNull(body["formRequest"]!["metadata"]!["group-board"]!["board"]);
            var filters = body["formRequest"]!["values"]!.AsObject();
            Assert.Equal(3, filters.Count);
            Assert.Equal("Real Estate", filters["board"]!.GetValue<string>());
            Assert.Equal("Active", filters["licenseStatus"]!.GetValue<string>());
            var query = filters["licenseType"]!.GetValue<string>();
            var segment = TennesseeVerifyImportService.SegmentTypes.Single(pair => pair.Value == query).Key;
            var start = body["start"]!.GetValue<int>();
            Pages.Add((segment, start));
            if (failure == "block")
            {
                Blocked.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            if ((failure is "recover-page" or "recover-drift") && start == 50 && !failedPage)
            {
                failedPage = true;
                var error = Reply(request, "{\"error\":\"source unavailable\"}");
                error.StatusCode = HttpStatusCode.ServiceUnavailable;
                return error;
            }
            if (failure is "transient" or "retry-after" or "forbidden")
            {
                var error = Reply(request, "{\"error\":\"source unavailable\"}");
                error.StatusCode = failure == "forbidden" ? HttpStatusCode.Forbidden : HttpStatusCode.ServiceUnavailable;
                if (failure == "retry-after") error.Headers.RetryAfter = new(TimeSpan.FromHours(2));
                return error;
            }
            if (failure == "challenge")
                return new(HttpStatusCode.OK) { RequestMessage = request, Content = new StringContent("<html>Human verification required</html>") };
            var population = segment == "individuals" ? 51 : segment == "firms" ? 1 : 0;
            var wrongType = failure == "type-mismatch" && start == 50 && !failedPage;
            if (wrongType) failedPage = true;
            var rows = Enumerable.Range(start, Math.Min(50, Math.Max(0, population - start)))
                .Select(index => new TennesseeSearchRow("C" + (failure == "duplicate" ? 0 :
                    (DriftFirstPage || failure == "recover-drift" && failedPage) && segment == "individuals" && start == 0 && index == 0
                        ? 99999 : segment == "firms" ? 90000 : index),
                    segment == "firms" ? "SOURCE FIRM" : "SOURCE, PERSON", segment == "firms" ? "Organization" : "Individual",
                    [new("License Details", [wrongType ? TennesseeVerifyImportService.SegmentTypes["firms"] : query,
                        segment == "firms" ? "Real Estate Firm" : "Affiliate Broker",
                        (segment == "firms" ? 90000 : index).ToString("D6"),
                        failure == "invalid-card" && segment == "individuals" && start == 0 && index == 0
                            ? "Pending" : "Active", "01/31/2028"])]))
                .ToArray();
            return Reply(request, JsonSerializer.Serialize(new TennesseeSearchResponse(
                failure == "population" && start == 50 ? population + 1 : population,
                ["board:Real Estate", $"licenseType:{query}", failure == "filters" ? "licenseStatus:Expired" : "licenseStatus:Active"],
                rows, JsonSerializer.SerializeToElement(new { errors = Array.Empty<string>(), genericErrors = Array.Empty<string>() }))));
        }

        private string Configuration()
        {
            var names = new[] { "lastName", "firstName", "organizationName", "board", "licenseType", "licenseStatus",
                "licenseNumber", "city", "state", "zip", "county" };
            return JsonSerializer.Serialize(new
            {
                form = true, recordLimit = failure == "configuration" ? 100 : 50,
                formShape = new
                {
                    groups = names.Select(id => new
                    {
                        id = "group-" + id,
                        fields = new[]
                        {
                            new { id, required = false, hidden = false, disabled = false,
                                options = (id == "board" ? new[] { "Real Estate" } : id == "licenseStatus" ? new[] { "Active" }
                                    : TennesseeVerifyImportService.SegmentTypes.Values).Select(value => new { value }) }
                        }
                    })
                }
            });
        }

        private static HttpResponseMessage Reply(HttpRequestMessage request, string json) =>
            new(HttpStatusCode.OK) { RequestMessage = request, Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}
