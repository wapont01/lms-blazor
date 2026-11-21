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

public sealed class UtahBulkRosterProviderTests
{
    [Fact]
    public async Task CollectionDownloadsBothSummariesWithoutBrowserAndPublishesIdempotently()
    {
        var root = Path.Combine(Path.GetTempPath(), $"utah-collection-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        using var handler = new UtahHandler();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ApplicationDbContext>(options => options.UseSqlite(connection));
        services.AddScoped<UtahDreBulkImportService>();
        await using var provider = services.BuildServiceProvider();
        await using (var scope = provider.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Database.EnsureCreatedAsync();
        await using var collection = new UtahBulkCollectionService(
            provider.GetRequiredService<IServiceScopeFactory>(), new TestHttpFactory(handler),
            new TestLifetime(), new TestEnvironment(root),
            Options.Create(new UtahBulkCollectionOptions { ArchiveDirectory = "stored", WeeklyEnabled = false }),
            provider.GetRequiredService<ILogger<UtahBulkCollectionService>>());
        try
        {
            await collection.CollectAsync();
            var first = await collection.GetStatusAsync();
            Assert.Equal("Completed", first.State);
            Assert.Equal(2, first.Files.Count);
            Assert.All(first.Files, file => Assert.Equal("Downloaded and validated", file.State));
            Assert.NotNull(await collection.GetExportPathAsync(UtahDreBulkImportService.IndividualsFile));
            Assert.NotNull(await collection.GetExportPathAsync(UtahDreBulkImportService.CompaniesFile));
            await collection.CollectAsync();
            var second = await collection.GetStatusAsync();
            Assert.Equal(first.SnapshotId, second.SnapshotId);
            Assert.Equal(first.SnapshotId, second.PreviousSnapshotId);
            await using var scope = provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            Assert.Equal(3, await db.RegulatorySourceRecords.CountAsync());
            Assert.Equal(2, await db.RegulatoryLicensees.CountAsync());
            Assert.Single(await db.RegulatoryFirms.ToListAsync());
            Assert.Single(await db.RegulatoryFirmLicenseeAffiliations.ToListAsync());
            Assert.Equal(RegulatorySnapshotStatuses.Approved, (await db.RegulatoryDataSnapshots.SingleAsync()).Status);
            Assert.Equal(8, handler.Calls);
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("csrf")]
    [InlineData("button")]
    [InlineData("html")]
    [InlineData("filename")]
    [InlineData("redirect")]
    [InlineData("truncated")]
    public async Task DownloaderRejectsChangedFormsChallengesAndInvalidAttachments(string failure)
    {
        using var handler = new UtahHandler(failure);
        using var client = new HttpClient(handler);
        var provider = new UtahDreBulkRosterProvider();
        var path = Path.Combine(Path.GetTempPath(), $"utah-download-{Guid.NewGuid():N}.csv");
        try
        {
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                provider.DownloadFileAsync(client, path, provider.Files[0], CancellationToken.None, (_, _) => { }));
            if (failure is "csrf" or "button") Assert.Equal(1, handler.Calls);
        }
        finally { File.Delete(path); }
    }

    internal static string Csv(bool companies) => string.Join(",", UtahDreBulkImportService.Headers) + "\n"
        + (companies
            ? "C1,Real Estate Company,,,,Active,1/2/2020,,Published Realty,C1,B1\n"
            : "B1,Principal Broker,Smith,Jane,,Active,1/2/2020,11/1/2027,Published Realty,C1,B1\n"
                + "S1,Sales Agent,Jones,Alex,,Expired,1/2/2020,11/1/2025,Published Realty,C1,B1\n");

    private sealed class UtahHandler(string? failure = null) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Assert.Equal(UtahDreBulkImportService.SourcePage, request.RequestUri!.AbsoluteUri);
            HttpResponseMessage response;
            if (request.Method == HttpMethod.Get)
            {
                var csrf = failure == "csrf" ? "" : """<input type="hidden" name="_csrf" value="token&amp;value" />""";
                var button = failure == "button" ? "changed" : "7700N";
                response = new(HttpStatusCode.OK)
                {
                    Content = new StringContent($"""
                        <form method="post" action="/rer/relv/search.html">
                        {csrf}
                        <input type="submit" name="{button}" value="Download Real Estate Agents and Brokers Summary" />
                        <input type="submit" name="7700Y" value="Download Real Estate Company Summary" />
                        </form>
                        """, Encoding.UTF8, "text/html")
                };
                response.Headers.Add("Set-Cookie", "JSESSIONID=sample; Path=/rer; Secure; HttpOnly");
            }
            else
            {
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.Equal("JSESSIONID=sample", Assert.Single(request.Headers.GetValues("Cookie")));
                Assert.Equal(UtahDreBulkImportService.SourcePage, request.Headers.Referrer!.AbsoluteUri);
                var body = await request.Content!.ReadAsStringAsync(ct);
                Assert.Contains("_csrf=token%26value", body);
                var companies = body.Contains("7700Y=", StringComparison.Ordinal);
                Assert.Contains(companies ? "7700Y=Download+Real+Estate+Company+Summary"
                    : "7700N=Download+Real+Estate+Agents+and+Brokers+Summary", body);
                response = new(HttpStatusCode.OK)
                {
                    Content = new StringContent(Csv(companies), Encoding.UTF8,
                        failure == "html" ? "text/html" : "application/vnd.ms-excel")
                };
                var filename = failure == "filename" ? "wrong.csv"
                    : companies ? UtahDreBulkImportService.CompaniesFile : UtahDreBulkImportService.IndividualsFile;
                response.Content.Headers.ContentDisposition = new("attachment") { FileName = filename };
                if (failure == "truncated") response.Content.Headers.ContentLength = 10000;
                if (failure == "redirect")
                {
                    response.RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://example.invalid/");
                    return response;
                }
            }
            response.RequestMessage = request;
            return response;
        }
    }
    private sealed class TestHttpFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            Assert.Equal("UtahBulk", name);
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
