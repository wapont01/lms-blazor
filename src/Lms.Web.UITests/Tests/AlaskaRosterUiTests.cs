using Lms.Application.Data;
using Lms.Application.Services;
using Lms.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Playwright;
using Xunit;

namespace Lms.Web.UITests.Tests;

public sealed class AlaskaRosterUiTests(WebHostFixture fixture) : IClassFixture<WebHostFixture>
{
    [UiFact]
    public async Task FolderPickerImportsCompleteNevadaExcelSetAndExplainsUnsupportedStates()
    {
        var root = Path.Combine(Path.GetTempPath(), "roster-folder-ui-" + Guid.NewGuid().ToString("N"));
        try
        {
            var folder = await NevadaBulkCollectionServiceTests.CreateSourceAsync(root, "downloads", "Folder synthetic licensee");
            var unrelated = Path.Combine(folder, "unrelated.txt");
            await File.WriteAllTextAsync(unrelated, "Do not process or delete me.");
            await using var context = await fixture.CreateBrowserContextAsync();
            var page = await context.NewPageAsync();
            await fixture.SignInAsync(page, "admin@wlr.com", "Admin123!", "/admin/regulatory-directory?state=Nevada");
            var panel = page.GetByRole(AriaRole.Region, new() { Name = "Nevada bulk collection", Exact = true });
            await Assertions.Expect(panel.Locator(".bulk-actions").GetByRole(AriaRole.Button, new() { Name = "Auto Collect", Exact = true })).ToBeVisibleAsync();
            await Assertions.Expect(panel.Locator(".bulk-actions input[webkitdirectory]")).ToHaveCountAsync(1);
            await Assertions.Expect(page.Locator("section[aria-label$='download folder import']")).ToHaveCountAsync(0);
            var invalidFolder = Path.Combine(root, "wrong-state");
            Directory.CreateDirectory(invalidFolder);
            await File.WriteAllTextAsync(Path.Combine(invalidFolder, "wrong-state.csv"), "not a Nevada workbook");
            await Assertions.Expect(panel.Locator("input[webkitdirectory]")).ToBeEnabledAsync();
            await panel.Locator("input[webkitdirectory]").SetInputFilesAsync(invalidFolder);
            await Assertions.Expect(panel.GetByRole(AriaRole.Alert).First).ToContainTextAsync("Missing required file");
            var duplicateFolder = Path.Combine(root, "duplicates");
            Directory.CreateDirectory(duplicateFolder);
            File.Copy(Path.Combine(folder, "NRED-ACTIVE-AMC.xlsx"), Path.Combine(duplicateFolder, "NRED-ACTIVE-AMC.xlsx"));
            File.Copy(Path.Combine(folder, "NRED-ACTIVE-AMC.xlsx"), Path.Combine(duplicateFolder, "amc.xlsx"));
            await panel.Locator("input[webkitdirectory]").SetInputFilesAsync(duplicateFolder);
            await Assertions.Expect(panel.GetByRole(AriaRole.Alert).First).ToContainTextAsync("Multiple files match");
            await panel.Locator("input[webkitdirectory]").SetInputFilesAsync(folder);
            await Assertions.Expect(panel.Locator("select")).ToHaveCountAsync(0);
            await Assertions.Expect(panel.Locator("input[type=file]")).ToHaveCountAsync(1);
            await Assertions.Expect(panel.GetByRole(AriaRole.Table)).ToContainTextAsync("Manually uploaded and validated", new() { Timeout = 30_000 });
            Assert.Equal("Do not process or delete me.", await File.ReadAllTextAsync(unrelated));
            Assert.Equal(13, Directory.GetFiles(folder).Length);
            var history = page.GetByRole(AriaRole.Region, new() { Name = "Nevada roster history", Exact = true });
            await Assertions.Expect(history).ToContainTextAsync("11 licensees");
            await page.GotoAsync(fixture.BaseUrl + "/admin/regulatory-statistics");
            await page.GetByLabel("Statistics state", new() { Exact = true }).SelectOptionAsync("Nevada");
            await Assertions.Expect(page.GetByRole(AriaRole.Region, new() { Name = "Nevada bulk collection", Exact = true }).Locator(".bulk-actions input[webkitdirectory]")).ToHaveCountAsync(1);
            await page.GetByLabel("Statistics state", new() { Exact = true }).SelectOptionAsync("Nebraska");
            await Assertions.Expect(page.GetByText("Nebraska needs a state-specific importer before raw download folders can be processed.", new() { Exact = true })).ToBeVisibleAsync();
            await page.GotoAsync(fixture.BaseUrl + "/admin/regulatory-directory?state=Nebraska");
            await Assertions.Expect(page.GetByText("Nebraska needs a state-specific importer before raw download folders can be processed.", new() { Exact = true })).ToBeVisibleAsync();
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [UiFact]
    public async Task ManualUploadPreservesHistoryComparesStatusesSearchesAndProtectsExports()
    {
        var folder = Path.Combine(Path.GetTempPath(), "alaska-ui-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, AlaskaCbplBulkImportService.FileName);
        try
        {
            await using var context = await fixture.CreateBrowserContextAsync();
            var page = await context.NewPageAsync();
            await fixture.SignInAsync(page, "admin@wlr.com", "Admin123!", "/admin/regulatory-directory?state=Alaska");
            var panel = page.GetByRole(AriaRole.Region, new() { Name = "Alaska bulk collection", Exact = true });
            await Assertions.Expect(panel.Locator("input[webkitdirectory]")).ToHaveCountAsync(1);
            await Assertions.Expect(panel.GetByRole(AriaRole.Button, new() { Name = "Auto Collect", Exact = true })).ToHaveCountAsync(0);
            await File.WriteAllTextAsync(file, Csv("Active"));
            await panel.Locator("input[type=file]").SetInputFilesAsync(folder);
            await Assertions.Expect(panel.GetByRole(AriaRole.Table)).ToContainTextAsync("Manually uploaded and validated", new() { Timeout = 30_000 });
            var history = page.GetByRole(AriaRole.Region, new() { Name = "Alaska roster history", Exact = true });
            await Assertions.Expect(history).ToContainTextAsync("1 licensees, 1 firms");
            var statisticsPage = await context.NewPageAsync();
            await statisticsPage.GotoAsync(fixture.BaseUrl + "/admin/regulatory-statistics");
            await statisticsPage.GetByLabel("Statistics state", new() { Exact = true }).SelectOptionAsync("Alaska");
            await File.WriteAllTextAsync(file, Csv("Suspended"));
            await panel.Locator("input[type=file]").SetInputFilesAsync(folder);
            await Assertions.Expect(history.Locator("tbody tr")).ToHaveCountAsync(2, new() { Timeout = 30_000 });
            await Assertions.Expect(statisticsPage.GetByRole(AriaRole.Region, new() { Name = "Comparison scope", Exact = true })
                .Locator(".summary-metrics strong")).ToHaveTextAsync(["2", "2", "1", "0", "0", "1"], new() { Timeout = 15_000 });
            var statsImport = statisticsPage.GetByRole(AriaRole.Region, new() { Name = "Alaska bulk collection", Exact = true });
            await Assertions.Expect(statsImport.GetByRole(AriaRole.Table)).ToContainTextAsync("Manually uploaded and validated");
            var export = await context.APIRequest.GetAsync(fixture.BaseUrl + "/admin/alaska-bulk/exports/ProfessionalLicenseDownload.csv");
            Assert.Equal(200, export.Status);
            Assert.Equal(Csv("Suspended"), await export.TextAsync());
            var unknown = await context.APIRequest.GetAsync(fixture.BaseUrl + "/admin/alaska-bulk/exports/unknown.csv");
            Assert.Equal(404, unknown.Status);

            await File.WriteAllTextAsync(file, "invalid CSV");
            await panel.Locator("input[type=file]").SetInputFilesAsync(folder);
            await Assertions.Expect(panel.GetByRole(AriaRole.Alert).First).ToContainTextAsync("Invalid Alaska file");
            await Assertions.Expect(history.Locator("tbody tr")).ToHaveCountAsync(2);
            await page.GotoAsync(fixture.BaseUrl + "/admin/regulatory-statistics");
            await page.GetByLabel("Statistics state", new() { Exact = true }).SelectOptionAsync("Alaska");
            var comparison = page.GetByRole(AriaRole.Region, new() { Name = "Comparison scope", Exact = true });
            await Assertions.Expect(comparison.Locator(".summary-metrics strong")).ToHaveTextAsync(["2", "2", "1", "0", "0", "1"]);
            await page.GetByLabel("Alaska name or license").FillAsync("0001");
            await page.GetByRole(AriaRole.Button, new() { Name = "Search Alaska licenses", Exact = true }).ClickAsync();
            await Assertions.Expect(page.GetByRole(AriaRole.Table, new() { Name = "Filtered Alaska licenses", Exact = true }))
                .ToContainTextAsync("Suspended");
            await page.GotoAsync(fixture.BaseUrl + "/admin/regulatory-schedules");
            await Assertions.Expect(page.GetByLabel("Alaska automatic updates")).ToHaveCountAsync(0);
            await using var anonymous = await fixture.CreateBrowserContextAsync();
            var denied = await anonymous.APIRequest.GetAsync(fixture.BaseUrl + "/admin/alaska-bulk/exports/manifest.json",
                new() { MaxRedirects = 0 });
            Assert.NotEqual(200, denied.Status);
            await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite($"Data Source={fixture.DatabasePath}").Options);
            Assert.Equal(2, await db.RegulatoryDataSnapshots.CountAsync(row => row.State == "Alaska"
                && row.ParserVersion == AlaskaCbplBulkImportService.ParserVersion));
            Assert.False(await db.UserRegulatoryLicenseLinks.AnyAsync());
        }
        finally { Directory.Delete(folder, true); }
    }

    private static string Csv(string status) =>
        string.Join(',', AlaskaCbplBulkImportService.Headers) + "\n"
        + $"Real Estate,Salesperson,0001,,Synthetic Person,{status},5/30/2001,10/3/2026,1/31/2028,1 MAIN ST,,JUNEAU,AK,99801\n"
        + "Real Estate Office,Real Estate Office Main,OFF0001,Synthetic Office,,Office Open,5/30/2001,,1/31/2028,1 MAIN ST,,JUNEAU,AK,99801\n";
}
