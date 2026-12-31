using System.Net;
using System.Text;
using Lms.Application.Services;
using Lms.Web.Services;
using Xunit;

namespace Lms.Web.UITests.Tests;

public sealed class LouisianaCollectorTests
{
    private static readonly LouisianaLrecCollectorSettings Settings = new()
    {
        FirstZip = 70808, LastZip = 70810, ZipPace = TimeSpan.Zero, NearPace = TimeSpan.Zero,
        LimitedPace = TimeSpan.Zero, RequestsPerIp = 4, ClusterGap = 10, ClusterPad = 1
    };

    [Fact]
    public void MergesNearbyAccountNumbersIntoPaddedClusters()
    {
        var ranges = LouisianaLrecBulkRosterProvider.Clusters([5, 12, 200, 3, 203], gap: 10, pad: 2);

        Assert.Equal([[1, 14], [198, 205]], ranges);
    }

    [Fact]
    public async Task ScansNumberClustersAndRotatesOnBudgetAndRefusal()
    {
        using var temp = new TempRoot();
        var rotations = new List<string>();
        var provider = Provider(temp, rotations);
        using var handler = new LrecHandler { RefuseProfileOnce = "b1" };
        using var client = new HttpClient(handler);

        await provider.DownloadFileAsync(client, temp.Output, provider.Files[0], default, (_, _) => { });

        var archive = await LouisianaLrecLiveCapture.ValidateAsync(temp.Output);
        Assert.Equal(["b1", "s1", "x1"], archive.Records.Select(row => row.Key).Order());
        Assert.Equal("SALE.00201-ACT", Assert.Single(archive.Records, row => row.Key == "x1").Account);
        // Ranges [100,102] and [199,201] are searched exactly once each, never the free ZIP or "near me" lookups.
        Assert.Equal(6, handler.Numbers.Count);
        Assert.Equal(6, handler.Numbers.Distinct().Count());
        Assert.Contains(rotations, reason => reason.Contains("budget", StringComparison.Ordinal));
        Assert.Contains(rotations, reason => reason.Contains("HTTP 400", StringComparison.Ordinal));
        Assert.Equal(2, handler.Profiles.Count(key => key == "b1"));
        // Known licenses get profiles during the scan, and x1 (found only by number 201) right after its search.
        Assert.True(handler.Log.IndexOf("p:s1") < handler.Log.IndexOf("n:201"));
        Assert.Equal("p:x1", handler.Log[handler.Log.IndexOf("n:201") + 1]);
        // A profile's education and brokerage history are fetched right after it.
        Assert.Equal(["p:s1", "e:s1", "h:s1"], handler.Log.Skip(handler.Log.IndexOf("p:s1")).Take(3));
        var sam = Assert.Single(archive.Records, row => row.Key == "s1");
        var course = Assert.Single(sam.Education!);
        Assert.Equal(("0217 - Mandatory", "Bob Brooks School"), (course.Course, course.Provider));
        Assert.Equal(["2025", "2026"], course.Credits.Select(credit => credit.Year));
        Assert.Equal(new LouisianaLrecBrokerage("Old Realty LLC", "BROK.00050-CORP", new(2010, 1, 2), new(2020, 2, 27)),
            Assert.Single(sam.History!));
        Assert.Null(Assert.Single(archive.Records, row => row.Key == "b1").Education);
    }

    [Fact]
    public async Task WithoutABudgetRotatesOnlyWhenLrecRefuses()
    {
        using var temp = new TempRoot();
        var rotations = new List<string>();
        var provider = new LouisianaLrecBulkRosterProvider(Path.Combine(temp.Root, "checkpoints"),
            Path.Combine(temp.Root, "gaps"), (reason, _) =>
            {
                rotations.Add(reason);
                return Task.FromResult(true);
            }, Settings with { RequestsPerIp = null }, (_, _) => Task.CompletedTask);
        using var handler = new LrecHandler { RefuseProfileOnce = "b1" };
        using var client = new HttpClient(handler);

        await provider.DownloadFileAsync(client, temp.Output, provider.Files[0], default, (_, _) => { });

        Assert.Contains("HTTP 400", Assert.Single(rotations), StringComparison.Ordinal);
        Assert.Equal(3, (await LouisianaLrecLiveCapture.ValidateAsync(temp.Output)).Records.Count);
    }

    [Fact]
    public async Task RotatesWhenLrecDropsTheSecureConnection()
    {
        using var temp = new TempRoot();
        var rotations = new List<string>();
        var provider = new LouisianaLrecBulkRosterProvider(Path.Combine(temp.Root, "checkpoints"),
            Path.Combine(temp.Root, "gaps"), (reason, _) =>
            {
                rotations.Add(reason);
                return Task.FromResult(true);
            }, Settings with { RequestsPerIp = null }, (_, _) => Task.CompletedTask);
        using var handler = new LrecHandler { RefuseProfileOnce = "b1", HandshakeDrop = true };
        using var client = new HttpClient(handler);

        await provider.DownloadFileAsync(client, temp.Output, provider.Files[0], default, (_, _) => { });

        Assert.Contains("secure connection", Assert.Single(rotations), StringComparison.Ordinal);
        Assert.Equal(3, (await LouisianaLrecLiveCapture.ValidateAsync(temp.Output)).Records.Count);
    }

    [Fact]
    public async Task RetriesAFailedRotationShortlyInsteadOfWaitingOutTheBlock()
    {
        using var temp = new TempRoot();
        var attempts = 0;
        var waits = new List<TimeSpan>();
        var provider = new LouisianaLrecBulkRosterProvider(Path.Combine(temp.Root, "checkpoints"),
            Path.Combine(temp.Root, "gaps"), (_, _) => Task.FromResult(++attempts > 1),
            Settings with { RequestsPerIp = null }, (wait, _) =>
            {
                waits.Add(wait);
                return Task.CompletedTask;
            });
        using var handler = new LrecHandler { RefuseProfileOnce = "b1" };
        using var client = new HttpClient(handler);

        await provider.DownloadFileAsync(client, temp.Output, provider.Files[0], default, (_, _) => { });

        Assert.Equal(1, attempts);
        Assert.Contains(Settings.RotationRetryWait, waits);
        Assert.DoesNotContain(Settings.BlockWait, waits);
        Assert.Equal(3, (await LouisianaLrecLiveCapture.ValidateAsync(temp.Output)).Records.Count);
    }

    [Fact]
    public async Task ResumesWithoutRepeatingSavedLookups()
    {
        using var temp = new TempRoot();
        var provider = Provider(temp, []);
        using var first = new LrecHandler();
        using var firstClient = new HttpClient(first);
        using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.DownloadFileAsync(firstClient,
            temp.Output, provider.Files[0], cancellation.Token, (_, _) => { }, (phase, _, _) =>
            {
                if (phase.StartsWith("Louisiana account-number scan planned", StringComparison.Ordinal))
                    cancellation.Cancel();
            }));

        using var resumed = new LrecHandler();
        using var resumedClient = new HttpClient(resumed);
        await Provider(temp, []).DownloadFileAsync(resumedClient, temp.Output, provider.Files[0], default, (_, _) => { });

        Assert.Equal(0, resumed.FreeRequests);
        Assert.Equal(6, resumed.Numbers.Count);
        Assert.Equal(3, (await LouisianaLrecLiveCapture.ValidateAsync(temp.Output)).Records.Count);
    }

    [Fact]
    public async Task NearMeOnlyStopsBeforeRateLimitedWorkAndAutoCollectContinues()
    {
        using var temp = new TempRoot();
        var rotations = new List<string>();
        var provider = Provider(temp, rotations);
        provider.NearMeOnlyRequested = true;
        using var near = new LrecHandler();
        using var nearClient = new HttpClient(near);

        var stage = await Assert.ThrowsAsync<BulkRosterStageCompleteException>(() =>
            provider.DownloadFileAsync(nearClient, temp.Output, provider.Files[0], default, (_, _) => { }));

        Assert.Contains("2 licenses saved", stage.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(temp.Output));
        Assert.Empty(near.Numbers);
        Assert.Empty(near.Profiles);
        Assert.Empty(rotations);
        Assert.False(provider.NearMeOnlyRequested);

        using var full = new LrecHandler();
        using var fullClient = new HttpClient(full);
        await provider.DownloadFileAsync(fullClient, temp.Output, provider.Files[0], default, (_, _) => { });

        Assert.Equal(0, full.FreeRequests);
        Assert.Equal(3, (await LouisianaLrecLiveCapture.ValidateAsync(temp.Output)).Records.Count);
    }

    private static LouisianaLrecBulkRosterProvider Provider(TempRoot temp, List<string> rotations) =>
        new(Path.Combine(temp.Root, "checkpoints"), Path.Combine(temp.Root, "gaps"), (reason, _) =>
        {
            rotations.Add(reason);
            return Task.FromResult(true);
        }, Settings, (_, _) => Task.CompletedTask);

    private sealed class TempRoot : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("la-collector-").FullName;
        public string Output => Path.Combine(Root, LouisianaLrecLiveCapture.CaptureFileName);
        public void Dispose() => Directory.Delete(Root, true);
    }

    private sealed class LrecHandler : HttpMessageHandler
    {
        public string? RefuseProfileOnce { get; init; }
        public bool HandshakeDrop { get; init; }
        public List<long> Numbers { get; } = [];
        public List<string> Profiles { get; } = [];
        public List<string> Log { get; } = [];
        public int FreeRequests { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var form = request.Content is null ? new Dictionary<string, string>()
                : (await request.Content.ReadAsStringAsync(ct)).Split('&').Select(pair => pair.Split('='))
                    .ToDictionary(pair => pair[0], pair => Uri.UnescapeDataString(pair[1]));
            if (path.StartsWith("/home/__CityStateForZip/", StringComparison.Ordinal))
            {
                FreeRequests++;
                return Ok(path.EndsWith("70809", StringComparison.Ordinal)
                    ? """{"Success":true,"City":"Baton Rouge","StateCode":"LA","County":"East Baton Rouge"}"""
                    : path.EndsWith("70808", StringComparison.Ordinal)
                        ? """{"Success":true,"City":"Gulfport","StateCode":"MS","County":""}""" : """{"Success":false}""");
            }
            if (path == "/Public/_FindLicense/")
            {
                FreeRequests++;
                return Ok((form["AccountDefinitionIdnt"], form["PostalCode"]) switch
                {
                    ("3", "70809") => NearPage("s1", "SALE.00200-ACT", "Sam Sales"),
                    ("2", "70809") => NearPage("b1", "BROK.00101.A-ACT", "Bob Broker"),
                    _ => Empty
                });
            }
            if (path == "/Public/_Search/")
            {
                var number = long.Parse(form["AccountNumber"]);
                Numbers.Add(number);
                Log.Add($"n:{number}");
                return Ok(number == 201
                    ? $"<fieldset><legend>Search Results</legend><table id=\"AccountSearchTable\"><tbody><tr><td>"
                        + $"{Link("x1", "SALE.00201-ACT")}</td><td>Salesperson</td><td>Xavier Gone</td></tr></tbody></table></fieldset>"
                    : Empty);
            }
            var key = Uri.UnescapeDataString(request.RequestUri.Query.Split('&')[0]["?key=".Length..]);
            if (path is "/Public/LRECEducationListing/" or "/Public/LRECBrokerageHistory/")
            {
                var owner = key.Trim('\'');
                var education = path.Contains("Education", StringComparison.Ordinal);
                Log.Add((education ? "e:" : "h:") + owner);
                return Ok(education
                    ? "<h2>Education Listing for Sam Sales</h2><table><thead><tr><th>Class Date</th></tr></thead><tbody>"
                        + "<tr><td rowspan=\"2\">11/27/2025</td><td rowspan=\"2\">0217 - Mandatory<br />Bob Brooks School</td>"
                        + "<td rowspan=\"2\">Distance Learning</td><td rowspan=\"2\">8.00</td><td>2025</td><td>4</td></tr>"
                        + "<tr><td>2026</td><td>4</td></tr></tbody></table>"
                    : "<h2>Brokerage Listing for Sam Sales</h2><table><thead><tr><th>Brokerage</th></tr></thead><tbody>"
                        + "<tr><td>Old Realty LLC</td><td>BROK.00050-CORP</td><td>01/02/2010</td><td>02/27/2020</td></tr>"
                        + "</tbody></table>");
            }
            Profiles.Add(key);
            Log.Add($"p:{key}");
            if (key == RefuseProfileOnce && Profiles.Count(seen => seen == key) == 1)
                return HandshakeDrop
                    ? throw new HttpRequestException(HttpRequestError.SecureConnectionError,
                        "The SSL connection could not be established, see inner exception.")
                    : new HttpResponseMessage(HttpStatusCode.BadRequest);
            return Ok(key switch
            {
                "s1" => Profile("Sam Sales", "Salesperson", "SALE.00200-ACT",
                    $"<fieldset><legend>{LouisianaLrecLiveCapture.Supervisor}</legend><div class=\"display-field\">"
                    + $"{Link("b1", "Bob Broker")}</div></fieldset>"
                    + "<a href=\"/Public/LRECEducationListing/?key='s1'\">View Education History</a>"
                    + "<a href=\"/Public/LRECBrokerageHistory/?key='s1'\">View Prior Supervision/Brokerage History</a>"),
                "b1" => Profile("Bob Broker", "Broker", "BROK.00101.A-ACT"),
                _ => Profile("Xavier Gone", "Salesperson", "SALE.00201-ACT")
            });
        }

        private const string Empty = "<p>No results found for search criteria.</p>";

        private static HttpResponseMessage Ok(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "text/html") };

        private static string Link(string key, string text) =>
            $"<a onclick=\"ShowAccountDetails( '{key}' );\" href=\"#void\">{text}</a>";

        private static string NearPage(string key, string account, string name) =>
            "<fieldset><legend>Search Results</legend><table id=\"AccountSearchTable\"><thead><tr><th>License #</th>"
            + "<th>Name</th><th>City, State</th><th>Distance</th></tr></thead><tbody>"
            + $"<tr><td>{Link(key, account)}</td><td>{name}</td><td>Baton Rouge, LA</td><td>0 Miles</td></tr></tbody></table></fieldset>";

        private static string Profile(string name, string type, string account, string extra = "") =>
            $"<fieldset><legend>Contact</legend><div class=\"display-label\">Name</div><div class=\"display-field\">{name}</div>"
            + "</fieldset><fieldset><legend>License</legend>"
            + $"<div class=\"display-label\">Account Type</div><div class=\"display-field\">{type}</div>"
            + "<div class=\"display-label\">Status</div><div class=\"display-field\"> Active </div>"
            + $"<div class=\"display-label\">License #</div><div class=\"display-field\">{account}</div>"
            + "<div class=\"display-label\">First Issued Date</div><div class=\"display-field\">01/02/2010</div>"
            + "<div class=\"display-label\">Expiration Date</div><div class=\"display-field\">12/31/2027</div>"
            + "</fieldset>" + extra;
    }
}
