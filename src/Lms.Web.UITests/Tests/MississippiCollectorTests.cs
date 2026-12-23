using System.Net;
using System.Text;
using System.Diagnostics;
using System.Text.Json;
using System.IO.Compression;
using Microsoft.Playwright;
using Lms.Application.Data;
using Lms.Application.Services;
using Lms.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lms.Web.UITests.Tests;

public sealed class MississippiCollectorTests
{
    [Fact]
    public async Task UnchangedDetailsOlderThanThirtyDaysAreRefreshed()
    {
        await using var fixture = await FloridaBulkTestFixture.CreateAsync(false);
        using var handler = new LookupHandler();
        await using var collection = fixture.NewMississippiCollection(handler);
        await collection.CollectAsync();
        var export = (await collection.GetExportPathAsync(MississippiMrecCapture.FileName))!;
        using (var zip = ZipFile.Open(export, ZipArchiveMode.Update))
        {
            foreach (var kind in MississippiMrecCapture.Kinds)
            {
                var entry = zip.GetEntry(kind + "/manifest.json")!;
                MississippiManifest manifest;
                using (var stream = entry.Open())
                    manifest = JsonSerializer.Deserialize<MississippiManifest>(stream, MississippiMrecCapture.JsonOptions)!;
                manifest = manifest with { Details = manifest.Details.Select(detail => detail with
                    { Evidence = detail.Evidence with { RetrievedAtUtc = DateTime.UtcNow.AddDays(-31) } }).ToArray() };
                entry.Delete();
                using var target = zip.CreateEntry(kind + "/manifest.json").Open();
                JsonSerializer.Serialize(target, manifest, MississippiMrecCapture.JsonOptions);
            }
        }
        await collection.CollectAsync();
        Assert.Equal("Completed", (await collection.GetStatusAsync()).State);
        Assert.Equal(8, handler.ExactQueries);
    }
    [Fact]
    public async Task IncrementalCollectionFetchesNewAndChangedRecordsAndVerifiesDepartures()
    {
        await using var fixture = await FloridaBulkTestFixture.CreateAsync(false);
        using var handler = new LookupHandler { SalespersonCount = 51 };
        await using var collection = fixture.NewMississippiCollection(handler);
        await collection.CollectAsync();
        Assert.Equal("Completed", (await collection.GetStatusAsync()).State);
        Assert.Equal(54, handler.ExactQueries);
        handler.SalespersonCount = 52;
        await collection.CollectAsync();
        Assert.Equal("Completed", (await collection.GetStatusAsync()).State);
        Assert.Equal(55, handler.ExactQueries);
        handler.ChangedNumber = "123";
        await collection.CollectAsync();
        Assert.Equal("Completed", (await collection.GetStatusAsync()).State);
        Assert.Equal(56, handler.ExactQueries);
        handler.SalespersonCount = 50;
        await collection.CollectAsync();
        Assert.Equal("Completed", (await collection.GetStatusAsync()).State);
        Assert.Equal(58, handler.ExactQueries);
        var archive = await MississippiMrecImportService.ValidateAsync(
            (await collection.GetExportPathAsync(MississippiMrecCapture.FileName))!);
        Assert.Equal(2, archive.StatusObservations!.Count);
        Assert.All(archive.StatusObservations!, observation => Assert.Equal("Expired", observation.Status));
        Assert.DoesNotContain(archive.Rows, row => row.Number is "S-173" or "S-174");
        await using var scope = fixture.Services.CreateAsyncScope();
        var statistics = await new RegulatoryStatisticsService(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>())
            .GetAsync("Mississippi", bulkOnly: true);
        Assert.Equal(2, statistics.Records.Count(record => record.Classification == "Status changed"));
        Assert.Equal(2, Assert.Single(statistics.Statuses.Where(status => status.Status == "Expired")).Collected);
    }
    [Theory]
    [InlineData("S", "30386")]
    [InlineData("B", "10621")]
    [InlineData("C", "23826")]
    [InlineData("BR", "19282")]
    public async Task LiveExactLookupMatchesFullDetailWithinEfficiencyBudget(string kind, string numeric)
    {
        if (Environment.GetEnvironmentVariable("RUN_LIVE_MREC_TESTS") != "1") return;
        using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = true };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) };
        var url = MississippiMrecCapture.Url(kind);
        var initialBytes = await client.GetByteArrayAsync(url);
        var initial = MississippiMrecCapture.Parse(Encoding.UTF8.GetString(initialBytes));
        Assert.True(initial.Hidden.ContainsKey("__VIEWSTATE"));
        var timer = Stopwatch.StartNew();
        using var lookupResponse = await client.PostAsync(url,
            new FormUrlEncodedContent(MississippiMrecCapture.SearchForm(initial, kind, numeric)));
        lookupResponse.EnsureSuccessStatusCode();
        var lookupBytes = await lookupResponse.Content.ReadAsByteArrayAsync();
        var lookup = MississippiMrecCapture.Parse(Encoding.UTF8.GetString(lookupBytes));
        var row = Assert.Single(lookup.Rows);
        MississippiMrecCapture.ValidateLookup(kind, row, lookup);
        var post = new Dictionary<string, string>(lookup.Hidden);
        foreach (var pair in lookup.Selected) post[pair.Key] = pair.Value;
        post["__EVENTTARGET"] = row.Target;
        post["__EVENTARGUMENT"] = "";
        using var detailResponse = await client.PostAsync(url, new FormUrlEncodedContent(post));
        detailResponse.EnsureSuccessStatusCode();
        var detailBytes = await detailResponse.Content.ReadAsByteArrayAsync();
        var parsed = MississippiMrecCapture.Parse(Encoding.UTF8.GetString(detailBytes));
        var verified = MississippiMrecCapture.VerifyDetail(kind, row, parsed);
        Assert.Equal(kind + "-" + numeric, verified.Number);
        Assert.NotNull(verified.Expiration);
        Assert.True(lookupBytes.Length + detailBytes.Length < 1024 * 1024);
        var compact = MississippiMrecCapture.Compact(detailBytes);
        Assert.True(compact.Length < detailBytes.Length);
        Console.WriteLine($"Live {kind}: {lookupBytes.Length + detailBytes.Length:N0} response bytes; "
            + $"{timer.Elapsed.TotalSeconds:F2}s; {compact.Length:N0} compact detail bytes.");
    }

    [Fact]
    public async Task LiveRetainedStatewidePagesAndDetailsAgreeWithNativeParser()
    {
        var root = Environment.GetEnvironmentVariable("MREC_CAPTURE_CHECKPOINT");
        if (string.IsNullOrEmpty(root)) return;
        using var manifest = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(root, "manifest.json")));
        var pages = new Dictionary<int, MississippiForm>();
        foreach (var page in manifest.RootElement.GetProperty("pages").EnumerateArray())
        {
            var evidence = page.Deserialize<MississippiEvidence>(MississippiMrecCapture.JsonOptions)!;
            var parsed = MississippiMrecCapture.ReadEvidence(await File.ReadAllBytesAsync(Path.Combine(root, evidence.File)), evidence);
            Assert.Equal(page.GetProperty("total").GetInt32(), parsed.Total);
            Assert.Equal(page.GetProperty("rows").GetInt32(), parsed.Rows.Length);
            Assert.Equal(MississippiMrecCapture.Headers("S"), parsed.Headers);
            pages.Add(page.GetProperty("page").GetInt32(), parsed);
        }
        foreach (var detail in manifest.RootElement.GetProperty("details").EnumerateArray())
        {
            var evidence = detail.Deserialize<MississippiEvidence>(MississippiMrecCapture.JsonOptions)!;
            var parsed = MississippiMrecCapture.ReadEvidence(await File.ReadAllBytesAsync(Path.Combine(root, evidence.File)), evidence);
            var source = pages[detail.GetProperty("page").GetInt32()].Rows[detail.GetProperty("row").GetInt32() - 1];
            var verified = MississippiMrecCapture.VerifyDetail("S", source, parsed);
            Assert.Equal(MississippiMrecCapture.Date(detail.GetProperty("expiration").GetString()!), verified.Expiration);
            if (detail.TryGetProperty("lookup", out var lookup))
            {
                var lookupEvidence = lookup.Deserialize<MississippiEvidence>(MississippiMrecCapture.JsonOptions)!;
                MississippiMrecCapture.ValidateLookup("S", source, MississippiMrecCapture.ReadEvidence(
                    await File.ReadAllBytesAsync(Path.Combine(root, lookupEvidence.File)), lookupEvidence));
            }
        }
        Console.WriteLine($"Native parser independently verified {manifest.RootElement.GetProperty("details").GetArrayLength()} retained details and all statewide pages.");
    }

    [Fact]
    public async Task AutoCollectPublishesFourScopesAndCancellationPreservesExportAndSnapshot()
    {
        await using var fixture = await FloridaBulkTestFixture.CreateAsync(false);
        using var handler = new LookupHandler();
        await using var collection = fixture.NewMississippiCollection(handler);
        await collection.CollectAsync();
        var completed = await collection.GetStatusAsync();
        Assert.Equal("Completed", completed.State);
        Assert.Null(completed.NextRunAtUtc);
        var export = await collection.GetExportPathAsync(MississippiMrecCapture.FileName);
        Assert.NotNull(export);
        var verified = await MississippiMrecImportService.ValidateAsync(export);
        Assert.Equal(4, verified.Rows.Count);
        Assert.Equal(new[] { "S", "B", "C", "BR" }, handler.Scopes);
        Assert.Equal(4, handler.ExactQueries);
        Assert.Empty(Directory.GetFiles(fixture.Root, "*.html*", SearchOption.AllDirectories));
        Assert.True(handler.DetailRequestLengths.All(length => length < 4096));
        await collection.CollectAsync();
        completed = await collection.GetStatusAsync();
        Assert.Equal("Completed", completed.State);
        export = await collection.GetExportPathAsync(MississippiMrecCapture.FileName);
        Assert.Equal(4, handler.ExactQueries);
        var incremental = await MississippiMrecImportService.ValidateAsync(export!);
        Assert.Equal(verified.Rows.Select(r => r.Number), incremental.Rows.Select(r => r.Number));
        handler.Block = true;
        await collection.StartAsync();
        try
        {
            await handler.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Assert.ThrowsAsync<InvalidOperationException>(() => collection.StartAsync());
        }
        finally { await collection.CancelCollectionAsync(); }
        Assert.Equal("Cancelled", (await collection.GetStatusAsync()).State);
        Assert.Equal(export, await collection.GetExportPathAsync(MississippiMrecCapture.FileName));
        await using var scope = fixture.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.Equal(completed.SnapshotId, (await RegulatoryRoster.Published(db.RegulatoryDataSnapshots).FirstAsync()).Id);
        Assert.Equal(2, await db.RegulatoryLicensees.CountAsync(r => r.SnapshotId == completed.SnapshotId));
        Assert.Equal(2, await db.RegulatoryFirms.CountAsync(r => r.SnapshotId == completed.SnapshotId));
        Assert.False(await db.RegulatoryFirmLicenseeAffiliations.AnyAsync());
    }

    [Theory]
    [InlineData("lookup")]
    [InlineData("number")]
    [InlineData("challenge")]
    [InlineData("count")]
    [InlineData("redirect")]
    [InlineData("efficiency")]
    public async Task InvalidSourceNeverProducesImportablePackage(string failure)
    {
        var root = Path.Combine(Path.GetTempPath(), "mrec-collector-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var handler = new LookupHandler { Failure = failure };
            using var client = new HttpClient(handler);
            var provider = new MississippiMrecBulkRosterProvider();
            var path = Path.Combine(root, MississippiMrecCapture.FileName);
            await Assert.ThrowsAsync<InvalidDataException>(() => provider.DownloadFileAsync(
                client, path, provider.Files[0], default, (_, _) => { }));
            Assert.False(File.Exists(path));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task CampaignRetriesDeferredEmptyDetailBeforeCompletingUpdate()
    {
        var root = Path.Combine(Path.GetTempPath(), "mrec-campaign-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var gaps = Path.Combine(root, "review");
            var provider = new MississippiMrecBulkRosterProvider(gaps);
            var path = Path.Combine(root, MississippiMrecCapture.FileName);
            using var bad = new LookupHandler { Failure = "first-empty", SalespersonCount = 2 };
            using var client = new HttpClient(bad);
            await provider.DownloadFileAsync(client, path, provider.Files[0], default, (_, _) => { });
            Assert.Equal(new[] { "S", "B", "C", "BR" }, bad.Scopes);
            Assert.Equal(8, bad.ExactQueries);
            Assert.True(File.Exists(path));
            Assert.Empty(Directory.GetFiles(gaps, "*.json"));
            Assert.Equal(5, (await MississippiMrecImportService.ValidateAsync(path)).Rows.Count);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task CampaignRetainsDeferredReasonWhenFinalDetailRetryAlsoFails()
    {
        var root = Path.Combine(Path.GetTempPath(), "mrec-campaign-unresolved-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var gaps = Path.Combine(root, "review");
            var provider = new MississippiMrecBulkRosterProvider(gaps);
            var path = Path.Combine(root, MississippiMrecCapture.FileName);
            using var handler = new LookupHandler { Failure = "always-empty" };
            using var client = new HttpClient(handler);

            var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
                provider.DownloadFileAsync(client, path, provider.Files[0], default, (_, _) => { }));

            Assert.Contains("1 unresolved", error.Message);
            Assert.False(File.Exists(path));
            var gap = Assert.Single(await new CampaignDetailGaps(gaps).ReadAsync(default));
            Assert.Equal("S-123", gap.License);
            Assert.Equal(4, gap.Attempts);
            Assert.Contains("schema", gap.Reason, StringComparison.OrdinalIgnoreCase);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void ProviderIsOnDemandAndRecognizedByDirectoryAndStatistics()
    {
        var provider = new MississippiMrecBulkRosterProvider();
        Assert.True(provider.SupportsDownload);
        Assert.True(RegulatoryRoster.HasBulkProvider("Mississippi"));
        Assert.Equal(provider.ParserVersion, RegulatoryRoster.BulkParser("Mississippi"));
        Assert.Equal(MississippiMrecCapture.FileName, Assert.Single(provider.Files).Name);
    }

    [Fact]
    public async Task PaginationRetainsEveryStatewideIdentityWhileDetailsUseSingleRecordQueries()
    {
        var root = Path.Combine(Path.GetTempPath(), "mrec-pagination-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var handler = new LookupHandler { SalespersonCount = 51 };
            using var client = new HttpClient(handler);
            var provider = new MississippiMrecBulkRosterProvider();
            var path = Path.Combine(root, MississippiMrecCapture.FileName);
            await provider.DownloadFileAsync(client, path, provider.Files[0], default, (_, _) => { });
            var archive = await MississippiMrecImportService.ValidateAsync(path);
            Assert.Equal(54, archive.Rows.Count);
            Assert.Equal(51, archive.Rows.Count(r => r.Kind == "S"));
            Assert.Equal(54, handler.ExactQueries);
            Assert.Equal(54, archive.Rows.Select(r => r.Number).Distinct().Count());
            Assert.Equal(new[] { "S", "B", "C", "BR" }, handler.Scopes);
            Assert.Empty(Directory.GetFiles(root, "*.html*", SearchOption.AllDirectories));
        }
        finally { Directory.Delete(root, true); }
    }

    internal sealed class LookupHandler : HttpMessageHandler
    {
        public string? Failure { get; init; }
        public bool Block { get; set; }
        public TaskCompletionSource Blocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<string> Scopes { get; } = [];
        public List<int> DetailRequestLengths { get; } = [];
        public int ExactQueries { get; private set; }
        public int SalespersonCount { get; set; } = 1;
        public string? ChangedNumber { get; set; }
        private string kind = "S";
        private int page = 1;
        private string numeric = "123";
        private int rejectedDetailCalls;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Block)
            {
                Blocked.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
            }
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            var fields = body.Split('&', StringSplitOptions.RemoveEmptyEntries).Select(v => v.Split('=', 2))
                .ToDictionary(v => WebUtility.UrlDecode(v[0]), v => WebUtility.UrlDecode(v.Length > 1 ? v[1] : ""));
            if (request.RequestUri!.AbsoluteUri.Contains("Company", StringComparison.Ordinal)) kind = "C";
            else if (request.RequestUri.AbsoluteUri.Contains("Branch", StringComparison.Ordinal)) kind = "BR";
            else kind = fields.GetValueOrDefault("ctl00$Main$ddlLicenseType") ?? kind;
            var hidden = "<input type='hidden' name='__VIEWSTATE' value='session'><input type='hidden' name='__EVENTVALIDATION' value='valid'>";
            var isDetail = fields.GetValueOrDefault("__EVENTTARGET")?.EndsWith("$lnkBtnDetails", StringComparison.Ordinal) == true;
            string html;
            if (request.Method == HttpMethod.Get) html = hidden;
            else if (isDetail)
            {
                DetailRequestLengths.Add(body.Length);
                var prefix = kind is "S" or "B" ? "ctl00_Main_lblIndvLicense"
                    : kind == "C" ? "ctl00_Main_lblRealEstateCompanyLicense" : "ctl00_Main_lblRealEstateBranchLicense";
                var type = kind == "S" ? "Real Estate Salesperson" : "Real Estate Broker";
                html = hidden + string.Concat(new[] { ("Number", kind + "-" + (Failure == "number" ? "999" : numeric)),
                    ("Type", type), ("Status", "Active"), ("EffDate", "01/01/2026"), ("ExpDate", "12/31/2028"),
                    ("OrgIssueDate", "01/01/2020") }.Select(p => $"<span id='{prefix}{p.Item1}'>{p.Item2}</span>"));
                if (Failure == "efficiency") html += new string('x', 1024 * 1024);
                if (Failure == "always-empty" && kind == "S" && numeric == "123"
                    || Failure == "first-empty" && kind == "S" && numeric == "123"
                    && ++rejectedDetailCalls <= 3) html = "";
            }
            else
            {
                var exact = fields.GetValueOrDefault("ctl00$Main$txtLicenseNumber") is { Length: > 0 };
                if (exact)
                {
                    ExactQueries++;
                    numeric = fields["ctl00$Main$txtLicenseNumber"];
                    if (SalespersonCount == 1 || kind != "S") Assert.Equal("123", numeric);
                }
                else if (fields.GetValueOrDefault("__EVENTTARGET") == "ctl00$Main$lnkNextPage") page++;
                else
                {
                    page = 1;
                    Scopes.Add(kind);
                }
                if (fields.ContainsKey("ctl00$Main$btnSearch"))
                {
                    Assert.Equal(exact && kind == "S" && int.Parse(numeric) >= 123 + SalespersonCount
                        ? "" : "ACTIVE", fields["ctl00$Main$ddlLicenseStatus"]);
                    foreach (var filter in new[] { "ddlState", "ddlCity", "ddlCounty", "txtName" })
                        Assert.Equal("", fields["ctl00$Main$" + filter]);
                }
                var type = kind == "S" ? "Real Estate Salesperson" : "Real Estate Broker";
                var name = exact && Failure == "lookup" ? "Changed" : "Example " + kind;
                var total = kind == "S" ? SalespersonCount : 1;
                var numbers = exact ? new[] { numeric }
                    : total == 1 ? new[] { "123" } : Enumerable.Range((page - 1) * 50 + 123,
                        Math.Min(50, total - (page - 1) * 50)).Select(n => n.ToString()).ToArray();
                string Row(string number)
                {
                    var rowName = name + (kind == "S" && number == ChangedNumber ? " Updated" : "");
                    var status = exact && fields.GetValueOrDefault("ctl00$Main$ddlLicenseStatus") == "" ? "Expired" : "Active";
                    var row = kind is "S" or "B"
                        ? new[] { rowName, number, type, status, "Resident", "Jackson", "MS", "Hinds" }
                        : new[] { rowName, number, status, "Jackson MS" };
                    return "<tr><td><a href=\"javascript:__doPostBack('x$lnkBtnDetails','')\">View Details</a></td>"
                        + string.Concat(row.Select(v => $"<td>{v}</td>")) + "</tr>";
                }
                html = hidden + (exact ? "" : $"<span>{(Failure == "count" ? 2 : total)} records found - Page {page} of {(total + 49) / 50}</span>")
                    + "<table id='ctl00_Main_gvLicensees'><tr>"
                    + string.Concat(MississippiMrecCapture.Headers(kind).Select(h => $"<th>{h}</th>"))
                    + "</tr>" + string.Concat(numbers.Select(Row)) + "</table>";
            }
            if (Failure == "challenge") html = "<html>Access challenge</html>";
            var response = new HttpResponseMessage(Failure == "redirect" ? HttpStatusCode.Redirect : HttpStatusCode.OK)
            {
                RequestMessage = request, Content = new StringContent(html, Encoding.UTF8, "text/html")
            };
            if (Failure == "redirect") response.Headers.Location = new Uri("https://example.invalid/");
            return response;
        }
    }

    public sealed class MississippiBulkUiTests(TennesseeWebHostFixture fixture) : IClassFixture<TennesseeWebHostFixture>
    {
        [Fact]
        public async Task ImportFolderAndExportsUseMississippiProviderWithoutScheduling()
        {
            if (Environment.GetEnvironmentVariable("RUN_UI_TESTS") != "1") return;
            var root = Path.Combine(Path.GetTempPath(), "mrec-ui-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                var path = Path.Combine(root, MississippiMrecCapture.FileName);
                using (var handler = new MississippiCollectorTests.LookupHandler())
                using (var client = new HttpClient(handler))
                {
                    var provider = new MississippiMrecBulkRosterProvider();
                    await provider.DownloadFileAsync(client, path, provider.Files[0], default, (_, _) => { });
                }
                foreach (var directory in Directory.GetDirectories(root))
                    Directory.Delete(directory, true);
                await using var context = await fixture.CreateBrowserContextAsync();
                var page = await context.NewPageAsync();
                await fixture.SignInAsync(page, "admin@wlr.com", "Admin123!", "/admin/regulatory-statistics?state=Mississippi");
                var collector = page.GetByRole(AriaRole.Region, new() { Name = "Mississippi bulk collection", Exact = true });
                var stylesheet = await page.APIRequest.GetAsync($"{fixture.BaseUrl}/Lms.Web.styles.css");
                Assert.Equal(200, stylesheet.Status);
                var folderStyle = await collector.Locator(".folder-action input[type=file]")
                    .EvaluateAsync<string>("input => getComputedStyle(input).opacity");
                Assert.Equal("0", folderStyle);
                await Assertions.Expect(collector.GetByRole(AriaRole.Button, new() { Name = "Auto Collect", Exact = true })).ToBeEnabledAsync();
                await Assertions.Expect(collector.Locator("input[webkitdirectory]")).ToBeEnabledAsync();
                await Assertions.Expect(collector).ToContainTextAsync("Disabled (on-demand collection only)");
                var unknown = await page.APIRequest.GetAsync($"{fixture.BaseUrl}/admin/mississippi-bulk/exports/unknown.json");
                Assert.Equal(404, unknown.Status);
                await using (var anonymous = await fixture.CreateBrowserContextAsync())
                {
                    var denied = await anonymous.APIRequest.GetAsync($"{fixture.BaseUrl}/admin/mississippi-bulk/exports/manifest.json",
                        new() { MaxRedirects = 0 });
                    Assert.Equal(302, denied.Status);
                }
                await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                    .UseSqlite($"Data Source={fixture.DatabasePath}").Options);
                await db.RegulatoryDataSnapshots.Where(s => s.State == "Mississippi").ExecuteDeleteAsync();
                var id = new Guid(Convert.FromHexString((await MississippiMrecImportService.ValidateAsync(path)).Hash).AsSpan(0, 16));
                await collector.Locator("input[type=file]").SetInputFilesAsync(root);
                await Assertions.Expect(collector).ToContainTextAsync(id.ToString(), new() { Timeout = 30_000 });
                Assert.Equal(2, await db.RegulatoryLicensees.CountAsync(r => r.SnapshotId == id));
                Assert.Equal(2, await db.RegulatoryFirms.CountAsync(r => r.SnapshotId == id));
                var url = $"{fixture.BaseUrl}/admin/mississippi-bulk/exports/{MississippiMrecCapture.FileName}";
                var export = await page.APIRequest.GetAsync(url);
                Assert.Equal(200, export.Status);
                var original = await export.BodyAsync();
                Assert.Equal(await File.ReadAllBytesAsync(path), original);
                await collector.Locator("input[type=file]").SetInputFilesAsync(root);
                await Assertions.Expect(collector.Locator("input[type=file]")).ToBeEnabledAsync(new() { Timeout = 30_000 });
                Assert.Equal(1, await db.RegulatoryDataSnapshots.CountAsync(s => s.State == "Mississippi"));
                using (var zip = System.IO.Compression.ZipFile.Open(path, System.IO.Compression.ZipArchiveMode.Update))
                {
                    await using var stream = zip.CreateEntry("S/unreferenced.json").Open();
                    await stream.WriteAsync(Encoding.UTF8.GetBytes("{}"));
                }
                await collector.Locator("input[type=file]").SetInputFilesAsync(root);
                await Assertions.Expect(collector.GetByRole(AriaRole.Alert)).ToContainTextAsync("unreferenced", new() { Timeout = 30_000 });
                var retained = await page.APIRequest.GetAsync(url);
                Assert.Equal(original, await retained.BodyAsync());
                Assert.Equal(id, (await RegulatoryRoster.Published(db.RegulatoryDataSnapshots.Where(s => s.State == "Mississippi")).FirstAsync()).Id);
                await page.GotoAsync($"{fixture.BaseUrl}/admin/regulatory-directory?state=Mississippi");
                await Assertions.Expect(page.GetByRole(AriaRole.Region, new() { Name = "Mississippi bulk collection", Exact = true })
                    .GetByRole(AriaRole.Button, new() { Name = "Auto Collect", Exact = true })).ToBeEnabledAsync();
                await Assertions.Expect(page.GetByRole(AriaRole.Button, new() { Name = "Refresh", Exact = false })).ToHaveCountAsync(0);
                await Assertions.Expect(page.GetByRole(AriaRole.Button, new() { Name = "Load approved licensees", Exact = true })).ToHaveCountAsync(0);
                await Assertions.Expect(page.GetByRole(AriaRole.Button, new() { Name = "Load campaign targets", Exact = true })).ToHaveCountAsync(0);
                db.RegulatoryDataSnapshots.Add(new Lms.Domain.Entities.RegulatoryDataSnapshot
                {
                    State = "Mississippi", SourceName = "Automatic directory update regression",
                    SourceUrl = MississippiMrecCapture.SourcePage, RetrievedAtUtc = DateTime.UtcNow,
                    ImportedAtUtc = DateTime.UtcNow, Status = Lms.Domain.Entities.RegulatorySnapshotStatuses.PendingReview
                });
                await db.SaveChangesAsync();
                await Assertions.Expect(page.GetByRole(AriaRole.Cell, new() { Name = "Automatic directory update regression Open source", Exact = true }))
                    .ToBeVisibleAsync(new() { Timeout = 45_000 });
            }
            finally { Directory.Delete(root, true); }
        }
    }
}
