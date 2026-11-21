using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Lms.Application.Data;
using Lms.Application.Services;
using Lms.Domain.Entities;
using Lms.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Playwright;
using Xunit;

namespace Lms.Web.UITests.Tests;

public sealed class TennesseeBulkUiTests(TennesseeWebHostFixture fixture) : IClassFixture<TennesseeWebHostFixture>
{
    [Fact]
    public void ProviderSupportsOnDemandCollectionAndUsesTheVerifiedCaptureParser()
    {
        var provider = new TennesseeVerifyBulkRosterProvider();
        Assert.True(provider.SupportsDownload);
        Assert.IsAssignableFrom<IBulkRosterFileDownloader>(provider);
        Assert.True(RegulatoryRoster.HasBulkProvider("Tennessee"));
        Assert.Equal(TennesseeVerifyImportService.ParserVersion, RegulatoryRoster.BulkParser("Tennessee"));
        Assert.Equal(TennesseeVerifyImportService.CaptureFileName, Assert.Single(provider.Files).Name);
    }

    [UiFact]
    public async Task FolderImportPublishesIndividualsThenFirmsAndRetainsSnapshotOnInvalidEvidence()
    {
        var folder = Path.Combine(Path.GetTempPath(), "tennessee-ui-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, TennesseeVerifyImportService.CaptureFileName);
        try
        {
            await using var context = await fixture.CreateBrowserContextAsync();
            var page = await context.NewPageAsync();
            await fixture.SignInAsync(page, "admin@wlr.com", "Admin123!",
                "/admin/regulatory-statistics?state=Tennessee");
            await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite($"Data Source={fixture.DatabasePath}").Options);
            await db.RegulatoryDataSnapshots.Where(s => s.State == "Tennessee").ExecuteDeleteAsync();
            var collector = page.GetByRole(AriaRole.Region, new() { Name = "Tennessee bulk collection", Exact = true });
            await Assertions.Expect(collector.GetByRole(AriaRole.Button, new() { Name = "Auto Collect", Exact = true }))
                .ToBeEnabledAsync();
            await Assertions.Expect(collector.Locator("input[webkitdirectory]")).ToBeEnabledAsync();
            await Assertions.Expect(collector).ToContainTextAsync("Disabled (on-demand collection only)");
            var unknown = await page.APIRequest.GetAsync($"{fixture.BaseUrl}/admin/tennessee-bulk/exports/unknown.json");
            Assert.Equal(404, unknown.Status);
            Assert.Contains("Unknown bulk export.", await unknown.TextAsync());
            await using (var anonymous = await fixture.CreateBrowserContextAsync())
            {
                var challenge = await anonymous.APIRequest.GetAsync(
                    $"{fixture.BaseUrl}/admin/tennessee-bulk/exports/manifest.json", new() { MaxRedirects = 0 });
                Assert.Equal(302, challenge.Status);
            }

            WriteCapture(path, firms: false);
            var individualId = new Guid(Convert.FromHexString((await TennesseeVerifyImportService.ValidateAsync(path)).Hash)
                .AsSpan(0, 16));
            await collector.Locator("input[type=file]").SetInputFilesAsync(folder);
            await Assertions.Expect(collector).ToContainTextAsync(individualId.ToString(), new() { Timeout = 30_000 });
            await Assertions.Expect(collector.Locator("input[type=file]")).ToBeEnabledAsync();
            Assert.Equal(3, await db.RegulatoryLicensees.CountAsync(p => p.SnapshotId == individualId));
            Assert.Equal(0, await db.RegulatoryFirms.CountAsync(f => f.SnapshotId == individualId));

            File.Delete(path);
            WriteCapture(path, firms: true);
            var combinedId = new Guid(Convert.FromHexString((await TennesseeVerifyImportService.ValidateAsync(path)).Hash)
                .AsSpan(0, 16));
            await collector.Locator("input[type=file]").SetInputFilesAsync(folder);
            await Assertions.Expect(collector).ToContainTextAsync(combinedId.ToString(), new() { Timeout = 30_000 });
            await Assertions.Expect(page.Locator("[aria-label='State totals'] strong"))
                .ToHaveTextAsync(new[] { "3", "4", "0", "1", "0", "3" }, new() { Timeout = 30_000 });
            Assert.Equal(3, await db.RegulatoryLicensees.CountAsync(p => p.SnapshotId == combinedId));
            Assert.Single(await db.RegulatoryFirms.Where(f => f.SnapshotId == combinedId).ToListAsync());
            Assert.Empty(await db.RegulatoryFirmLicenseeAffiliations.Where(a => a.SnapshotId == combinedId).ToListAsync());

            var exportUrl = $"{fixture.BaseUrl}/admin/tennessee-bulk/exports/{TennesseeVerifyImportService.CaptureFileName}";
            var export = await page.APIRequest.GetAsync(exportUrl);
            Assert.Equal(200, export.Status);
            var original = await export.BodyAsync();
            Assert.Equal(await File.ReadAllBytesAsync(path), original);
            await Assertions.Expect(collector.Locator("input[type=file]")).ToBeEnabledAsync();
            await collector.Locator("input[type=file]").SetInputFilesAsync(folder);
            await Assertions.Expect(collector.Locator("input[type=file]")).ToBeEnabledAsync(new() { Timeout = 30_000 });
            await Assertions.Expect(page.Locator("main"))
                .ToContainTextAsync("Previous and current roster are identical.", new() { Timeout = 30_000 });
            Assert.Equal(2, await db.RegulatoryDataSnapshots.CountAsync(s => s.State == "Tennessee"));

            await page.GotoAsync($"{fixture.BaseUrl}/admin/regulatory-directory?state=Tennessee");
            await Assertions.Expect(collector.Locator("input[type=file]")).ToBeEnabledAsync();
            using (var zip = ZipFile.Open(path, ZipArchiveMode.Update))
            {
                await using var stream = zip.CreateEntry("individuals/000050.json").Open();
                await stream.WriteAsync(new byte[] { 1 });
            }
            await collector.Locator("input[type=file]").SetInputFilesAsync(folder);
            await Assertions.Expect(collector.GetByRole(AriaRole.Alert))
                .ToContainTextAsync("pages not covered", new() { Timeout = 30_000 });
            var retained = await page.APIRequest.GetAsync(exportUrl);
            Assert.Equal(200, retained.Status);
            Assert.Equal(original, await retained.BodyAsync());
            Assert.Equal(combinedId, (await RegulatoryRoster.Published(db.RegulatoryDataSnapshots
                .Where(s => s.State == "Tennessee")).FirstAsync()).Id);
            await Assertions.Expect(collector.GetByRole(AriaRole.Button, new() { Name = "Auto Collect", Exact = true }))
                .ToBeEnabledAsync();
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
            Directory.Delete(folder);
        }
    }

    private static void WriteCapture(string path, bool firms)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        var now = DateTime.UtcNow.AddSeconds(-1);
        foreach (var (segment, query, subtype, number) in new[]
        {
            ("individuals", TennesseeVerifyImportService.IndividualQueryType, "Affiliate Broker", "001"),
            ("acquisition-agents", "Real Estate Acquisition Agent", "Acquisition Agent License", "002"),
            ("vls-agents", "Real Estate VLS Designated Agent", "VLS Designated Agent", "003"),
            ("firms", "Real Estate Firms", "Real Estate Firm", "004")
        })
        {
            if (segment == "firms" && !firms) continue;
            var row = new TennesseeSearchRow("C" + number, segment == "firms" ? "SOURCE FIRM" : "SOURCE, PERSON",
                segment == "firms" ? "Organization" : "Individual",
                [new("License Details", [query, subtype, number, "Active", "01/31/2028"])]);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new TennesseeSearchResponse(1,
                ["board:Real Estate", $"licenseType:{query}", "licenseStatus:Active"], [row],
                JsonSerializer.SerializeToElement(new { errors = Array.Empty<string>(), genericErrors = Array.Empty<string>() })));
            using (var stream = zip.CreateEntry(segment + "/000000.json").Open()) stream.Write(bytes);
            var page = new TennesseePage("000000.json", 0, 1, 1, query,
                Convert.ToHexString(SHA256.HashData(bytes)), bytes.Length, now, TennesseeVerifyImportService.SearchEndpoint);
            var verification = new TennesseeVerification("Tennessee", segment, TennesseeVerifyImportService.SourcePage,
                TennesseeVerifyImportService.SearchEndpoint,
                new() { ["board"] = "Real Estate", ["licenseType"] = query, ["licenseStatus"] = "Active" },
                now.AddMinutes(-1), now, 1, 1, 1, 1, [page]);
            using var manifest = zip.CreateEntry(segment + "/verification.json").Open();
            JsonSerializer.Serialize(manifest, verification);
        }
    }
}

public sealed class TennesseeWebHostFixture : IAsyncLifetime
{
    private readonly WebHostFixture host = new();
    public string BaseUrl => host.BaseUrl;
    public string DatabasePath => host.DatabasePath;
    public Task<IBrowserContext> CreateBrowserContextAsync() => host.CreateBrowserContextAsync();
    public Task SignInAsync(IPage page, string email, string password, string returnUrl) =>
        host.SignInAsync(page, email, password, returnUrl);
    public Task InitializeAsync()
    {
        host.SkipRegulatoryCapturesBeforeStartup();
        return host.InitializeAsync();
    }
    public Task DisposeAsync() => host.DisposeAsync();
}
