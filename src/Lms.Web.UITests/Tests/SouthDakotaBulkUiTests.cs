using System.Text.Json;
using Lms.Application.Services;
using Microsoft.Playwright;
using Xunit;

namespace Lms.Web.UITests.Tests;

public sealed class SouthDakotaBulkUiTests(WebHostFixture fixture) : IClassFixture<WebHostFixture>
{
    [UiFact]
    public async Task ManualCaptureImportExposesCoverageAndIsolatesCityBaseline()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"sd-ui-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, SouthDakotaSdrecBulkImportService.FileName);
        try
        {
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(SouthDakotaBulkRosterProviderTests.Capture()));
            await using var context = await fixture.CreateBrowserContextAsync();
            var page = await context.NewPageAsync();
            await fixture.SignInAsync(page, "admin@wlr.com", "Admin123!", "/admin/regulatory-directory?state=South%20Dakota");
            var panel = page.GetByRole(AriaRole.Region, new() { Name = "South Dakota bulk collection", Exact = true });
            await Assertions.Expect(panel.GetByRole(AriaRole.Button, new() { Name = "Auto Collect", Exact = true })).ToBeEnabledAsync();
            await Assertions.Expect(panel).ToContainTextAsync("searches every listed firm city with Firm Name blank");
            await Assertions.Expect(panel.Locator("input[type=file]")).ToBeEnabledAsync();
            await panel.Locator("input[type=file]").SetInputFilesAsync(folder);
            await Assertions.Expect(page.GetByRole(AriaRole.Region, new() { Name = "South Dakota roster history", Exact = true }))
                .ToContainTextAsync("26 licensees", new() { Timeout = 30_000 });
            await page.GotoAsync($"{fixture.BaseUrl}/admin/regulatory-statistics?state=South%20Dakota");
            await Assertions.Expect(page.Locator("[aria-label='State totals'] strong"))
                .ToHaveTextAsync(new[] { "0", "26", "0", "26", "0", "0" });
            await Assertions.Expect(page.GetByText("Initial synchronization; no previous roster.", new() { Exact = true })).ToBeVisibleAsync();
            var response = await page.APIRequest.GetAsync($"{fixture.BaseUrl}/admin/south%20dakota-bulk/exports/{SouthDakotaSdrecBulkImportService.FileName}");
            Assert.Equal(200, response.Status);
            Assert.Contains("SourceUrl", await response.TextAsync());
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(SouthDakotaBulkRosterProviderTests.Capture()
                with { FirmCities = await SouthDakotaFirmCityCollectorTests.SuccessfulCaptureAsync() }));
            await page.GotoAsync($"{fixture.BaseUrl}/admin/regulatory-directory?state=South%20Dakota");
            panel = page.GetByRole(AriaRole.Region, new() { Name = "South Dakota bulk collection", Exact = true });
            await Assertions.Expect(panel.Locator("input[type=file]")).ToBeEnabledAsync();
            await panel.Locator("input[type=file]").SetInputFilesAsync(folder);
            await Assertions.Expect(page.GetByRole(AriaRole.Region, new() { Name = "South Dakota roster history", Exact = true }))
                .ToContainTextAsync("26 firms", new() { Timeout = 30_000 });
            var bundled = await page.APIRequest.GetAsync($"{fixture.BaseUrl}/admin/south%20dakota-bulk/exports/{SouthDakotaSdrecBulkImportService.FileName}");
            Assert.Equal(200, bundled.Status);
            var exported = JsonSerializer.Deserialize<SouthDakotaSdrecCapture>(await bundled.TextAsync())!;
            Assert.Equal(26, exported.FirmCities!.ToSupplement().ValidatedFirms().Count);
            Assert.Empty(exported.FirmCities.ToSupplement().FailedCities);
        }
        finally { File.Delete(path); Directory.Delete(folder); }
    }
}
