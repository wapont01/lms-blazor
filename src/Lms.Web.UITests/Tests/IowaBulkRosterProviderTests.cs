using System.Net;
using System.Text;
using Lms.Application.Data;
using Lms.Application.Services;
using Lms.Domain.Entities;
using Lms.Web.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lms.Web.UITests.Tests;

public sealed class IowaBulkRosterProviderTests
{
    [Fact]
    public async Task CollectionDownloadsBothOfficialGroupsAndPublishesIdempotentlyWithoutBrowser()
    {
        var root = Path.Combine(Path.GetTempPath(), $"iowa-collection-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        using var handler = new IowaHandler();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ApplicationDbContext>(options => options.UseSqlite(connection));
        services.AddScoped<IowaPlbBulkImportService>();
        await using var provider = services.BuildServiceProvider();
        await using (var scope = provider.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Database.EnsureCreatedAsync();
        await using var collection = new IowaBulkCollectionService(
            provider.GetRequiredService<IServiceScopeFactory>(), new TestHttpFactory(handler),
            new TestLifetime(), new TestEnvironment(root),
            Options.Create(new IowaBulkCollectionOptions { ArchiveDirectory = "stored", WeeklyEnabled = false }),
            provider.GetRequiredService<ILogger<IowaBulkCollectionService>>());
        try
        {
            await collection.CollectAsync();
            var first = await collection.GetStatusAsync();
            Assert.Equal("Completed", first.State);
            Assert.Equal(2, first.Files.Count);
            Assert.All(first.Files, file => Assert.Equal("Downloaded and validated", file.State));
            Assert.NotNull(await collection.GetExportPathAsync(IowaPlbBulkImportService.AkFile));
            Assert.NotNull(await collection.GetExportPathAsync(IowaPlbBulkImportService.LzFile));
            await collection.CollectAsync();
            var second = await collection.GetStatusAsync();
            Assert.Equal(first.SnapshotId, second.SnapshotId);
            Assert.Equal(first.SnapshotId, second.PreviousSnapshotId);
            await using var scope = provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            Assert.Equal(4, await db.RegulatorySourceRecords.CountAsync());
            Assert.Equal(2, await db.RegulatoryLicensees.CountAsync());
            Assert.Single(await db.RegulatoryFirms.ToListAsync());
            Assert.False(await db.RegulatoryFirmLicenseeAffiliations.AnyAsync());
            Assert.Equal(RegulatorySnapshotStatuses.Approved, (await db.RegulatoryDataSnapshots.SingleAsync()).Status);
            Assert.Equal(16, handler.Calls);
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("state")]
    [InlineData("option")]
    [InlineData("host")]
    [InlineData("html")]
    [InlineData("filename")]
    [InlineData("rows")]
    [InlineData("truncated")]
    public async Task DownloaderRejectsChangedFormsRedirectsInvalidAttachmentsAndCountMismatch(string failure)
    {
        using var handler = new IowaHandler(failure);
        using var client = new HttpClient(handler);
        var provider = new IowaPlbBulkRosterProvider();
        var path = Path.Combine(Path.GetTempPath(), $"iowa-download-{Guid.NewGuid():N}.csv");
        try
        {
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                provider.DownloadFileAsync(client, path, provider.Files[0], CancellationToken.None, (_, _) => { }));
            if (failure is "state" or "option") Assert.Equal(1, handler.Calls);
            if (failure == "host") Assert.Equal(3, handler.Calls);
        }
        finally { File.Delete(path); }
    }

    internal static string Csv(bool lz) => string.Join(",", IowaPlbBulkImportService.Headers) + "\n"
        + $"{(lz ? "S2" : "S1")},Real Estate Salesperson,Active,Exam,Published Person,,Individual,2020-01-02,12/31/2027,Published Firm,\n"
        + "F1,Real Estate Firm,Active,Not Applicable,Published Firm,,Firm,2020-01-02,12/31/2027,,\n";
    private sealed class IowaHandler(string? failure = null) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        private bool lz;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            var step = (Calls - 1) % 4;
            string content;
            string mediaType = "text/html";
            if (step == 0)
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                var option = failure == "option" ? "changed" : "Real Estate Commission";
                content = Hidden(failure == "state") + $"""
                    <select name="form:licenseBoard"><option value="{option}">Board</option></select>
                    <select name="form:licenseStatus"><option value="Active">Active</option></select>
                    <select name="form:lastNameGroup"><option value="A-K">A-K</option><option value="L-Z">L-Z</option></select>
                    <input type="submit" name="form:search" value="Search" />
                    """;
            }
            else if (step == 1)
            {
                Assert.Equal(HttpMethod.Post, request.Method);
                var body = await request.Content!.ReadAsStringAsync(ct);
                Assert.Contains("form%3AlicenseBoard=Real+Estate+Commission", body);
                Assert.Contains("form%3AlicenseStatus=Active", body);
                Assert.DoesNotContain("city", body);
                Assert.DoesNotContain("zip", body);
                Assert.Contains("SESSION=sample", Assert.Single(request.Headers.GetValues("Cookie")));
                lz = body.Contains("form%3AlastNameGroup=L-Z", StringComparison.Ordinal);
                content = Hidden(false) + $"Viewing 1-2 of {(failure == "rows" ? 3 : 2)}"
                    + """<a onclick="jsfcljs(document.getElementById('form'),'form:download,form:download','_blank');">Download Results</a>""";
            }
            else if (step == 2)
            {
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.Contains("form%3Adownload=form%3Adownload", await request.Content!.ReadAsStringAsync(ct));
                content = failure == "host" ? """window.location.replace('https://example.invalid/downloadsearchresults?Query=sample')"""
                    : """window.location.replace('/downloadsearchresults?Query=sample')""";
            }
            else
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal("/downloadsearchresults", request.RequestUri!.AbsolutePath);
                content = Csv(lz);
                mediaType = failure == "html" ? "text/html" : "application/octet-stream";
            }
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request, Content = new StringContent(content, Encoding.UTF8, mediaType)
            };
            if (step == 0) response.Headers.Add("Set-Cookie", "SESSION=sample; Path=/; Secure");
            if (step == 3)
            {
                response.Content.Headers.TryAddWithoutValidation("Content-Disposition",
                    failure == "filename" ? "attachment; filename=wrong.csv"
                        : "attachment; filename=Iowa_PLB_Export 2026_11_06-12_32_51.csv");
                if (failure == "truncated") response.Content.Headers.ContentLength = 10000;
            }
            return response;
        }
        private static string Hidden(bool omitState) =>
            (omitState ? "" : """<input type="hidden" name="com.salesforce.visualforce.ViewState" value="state&amp;value" />""")
            + """<input type="hidden" name="com.salesforce.visualforce.ViewStateMAC" value="mac" />""";
    }
    private sealed class TestHttpFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            Assert.Equal("IowaBulk", name);
            return new(handler, disposeHandler: false);
        }
    }
    private sealed class TestLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }
    private sealed class TestEnvironment(string root) : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "Tests";
        public string EnvironmentName { get; set; } = "Testing";
        public string ContentRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = root;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }
}
