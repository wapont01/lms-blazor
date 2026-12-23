using Lms.Web.Services;
using Microsoft.Playwright;
using Xunit;

namespace Lms.Web.UITests.Tests;

public sealed class MinnesotaCollectorTests
{
    [Fact]
    public async Task SirconRecoversRejectedBOnFreshFormsAndLimitsExactLookups()
    {
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync();
        var context = await browser.NewContextAsync();
        var submissions = new List<(string Last, string First, string Size)>();
        const string form = """
            <select name="state"><option>MN</option></select>
            <input type="radio" name="entityType" value="IL">
            <form action="/result">
              <input name="lastName"><input name="firstName"><input name="licenseNumber"><input name="city">
              <select name="licenseType"><option value="1">Salesperson</option></select>
              <select name="qualificationType"><option value=""></option></select>
              <select name="maxRecords"><option>200</option><option>20</option><option>10</option></select>
              <button id="submitButton">Search</button>
            </form>
            """;
        await context.RouteAsync("**/*", async route =>
        {
            var uri = new Uri(route.Request.Url);
            var body = form;
            if (uri.AbsolutePath == "/result")
            {
                var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
                submissions.Add((query["lastName"]!.Trim(), query["firstName"]!, query["maxRecords"]!));
                body = query["licenseNumber"] == "12345"
                    ? """
                      Licenses<table><tr><td>Brown, Ann</td></tr>
                      <tr><td>Non-Res Real Est Salesperson</td><td>12345</td><td>01-01-2020</td>
                      <td>Active</td><td>01-01-2020</td><td>01-01-2030</td></tr></table>
                      """
                    : query["firstName"] == "A " ? "No licensees found matching the criteria"
                    : query["firstName"]!.Length == 1 ? "First Name must be at least 2 characters."
                    : "Unable to process request at this time";
            }
            await route.FulfillAsync(new() { ContentType = "text/html", Body = body });
        });
        var page = await context.NewPageAsync();
        var root = Directory.CreateTempSubdirectory("mn-sircon-recovery-").FullName;
        try
        {
            var scope = new MinnesotaSirconBulkRosterProvider.Scope("Non-Res Real Est Salesperson", "1", "IL");
            var failover = new MinnesotaSirconBulkRosterProvider.EgressFailover(null, _ => { });
            var start = DateTimeOffset.UtcNow;
            var split = await MinnesotaSirconBulkRosterProvider.QueryAndSavePartitionAsync(
                page, root, scope, "B", start, failover, CancellationToken.None);
            Assert.Equal(26, split.Children!.Length);
            var saved = Assert.IsType<MinnesotaSirconBulkRosterProvider.PartitionCheckpoint>(
                await ScrapingCollectorKit.LoadJsonAsync<MinnesotaSirconBulkRosterProvider.PartitionCheckpoint>(
                    MinnesotaSirconBulkRosterProvider.PartitionPath(root, scope, "B"), CancellationToken.None));
            Assert.True(MinnesotaSirconBulkRosterProvider.IsReusablePartition(saved, scope, "B", start));
            Assert.True(MinnesotaSirconBulkRosterProvider.IsReusablePartition(
                saved with { ReportedTotal = MinnesotaSirconBulkRosterProvider.UnknownTotal }, scope, "B", start));
            Assert.False(MinnesotaSirconBulkRosterProvider.IsReusablePartition(
                split with { Children = ["B~A"] }, scope, "B", start));
            var child = await MinnesotaSirconBulkRosterProvider.QueryAndSavePartitionAsync(
                page, root, scope, Assert.IsType<string[]>(saved.Children)[0], start, failover,
                CancellationToken.None);
            Assert.Equal(0, child.ReportedTotal);
            var profile = await MinnesotaSirconBulkRosterProvider.ReadDetailAsync(context, scope,
                new("12345", "Brown, Ann", page.Url, "fingerprint", "12345"), CancellationToken.None);
            Assert.Equal("12345", Assert.Single(profile.Licenses).LicenseNumber);
            Assert.Equal([("B", "", "20"), ("B", "", "10"), ("B", "A ", "20"), ("", "", "10")], submissions);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SirconSplitsPrefixWhenALaterResultPageIsRejected()
    {
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync();
        var context = await browser.NewContextAsync();
        const string form = """
            <select name="state"><option>MN</option></select>
            <input type="radio" name="entityType" value="IL">
            <form action="/result">
              <input name="lastName"><input name="firstName"><input name="licenseNumber"><input name="city">
              <select name="licenseType"><option value="1">Salesperson</option></select>
              <select name="qualificationType"><option value=""></option></select>
              <select name="maxRecords"><option>20</option><option>10</option></select>
              <button id="submitButton">Search</button>
            </form>
            """;
        var nextRequests = new List<string>();
        await context.RouteAsync("**/*", async route =>
        {
            var uri = new Uri(route.Request.Url);
            var body = form;
            if (uri.AbsolutePath == "/result")
            {
                var size = System.Web.HttpUtility.ParseQueryString(uri.Query)["maxRecords"]!;
                body = form + $"""
                    Displaying 1 - 2 (of 4 matching records)
                    <table>
                      <tr><td><a href="/d?action=selectProducer&criteriaId=1">Bachand, Aiden</a></td><td>40737099</td></tr>
                      <tr><td><a href="/d?action=selectProducer&criteriaId=2">Backsen, Connie</a></td><td>20084676</td></tr>
                    </table>
                    <form action="/next"><input type="hidden" name="size" value="{size}">
                    <input type="submit" name="buttons.next" value="Next"></form>
                    """;
            }
            else if (uri.AbsolutePath == "/next")
            {
                nextRequests.Add(System.Web.HttpUtility.ParseQueryString(uri.Query)["size"]!);
                body = form + "Unable to process request at this time. Contact the system administrator.";
            }
            await route.FulfillAsync(new() { ContentType = "text/html", Body = body });
        });
        var page = await context.NewPageAsync();
        var root = Directory.CreateTempSubdirectory("mn-sircon-page-reject-").FullName;
        try
        {
            var scope = new MinnesotaSirconBulkRosterProvider.Scope("Non-Res Real Est Salesperson", "1", "IL");
            var failover = new MinnesotaSirconBulkRosterProvider.EgressFailover(null, _ => { });
            var split = await MinnesotaSirconBulkRosterProvider.QueryAndSavePartitionAsync(
                page, root, scope, "B", DateTimeOffset.UtcNow, failover, CancellationToken.None);

            Assert.Equal(MinnesotaSirconBulkRosterProvider.UnknownTotal, split.ReportedTotal);
            Assert.Equal(26, split.Children!.Length);
            Assert.Equal(["20"], nextRequests);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void SirconPageSizesPreferTwentyAndFallBackToTen()
    {
        Assert.Equal([20, 10], MinnesotaSirconBulkRosterProvider.PageSizeFallbacks);
    }

    [Fact]
    public async Task SirconRetriesAtTenWhenSourceDeniesOpeningTheTwentyRowSearchForm()
    {
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync();
        var context = await browser.NewContextAsync();
        var form = """
            <select name="state"><option>MN</option></select>
            <input type="radio" name="entityType" value="IL">
            <form action="/result">
              <input name="lastName"><input name="firstName"><input name="licenseNumber"><input name="city">
              <select name="licenseType"><option value="1">Salesperson</option></select>
              <select name="qualificationType"><option value=""></option></select>
              <select name="maxRecords"><option>200</option><option>20</option><option>10</option></select>
              <button id="submitButton">Search</button>
            </form>
            """;
        var formRequests = 0;
        var submittedSizes = new List<string>();
        await context.RouteAsync("**/*", async route =>
        {
            var uri = new Uri(route.Request.Url);
            var body = form;
            if (uri.AbsolutePath == "/result")
            {
                var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
                submittedSizes.Add(query["maxRecords"]!);
                body = "No licensees found matching the criteria";
            }
            else if (formRequests++ == 0)
            {
                body = "Unable to process request at this time";
            }
            await route.FulfillAsync(new() { ContentType = "text/html", Body = body });
        });
        var page = await context.NewPageAsync();
        var root = Directory.CreateTempSubdirectory("mn-sircon-form-fallback-").FullName;
        var reports = new List<string>();
        try
        {
            var scope = new MinnesotaSirconBulkRosterProvider.Scope("Non-Res Real Est Salesperson", "1", "IL");
            var failover = new MinnesotaSirconBulkRosterProvider.EgressFailover(null, reports.Add);
            var partition = await MinnesotaSirconBulkRosterProvider.QueryAndSavePartitionAsync(
                page, root, scope, "B", DateTimeOffset.UtcNow, failover, CancellationToken.None);

            Assert.Equal(0, partition.ReportedTotal);
            Assert.Equal(["10"], submittedSizes);
            Assert.Equal(2, formRequests);
            Assert.Contains(reports, report => report.Contains(
                "Retrying on a fresh form with 10 rows/page.", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void SirconRefinesCappedIndividualPrefixesByFirstName()
    {
        var initial = MinnesotaSirconBulkRosterProvider.RefineCappedPrefix("A.....O");
        Assert.Equal(26, initial.Count);
        Assert.Equal("A.....O~A", initial[0]);
        Assert.Equal("A.....O~Z", initial[^1]);

        var second = MinnesotaSirconBulkRosterProvider.RefineCappedPrefix("A.....O~A");
        Assert.Equal(26, second.Count);
        Assert.Equal("A.....O~AA", second[0]);
    }

    [Fact]
    public async Task SirconReusesVerifiedLegacyChildrenOfConfirmedCappedPrefix()
    {
        var root = Directory.CreateTempSubdirectory("mn-sircon-test-").FullName;
        try
        {
            var scope = new MinnesotaSirconBulkRosterProvider.Scope("Non-Res Real Est Salesperson", "1", "IL");
            var start = DateTimeOffset.UtcNow;
            var child = new MinnesotaSirconBulkRosterProvider.PartitionCheckpoint(
                scope.Name, scope.EntityType, "BA", 0, [], start);
            await ScrapingCollectorKit.SaveJsonAsync(
                MinnesotaSirconBulkRosterProvider.PartitionPath(root, scope, child.Prefix),
                child, CancellationToken.None);

            var children = await MinnesotaSirconBulkRosterProvider.ChooseSplitAsync(
                root, scope, "B", start.AddHours(-24), CancellationToken.None);
            Assert.Equal("BA", children[0]);
            Assert.Contains("BE", children);

            var path = MinnesotaSirconBulkRosterProvider.PartitionPath(root, scope, "B");
            var split = child with { Prefix = "B", ReportedTotal = 200, Children = children };
            await ScrapingCollectorKit.SaveJsonAsync(path, split, CancellationToken.None);
            var restored = await ScrapingCollectorKit.LoadJsonAsync<
                MinnesotaSirconBulkRosterProvider.PartitionCheckpoint>(path, CancellationToken.None);
            Assert.NotNull(restored);
            Assert.True(MinnesotaSirconBulkRosterProvider.IsReusablePartition(
                restored, scope, "B", start.AddHours(-24)));
            Assert.False(MinnesotaSirconBulkRosterProvider.IsReusablePartition(
                restored with { Children = ["BA"] }, scope, "B", start.AddHours(-24)));
            Assert.False(MinnesotaSirconBulkRosterProvider.IsReusablePartition(
                restored, scope, "B", start.AddTicks(1)));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SirconFlagsRejectedFilterWhenEveryNarrowerFilterSucceeds()
    {
        var root = Directory.CreateTempSubdirectory("mn-sircon-test-").FullName;
        try
        {
            var scope = new MinnesotaSirconBulkRosterProvider.Scope("Non-Res Real Est Salesperson", "1", "IL");
            var start = DateTimeOffset.UtcNow;
            async Task SaveAsync(string prefix, int total, string[]? children = null) =>
                await ScrapingCollectorKit.SaveJsonAsync(
                    MinnesotaSirconBulkRosterProvider.PartitionPath(root, scope, prefix),
                    new MinnesotaSirconBulkRosterProvider.PartitionCheckpoint(
                        scope.Name, scope.EntityType, prefix, total, [], start, children),
                    CancellationToken.None);

            var unknown = MinnesotaSirconBulkRosterProvider.UnknownTotal;
            var outer = MinnesotaSirconBulkRosterProvider.RefineCappedPrefix("B").ToArray();
            var inner = MinnesotaSirconBulkRosterProvider.RefineCappedPrefix("B~N").ToArray();
            await SaveAsync("B", unknown, outer);
            await SaveAsync("B~N", unknown, inner);
            foreach (var child in outer.Where(child => child != "B~N")) await SaveAsync(child, 0);
            foreach (var child in inner) await SaveAsync(child, 0);

            Assert.Equal(["B~N"], await MinnesotaSirconBulkRosterProvider.FindIsolatedRejectedPrefixesAsync(
                root, scope, ["B", "B~N"], start.AddHours(-24), CancellationToken.None));

            File.Delete(MinnesotaSirconBulkRosterProvider.PartitionPath(root, scope, inner[^1]));
            Assert.Empty(await MinnesotaSirconBulkRosterProvider.FindIsolatedRejectedPrefixesAsync(
                root, scope, ["B", "B~N"], start.AddHours(-24), CancellationToken.None));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void SirconTreatsZeroResultsAsAnEmptyPartition()
    {
        Assert.Empty(MinnesotaSirconBulkRosterProvider.ParseListingPage(
            "<p>No licensees found matching the criteria</p>"));
        Assert.Empty(MinnesotaSirconBulkRosterProvider.ParseListingPage(
            "<p>No records found.</p>"));
        Assert.Empty(MinnesotaSirconBulkRosterProvider.ParseListingPage(
            "<p>There are no matching records.</p>"));
    }

    [Fact]
    public void SirconUsesShortCheckpointSafeScheduledRecovery()
    {
        IBulkRosterRecoveryPolicy provider = new MinnesotaSirconBulkRosterProvider();

        Assert.Equal(TimeSpan.FromMinutes(2), provider.MaximumScheduledRecoveryWait);
    }

    [Fact]
    public void ParsesSirconListingRowsAndRejectsTruncatedPagination()
    {
        var html = """
            <p>Displaying 1 - 2 (of 2 matching records)</p>
            <table>
              <tr><td><a href="/ComplianceExpress/Inquiry/consumerInquiry.do?state=MN&amp;action=selectProducer&amp;criteriaId=6338732">Aanden, Annadee Marie</a></td><td>40849608 85748 292</td><td>Active</td></tr>
              <tr><td><a href="/ComplianceExpress/Inquiry/consumerInquiry.do?state=MN&amp;action=selectProducer&amp;criteriaId=6533066">Aarestad, Halie</a></td><td>40851234</td><td>Active</td></tr>
            </table>
            """;

        var rows = MinnesotaSirconBulkRosterProvider.ParseListingPage(html);

        Assert.Equal(["6338732", "6533066"], rows.Select(row => row.EntityId));
        Assert.Equal(["40849608", "40851234"], rows.Select(row => row.LicenseNumber));
        Assert.Equal(["40849608", "85748"], rows[0].LicenseNumbers);
        Assert.All(rows, row => Assert.Contains("criteriaId=", row.DetailUrl));
        Assert.Equal(2, rows.Select(row => row.Fingerprint).Distinct().Count());
        Assert.Throws<InvalidDataException>(() =>
            MinnesotaSirconBulkRosterProvider.ParseListingPage(
                html.Replace("of 2 matching", "of 201 matching")));
        Assert.Equal(2,
            MinnesotaSirconBulkRosterProvider.ParseListingPage(
                html.Replace("Displaying 1 - 2", "Displaying 21 - 22")
                    .Replace("of 2 matching", "of 40 matching"), allowPartial: true).Length);
    }

    [Fact]
    public void ParsesSirconDetailAndRequiresExactLicenseRows()
    {
        var html = """
            <table><tr><td>Individual Consumer Inquiry for the State of Minnesota</td></tr></table>
            <table><tr><td>Aanden, Annadee Marie</td></tr></table>
            <table>
              <tr><td>Business Address</td><td>800 N WASHINGTON<br>MINNEAPOLIS, MN 55401</td></tr>
              <tr><td>Phone</td><td>612-821-7400</td></tr>
            </table>
            <table>
              <tr><th>License Type</th><th>License Number</th><th>Original Issue Date</th><th>Status</th><th>Effective Date</th><th>Expiration Date</th></tr>
              <tr><td>Resident Insurance Producer</td><td>20517050</td><td>04-13-2005</td><td>Active</td><td>01-03-2025</td><td>11-30-2028</td></tr>
              <tr><td colspan="6"><table><tr><td>Qualification Type</td><td>Original Issue Date</td><td>Status</td><td>Effective Date</td></tr><tr><td>Title</td><td>04-13-2005</td><td>Active</td><td>01-03-2025</td></tr></table></td></tr>
              <tr><td>Resident Real Est Salesperson</td><td>40849608</td><td>02-14-2023</td><td>Active</td><td>02-14-2023</td><td>06-30-2028</td></tr>
            </table>
            """;
        var scope = new MinnesotaSirconBulkRosterProvider.Scope(
            "Resident Real Est Salesperson", "197", "IL");
        var listing = new MinnesotaSirconBulkRosterProvider.Listing(
            "6338732", "Aanden, Annadee Marie",
            "https://www.sircon.com/ComplianceExpress/Inquiry/consumerInquiry.do?criteriaId=6338732",
            "fingerprint");

        var profile = MinnesotaSirconBulkRosterProvider.ParseDetail(html, scope, listing);

        Assert.Equal("Aanden, Annadee Marie", profile.Name);
        Assert.Equal("612-821-7400", profile.Phone);
        Assert.Contains("MINNEAPOLIS", profile.BusinessLocationAddress);
        Assert.Equal(["20517050", "40849608"], profile.Licenses.Select(license => license.LicenseNumber));
        Assert.Equal(new DateOnly(2028, 6, 30), profile.Licenses[1].ExpirationDate);
        Assert.Throws<InvalidDataException>(() =>
            MinnesotaSirconBulkRosterProvider.ParseDetail(
                "<table><tr><td>Aanden, Annadee Marie</td></tr></table>", scope, listing));
    }

    [Fact]
    public void ParsesSirconAutoOpenedSingleResultDetail()
    {
        var listing = MinnesotaSirconBulkRosterProvider.ParseSingleResultDetail(
            """
            <table><tr><td>Individual Consumer Inquiry for the State of Minnesota</td></tr></table>
            <table><tr><td>QUANSAH, LATEASHA LARAE</td></tr></table>
            <table><tr><td>Closing Agent</td><td>40896968</td><td>11-30-2023</td><td>Active</td><td>11-30-2023</td><td>06-30-2027</td></tr></table>
            """,
            "https://www.sircon.com/ComplianceExpress/Inquiry/consumerInquiry.do",
            new("Closing Agent", "123", "IL"));

        Assert.Equal("40896968", listing.EntityId);
        Assert.Equal("QUANSAH, LATEASHA LARAE", listing.Name);
        Assert.Contains("licenseNumber=40896968", listing.DetailUrl);
    }

    [Fact]
    public void AcceptsShortSirconLicenseNumberWhenItIsTheWholeCell()
    {
        var html = """
            <p>Displaying 1 - 1 (of 1 matching records)</p>
            <table>
              <tr><td><a href="/ComplianceExpress/Inquiry/consumerInquiry.do?state=MN&amp;action=selectProducer&amp;criteriaId=45602">Kmiecik, Michael Charles Mr.</a></td><td></td><td>2668</td></tr>
            </table>
            """;

        var row = Assert.Single(MinnesotaSirconBulkRosterProvider.ParseListingPage(html));

        Assert.Equal("2668", row.LicenseNumber);
    }

    [Fact]
    public void EgressFailoverTreatsOnlyConfirmedNetworkFailuresAsOutages()
    {
        Assert.True(MinnesotaSirconBulkRosterProvider.IsNetworkOutage(
            new Microsoft.Playwright.PlaywrightException("net::ERR_INTERNET_DISCONNECTED at https://www.sircon.com")));
        Assert.True(MinnesotaSirconBulkRosterProvider.IsNetworkOutage(
            new Microsoft.Playwright.PlaywrightException("net::ERR_CONNECTION_RESET")));
        Assert.False(MinnesotaSirconBulkRosterProvider.IsNetworkOutage(
            new InvalidDataException("Minnesota Sircon result range is missing.")));
        Assert.False(MinnesotaSirconBulkRosterProvider.IsNetworkOutage(
            new TimeoutException("Minnesota Sircon did not produce a result page. Performing security verification")));
    }

    [Fact]
    public void SirconUnavailableResponsesUseSourceBackoffWithoutClassifyingAsNetworkOutages()
    {
        var now = DateTimeOffset.UtcNow;
        var sourceError = Assert.IsType<BulkRosterSourceException>(
            MinnesotaSirconBulkRosterProvider.DetectSourceUnavailable(
                "Individual Consumer Inquiry: Unable to process request at this time. "
                    + "Contact the system administrator if problem persists.",
                now));
        var redirectError = Assert.IsType<BulkRosterSourceException>(
            MinnesotaSirconBulkRosterProvider.DetectSourceUnavailable(
                "net::ERR_TOO_MANY_REDIRECTS while waiting for navigation",
                now));

        Assert.Equal(System.Net.HttpStatusCode.ServiceUnavailable, sourceError.StatusCode);
        Assert.Equal(now.AddMinutes(15), sourceError.RetryAfterUtc);
        Assert.False(sourceError.StopRetryingCurrentRun);
        Assert.True(CollectionRequestRecovery.IsRecoverable(sourceError, CancellationToken.None));
        Assert.False(MinnesotaSirconBulkRosterProvider.IsNetworkOutage(sourceError));
        var failedPartition = MinnesotaSirconBulkRosterProvider.DescribePartitionFailure(
            new("Non-Res Real Est Salesperson", "1", "IL"), "B", 20, sourceError);
        Assert.Contains("Non-Res Real Est Salesperson / prefix B (20 rows/page)", failedPartition.Message);
        Assert.Equal(sourceError.RetryAfterUtc, failedPartition.RetryAfterUtc);
        Assert.True(CollectionRequestRecovery.IsRecoverable(failedPartition, CancellationToken.None));
        Assert.Equal(now.AddMinutes(15), redirectError.RetryAfterUtc);
        Assert.True(redirectError.StopRetryingCurrentRun);
        Assert.Null(MinnesotaSirconBulkRosterProvider.DetectSourceUnavailable(
            "A normal Sircon result page was returned.", now));
    }

    [Fact]
    public async Task EgressFailoverCountsOutagesAndRethrowsForBoundedRetry()
    {
        var messages = new List<string>();
        var failover = new MinnesotaSirconBulkRosterProvider.EgressFailover(null, messages.Add);

        for (var i = 0; i < 2; i++)
            await Assert.ThrowsAsync<Microsoft.Playwright.PlaywrightException>(() =>
                failover.RunAsync<int>(() => throw new Microsoft.Playwright.PlaywrightException(
                    "net::ERR_NAME_NOT_RESOLVED"), CancellationToken.None));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            failover.RunAsync<int>(() => throw new InvalidDataException("parser"), CancellationToken.None));

        Assert.Equal(2, failover.Outages);
        Assert.Equal(0, failover.Rotations);
        Assert.Equal(7, await failover.RunAsync(() => Task.FromResult(7), CancellationToken.None));
    }

    [Fact]
    public async Task EgressFailoverRecoversFromRedirectLoopsWithinBoundThenStops()
    {
        var cleared = 0;
        var failover = new MinnesotaSirconBulkRosterProvider.EgressFailover(null, _ => { })
        {
            ClearSessionAsync = () => { cleared++; return Task.CompletedTask; },
            RecoveryDelay = TimeSpan.Zero
        };
        var loop = MinnesotaSirconBulkRosterProvider.DetectSourceUnavailable(
            "net::ERR_TOO_MANY_REDIRECTS", DateTimeOffset.UtcNow)!;

        var calls = 0;
        Assert.Equal(5, await failover.RunAsync(() =>
            ++calls < 3 ? throw loop : Task.FromResult(5), CancellationToken.None));
        Assert.Equal(2, cleared);

        await Assert.ThrowsAsync<BulkRosterSourceException>(() =>
            failover.RunAsync<int>(() => throw loop, CancellationToken.None));
        Assert.Equal(4, cleared);
    }

    [Fact]
    public async Task SourceDenialResetsOnlyMinnesotaBrowserProfile()
    {
        var root = Path.Combine(Path.GetTempPath(), "lms-mn-profile-reset-" + Guid.NewGuid().ToString("N"));
        var browserProfile = Path.Combine(root, "browser-profile");
        var partitions = Path.Combine(root, "sircon-partitions");
        var details = Path.Combine(root, "details", "profiles");
        Directory.CreateDirectory(browserProfile);
        Directory.CreateDirectory(partitions);
        Directory.CreateDirectory(details);
        await File.WriteAllTextAsync(Path.Combine(browserProfile, "session"), "stale");
        await File.WriteAllTextAsync(Path.Combine(partitions, "partition.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(details, "profile.json"), "{}");
        try
        {
            await MinnesotaSirconBulkRosterProvider.ResetBrowserProfileAfterSourceDenialAsync(
                root, CancellationToken.None);

            Assert.False(Directory.Exists(browserProfile));
            Assert.True(File.Exists(Path.Combine(partitions, "partition.json")));
            Assert.True(File.Exists(Path.Combine(details, "profile.json")));
            Assert.False(File.Exists(Path.Combine(root, "browser-profile-reset.pending")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void DiscoversIndividualAndBusinessCategoriesFromLiveForm()
    {
        var html = """
            <form action="/Inquiry/searchEntityForProducerInfoSimple.do">
              <input name="criteriaNextAction" value="producerInformationSimple">
              <select name="licenseType">
                <option value="">Select</option>
                <option value="RSP">Resident Real Est Salesperson</option>
                <option value="RBRKR">Resident Real Estate Broker</option>
                <option value="LBRKRBE">Limited Broker</option>
                <option value="REIP">Real Estate Indv Proprietor</option>
              </select>
              <input name="maxRecords" value="10">
            </form>
            """;

        var scopes = MinnesotaPulseBulkRosterProvider.DiscoverScopes(html);

        Assert.Equal(4, scopes.Count);
        Assert.Contains(scopes, scope => scope.Code == "RSP");
        Assert.Contains(scopes, scope => scope.Code == "RBRKR");
        Assert.Contains(scopes, scope => scope.Code == "LBRKRBE");
        Assert.Contains(scopes, scope => scope.Code == "REIP");
        Assert.Equal("AG", scopes.Single(scope => scope.Code == "LBRKRBE").EntityType);
        Assert.Equal("IL", scopes.Single(scope => scope.Code == "RSP").EntityType);
    }

    [Fact]
    public async Task SirconDiscoveryWaitsForReloadedIndividualAndBusinessForms()
    {
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync();
        var context = await browser.NewContextAsync();
        await context.RouteAsync("**/*", async route =>
        {
            var type = System.Web.HttpUtility.ParseQueryString(new Uri(route.Request.Url).Query)["type"];
            var (heading, options) = type switch
            {
                "IL" => ("Individual Consumer Inquiry",
                    "<option value='197'>Resident Real Est Salesperson</option><option value='198'>Non-Res Real Est Salesperson</option><option value='187'>Resident Real Estate Broker</option><option value='188'>Non-Res Real Estate Broker</option><option value='186'>Closing Agent</option><option value='281'>Resident Insurance Producer</option>"),
                "AG" => ("Firm Consumer Inquiry",
                    "<option value='189'>Real Estate Company</option><option value='199'>Real Estate Indv Proprietor</option><option value='196'>Limited Broker</option><option value='067'>Resident Agency</option>"),
                _ => ("Consumer Inquiry", ""),
            };
            // Sircon reloads the form after a delay; stale reads would see the previous entity type's options.
            await route.FulfillAsync(new() { ContentType = "text/html", Body = $"""
                <h1>{heading}</h1><select name="state"><option>MN</option></select>
                <input type="radio" name="entityType" value="AG" {(type == "AG" ? "checked" : "")}
                  onclick="setTimeout(() => location.search = '?type=AG', 300)">
                <input type="radio" name="entityType" value="IL" {(type == "IL" ? "checked" : "")}
                  onclick="setTimeout(() => location.search = '?type=IL', 300)">
                <select name="licenseType"><option value=""></option>{options}</select>
                """ });
        });
        var page = await context.NewPageAsync();

        var scopes = await MinnesotaSirconBulkRosterProvider.DiscoverScopesAsync(page, CancellationToken.None);

        Assert.Equal(
            ["IL:Closing Agent", "IL:Non-Res Real Est Salesperson", "IL:Non-Res Real Estate Broker",
             "IL:Resident Real Est Salesperson", "IL:Resident Real Estate Broker",
             "AG:Limited Broker", "AG:Real Estate Company", "AG:Real Estate Indv Proprietor"],
            scopes.Select(scope => $"{scope.EntityType}:{scope.Name}"));
        Assert.Equal(["AG:Limited Broker"], MinnesotaSirconBulkRosterProvider.MissingRequiredScopes(
            scopes.Where(scope => scope.Name != "Limited Broker")));
    }

    [Fact]
    public void SearchAndPageFingerprintsDetectRowChanges()
    {
        const string template = """
            <p>Displaying 1 - 2 (of 12 matching records)</p>
            <table>
              <tr><td><a href="/Inquiry/producerInformationSimple.do?method=selectIndividual&criteriaId=12">Alpha, Alice</a></td><td>{0}</td></tr>
              <tr><td><a href="/Inquiry/producerInformationSimple.do?method=selectFirm&criteriaId=34">Company LLC</a></td><td>Active</td></tr>
            </table>
            """;

        var first = MinnesotaPulseBulkRosterProvider.ParsePage(string.Format(template, "Active"));
        var unchanged = MinnesotaPulseBulkRosterProvider.ParsePage(string.Format(template, "Active"));
        var changed = MinnesotaPulseBulkRosterProvider.ParsePage(string.Format(template, "Inactive"));

        Assert.Equal(1, first.Page);
        Assert.Equal(2, first.PageCount);
        Assert.Equal(["12", "34"], first.Ids);
        Assert.Equal(first.Fingerprints["12"], unchanged.Fingerprints["12"]);
        Assert.NotEqual(first.Fingerprints["12"], changed.Fingerprints["12"]);
    }

    [Fact]
    public void ParsesEachExactLicenseFromMixedProfile()
    {
        var html = """
            <table>
              <caption>Resident Real Est Salesperson</caption>
              <tr><th>License Number</th><th>Original Issue Date</th><th>Status</th><th></th><th>Effective Date</th><th>Expiration Date</th></tr>
              <tr><td>123456</td><td>01/02/2020</td><td>Active</td><td></td><td>06/01/2025</td><td>06/30/2027</td></tr>
            </table>
            <table>
              <caption>Resident Real Estate Broker</caption>
              <tr><td>License Number</td><td>Original Issue Date</td><td>Status</td><td></td><td>Effective Date</td><td>Expiration Date</td></tr>
              <tr><td>654321</td><td>2021-03-04</td><td>Inactive</td><td></td><td>2021-03-04</td><td>2023-03-04</td></tr>
            </table>
            """;

        var licenses = MinnesotaPulseBulkRosterProvider.ParseLicenseTables(html);

        Assert.Collection(licenses,
            salesperson =>
            {
                Assert.Equal("Resident Real Est Salesperson", salesperson.LicenseType);
                Assert.Equal("Active", salesperson.Status);
                Assert.Equal(new DateOnly(2020, 1, 2), salesperson.OriginalIssueDate);
                Assert.Equal(new DateOnly(2025, 6, 1), salesperson.EffectiveDate);
            },
            broker =>
            {
                Assert.Equal("Resident Real Estate Broker", broker.LicenseType);
                Assert.Equal("Inactive", broker.Status);
                Assert.Equal(new DateOnly(2023, 3, 4), broker.ExpirationDate);
            });
    }

    [Fact]
    public void FingerprintDeltaClassifiesAddedChangedUnchangedAndRemoved()
    {
        var previous = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["1"] = "a", ["2"] = "b", ["4"] = "d"
        };
        var current = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["1"] = "a", ["2"] = "bee", ["3"] = "c"
        };

        var delta = ScrapingCollectorKit.CompareListingIndexes(previous, current);

        Assert.Equal((1, 1, 1, 1),
            (delta.Added, delta.Changed, delta.Unchanged, delta.Removed));
        Assert.Equal(ListingDeltaDisposition.Unchanged,
            ScrapingCollectorKit.ClassifyListingCheckpoint(true, true, "a", "a",
                DateTimeOffset.UtcNow, TimeSpan.FromDays(1)));
        Assert.Equal(ListingDeltaDisposition.Unchanged,
            ScrapingCollectorKit.ClassifyListingCheckpoint(true, true, "b", "B",
                DateTimeOffset.UtcNow, TimeSpan.FromDays(1)));
        Assert.Equal(ListingDeltaDisposition.Changed,
            ScrapingCollectorKit.ClassifyListingCheckpoint(true, true, "b", "bee",
                DateTimeOffset.UtcNow, TimeSpan.FromDays(1)));
        Assert.Equal(ListingDeltaDisposition.Changed,
            ScrapingCollectorKit.ClassifyListingCheckpoint(true, false, "a", "a",
                DateTimeOffset.UtcNow, TimeSpan.FromDays(1)));
        Assert.Equal(ListingDeltaDisposition.New,
            ScrapingCollectorKit.ClassifyListingCheckpoint(false, true, null, "c"));
    }
}
