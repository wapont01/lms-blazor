using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Lms.Application.Services;
using Lms.Web.Services;
using Xunit;

namespace Lms.Web.UITests.Tests;

public sealed class MissouriMoproBulkRosterProviderTests
{
    [Fact]
    public async Task DiscoversCurrentOfficialFileUrlAndValidatesOriginalZip()
    {
        using var handler = new Handler();
        using var client = new HttpClient(handler);
        var provider = new MissouriMoproBulkRosterProvider();
        var root = Path.Combine(Path.GetTempPath(), $"mo-provider-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var file = provider.Files.Single(f => f.Name == "brk.zip");
            var path = Path.Combine(root, file.Name);
            var result = await provider.DownloadFileAsync(client, path, file, CancellationToken.None, (_, _) => { });
            Assert.Equal(3, handler.Calls);
            Assert.Equal(new FileInfo(path).Length, result.Bytes);
            Assert.Equal(0, await provider.CheckFileAsync(path, file, CancellationToken.None));
            Assert.True(File.Exists(path + ".listing.json"));
            Assert.True(File.Exists(path + ".source.html"));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData("origin")]
    [InlineData("files")]
    [InlineData("failed")]
    [InlineData("duplicate")]
    public void RejectsUntrustedOrIncompleteSourceListings(string failure) =>
        Assert.Throws<InvalidDataException>(() => MissouriMoproBulkRosterProvider.DownloadUrl(Listing(failure), "brk.zip"));

    [Theory]
    [InlineData("redirect")]
    [InlineData("bootstrap")]
    [InlineData("zip")]
    public async Task RejectsChangedWorkflowOrNonZipWithoutImport(string failure)
    {
        using var handler = new Handler(failure);
        using var client = new HttpClient(handler);
        var provider = new MissouriMoproBulkRosterProvider();
        var root = Path.Combine(Path.GetTempPath(), $"mo-invalid-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => provider.DownloadFileAsync(client,
                Path.Combine(root, "brk.zip"), provider.Files.Single(f => f.Name == "brk.zip"),
                CancellationToken.None, (_, _) => { }));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static string Listing(string? failure = null)
    {
        var files = MissouriMoproBulkImportService.Definitions.Select(f => new
        {
            fileName = f.Name.ToUpperInvariant(),
            fileUrl = failure == "origin" ? "https://example.invalid/export.zip"
                : "https://modpr.file.force.com/sfc/dist/version/download/?ids=current",
            licenseName = Path.GetFileNameWithoutExtension(f.Name)
        }).ToArray();
        if (failure == "files") files = files[..^1];
        if (failure == "duplicate") files[0] = files[1];
        return JsonSerializer.Serialize(new
        {
            actions = new[] { new { state = failure == "failed" ? "ERROR" : "SUCCESS", returnValue = new { returnValue = files } } }
        });
    }

    private sealed class Handler(string? failure = null) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Assert.True(request.Headers.ConnectionClose);
            byte[] bytes;
            if (Calls == 1)
            {
                var context = Uri.EscapeDataString(JsonSerializer.Serialize(new
                {
                    fwuid = "current-framework", loaded = new Dictionary<string, string> { ["APPLICATION@markup://siteforce:communityApp"] = "current-app" }
                }));
                bytes = Encoding.UTF8.GetBytes(failure == "bootstrap" ? "<html>Changed</html>"
                    : $"<script src=\"/license/s/sfsites/l/{context}/resources.js?current\"></script>");
            }
            else if (Calls == 2)
            {
                Assert.Equal(HttpMethod.Post, request.Method);
                var body = WebUtility.UrlDecode(await request.Content!.ReadAsStringAsync(ct));
                Assert.Contains("getFilesForSelectedBoard", body);
                Assert.Contains("current-framework", body);
                Assert.Contains("Real Estate", body);
                Assert.Contains("aura.token=null", body);
                bytes = Encoding.UTF8.GetBytes(Listing());
            }
            else
            {
                Assert.Equal("modpr.file.force.com", request.RequestUri!.Host);
                if (failure == "zip") bytes = Encoding.UTF8.GetBytes("<html>Not a ZIP</html>");
                else
                {
                    using var memory = new MemoryStream();
                    using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
                    {
                        zip.CreateEntry("FILEDESC.TXT");
                        using var writer = new StreamWriter(zip.CreateEntry("BRK.TXT").Open(), new UTF8Encoding(false));
                        writer.WriteLine(string.Join("\t", MissouriMoproBulkImportService.BrokerHeaders));
                    }
                    bytes = memory.ToArray();
                }
            }
            return new(HttpStatusCode.OK)
            {
                RequestMessage = failure == "redirect" ? new(HttpMethod.Get, "https://example.invalid/") : request,
                Content = new ByteArrayContent(bytes)
            };
        }
    }
}
