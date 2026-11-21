using Lms.Application.Data;
using Lms.Application.Services;
using Lms.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Playwright;
using Xunit;

namespace Lms.Web.UITests.Tests;

public sealed class GeorgiaBulkUiTests(TennesseeWebHostFixture fixture) : IClassFixture<TennesseeWebHostFixture>
{
    [Fact]
    public async Task GeorgiaFolderImportPublishesAllStatusesWithoutRefreshOrSchedule()
    {
        if (Environment.GetEnvironmentVariable("RUN_UI_TESTS") != "1") return;
        var root = Path.Combine(Path.GetTempPath(), "grec-ui-" + Guid.NewGuid().ToString("N"));
        var upload = Path.Combine(root, "upload");
        Directory.CreateDirectory(upload);
        try
        {
            using (var handler = new GeorgiaCollectorTests.LookupHandler())
            using (var client = new HttpClient(handler))
            {
                var provider = new GeorgiaGrecBulkRosterProvider(Path.Combine(root, "checkpoints"));
                await provider.DownloadFileAsync(client, Path.Combine(upload, GeorgiaGrecRosterImportService.ZipFileName),
                    provider.Files[0], default, (_, _) => { });
            }
            await using var context = await fixture.CreateBrowserContextAsync();
            var page = await context.NewPageAsync();
            await fixture.SignInAsync(page, "admin@wlr.com", "Admin123!", "/admin/regulatory-statistics?state=Georgia");
            var collector = page.GetByRole(AriaRole.Region, new() { Name = "Georgia bulk collection", Exact = true });
            await Assertions.Expect(collector.GetByRole(AriaRole.Button, new() { Name = "Auto Collect", Exact = true })).ToBeEnabledAsync();
            await Assertions.Expect(collector.Locator("input[webkitdirectory]")).ToBeEnabledAsync();
            await Assertions.Expect(collector.Locator("dt").Filter(new() { HasText = "Next automatic run" })
                .Locator("+ dd")).ToHaveTextAsync("Disabled");
            await Assertions.Expect(collector).ToContainTextAsync("not a certified census");
            await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite($"Data Source={fixture.DatabasePath}").Options);
            await db.RegulatoryDataSnapshots.Where(snapshot => snapshot.State == "Georgia").ExecuteDeleteAsync();
            await collector.Locator("input[webkitdirectory]").SetInputFilesAsync(upload);
            await Assertions.Expect(collector.Locator("dd").First).ToHaveTextAsync("Completed", new() { Timeout = 30_000 });
            var people = await db.RegulatoryLicensees.Where(row => row.State == "Georgia").ToListAsync();
            Assert.Equal("INACTIVE", Assert.Single(people).LicenseStatus);
            var export = await page.APIRequest.GetAsync($"{fixture.BaseUrl}/admin/georgia-bulk/exports/{GeorgiaGrecRosterImportService.ZipFileName}");
            Assert.Equal(200, export.Status);
            Assert.Equal(await File.ReadAllBytesAsync(Path.Combine(upload, GeorgiaGrecRosterImportService.ZipFileName)), await export.BodyAsync());
            await page.GotoAsync($"{fixture.BaseUrl}/admin/regulatory-directory?state=Georgia");
            await Assertions.Expect(page.GetByRole(AriaRole.Region, new() { Name = "Georgia bulk collection", Exact = true })).ToBeVisibleAsync();
            await Assertions.Expect(page.GetByRole(AriaRole.Button, new() { Name = "Refresh", Exact = false })).ToHaveCountAsync(0);
            await Assertions.Expect(page.GetByRole(AriaRole.Cell, new() { Name = "Person 123", Exact = true })).ToBeVisibleAsync();
            await using var anonymous = await fixture.CreateBrowserContextAsync();
            var denied = await anonymous.APIRequest.GetAsync($"{fixture.BaseUrl}/admin/georgia-bulk/exports/manifest.json",
                new() { MaxRedirects = 0 });
            Assert.Equal(302, denied.Status);
        }
        finally { Directory.Delete(root, true); }
    }
}
