using System.Text.Json;
using Lms.Application.Services;
using Lms.Web.Services;
using Xunit;

namespace Lms.Web.UITests.Tests;

public sealed class WisconsinCollectorTests
{
    [Theory]
    [InlineData("1 – 10 of 10,885", 10885, 10)]
    [InlineData("1-25 of 29329", 29329, 25)]
    [InlineData("1 — 3 of 3", 3, 3)]
    public void FirstResultPageReadsFullTotalAndDisplayedPageSize(string text, int total, int pageSize)
    {
        Assert.Equal<(int Total, int PageSize)?>((total, pageSize),
            WisconsinDspsBulkRosterProvider.ParseFirstResultPage(text));
    }

    [Theory]
    [InlineData("11 – 20 of 10,885")]
    [InlineData("1 – 10 of 10,88")]
    [InlineData("1 – 10 of 3")]
    [InlineData("Performing security verification")]
    public void FirstResultPageRejectsUnusableCounts(string text)
    {
        Assert.Null(WisconsinDspsBulkRosterProvider.ParseFirstResultPage(text));
    }

    [Theory]
    [InlineData("Real Estate Salesperson", "Real Estate Salesperson", "Real Estate Salesperson", true)]
    [InlineData("Real Estate Salesperson", "Real Estate Broker", "Real Estate Broker", false)]
    [InlineData("Real Estate Salesperson", "Real Estate Salesperson", "Real Estate Broker", false)]
    public void SearchResultsMustMatchSelectedLicenseType(
        string requested, string selected, string rowProfession, bool expected)
    {
        Assert.Equal(expected, WisconsinDspsBulkRosterProvider.SearchRowsMatchLicense(
            requested, selected, [rowProfession]));
    }

    [Fact]
    public void SearchResultsRejectEmptyRowsEvenWhenSelectionMatches()
    {
        Assert.False(WisconsinDspsBulkRosterProvider.SearchRowsMatchLicense(
            "Real Estate Salesperson", "Real Estate Salesperson", []));
    }

    [Theory]
    [InlineData("Showing 901 – 1,000 of 29,336 results", 901, 1000, 29336)]
    [InlineData("29301-29336 of 29336", 29301, 29336, 29336)]
    public void ResultRangeIdentifiesTheDisplayedPage(string text, int start, int end, int total)
    {
        Assert.Equal<(int Start, int End, int Total)?>((start, end, total),
            WisconsinDspsBulkRosterProvider.ParseResultRange(text));
    }

    [Theory]
    [InlineData("101 – 90 of 29336")]
    [InlineData("1 – 100 of 50")]
    [InlineData("Performing security verification")]
    public void ResultRangeRejectsInconsistentText(string text)
    {
        Assert.Null(WisconsinDspsBulkRosterProvider.ParseResultRange(text));
    }

    [Theory]
    [InlineData("86681 - 94", "86681 - 94", true)]
    [InlineData("86681  -   94", "86681 - 94", true)]
    [InlineData(": 86681 - 94", "86681 - 94", false)]
    [InlineData("85802 - 94", "86681 - 94", false)]
    public void DetailMustBelongToTheGridCredential(string detail, string credential, bool expected)
    {
        Assert.Equal(expected, WisconsinDspsBulkRosterProvider.DetailMatchesCredential(detail, credential));
    }

    [Fact]
    public void EmptyDetailLabelDoesNotConsumeTheFollowingLine()
    {
        const string body = "Eligible To Practice : \r\nOrders : 1\r\n";
        Assert.Equal("", WisconsinDspsBulkRosterProvider.ReadLabel(body, "Eligible To Practice"));
        Assert.Equal("1", WisconsinDspsBulkRosterProvider.ReadLabel(body, "Orders"));
    }

    [Fact]
    public void DetailMustFinishLoadingAndMatchTheRequestedProfile()
    {
        const string complete = """
            Credential/License Number : 86681 - 94
            Professions : Real Estate Salesperson
            Status : Active
            Eligible To Practice : Eligible
            Orders : 0
            """;
        Assert.True(WisconsinDspsBulkRosterProvider.DetailFieldsReady(
            complete, "86681 - 94", "Real Estate Salesperson"));
        Assert.False(WisconsinDspsBulkRosterProvider.DetailFieldsReady(
            complete + "\nLoading\n", "86681 - 94", "Real Estate Salesperson"));
        Assert.False(WisconsinDspsBulkRosterProvider.DetailFieldsReady(
            complete.Replace("Orders : 0", "Orders : "), "86681 - 94", "Real Estate Salesperson"));
        Assert.False(WisconsinDspsBulkRosterProvider.DetailFieldsReady(
            complete, "85802 - 94", "Real Estate Salesperson"));
        Assert.False(WisconsinDspsBulkRosterProvider.DetailFieldsReady(
            complete, "86681 - 94", "Real Estate Broker"));
    }

    [Fact]
    public void IndividualProfilesNeedAtLeastOneRelationshipGrid()
    {
        const string complete = """
            Credential/License Number : 86681 - 94
            Professions : Real Estate Salesperson
            Status : Active
            Eligible To Practice : Eligible
            Orders : 0
            """;
        Assert.True(WisconsinDspsBulkRosterProvider.RelationshipReady(
            1, complete, "86681 - 94", "Real Estate Salesperson"));
        Assert.False(WisconsinDspsBulkRosterProvider.RelationshipReady(
            0, complete, "86681 - 94", "Real Estate Salesperson"));
    }

    [Fact]
    public void ProviderIsOnDemandAndRegisteredAsWisconsinBulk()
    {
        var provider = new WisconsinDspsBulkRosterProvider();
        Assert.True(provider.SupportsDownload);
        Assert.IsAssignableFrom<IBulkRosterFileDownloader>(provider);
        Assert.True(RegulatoryRoster.HasBulkProvider("Wisconsin"));
        Assert.Equal(provider.ParserVersion, RegulatoryRoster.BulkParser("Wisconsin"));
        Assert.Equal(WisconsinDspsBulkImportService.CaptureFileName, Assert.Single(provider.Files).Name);
    }

    [Fact]
    public void CaptureValidationRequiresDeclaredDeferralForUnresolvedProfileRows()
    {
        var root = Path.Combine(Path.GetTempPath(), "wisconsin-validation-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var rows = WisconsinDspsBulkImportService.LicenseNames.Select(type =>
                Credential(type, "Cloudflare detail failure")).ToArray();
            var capture = new WisconsinDspsCapture(
                "Wisconsin",
                WisconsinDspsBulkImportService.ParserVersion,
                WisconsinDspsBulkImportService.SourceUrl,
                "2026-11-22T00:00:00Z",
                rows,
                WisconsinDspsBulkImportService.LicenseNames.ToDictionary(type => type, _ => 1),
                []);
            var path = Path.Combine(root, WisconsinDspsBulkImportService.CaptureFileName);
            File.WriteAllText(path, JsonSerializer.Serialize(capture));
            var error = Assert.Throws<InvalidDataException>(() =>
                WisconsinDspsBulkImportService.ReadCapture(path));
            Assert.Contains("unresolved profile", error.Message);

            var declared = capture with
            {
                Warnings = rows.Skip(1).Select(row =>
                    $"{WisconsinDspsBulkImportService.DeferredDetailPrefix}{row.CredentialNumber}: {row.DetailError}").ToArray()
            };
            File.WriteAllText(path, JsonSerializer.Serialize(declared));
            Assert.Throws<InvalidDataException>(() => WisconsinDspsBulkImportService.ReadCapture(path));

            File.WriteAllText(path, JsonSerializer.Serialize(declared with
            {
                Warnings = rows.Select(row =>
                    $"{WisconsinDspsBulkImportService.DeferredDetailPrefix}{row.CredentialNumber}: {row.DetailError}").ToArray()
            }));
            Assert.Equal(rows.Length, WisconsinDspsBulkImportService.ReadCapture(path).Credentials.Length);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("Temporary detail failure", false)]
    public async Task CheckpointReusesVerifiedDetailsAndRetriesUnresolvedDetails(string? error, bool reusable)
    {
        var path = Path.GetTempFileName();
        try
        {
            var credential = Credential("Real Estate Broker", error);
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(credential));
            var result = await WisconsinDspsBulkRosterProvider.ReadCheckpointAsync(
                path, credential.CredentialNumber, CancellationToken.None);
            Assert.Equal(reusable, result is not null);
            if (result is not null)
                Assert.Equal(credential.CredentialNumber, result.CredentialNumber);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task CheckpointRejectsAnotherCredentialsDetails()
    {
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(Credential("Real Estate Broker", null)));
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                WisconsinDspsBulkRosterProvider.ReadCheckpointAsync(path, "different", CancellationToken.None));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(": Eligible", 0)]
    [InlineData("Eligible", null)]
    public async Task CheckpointRetriesIncompleteOrMalformedDetails(string eligible, int? orders)
    {
        var path = Path.GetTempFileName();
        try
        {
            var credential = Credential("Real Estate Broker", null) with
            {
                EligibleToPractice = eligible,
                Orders = orders
            };
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(credential));
            Assert.Null(await WisconsinDspsBulkRosterProvider.ReadCheckpointAsync(
                path, credential.CredentialNumber, CancellationToken.None));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task CaptureIsStreamedFromCheckpointsWithDeferredDetailsDeclared()
    {
        var root = Path.Combine(Path.GetTempPath(), "wisconsin-stream-" + Guid.NewGuid().ToString("N"));
        try
        {
            var credentials = WisconsinDspsBulkImportService.LicenseNames
                .Select((type, index) => Credential(type, index == 0 ? "Navigation timeout" : null)).ToArray();
            var rows = new Dictionary<string, WisconsinDspsBulkRosterProvider.WisconsinRowState>();
            foreach (var credential in credentials)
            {
                await WisconsinDspsBulkRosterProvider.SaveCheckpointAsync(WisconsinDspsBulkRosterProvider.CheckpointPath(
                    root, credential.Profession, credential.CredentialNumber), credential, CancellationToken.None);
                rows[credential.CredentialNumber] = new(credential.Profession, credential.DetailError is not null);
            }
            var path = Path.Combine(root, WisconsinDspsBulkImportService.CaptureFileName);

            var warnings = await WisconsinDspsBulkRosterProvider.WriteCaptureAsync(path, rows,
                credentials.ToDictionary(row => row.Profession, _ => 1), root, CancellationToken.None);

            Assert.Single(warnings);
            Assert.False(File.Exists(path + ".partial"));
            var capture = WisconsinDspsBulkImportService.ReadCapture(path);
            Assert.Equal(credentials.Select(row => row.CredentialNumber).Order(StringComparer.Ordinal),
                capture.Credentials.Select(row => row.CredentialNumber).Order(StringComparer.Ordinal));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task ScanProgressSeedsSavedPagesAndReturnsOnlyGapPages()
    {
        var root = Path.Combine(Path.GetTempPath(), "wisconsin-progress-" + Guid.NewGuid().ToString("N"));
        try
        {
            var profession = "Real Estate Broker";
            string[] pageOne = ["1 - 90", "2 - 90", "3 - 90"];
            string[] pageTwo = ["4 - 90", "5 - 90"];
            foreach (var number in pageOne.Append(pageTwo[0]))
                await WisconsinDspsBulkRosterProvider.SaveCheckpointAsync(
                    WisconsinDspsBulkRosterProvider.CheckpointPath(root, profession, number),
                    Credential(profession, number == "3 - 90" ? "Navigation timeout" : null) with { CredentialNumber = number },
                    CancellationToken.None);
            var progress = new CategoryScanProgress
            {
                Total = 5,
                PageSize = 3,
                // Page 2 is recorded but "5 - 90" has no checkpoint, so page 2 must be revisited.
                Pages = { [1] = pageOne, [2] = pageTwo }
            };
            var rows = new Dictionary<string, WisconsinDspsBulkRosterProvider.WisconsinRowState>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var scans = new List<(string Unit, int Scanned, int Total)>();

            var gaps = await WisconsinDspsBulkRosterProvider.SeedFromScanProgressAsync(
                progress, profession, rows, seen, root, CancellationToken.None,
                (unit, scanned, total) => scans.Add((unit, scanned, total)));

            Assert.Equal(new[] { 2 }, gaps.Order());
            Assert.Equal(("pages", 2, 2), scans[^1]);
            Assert.Equal(pageOne.Order(StringComparer.Ordinal), seen.Order(StringComparer.Ordinal));
            Assert.False(rows["1 - 90"].Unresolved);
            Assert.True(rows["3 - 90"].Unresolved);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task ScanProgressIsDiscardedWhenLiveTotalsShift()
    {
        var root = Path.Combine(Path.GetTempPath(), "wisconsin-progress-" + Guid.NewGuid().ToString("N"));
        try
        {
            var path = ScrapingCollectorKit.ScanProgressPath(root, "Real Estate Broker");
            await ScrapingCollectorKit.SaveJsonAsync(path,
                new CategoryScanProgress { Total = 5, PageSize = 3, Pages = { [1] = ["1 - 90"] } },
                CancellationToken.None);

            var kept = await ScrapingCollectorKit.LoadScanProgressAsync(path, 5, 3, CancellationToken.None);
            var shifted = await ScrapingCollectorKit.LoadScanProgressAsync(path, 6, 3, CancellationToken.None);

            Assert.Single(kept.Pages);
            Assert.Empty(shifted.Pages);
            Assert.Equal(6, shifted.Total);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task ScanProgressLayoutShiftPreservesSavedDetailIdentities()
    {
        var root = Path.Combine(Path.GetTempPath(), "wisconsin-progress-shift-" + Guid.NewGuid().ToString("N"));
        try
        {
            var profession = "Real Estate Broker";
            string[] saved = ["1 - 90", "2 - 90", "3 - 90"];
            foreach (var number in saved)
                await WisconsinDspsBulkRosterProvider.SaveCheckpointAsync(
                    WisconsinDspsBulkRosterProvider.CheckpointPath(root, profession, number),
                    Credential(profession, null) with { CredentialNumber = number },
                    CancellationToken.None);
            await WisconsinDspsBulkRosterProvider.SaveCheckpointAsync(
                WisconsinDspsBulkRosterProvider.CheckpointPath(root, profession, "4 - 90"),
                Credential(profession, null) with { CredentialNumber = "4 - 90" },
                CancellationToken.None);
            var path = ScrapingCollectorKit.ScanProgressPath(root, profession);
            await ScrapingCollectorKit.SaveJsonAsync(path,
                new CategoryScanProgress
                {
                    Total = 3,
                    PageSize = 3,
                    Pages = { [1] = saved }
                },
                CancellationToken.None);
            var rows = new Dictionary<string, WisconsinDspsBulkRosterProvider.WisconsinRowState>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var restored = await WisconsinDspsBulkRosterProvider.RestoreScanProgressAsync(
                path, 4, 4, profession, rows, seen, root, CancellationToken.None);

            Assert.True(restored.LayoutChanged);
            Assert.Equal(4, restored.PreservedCount);
            Assert.Equal(4, rows.Count);
            Assert.Equal(saved.Append("4 - 90").Order(StringComparer.Ordinal), seen.Order(StringComparer.Ordinal));
            Assert.Equal(4, restored.Progress.Total);
            Assert.Equal(4, restored.Progress.PageSize);
            Assert.Empty(restored.Progress.Pages);
            Assert.Empty(restored.Gaps);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task MissingPageIndexDoesNotReplayOrphanedDetails()
    {
        var root = Path.Combine(Path.GetTempPath(), "wisconsin-orphan-index-" + Guid.NewGuid().ToString("N"));
        try
        {
            var profession = "Real Estate Broker";
            string[] saved = ["1 - 90", "2 - 90", "3 - 90"];
            foreach (var number in saved)
                await WisconsinDspsBulkRosterProvider.SaveCheckpointAsync(
                    WisconsinDspsBulkRosterProvider.CheckpointPath(root, profession, number),
                    Credential(profession, null) with { CredentialNumber = number },
                    CancellationToken.None);
            var path = ScrapingCollectorKit.ScanProgressPath(root, profession);
            await ScrapingCollectorKit.SaveJsonAsync(path,
                new CategoryScanProgress { Total = 6, PageSize = 2 },
                CancellationToken.None);

            var restored = await WisconsinDspsBulkRosterProvider.RestoreScanProgressAsync(
                path, 6, 2, profession,
                new Dictionary<string, WisconsinDspsBulkRosterProvider.WisconsinRowState>(),
                new HashSet<string>(StringComparer.OrdinalIgnoreCase), root, CancellationToken.None);

            Assert.False(restored.LayoutChanged);
            Assert.Equal(3, restored.PreservedCount);
            Assert.Empty(restored.Gaps);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static WisconsinCredential Credential(string type, string? error) =>
        new(
            Guid.NewGuid().ToString("N"), type, "Regular", "Test Name", null,
            "Madison", "Wisconsin", "53703", "2026-01-01", "License is current (Active)",
            "https://license.wi.gov/s/licenseView?id=test", "Eligible", "2026-12-14", "N",
            0, "", "", "", [], error);
}
