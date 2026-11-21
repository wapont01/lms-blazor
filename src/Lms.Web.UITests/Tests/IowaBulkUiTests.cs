using Lms.Application.Services;
using Microsoft.Playwright;
using Xunit;

namespace Lms.Web.UITests.Tests;

public sealed class IowaBulkUiTests(WebHostFixture fixture) : IClassFixture<WebHostFixture>
{
    [UiFact]
    public async Task BothGroupsImportWithAutoCollectAvailableAndStatisticsExcludeCitySample()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"iowa-ui-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        try
        {
            foreach (var definition in IowaPlbBulkImportService.Definitions)
                await File.WriteAllTextAsync(Path.Combine(folder, definition.Name),
                    IowaBulkRosterProviderTests.Csv(definition.Name == IowaPlbBulkImportService.LzFile));
            await using var context = await fixture.CreateBrowserContextAsync();
            var page = await context.NewPageAsync();
            await fixture.SignInAsync(page, "admin@wlr.com", "Admin123!", "/admin/regulatory-directory?state=Iowa");
            var panel = page.GetByRole(AriaRole.Region, new() { Name = "Iowa bulk collection", Exact = true });
            await Assertions.Expect(panel.GetByRole(AriaRole.Button, new() { Name = "Auto Collect", Exact = true })).ToBeEnabledAsync();
            await Assertions.Expect(panel.Locator("input[type=file]")).ToBeEnabledAsync();
            await panel.Locator("input[type=file]").SetInputFilesAsync(folder);
            await Assertions.Expect(page.GetByRole(AriaRole.Region, new() { Name = "Iowa roster history", Exact = true }))
                .ToContainTextAsync("2 licensees", new() { Timeout = 30_000 });
            await page.GotoAsync($"{fixture.BaseUrl}/admin/regulatory-statistics?state=Iowa");
            await Assertions.Expect(page.Locator("[aria-label='State totals'] strong"))
                .ToHaveTextAsync(new[] { "0", "3", "0", "3", "0", "0" });
            await Assertions.Expect(page.GetByText("Initial synchronization; no previous roster.", new() { Exact = true })).ToBeVisibleAsync();
            await Assertions.Expect(page.GetByRole(AriaRole.Alert)).ToHaveCountAsync(0);
            foreach (var definition in IowaPlbBulkImportService.Definitions)
            {
                var response = await page.APIRequest.GetAsync($"{fixture.BaseUrl}/admin/iowa-bulk/exports/{definition.Name}");
                Assert.Equal(200, response.Status);
                Assert.Contains("License Status", await response.TextAsync());
            }
        }
        finally
        {
            foreach (var definition in IowaPlbBulkImportService.Definitions) File.Delete(Path.Combine(folder, definition.Name));
            Directory.Delete(folder);
        }
    }
}
