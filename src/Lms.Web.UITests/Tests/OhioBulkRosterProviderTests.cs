using System.Net;
using System.Text;
using Lms.Application.Data;
using Lms.Application.Services;
using Lms.Domain.Entities;
using Lms.Web.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Lms.Web.UITests.Tests;

public sealed class OhioBulkRosterProviderTests
{
    [Fact]
    public async Task Collection_DownloadsValidatesImportsAndPublishesRoster()
    {
        var root = Path.Combine(Path.GetTempPath(), "ohio-collection-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        using var handler = new OhioHandler();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(connection);
        services.AddDbContext<ApplicationDbContext>(options => options.UseSqlite(connection));
        services.AddScoped<OhioBulkImportService>();
        await using var serviceProvider = services.BuildServiceProvider();
        await using (var scope = serviceProvider.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Database.EnsureCreatedAsync();

        await using var collection = new OhioBulkCollectionService(
            serviceProvider.GetRequiredService<IServiceScopeFactory>(),
            new OhioHttpFactory(handler),
            new OhioApplicationLifetime(),
            new OhioTestEnvironment(root),
            Options.Create(new OhioBulkCollectionOptions { ArchiveDirectory = "stored", WeeklyEnabled = false }),
            serviceProvider.GetRequiredService<ILogger<OhioBulkCollectionService>>());

        try
        {
            await collection.CollectAsync();

            var status = await collection.GetStatusAsync();
            Assert.Equal("Completed", status.State);
            Assert.NotNull(status.SnapshotId);
            Assert.Equal(2, Assert.Single(status.Files).Rows);
            Assert.Equal("Downloaded and validated", status.Files[0].State);
            Assert.NotNull(await collection.GetExportPathAsync(OhioBulkImportService.FileName));
            Assert.NotNull(await collection.GetExportPathAsync("manifest.json"));

            await using var scope = serviceProvider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            Assert.Equal(2, await db.RegulatorySourceRecords.CountAsync());
            Assert.Single(await db.RegulatoryLicensees.ToListAsync());
            Assert.Single(await db.RegulatoryFirms.ToListAsync());
            Assert.Single(await db.RegulatoryFirmLicenseeAffiliations.ToListAsync());
            var published = await RegulatoryRoster.Published(db.RegulatoryDataSnapshots).SingleAsync();
            Assert.Equal(status.SnapshotId, published.Id);
            Assert.Equal("Ohio", published.State);
            Assert.Equal(RegulatorySnapshotStatuses.Approved, published.Status);
            Assert.Equal(3, handler.Calls);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task Downloader_GeneratesFreeRosterAndVerifiesDownloadedRowsAgainstPublishedCount()
    {
        using var handler = new OhioHandler();
        using var client = new HttpClient(handler);
        var provider = new OhioBulkRosterProvider();
        var path = NewPath();
        try
        {
            var result = await provider.DownloadFileAsync(client, path, provider.Files[0], CancellationToken.None, (_, _) => { });
            Assert.Equal(new FileInfo(path).Length, result.Bytes);
            Assert.Equal(2, await provider.CheckFileAsync(path, provider.Files[0], CancellationToken.None));
            Assert.Equal(3, handler.Calls);
            Assert.Contains("ctl00%24MainContentPlaceHolder%24ckbRoster0=on", handler.PostBody);
            Assert.Contains("ctl00%24MainContentPlaceHolder%24btnRosterContinue=Continue", handler.PostBody);
            Assert.Equal(9, handler.PostBody.Split("lbMultipleCredentialTypePrefix", StringSplitOptions.None).Length - 1);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public async Task Downloader_RejectsChangedCredentialOptionsBeforePosting()
    {
        using var handler = new OhioHandler(changeCredentialOption: true);
        using var client = new HttpClient(handler);
        var provider = new OhioBulkRosterProvider();
        var path = NewPath();
        try
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => provider.DownloadFileAsync(client, path,
                provider.Files[0], CancellationToken.None, (_, _) => { }));
            Assert.Equal(1, handler.Calls);
            Assert.False(File.Exists(path));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    private static string NewPath() => Path.Combine(Path.GetTempPath(), "ohio-provider-" + Guid.NewGuid().ToString("N") + ".csv");

    private sealed class OhioHttpFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            Assert.Equal("OhioBulk", name);
            return new HttpClient(handler, disposeHandler: false);
        }
    }

    private sealed class OhioApplicationLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }

    private sealed class OhioTestEnvironment(string root) : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "Tests";
        public string EnvironmentName { get; set; } = "Testing";
        public string ContentRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = root;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class OhioHandler(bool changeCredentialOption = false) : HttpMessageHandler
    {
        private static readonly IReadOnlyDictionary<string, string> CredentialOptions = new Dictionary<string, string>
        {
            ["Associate Broker (BRKA)"] = "78",
            ["Branch Office (BBB)"] = "12",
            ["Broker (BRK)"] = "3",
            ["Real Estate Company (REC)"] = "44",
            ["Management Level Broker (BRKM)"] = "79",
            ["Management Level Salesperson (SALM)"] = "77",
            ["Principal Broker (BRKP)"] = "81",
            ["Salesperson (SAL)"] = "11",
            ["Sole Proprietor (SOLE)"] = "61"
        };
        public int Calls { get; private set; }
        public string PostBody { get; private set; } = "";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            var url = request.RequestUri!.AbsoluteUri;
            if (request.Method == HttpMethod.Get && url == OhioBulkImportService.SourcePage)
            {
                var options = string.Join("", CredentialOptions.Select((option, index) =>
                    $"<option value=\"{(changeCredentialOption && index == 0 ? "999" : option.Value)}\">{option.Key}</option>"));
                var html = """
                    <form method="post" action="./GenerateRoster.aspx">
                    <input type="hidden" name="__VIEWSTATE" value="view-state" />
                    <input type="hidden" name="__VIEWSTATEGENERATOR" value="generator" />
                    <span><input id="ctl00_MainContentPlaceHolder_ckbRoster0" type="checkbox" name="ctl00$MainContentPlaceHolder$ckbRoster0" /></span>Real Estate and Profession Licensing (No Fee Required)
                    <select name="ctl00$MainContentPlaceHolder$ucSearchCriteria140$lbMultipleCredentialTypePrefix" multiple="multiple">
                    """ + options + """
                    </select>
                    </form>
                    """;
                var response = WithRequest(request, Html(html));
                response.Headers.TryAddWithoutValidation("Set-Cookie", "session=abc; path=/; HttpOnly");
                return response;
            }
            if (request.Method == HttpMethod.Post && url == OhioBulkImportService.SourcePage)
            {
                Assert.Contains("session=abc", string.Join(";", request.Headers.GetValues("Cookie")));
                PostBody = await request.Content!.ReadAsStringAsync(cancellationToken);
                return WithRequest(request, Html("""
                    <table><tr>
                    <td><input type="radio" /></td>
                    <td>Real Estate and Profession Licensing</td>
                    <td>2 records found</td><td>Ready for Download</td>
                    <td><input type="submit" RosterIdnt="123" /></td>
                    </tr></table>
                    """));
            }
            if (request.Method == HttpMethod.Get
                && url == OhioBulkImportService.DownloadUrl + "?Idnt=123&Type=Comma")
            {
                Assert.Contains("session=abc", string.Join(";", request.Headers.GetValues("Cookie")));
                var csv = BuildCsv();
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(csv, Encoding.UTF8, "text/csv")
                };
                return WithRequest(request, response);
            }
            throw new InvalidOperationException($"Unexpected Ohio source request: {request.Method} {url}");
        }

        private static HttpResponseMessage Html(string html) =>
            new(HttpStatusCode.OK) { Content = new StringContent(html, Encoding.UTF8, "text/html") };

        private static HttpResponseMessage WithRequest(HttpRequestMessage request, HttpResponseMessage response)
        {
            response.RequestMessage = request;
            return response;
        }

        private static string BuildCsv()
        {
            var company = new string[OhioBulkImportService.RecordColumns];
            Array.Fill(company, "");
            company[5] = "Example Realty";
            company[6] = "F1";
            company[14] = "Real Estate Company";
            company[15] = "ACTIVE";
            var salesperson = new string[OhioBulkImportService.RecordColumns];
            Array.Fill(salesperson, "");
            salesperson[1] = "Taylor";
            salesperson[3] = "Agent";
            salesperson[6] = "S1";
            salesperson[14] = "Real Estate Salesperson";
            salesperson[15] = "ACTIVE";
            salesperson[21] = "F1";
            salesperson[22] = "Example Realty";
            return string.Join(',', OhioBulkImportService.Headers) + "\n"
                + string.Join(',', company) + "\n" + string.Join(',', salesperson) + "\n";
        }
    }
}
