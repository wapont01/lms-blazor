using Lms.Application.Data;
using Lms.Application.Services;
using Lms.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Playwright;
using Xunit;

namespace Lms.Web.UITests.Tests;

public sealed class KansasBulkUiTests(WebHostFixture fixture) : IClassFixture<WebHostFixture>
{
    [UiFact]
    public async Task ManualFolderImportRetainsAllStatusesAndComparesMatchingBulkVersions()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"kansas-ui-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, KansasKrecBulkImportService.FileName);
        try
        {
            async Task WriteAsync(bool updated)
            {
                var header = string.Join(",", KansasKrecBulkImportService.Headers) + "\n";
                var broker = $"Smith,Jane,B1,Broker,1/2/2020,11/1/2026,11/1/2027,{(updated ? "Inactive" : "Active")},Y,C1,Published Realty,123 Main St,Topeka,KS,66603,-,B1\n";
                var salesperson = "Jones,Alex,S1,Salesperson,1/2/2020,11/1/2026,11/1/2027,Active,Y,C1,Published Realty,123 Main St,Topeka,KS,66603,-,B1\n";
                await File.WriteAllTextAsync(path, header + broker + (updated ? salesperson : ""));
            }
            await using var context = await fixture.CreateBrowserContextAsync();
            var page = await context.NewPageAsync();
            await fixture.SignInAsync(page, "admin@wlr.com", "Admin123!", "/admin/regulatory-directory?state=Kansas");
            var collector = page.GetByRole(AriaRole.Region, new() { Name = "Kansas bulk collection", Exact = true });
            await Assertions.Expect(collector.GetByRole(AriaRole.Button, new() { Name = "Auto Collect", Exact = true })).ToBeDisabledAsync();
            await Assertions.Expect(collector.Locator("input[webkitdirectory]")).ToBeEnabledAsync();
            await WriteAsync(false);
            await collector.Locator("input[type=file]").SetInputFilesAsync(folder);
            await Assertions.Expect(collector).ToContainTextAsync("Completed", new() { Timeout = 30_000 });
            await Assertions.Expect(collector.Locator("input[type=file]")).ToBeEnabledAsync();
            await WriteAsync(true);
            await collector.Locator("input[type=file]").SetInputFilesAsync(folder);
            await Assertions.Expect(page.GetByRole(AriaRole.Region, new() { Name = "Kansas roster history", Exact = true }))
                .ToContainTextAsync("2 licensees", new() { Timeout = 30_000 });
            await page.GotoAsync($"{fixture.BaseUrl}/admin/regulatory-statistics?state=Kansas");
            await Assertions.Expect(page.Locator("[aria-label='State totals'] strong"))
                .ToHaveTextAsync(new[] { "2", "3", "1", "1", "0", "1" });
            await Assertions.Expect(page.GetByRole(AriaRole.Alert)).ToHaveCountAsync(0);
            await Assertions.Expect(page.GetByRole(AriaRole.Region, new() { Name = "Kansas bulk collection", Exact = true })
                .GetByRole(AriaRole.Button, new() { Name = "Auto Collect", Exact = true })).ToBeDisabledAsync();
            var response = await page.APIRequest.GetAsync($"{fixture.BaseUrl}/admin/kansas-bulk/exports/{Uri.EscapeDataString(KansasKrecBulkImportService.FileName)}");
            Assert.Equal(200, response.Status);
            var completedCsv = await response.TextAsync();
            Assert.Contains("Inactive", completedCsv);
            await page.GotoAsync($"{fixture.BaseUrl}/admin/regulatory-directory?state=Kansas");
            await File.WriteAllTextAsync(path, completedCsv.Replace("last_name", "changed_header", StringComparison.Ordinal));
            await Assertions.Expect(collector.Locator("input[type=file]")).ToBeEnabledAsync();
            await collector.Locator("input[type=file]").SetInputFilesAsync(folder);
            await Assertions.Expect(collector.GetByRole(AriaRole.Alert))
                .ToContainTextAsync("Kansas KREC CSV header changed.", new() { Timeout = 30_000 });
            var retained = await page.APIRequest.GetAsync($"{fixture.BaseUrl}/admin/kansas-bulk/exports/{Uri.EscapeDataString(KansasKrecBulkImportService.FileName)}");
            Assert.Equal(200, retained.Status);
            Assert.Equal(completedCsv, await retained.TextAsync());
            await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite($"Data Source={fixture.DatabasePath}").Options);
            var snapshot = await RegulatoryRoster.Published(db.RegulatoryDataSnapshots.Where(s => s.State == "Kansas")).FirstAsync();
            Assert.Equal(RegulatorySnapshotStatuses.Approved, snapshot.Status);
            Assert.Equal(2, await db.RegulatorySourceRecords.CountAsync(r => r.SnapshotId == snapshot.Id));
            Assert.Equal(1, await db.RegulatoryFirmLicenseeAffiliations.CountAsync(r => r.SnapshotId == snapshot.Id));
            Assert.Equal(2, await db.RegulatoryDataSnapshots.CountAsync(s =>
                s.State == "Kansas" && s.ParserVersion == KansasKrecBulkImportService.ParserVersion));
        }
        finally
        {
            File.Delete(path);
            Directory.Delete(folder);
        }
    }
}
