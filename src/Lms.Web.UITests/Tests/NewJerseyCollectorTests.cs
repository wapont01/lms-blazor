using System.Net;
using Lms.Web.Services;
using Microsoft.Playwright;
using Xunit;

namespace Lms.Web.UITests.Tests;

public sealed class NewJerseyCollectorTests
{
    [Fact]
    public void RecoveryProfileCleanupPreservesOtherProfilesAndCheckpoints()
    {
        var root = Path.Combine(Path.GetTempPath(), $"nj-profile-test-{Guid.NewGuid():N}");
        var recovery = Path.Combine(root, "browser-profile-recovery");
        var primary = Path.Combine(root, "browser-profile");
        var partitions = Path.Combine(root, "partitions");
        Directory.CreateDirectory(recovery);
        Directory.CreateDirectory(primary);
        Directory.CreateDirectory(partitions);
        File.WriteAllText(Path.Combine(recovery, "cache"), "temporary");
        File.WriteAllText(Path.Combine(primary, "session"), "keep");
        File.WriteAllText(Path.Combine(partitions, "SP-AA.json"), "keep");
        try
        {
            NewJerseyCollectorSession.DeleteRecoveryProfile(recovery, message => throw new Exception(message));
            Assert.False(Directory.Exists(recovery));
            Assert.True(File.Exists(Path.Combine(primary, "session")));
            Assert.True(File.Exists(Path.Combine(partitions, "SP-AA.json")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(403, "Forbidden")]
    [InlineData(405, "Blocked")]
    [InlineData(429, "Too many requests")]
    [InlineData(200, "Pardon Our Interruption")]
    public async Task RateLimitsSlowDownAndRestoreBeforeRetrying(int status, string body)
    {
        var waits = new List<TimeSpan>();
        var requests = 0;
        var restores = 0;
        var policy = new NewJerseyRequestPolicy(_ => { }, (wait, _) =>
        {
            waits.Add(wait);
            return Task.CompletedTask;
        });
        var result = await policy.ReadAsync(() => Task.FromResult(++requests == 1
            ? new NewJerseyBrowserResponse(status, body)
            : new NewJerseyBrowserResponse(200, "results")),
            () => { restores++; return Task.CompletedTask; }, default);

        Assert.Equal("results", result);
        Assert.Equal(1, restores);
        Assert.Equal(TimeSpan.FromMilliseconds(2000), policy.Pacing);
        Assert.Equal([TimeSpan.FromMilliseconds(1500), TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(2000)], waits);
    }

    [Fact]
    public async Task ClosedBrowserIsRestoredBeforeTheRequestIsRetried()
    {
        var restored = false;
        var policy = new NewJerseyRequestPolicy(_ => { }, (_, _) => Task.CompletedTask);
        var result = await policy.ReadAsync(() => restored
            ? Task.FromResult(new NewJerseyBrowserResponse(200, "resumed"))
            : Task.FromException<NewJerseyBrowserResponse>(new PlaywrightException("Target page, context or browser has been closed")),
            () => { restored = true; return Task.CompletedTask; }, default);

        Assert.True(restored);
        Assert.Equal("resumed", result);
    }

    [Fact]
    public async Task ABlockedRequestRotatesEgressOnceAndResumesTheSameCheckpoint()
    {
        var requests = 0;
        var rotations = 0;
        var policy = new NewJerseyRequestPolicy(_ => { }, (_, _) => Task.CompletedTask);
        var result = await policy.ReadAsync(
            () =>
            {
                requests++;
                return Task.FromResult(new NewJerseyBrowserResponse(rotations == 0 ? 403 : 200,
                    rotations == 0 ? "blocked" : "resumed"));
            },
            () => Task.CompletedTask, default, _ =>
            {
                rotations++;
                return Task.FromResult(true);
            });

        Assert.Equal("resumed", result);
        Assert.Equal(2, requests);
        Assert.Equal(1, rotations);
    }

    [Fact]
    public async Task ReportsWhenTheFirstRequestAfterRotationIsBlockedAgain()
    {
        var reports = new List<string>();
        var clock = new AdvancingTimeProvider();
        var policy = new NewJerseyRequestPolicy(reports.Add, (wait, _) =>
        {
            clock.Advance(wait);
            return Task.CompletedTask;
        }, clock);
        var requests = 0;
        var rotations = 0;

        var result = await policy.ReadAsync(() =>
        {
            requests++;
            return Task.FromResult(requests switch
            {
                1 or 2 => new NewJerseyBrowserResponse(403, "blocked"),
                _ => new NewJerseyBrowserResponse(200, "resumed")
            });
        }, () => Task.CompletedTask, default, _ =>
        {
            rotations++;
            return Task.FromResult(true);
        });

        Assert.Equal("resumed", result);
        Assert.Equal(1, rotations);
        Assert.Contains(reports, message =>
            message == "New Jersey first response after IP rotation blocked again (HTTP 403) in 2s.");
    }

    private sealed class AdvancingTimeProvider : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UnixEpoch;

        public override DateTimeOffset GetUtcNow() => now;

        internal void Advance(TimeSpan duration) => now += duration;
    }

    [Fact]
    public async Task RetryAfterIsRespectedEvenWhenLongerThanTheDefaultCooldown()
    {
        var waits = new List<TimeSpan>();
        var requests = 0;
        var policy = new NewJerseyRequestPolicy(_ => { }, (wait, _) =>
        {
            waits.Add(wait);
            return Task.CompletedTask;
        });
        await policy.ReadAsync(() => Task.FromResult(++requests == 1
            ? new NewJerseyBrowserResponse(429, "blocked", "300")
            : new NewJerseyBrowserResponse(200, "ok")), () => Task.CompletedTask, default);

        Assert.Contains(TimeSpan.FromMinutes(5), waits);
        Assert.Equal(TimeSpan.FromMinutes(5), NewJerseyRequestPolicy.ParseRetryAfter(
            "Sat, 28 Nov 2026 16:05:00 GMT", new DateTimeOffset(2026, 11, 28, 16, 0, 0, TimeSpan.Zero)));
    }

    [Fact]
    public async Task PersistentRateLimitsAreBoundedAndCleanRequestsGraduallyReducePacing()
    {
        var waits = new List<TimeSpan>();
        var policy = new NewJerseyRequestPolicy(_ => { }, (wait, _) =>
        {
            waits.Add(wait);
            return Task.CompletedTask;
        });
        await Assert.ThrowsAsync<BulkRosterSourceException>(() => policy.ReadAsync(
            () => Task.FromResult(new NewJerseyBrowserResponse(405, "blocked")),
            () => Task.CompletedTask, default));
        Assert.Equal(TimeSpan.FromMilliseconds(6000), policy.Pacing);
        Assert.All(waits, wait => Assert.True(wait <= TimeSpan.FromMinutes(3)));
        for (var index = 0; index < 99; index++)
            await policy.ReadAsync(() => Task.FromResult(new NewJerseyBrowserResponse(200, "ok")),
                () => Task.CompletedTask, default);
        Assert.Equal(TimeSpan.FromMilliseconds(6000), policy.Pacing);
        await policy.ReadAsync(() => Task.FromResult(new NewJerseyBrowserResponse(200, "ok")),
            () => Task.CompletedTask, default);
        Assert.Equal(TimeSpan.FromMilliseconds(5800), policy.Pacing);
    }

    [Fact]
    public async Task CancellationDuringCooldownDoesNotRetryOrRestore()
    {
        using var stop = new CancellationTokenSource();
        var requests = 0;
        var restores = 0;
        var policy = new NewJerseyRequestPolicy(_ => { }, (wait, ct) =>
        {
            if (wait >= TimeSpan.FromSeconds(30)) stop.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => policy.ReadAsync(() =>
        {
            requests++;
            return Task.FromResult(new NewJerseyBrowserResponse(429, "blocked"));
        }, () => { restores++; return Task.CompletedTask; }, stop.Token));
        Assert.Equal(1, requests);
        Assert.Equal(0, restores);
    }

    [Fact]
    public void UnrecognizedSearchIsRejectedAndResultsDoNotRequireProfileFields()
    {
        Assert.Throws<InvalidDataException>(() => NewJerseyNjdobiBulkRosterProvider.ParseReportedTotal(
            "<html>Service temporarily unavailable</html>"));
        Assert.Equal(0, NewJerseyNjdobiBulkRosterProvider.ParseReportedTotal("No records found"));
        Assert.Equal(0, NewJerseyNjdobiBulkRosterProvider.ParseReportedTotal(
            "<td>No records returned</td>"));
        var row = new NewJerseyNjdobiRowCapture("7830103", "AARON,AGNES F", "9911918", "",
            "SP:AA", "SALESPERSON", null, null, null, null, null, null, null, null);
        Assert.True(NewJerseyNjdobiBulkRosterProvider.IsUsableResultRow(row));
        Assert.True(NewJerseyNjdobiBulkRosterProvider.IsUsableResultRow(row with
            { Expiration = null, FirstLicensed = null }));
        Assert.False(NewJerseyNjdobiBulkRosterProvider.IsUsableResultRow(row with { LicenseReference = "123" }));
        Assert.False(NewJerseyNjdobiBulkRosterProvider.IsUsableResultRow(row,
            "SP:AB", "SALESPERSON"));
        Assert.True(NewJerseyNjdobiBulkRosterProvider.IsUsableResultRow(row,
            "SP:AA", "SALESPERSON"));
    }

    [Fact]
    public void PagingMustMatchTheRequestedOffsetAndPartitionTotal()
    {
        const string html = "<strong>51-86</strong> of <strong>86</strong> found";
        NewJerseyNjdobiBulkRosterProvider.ValidatePageRange(html, 50, 86);
        Assert.Throws<InvalidDataException>(() =>
            NewJerseyNjdobiBulkRosterProvider.ValidatePageRange(html, 0, 86));
        Assert.Throws<InvalidDataException>(() =>
            NewJerseyNjdobiBulkRosterProvider.ValidatePageRange(html, 50, 87));
    }

    [Fact]
    public void InvalidPageReportsAcceptedAndSourceRowCounts()
    {
        const string valid = """
            <strong>1-50</strong> of <strong>100</strong> found
            <tr><td>AARON,AGNES F</td><td>9911918</td><td>7830103</td>
            <td>ALLIANCE REALTY</td><td>SALESPERSON</td><td>ACTIVELY LICENSED</td><td>N/A</td></tr>
            """;
        var html = valid + string.Concat(Enumerable.Range(0, 49).Select(_ =>
            "<tr><td>A NAME</td><td>9911918</td><td>not-seven-digits</td>" +
            "<td>ALLIANCE REALTY</td><td>SALESPERSON</td><td>ACTIVELY LICENSED</td><td>N/A</td></tr>"));

        var error = Assert.Throws<InvalidDataException>(() =>
            NewJerseyNjdobiBulkRosterProvider.ParsePartitionPage(html, "SP:A", "SALESPERSON", 0, 100));

        Assert.Contains("accepted 1 of 50 expected rows (50 seven-cell result rows returned)", error.Message);
    }

    [Fact]
    public void ShortMalformedPartitionsRemainSplittableEvenBelowThe500Limit()
    {
        const string partition = "B";

        var children = NewJerseyNjdobiBulkRosterProvider.AdaptiveChildren(partition);

        Assert.Equal(26, children.Count);
        Assert.Equal("BA", children[0]);
        Assert.Equal("BZ", children[^1]);
        Assert.Empty(NewJerseyNjdobiBulkRosterProvider.AdaptiveChildren("BAAA"));
    }

    [Theory]
    [InlineData("CO", "REAL ESTATE COMPANY", "null")]
    [InlineData("SP", "SALESPERSON", "")]
    [InlineData("SB", "BROKER/SALESPERSON", "null")]
    public void MissingTypeLabelUsesMatchingOfficialLinksWithoutDroppingAResult(
        string code, string licenseType, string label)
    {
        var html = "<strong>51-100</strong> of <strong>245</strong> found"
            + string.Concat(Enumerable.Range(0, 49).Select(index =>
                $"<tr><td>VALID NAME</td><td>9911918</td><td>{7800000 + index}</td>"
                + $"<td>BUSINESS ADDRESS</td><td>{licenseType}</td><td>ACTIVELY LICENSED</td><td>N/A</td></tr>"))
            + MissingTypeRow(code, code, label);

        var rows = NewJerseyNjdobiBulkRosterProvider.ParsePartitionPage(
            html, $"{code}:B", licenseType, 50, 245);

        Assert.Equal(50, rows.Count);
        Assert.Equal(licenseType, Assert.Single(rows.Where(row =>
            row.LicenseReference == "1864874")).LicenseType);
    }

    [Fact]
    public void MissingReferenceAndStatusLabelsUseMatchingOfficialLinks()
    {
        var row = MissingTypeRow("CO", "CO", "null",
            displayedReference: "null", displayedEmployeeReference: "", displayedStatus: "null");
        var html = "<strong>1-1</strong> of <strong>1</strong> found" + row;

        var parsed = Assert.Single(NewJerseyNjdobiBulkRosterProvider.ParsePartitionPage(
            html, "CO:B", "REAL ESTATE COMPANY", 0, 1));

        Assert.Equal("1864874", parsed.LicenseReference);
        Assert.Equal("1864874", parsed.EmployeeReference);
    }

    [Theory]
    [InlineData("SP", "CO", "null", "1864874", "1864874", "ACTIVELY LICENSED")]
    [InlineData("CO", "SP", "null", "1864874", "1864874", "ACTIVELY LICENSED")]
    [InlineData("CO", "CO", "SALESPERSON", "1864874", "1864874", "ACTIVELY LICENSED")]
    [InlineData("CO", "CO", "null", "9999999", "1864874", "ACTIVELY LICENSED")]
    [InlineData("CO", "CO", "null", "1864874", "9999999", "ACTIVELY LICENSED")]
    [InlineData("CO", "CO", "null", "1864874", "1864874", "INACTIVE")]
    [InlineData("", "", "null", "1864874", "1864874", "ACTIVELY LICENSED")]
    public void MissingTypeDoesNotOverrideConflictingIdentityTypeOrStatus(
        string nameCode, string statusCode, string label, string linkReference,
        string linkEmployeeReference, string status)
    {
        var html = "<strong>1-1</strong> of <strong>1</strong> found"
            + MissingTypeRow(nameCode, statusCode, label, linkReference, linkEmployeeReference, status);

        Assert.Throws<InvalidDataException>(() =>
            NewJerseyNjdobiBulkRosterProvider.ParsePartitionPage(
                html, "CO:B", "REAL ESTATE COMPANY", 0, 1));
    }

    private static string MissingTypeRow(string nameCode, string statusCode, string label,
        string linkReference = "1864874", string linkEmployeeReference = "1864874",
        string status = "ACTIVELY LICENSED", string? displayedReference = null,
        string? displayedEmployeeReference = null, string? displayedStatus = null) => $"""
        <tr><td><font face="Arial" size="2"><a href="javascript:getRealEstateList('{linkReference},{nameCode},TEST!COMPANY')">TEST COMPANY</a></font></td>
        <td><font size="2">{displayedEmployeeReference ?? "1864874"}</font></td><td><font size="2">{displayedReference ?? "1864874"}</font></td>
        <td><font size="2">BUSINESS ADDRESS<br>CITY, NJ</font></td><td><font size="2">{label}</font></td>
        <td><font size="2"><a href="javascript:getRECEmployeeList('{linkReference},{linkEmployeeReference},ACTIVELY!LICENSED,{statusCode}')">{displayedStatus ?? status}</a></font></td>
        <td>N/A</td></tr>
        """;

    [Fact]
    public void OfficialUnpaginatedResultsAreCountedRatherThanDiscardedAsEmpty()
    {
        const string html = """
            <title>Licensee Search results</title>
            <tr><td>Licensee Name</td><td>Emp Ref Num</td><td>Ref Num</td>
            <td>Business Name Address</td><td>License Type</td><td>Status</td><td>Authorities</td></tr>
            <tr><td>AARON,AGNES F</td><td>9911918</td><td>7830103</td>
            <td>ALLIANCE REALTY</td><td>SALESPERSON</td><td>ACTIVELY LICENSED</td><td>N/A</td></tr>
            """;
        Assert.Equal(1, NewJerseyNjdobiBulkRosterProvider.ParseReportedTotal(html));
        NewJerseyNjdobiBulkRosterProvider.ValidatePageRange(html, 0, 1);
        Assert.Throws<InvalidDataException>(() =>
            NewJerseyNjdobiBulkRosterProvider.ParseReportedTotal(html + "<a href='results?pager.offset=50'>Next</a>"));
    }

    [Theory]
    [InlineData(2284, "A", true)]
    [InlineData(499, "A", false)]
    [InlineData(608, "MAR", true)]
    [InlineData(228, "MART", false)]
    [InlineData(501, "MART", false)]
    public void AdaptivePartitionRules(int total, string prefix, bool split)
    {
        Assert.Equal(split, NewJerseyNjdobiBulkRosterProvider.RequiresAdaptiveSplit(prefix, total));
    }

    [Fact]
    public void AdaptiveChildrenProduceAlphabeticTwoAndThreeLetterPrefixes()
    {
        Assert.Equal(["MAA", "MAB", "MAC"], NewJerseyNjdobiBulkRosterProvider.AdaptiveChildren("MA").Take(3));
        Assert.Equal(["MAX", "MAY", "MAZ"], NewJerseyNjdobiBulkRosterProvider.AdaptiveChildren("MA").TakeLast(3));
        Assert.Empty(NewJerseyNjdobiBulkRosterProvider.AdaptiveChildren("MART"));
    }

    [Fact]
    public void ParsesCountAndActiveSalespersonRows()
    {
        var html = """
                   <strong>1-50</strong> of <strong>2284</strong> found
                   <tr><td>AARON,AGNES F</td><td>9911918</td><td>7830103</td>
                   <td>ALLIANCE REALTY<br>MOORESTOWN,NJ 08057</td><td>SALESPERSON</td>
                   <td>ACTIVELY LICENSED</td><td>N/A</td></tr>
                   """;
        Assert.Equal(2284, NewJerseyNjdobiBulkRosterProvider.ParseReportedTotal(html));
        var rows = NewJerseyNjdobiBulkRosterProvider.ParseRows(html, "A");
        var row = Assert.Single(rows);
        Assert.Equal("7830103", row.LicenseReference);
        Assert.Equal("AARON,AGNES F", row.Name);
        Assert.Equal("A", row.Partition);
    }

    [Fact]
    public void ParsesOfficialProfileDetails()
    {
        var html = """
                   AARON,AGNES F
                   REFERENCE NUMBER: 7830103
                   License Type: SALESPERSON
                   License Status: ACTIVELY LICENSED 01/29/2021
                   License Expiration: 06/30/2027
                   Date First Licensed in NJ: First Licensed in New Jersey prior to 1980
                   Name: ALLIANCE
                   Reference number: 9911918
                   Address: ALLIANCE REALTY OF NEW JERSEY LLC
                   704 E. MAIN STREET
                   SUITE K
                   MOORESTOWN,NJ 08057
                   Phone Number(s): 856-552-1330
                   """;
        var row = Assert.Single(NewJerseyNjdobiBulkRosterProvider.ParseRows(
            "<tr><td>AARON,AGNES F</td><td>9911918</td><td>7830103</td><td>ALLIANCE REALTY<br>MOORESTOWN,NJ 08057</td><td>SALESPERSON</td><td>ACTIVELY LICENSED</td><td>N/A</td></tr>",
            "A"));
        var profile = NewJerseyNjdobiBulkRosterProvider.ParseProfileDetails(row, html);
        Assert.Equal("01/29/2021", profile.StatusDate);
        Assert.Equal("06/30/2027", profile.Expiration);
        Assert.Equal("First Licensed in New Jersey prior to 1980", profile.FirstLicensed);
        Assert.Equal("9911918", profile.EmployerReference);
        Assert.Equal("856-552-1330", profile.EmployerPhone);
        Assert.Contains("ALLIANCE REALTY OF NEW JERSEY LLC", profile.EmployerAddress);
    }

    [Theory]
    [InlineData("<html></html>", "empty or unrecognized")]
    [InlineData("REFERENCE NUMBER: 1111111\nLicense Type: SALESPERSON\nLicense Status: ACTIVELY LICENSED 01/29/2021\nLicense Expiration: 06/30/2027\nDate First Licensed in NJ: 2001", "reference number did not match")]
    [InlineData("REFERENCE NUMBER: 7830103\nLicense Type: BROKER OF RECORD\nLicense Status: ACTIVELY LICENSED 01/29/2021\nLicense Expiration: 06/30/2027\nDate First Licensed in NJ: 2001", "license type did not match")]
    [InlineData("REFERENCE NUMBER: 7830103\nLicense Type: SALESPERSON\nLicense Status: EXPIRED 01/29/2021\nLicense Expiration: 06/30/2027\nDate First Licensed in NJ: 2001", "status was not active")]
    [InlineData("REFERENCE NUMBER: 7830103\nLicense Type: SALESPERSON\nLicense Status: ACTIVELY LICENSED 01/29/2021\nDate First Licensed in NJ: 2001", "required dates were missing (expiration)")]
    public void ProfileValidationReportsDistinctFailureReasons(string html, string expected)
    {
        var row = Assert.Single(NewJerseyNjdobiBulkRosterProvider.ParseRows(
            "<tr><td>AARON,AGNES F</td><td>9911918</td><td>7830103</td><td>ALLIANCE REALTY<br>MOORESTOWN,NJ 08057</td><td>SALESPERSON</td><td>ACTIVELY LICENSED</td><td>N/A</td></tr>",
            "A"));
        var profile = NewJerseyNjdobiBulkRosterProvider.ParseProfileDetails(row, html);
        var error = Assert.Throws<InvalidDataException>(
            () => NewJerseyNjdobiBulkRosterProvider.ValidateProfile(profile, html));
        Assert.StartsWith(NewJerseyNjdobiBulkRosterProvider.ProfileValidationPrefix, error.Message);
        Assert.Contains(expected, error.Message);
        Assert.DoesNotContain("AARON", error.Message);
    }

    [Fact]
    public async Task RecoveryProfileSweepRemovesOnlyStaleUnusedRecoveryProfiles()
    {
        var root = Path.Combine(Path.GetTempPath(), $"nj-sweep-test-{Guid.NewGuid():N}");
        var primary = Path.Combine(root, "browser-profile");
        var stale = Path.Combine(root, "browser-profile-recovery-2-abc");
        var bare = Path.Combine(root, "browser-profile-recovery");
        var recent = Path.Combine(root, "browser-profile-recovery-def");
        var live = Path.Combine(root, "browser-profile-recovery-live");
        var unrelated = Path.Combine(root, "browser-profile-recoveryx");
        foreach (var directory in new[] { primary, stale, bare, recent, live, unrelated })
            Directory.CreateDirectory(directory);
        foreach (var directory in new[] { stale, bare, live, unrelated })
            Directory.SetLastWriteTimeUtc(directory, DateTime.UtcNow.AddHours(-2));
        try
        {
            var deleted = await CollectorBrowser.SweepStaleRecoveryProfilesAsync(primary, CancellationToken.None,
                path => Task.FromResult(path == live));
            Assert.Equal(2, deleted);
            Assert.False(Directory.Exists(stale));
            Assert.False(Directory.Exists(bare));
            Assert.True(Directory.Exists(primary));
            Assert.True(Directory.Exists(recent));
            Assert.True(Directory.Exists(live));
            Assert.True(Directory.Exists(unrelated));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("SP", "SALESPERSON", false)]
    [InlineData("SB", "BROKER/SALESPERSON", false)]
    [InlineData("RB", "BROKER OF RECORD", false)]
    [InlineData("SR", "SALESPERSON (REFERRAL)", false)]
    [InlineData("BO", "BRANCH OFFICE", true)]
    [InlineData("CO", "REAL ESTATE COMPANY", true)]
    [InlineData("RC", "REAL ESTATE REFERRAL COMPANY", true)]
    public void IncludesEveryNjdobiRealEstateCategory(string code, string name, bool isFirm)
    {
        var category = Assert.Single(Lms.Application.Services.NewJerseyNjdobiBulkImportService.LicenseCategories,
            value => value.Code == code);
        Assert.Equal(name, category.Name);
        Assert.Equal(isFirm, category.IsFirm);
    }

    [Fact]
    public void BrowserFormEncodingMatchesNjdobiPostData()
    {
        var form = NewJerseyNjdobiBulkRosterProvider.EncodeForm(new Dictionary<string, string>
        {
            ["refNum"] = "7830103",
            ["licStatus"] = "ACTIVELY LICENSED",
            ["licName"] = "AARON,AGNES F"
        });

        Assert.Equal(
            "refNum=7830103&licStatus=ACTIVELY+LICENSED&licName=AARON%2CAGNES+F",
            form);
    }

    [Theory]
    [InlineData("Pardon Our Interruption")]
    [InlineData("Imperva security challenge")]
    [InlineData("This automated access was blocked")]
    [InlineData("Access Denied")]
    [InlineData("Request unsuccessful")]
    [InlineData("The request is blocked")]
    [InlineData("Please verify you are human to continue")]
    public void RecognizesNjdobiAccessChallenges(string text) =>
        Assert.True(NewJerseyNjdobiBulkRosterProvider.IsChallenge(text));

    [Theory]
    [InlineData("chrome-error://chromewebdata/", "", "ERR_EMPTY_RESPONSE")]
    [InlineData("https://www-dobi.nj.gov/", "This site can't be reached ERR_CONNECTION_RESET", null)]
    [InlineData("https://www-dobi.nj.gov/DOBI_LicSearch/recSearch.jsp", "", null)]
    public void RecognizesBrowserErrorPages(string url, string body, string? sourceError)
    {
        var text = string.IsNullOrEmpty(sourceError) ? body : sourceError;

        Assert.True(NewJerseyNjdobiBulkRosterProvider.IsBrowserErrorPage(url, text));
        Assert.Contains("cannot load", NewJerseyNjdobiBulkRosterProvider.SearchReadinessMessage(url, text));
    }

    [Fact]
    public void NormalResultIsNotAccessChallenge() =>
        Assert.False(NewJerseyNjdobiBulkRosterProvider.IsChallenge("Licensee Search results"));

    [Fact]
    public void SharedBrowserRecoveryHelpersClassifyAllCollectorStates()
    {
        Assert.True(ScrapingCollectorKit.IsAccessBlock("Access Denied"));
        Assert.True(ScrapingCollectorKit.IsVerificationChallenge(
            "Please verify you are human"));
        Assert.True(ScrapingCollectorKit.IsBrowserErrorPage(
            "chrome-error://chromewebdata/", ""));
        Assert.Equal(TimeSpan.FromSeconds(30),
            ScrapingCollectorKit.AccessRecoveryDelay(1));
        Assert.Equal(TimeSpan.FromSeconds(90),
            ScrapingCollectorKit.AccessRecoveryDelay(10));
    }

    [Fact]
    public void UnchangedDeferredProfileIsSkippedButChangedListingIsRetried()
    {
        var deferred = new NewJerseyNjdobiRowCapture(
            "7830103", "AARON,AGNES F", "9911918", "ALLIANCE", "SP:A",
            "SALESPERSON", null, null, null, null, null, null, null, "identity mismatch");

        Assert.True(NewJerseyNjdobiBulkRosterProvider.CanReuseDeferred(
            deferred, "ABC", "abc"));
        Assert.False(NewJerseyNjdobiBulkRosterProvider.CanReuseDeferred(
            deferred, "ABC", "DEF"));
        Assert.False(NewJerseyNjdobiBulkRosterProvider.CanReuseDeferred(
            deferred with { ProfileError = null }, "ABC", "abc"));
    }

    [Fact]
    public void OnlyDeferredProfilesEnterFinalRetryPass()
    {
        var profile = new NewJerseyNjdobiRowCapture(
            "7830103", "AARON,AGNES F", "9911918", "ALLIANCE", "SP:A",
            "SALESPERSON", "01/01/2024", "01/01/2026", "01/01/2020",
            "ALLIANCE", "9911918", "BUSINESS", "555-0100", null);

        Assert.False(NewJerseyNjdobiBulkRosterProvider.ShouldRetryDeferred(profile));
        Assert.True(NewJerseyNjdobiBulkRosterProvider.ShouldRetryDeferred(
            profile with { ProfileError = "temporary blank table" }));
    }

    [Fact]
    public void ParsesFirmProfileDatesWithoutInventingAnEmployer()
    {
        var html = """
                   NICHOLAS REAL ESTATE AGENCY II
                   REFERENCE NUMBER: 0123294
                   License Type: REAL ESTATE COMPANY
                   License Status: ACTIVELY LICENSED 08/08/2001
                   License Expiration: 06/30/2027
                   Date First Licensed in NJ: 08/08/2001
                   -Business Information-
                   Address: REALTY 2000 BUYER'S RESOURCE REAL ESTATE CENTER INC
                   1624 MAIN AVE
                   CLIFTON, NJ 07011
                   Phone Number(s): 973-340-1526
                   -Broker of Record-
                   MAKI,WENDELL
                   """;
        var row = Assert.Single(NewJerseyNjdobiBulkRosterProvider.ParseRows(
            "<tr><td>NICHOLAS REAL ESTATE AGENCY II</td><td>0123294</td><td>0123294</td><td>REALTY 2000<br>CLIFTON,NJ 07011</td><td>REAL ESTATE COMPANY</td><td>ACTIVELY LICENSED</td><td>N/A</td></tr>",
            "REALTY", "REAL ESTATE COMPANY"));

        var profile = NewJerseyNjdobiBulkRosterProvider.ParseProfileDetails(row, html);

        Assert.Equal("08/08/2001", profile.StatusDate);
        Assert.Equal("06/30/2027", profile.Expiration);
        Assert.Equal("08/08/2001", profile.FirstLicensed);
        Assert.Null(profile.EmployerName);
        Assert.Equal("973-340-1526", profile.EmployerPhone);
    }
}
