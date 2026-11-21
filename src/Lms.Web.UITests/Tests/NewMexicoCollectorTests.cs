using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lms.Application.Services;
using Lms.Web.Services;
using Xunit;

namespace Lms.Web.UITests.Tests;

public sealed class NewMexicoCollectorTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResumesVerifiedCategoriesOnlyAfterSourceRecheck(bool drift)
    {
        var root = Path.Combine(Path.GetTempPath(), "new-mexico-resume-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var checkpoints = Path.Combine(root, "checkpoints");
            var path = Path.Combine(root, NewMexicoRldCapture.CaptureFileName);
            var provider = new NewMexicoRldBulkRosterProvider(checkpoints);
            using var initialHandler = new LookupHandler(false);
            using var initialClient = new HttpClient(initialHandler) { Timeout = Timeout.InfiniteTimeSpan };
            using var cancellation = new CancellationTokenSource();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.DownloadFileAsync(
                initialClient, path, provider.Files[0], cancellation.Token, (_, _) => { },
                (phase, _, _) =>
                {
                    if (phase == "Associate Broker: repeated query verified") cancellation.Cancel();
                }));
            Assert.False(File.Exists(path));
            provider = new NewMexicoRldBulkRosterProvider(checkpoints);
            using var resumedHandler = new LookupHandler(false) { DriftAll = drift };
            using var resumedClient = new HttpClient(resumedHandler) { Timeout = Timeout.InfiniteTimeSpan };
            var resumed = provider.DownloadFileAsync(resumedClient, path, provider.Files[0], default, (_, _) => { });
            if (drift)
            {
                var error = await Assert.ThrowsAsync<InvalidDataException>(() => resumed);
                Assert.Contains("changed during checkpoint", error.Message);
                Assert.False(File.Exists(path));
                Assert.Single(resumedHandler.Queries);
                Assert.Single(Directory.GetFiles(checkpoints, "drift.json", SearchOption.AllDirectories));
                using var freshHandler = new LookupHandler(false);
                using var freshClient = new HttpClient(freshHandler) { Timeout = Timeout.InfiniteTimeSpan };
                await provider.DownloadFileAsync(freshClient, path, provider.Files[0], default, (_, _) => { });
                Assert.Equal(2, Directory.GetDirectories(checkpoints).Length);
            }
            else
            {
                await resumed;
                Assert.Equal(7, resumedHandler.Queries.Count);
            }
            Assert.Equal(4, (await NewMexicoRldCapture.ValidateAsync(path)).Rows.Count);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task TransientFailureRetriesAndRetainsFailureEvidence()
    {
        var root = Path.Combine(Path.GetTempPath(), "new-mexico-retry-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var handler = new LookupHandler(false, failFirst: true);
            using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            var provider = new NewMexicoRldBulkRosterProvider();
            var path = Path.Combine(root, NewMexicoRldCapture.CaptureFileName);
            await provider.DownloadFileAsync(client, path, provider.Files[0], default, (_, _) => { });
            Assert.Equal(4, (await NewMexicoRldCapture.ValidateAsync(path)).Rows.Count);
            Assert.Equal(9, handler.PostAttempts);
            Assert.Single(Directory.GetFiles(Path.Combine(root, "new-mexico-captures"), "*.attempt-1",
                SearchOption.AllDirectories));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RepeatsIndividualsBeforeFirmsAndRejectsChangedResponses(bool drift)
    {
        var root = Path.Combine(Path.GetTempPath(), "new-mexico-collector-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var handler = new LookupHandler(drift);
            using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            var provider = new NewMexicoRldBulkRosterProvider();
            var path = Path.Combine(root, NewMexicoRldCapture.CaptureFileName);
            var task = provider.DownloadFileAsync(client, path, provider.Files[0], default, (_, _) => { });
            if (drift)
            {
                var error = await Assert.ThrowsAsync<InvalidDataException>(() => task);
                Assert.Contains("repeated query differs", error.Message);
                Assert.False(File.Exists(path));
                Assert.Equal(new[] { "Associate Broker", "Associate Broker" }, handler.Queries);
            }
            else
            {
                await task;
                Assert.Equal(4, (await NewMexicoRldCapture.ValidateAsync(path)).Rows.Count);
                Assert.Equal(NewMexicoRldCapture.Categories.Values.SelectMany(type => new[] { type, type }), handler.Queries);
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private sealed class LookupHandler(bool drift, bool failFirst = false) : HttpMessageHandler
    {
        public List<string> Queries { get; } = [];
        public int PostAttempts { get; private set; }
        public bool DriftAll { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Get)
            {
                Assert.Equal(NewMexicoRldCapture.SourcePage, request.RequestUri!.AbsoluteUri);
                var bootstrap = Uri.EscapeDataString(JsonSerializer.Serialize(new
                {
                    app = "siteforce:communityApp", fwuid = "test", loaded = new { test = "version" }
                }));
                return Reply(request, $"<script src=\"/bcd/s/sfsites/l/{bootstrap}/resources.js?v=1\"></script>", "text/html");
            }
            Assert.Equal("https://nmrldlpi.my.site.com/bcd/s/sfsites/aura", request.RequestUri!.AbsoluteUri);
            PostAttempts++;
            if (failFirst && PostAttempts == 1)
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                {
                    RequestMessage = request, Content = new StringContent("Temporarily unavailable")
                };
            var encoded = await request.Content!.ReadAsStringAsync(ct);
            var fields = encoded.Split('&').Select(part => part.Split('=', 2))
                .ToDictionary(part => Uri.UnescapeDataString(part[0].Replace('+', ' ')),
                    part => Uri.UnescapeDataString(part[1].Replace('+', ' ')), StringComparer.Ordinal);
            var action = JsonNode.Parse(fields["message"])!["actions"]![0]!["params"]!;
            Assert.Equal("RLDLicenseSearchController", action["classname"]!.GetValue<string>());
            var query = action["params"]!;
            Assert.Equal("New Mexico Real Estate Commission", query["professionValue"]!.GetValue<string>());
            Assert.Equal("", query["licenseStatusValue"]!.GetValue<string>());
            var type = query["licenseTypeValue"]!.GetValue<string>();
            Queries.Add(type);
            var status = DriftAll || drift && Queries.Count == 2 ? "Expired" : "Active";
            var body = JsonSerializer.Serialize(new
            {
                actions = new[] { new { state = "SUCCESS", returnValue = new { returnValue = new[]
                {
                    new { Id = type, Name = type, License_Holder_Name__c = "Synthetic Holder", Status = status,
                        Regulatory_Authorization_Type_Name__c = type }
                } } } }
            });
            return Reply(request, body, "application/json");
        }

        private static HttpResponseMessage Reply(HttpRequestMessage request, string content, string type) =>
            new(HttpStatusCode.OK) { RequestMessage = request, Content = new StringContent(content, Encoding.UTF8, type) };
    }
}
