using System.Net;
using System.Text;
using System.Text.Json;
using Lms.Application.Services;
using Lms.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lms.Web.UITests.Tests;

public sealed class GeorgiaCollectorTests
{
    [Fact]
    public void DownloadAttemptIsBoundedTo24Hours()
    {
        var provider = new GeorgiaGrecBulkRosterProvider(Path.Combine(Path.GetTempPath(), "grec-timeout-test"));

        Assert.Equal(TimeSpan.FromHours(24), provider.DownloadTimeout);
    }

    [Fact]
    public async Task LiveBoundedNativeCaptureMeasuresSourceWithoutPublishing()
    {
        if (Environment.GetEnvironmentVariable("RUN_LIVE_GREC_TESTS") != "1") return;
        var root = Path.Combine(Path.GetTempPath(), "grec-live-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = true };
            using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            var provider = new GeorgiaGrecBulkRosterProvider(Path.Combine(root, "checkpoints"));
            var timer = System.Diagnostics.Stopwatch.StartNew();
            var queries = 0;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.DownloadFileAsync(client,
                Path.Combine(root, GeorgiaGrecRosterImportService.ZipFileName), provider.Files[0], stop.Token,
                (_, _) => { }, (message, _, _) =>
                {
                    if (!message.StartsWith("RE-PR:", StringComparison.Ordinal)) return;
                    queries++;
                    Console.WriteLine(message);
                    if (queries == 12) stop.Cancel();
                }));
            Assert.Equal(12, queries);
            Assert.False(File.Exists(Path.Combine(root, GeorgiaGrecRosterImportService.ZipFileName)));
            Console.WriteLine($"Georgia native bounded capture: {queries} queries in {timer.Elapsed.TotalSeconds:F2}s including pacing, parsing and checkpoints.");
        }
        finally { Directory.Delete(root, true); }
    }
    [Fact]
    public async Task TraversesEveryCappedPrefixThenFirmsAndNextCompletedRunSearchesAgain()
    {
        var root = Path.Combine(Path.GetTempPath(), "grec-collector-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var handler = new LookupHandler { Capped = true };
            using var client = new HttpClient(handler);
            var provider = new GeorgiaGrecBulkRosterProvider(Path.Combine(root, "checkpoints"));
            var path = Path.Combine(root, GeorgiaGrecRosterImportService.ZipFileName);
            await provider.DownloadFileAsync(client, path, provider.Files[0], default, (_, _) => { });
            var archive = await GeorgiaGrecRosterImportService.ValidateAsync(path);
            Assert.Equal(51, archive.Rows.Count);
            Assert.Equal(190, handler.Searches.Count);
            Assert.Equal(("Company", "99"), handler.Searches.Last());
            Assert.DoesNotContain(handler.Searches, query => query.Prefix.Length < 2 || query.Prefix[0] == '0');
            Assert.Contains(("RE-PR", "100"), handler.Searches);
            Assert.Contains(("RE-PR", "109"), handler.Searches);
            var second = Path.Combine(root, "second.zip");
            await provider.DownloadFileAsync(client, second, provider.Files[0], default, (_, _) => { });
            Assert.Equal(380, handler.Searches.Count);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task CancelledRunResumesVerifiedQueriesWithoutPublishingPartialCapture()
    {
        var root = Path.Combine(Path.GetTempPath(), "grec-resume-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var handler = new LookupHandler();
            using var client = new HttpClient(handler);
            var provider = new GeorgiaGrecBulkRosterProvider(Path.Combine(root, "checkpoints"));
            var path = Path.Combine(root, GeorgiaGrecRosterImportService.ZipFileName);
            using var stop = new CancellationTokenSource();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.DownloadFileAsync(client,
                path, provider.Files[0], stop.Token, (_, _) => { }, StopAfterFirstCheckpoint));
            Assert.False(File.Exists(path));
            await provider.DownloadFileAsync(client, path, provider.Files[0], default, (_, _) => { });
            Assert.Equal(180, handler.Searches.Count);
            Assert.Equal(2, (await GeorgiaGrecRosterImportService.ValidateAsync(path)).Rows.Count);

            void StopAfterFirstCheckpoint(string phase, long rows, long? expected)
            {
                if (phase.Contains("lookup page 1 complete", StringComparison.Ordinal)) stop.Cancel();
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task ChallengeStopsWithoutImportableOutput()
    {
        var root = Path.Combine(Path.GetTempPath(), "grec-challenge-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var handler = new LookupHandler { Challenge = true };
            using var client = new HttpClient(handler);
            var provider = new GeorgiaGrecBulkRosterProvider(Path.Combine(root, "checkpoints"));
            var path = Path.Combine(root, GeorgiaGrecRosterImportService.ZipFileName);
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                provider.DownloadFileAsync(client, path, provider.Files[0], default, (_, _) => { }));
            Assert.False(File.Exists(path));
            Assert.Single(handler.Searches);
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResumeRejectsCorruptEvidenceAndRequeriesExpiredEvidence(bool expired)
    {
        var root = Path.Combine(Path.GetTempPath(), "grec-integrity-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var handler = new LookupHandler();
            using var client = new HttpClient(handler);
            var provider = new GeorgiaGrecBulkRosterProvider(Path.Combine(root, "checkpoints"));
            var path = Path.Combine(root, GeorgiaGrecRosterImportService.ZipFileName);
            using var stop = new CancellationTokenSource();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.DownloadFileAsync(client, path,
                provider.Files[0], stop.Token, (_, _) => { }, (phase, _, _) =>
                {
                    if (phase.Contains("lookup page 1 complete", StringComparison.Ordinal)) stop.Cancel();
                }));
            var checkpoint = Directory.GetFiles(Path.Combine(root, "checkpoints"), "RE-PR-10.json",
                SearchOption.AllDirectories).Single();
            var query = JsonSerializer.Deserialize<GeorgiaRosterQuery>(await File.ReadAllBytesAsync(checkpoint),
                GeorgiaGrecRosterImportService.JsonOptions)!;
            query = expired ? query with { RetrievedAtUtc = DateTime.UtcNow.AddHours(-73) }
                : query with { Sha256 = new string('0', 64) };
            await File.WriteAllBytesAsync(checkpoint, JsonSerializer.SerializeToUtf8Bytes(query,
                GeorgiaGrecRosterImportService.JsonOptions));
            if (expired)
            {
                await provider.DownloadFileAsync(client, path, provider.Files[0], default, (_, _) => { });
                Assert.Equal(181, handler.Searches.Count);
            }
            else
            {
                await Assert.ThrowsAsync<InvalidDataException>(() =>
                    provider.DownloadFileAsync(client, path, provider.Files[0], default, (_, _) => { }));
                Assert.False(File.Exists(path));
                Assert.Single(handler.Searches);
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task CoordinatorPublishesAllStatusesWithNoScheduleAndKeepsExportsAfterCancellation()
    {
        await using var fixture = await FloridaBulkTestFixture.CreateAsync(false);
        using var handler = new LookupHandler();
        await using var collection = fixture.NewGeorgiaCollection(handler);
        await collection.CollectAsync();
        var status = await collection.GetStatusAsync();
        Assert.Equal("Completed", status.State);
        Assert.Null(status.NextRunAtUtc);
        var export = await collection.GetExportPathAsync(GeorgiaGrecRosterImportService.ZipFileName);
        Assert.NotNull(export);
        await using var scope = fixture.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Lms.Application.Data.ApplicationDbContext>();
        Assert.Equal("INACTIVE", (await db.RegulatoryLicensees.SingleAsync(r => r.SnapshotId == status.SnapshotId)).LicenseStatus);
        handler.Block = true;
        await collection.StartAsync();
        await handler.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await collection.CancelCollectionAsync();
        Assert.Equal("Cancelled", (await collection.GetStatusAsync()).State);
        Assert.Equal(export, await collection.GetExportPathAsync(GeorgiaGrecRosterImportService.ZipFileName));
    }

    [Fact]
    public async Task CoordinatorReportsCurrentGeorgiaLookupPageAndQueuedPrefixes()
    {
        await using var fixture = await FloridaBulkTestFixture.CreateAsync(false);
        using var handler = new LookupHandler { BlockAfterSearches = 1 };
        await using var collection = fixture.NewGeorgiaCollection(handler);
        await collection.StartAsync();
        await handler.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var status = await collection.GetStatusAsync();
        var file = Assert.Single(status.Files);
        Assert.Contains("Individuals: lookup page 1 complete (prefix 10)", file.State);
        Assert.Contains("89 prefixes queued", file.State);
        Assert.Contains("total pages unknown until traversal completes", file.State);

        await collection.CancelCollectionAsync();
        Assert.Equal("Cancelled", (await collection.GetStatusAsync()).State);
    }

    internal sealed class LookupHandler : HttpMessageHandler
    {
        public bool Capped { get; init; }
        public bool Challenge { get; init; }
        public bool Block { get; set; }
        public int? BlockAfterSearches { get; init; }
        public TaskCompletionSource Blocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<(string Kind, string Prefix)> Searches { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Block)
            {
                Blocked.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
            }
            const string token = "<input name=\"__RequestVerificationToken\" value=\"test-token\" type=\"hidden\">";
            string html = token;
            if (request.Method == HttpMethod.Post)
            {
                var body = await request.Content!.ReadAsStringAsync(ct);
                var form = body.Split('&').Select(value => value.Split('=', 2))
                    .ToDictionary(value => WebUtility.UrlDecode(value[0]), value => WebUtility.UrlDecode(value[1]));
                Assert.Equal("", form["Name"]);
                Assert.Equal("", form["LastName"]);
                Assert.Equal("", form["City"]);
                var kind = form["EntityType"];
                var prefix = form["AuthorizationNumber"];
                Searches.Add((kind, prefix));
                if (BlockAfterSearches is { } limit && Searches.Count > limit)
                {
                    Blocked.TrySetResult();
                    await Task.Delay(Timeout.Infinite, ct);
                }
                if (Challenge) html += "<p>Please complete CAPTCHA verification.</p>";
                else
                {
                    var numbers = kind == "RE-PR" && Capped ? Enumerable.Range(1000, 50).Select(n => n.ToString())
                        : ["123"];
                    var selected = numbers.Where(n => n.StartsWith(prefix, StringComparison.Ordinal)).Take(50).ToArray();
                    html += selected.Length == 0 ? "No records found." : Results(kind, selected);
                }
            }
            return new(HttpStatusCode.OK)
            {
                RequestMessage = request, Content = new StringContent(html, Encoding.UTF8, "text/html")
            };
        }
    }

    internal static string Results(string kind, string[] numbers)
    {
        string[] headers = kind == "RE-PR"
            ? ["Full Name", "License", "License Type", "License Status", "Renewal Due Date", "Firm Name", "Firm Role", "History"]
            : ["Firm Name", "Firm Location", "License", "License Status", "Renewal Due Date",
                "Phone", "Email", "DBAName", "# of Active Agents", "Broker's License #", "History"];
        return "<table><tr>" + string.Concat(headers.Select(h => $"<th>{h}</th>")) + "</tr>"
            + string.Concat(numbers.Select(number =>
            {
                string[] fields = kind == "RE-PR"
                    ? ["Person " + number, number, "SLSP", "INACTIVE", "12/31/2028", "Office", "SLSP"]
                    : ["Office " + number, "Atlanta", number, "ACTIVE", "12/31/2028", "", "", "", "1", "456"];
                return "<tr>" + string.Concat(fields.Select(f => $"<td>{f}</td>"))
                    + $"<td><a href=\"/Account/ViewHistoryCertification?pAuthorizationNumber={number}&amp;pAuthorizationType={(kind == "RE-PR" ? "SLSP" : "BKFM")}\">History</a></td></tr>";
            })) + "</table>";
    }
}
