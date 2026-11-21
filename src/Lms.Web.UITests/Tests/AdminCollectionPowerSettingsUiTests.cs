using Microsoft.Playwright;
using Lms.Application.Services;
using Xunit;

namespace Lms.Web.UITests.Tests;

public sealed class AdminCollectionPowerSettingsUiTests : IAsyncLifetime
{
    private readonly WebHostFixture fixture = new();

    public Task InitializeAsync()
    {
        fixture.SkipRegulatoryCapturesBeforeStartup();
        return fixture.InitializeAsync();
    }

    public Task DisposeAsync() => fixture.DisposeAsync();

    [UiFact]
    public async Task AllStatesHaveDirectoryAndStatisticsAccessWithoutInventingMissingCollectors()
    {
        await using var context = await fixture.CreateBrowserContextAsync();
        var page = await context.NewPageAsync();
        await fixture.SignInAsync(page, "admin@wlr.com", "Admin123!", "/admin/regulatory-directory");
        var states = StateLicensingReferenceService.GetStates().Select(state => state.Name).ToArray();
        foreach (var (route, label) in new[]
        {
            ("regulatory-directory", "Bulk roster state"),
            ("regulatory-statistics", "Statistics state")
        })
        {
            await page.GotoAsync($"{fixture.BaseUrl}/admin/{route}");
            var selection = page.GetByLabel(label, new() { Exact = true });
            await Assertions.Expect(selection).ToBeEnabledAsync();
            var options = await selection.Locator("option").AllTextContentsAsync();
            Assert.All(states, state => Assert.Contains(state, options));
            await Assertions.Expect(selection).ToHaveValueAsync("");
            foreach (var state in states.Where(state => !RegulatoryRoster.HasBulkProvider(state)))
            {
                await selection.SelectOptionAsync(state);
                await Assertions.Expect(page.GetByRole(AriaRole.Status)
                    .Filter(new() { HasText = "Native Auto Collect and raw-folder import are not implemented" })).ToContainTextAsync(state);
                await Assertions.Expect(page.GetByRole(AriaRole.Button, new() { Name = "Auto Collect", Exact = true })).ToHaveCountAsync(0);
                await Assertions.Expect(page.GetByRole(AriaRole.Link, new() { Name = state + " licensing regulations", Exact = true })).ToBeVisibleAsync();
                await Assertions.Expect(page.Locator(".collection-power-settings")).ToHaveCountAsync(1);
                await Assertions.Expect(page.GetByRole(AriaRole.Alert)).ToHaveCountAsync(0);
                if (state == "Massachusetts" && route == "regulatory-statistics")
                {
                    await Assertions.Expect(page.GetByRole(AriaRole.Region, new() { Name = "Massachusetts captured source statistics", Exact = true }))
                        .ToContainTextAsync("385,101 individual credentials for review");
                    await Assertions.Expect(page.GetByText("These archives have not been imported into the LMS.", new() { Exact = false })).ToHaveCountAsync(0);
                }
            }
            await selection.SelectOptionAsync("Arkansas");
            var collector = page.GetByRole(AriaRole.Region, new() { Name = "Arkansas bulk collection", Exact = true });
            await Assertions.Expect(collector).ToBeVisibleAsync();
            await Assertions.Expect(collector.GetByRole(AriaRole.Button, new() { Name = "Auto Collect", Exact = true })).ToBeEnabledAsync();
            await Assertions.Expect(collector.Locator("input[webkitdirectory]")).ToHaveCountAsync(1);
            await selection.SelectOptionAsync("Kansas");
            collector = page.GetByRole(AriaRole.Region, new() { Name = "Kansas bulk collection", Exact = true });
            await Assertions.Expect(collector.GetByRole(AriaRole.Button, new() { Name = "Auto Collect", Exact = true })).ToBeDisabledAsync();
            await Assertions.Expect(collector.Locator("input[webkitdirectory]")).ToBeEnabledAsync();
            await selection.SelectOptionAsync("");
            await Assertions.Expect(page.Locator(".bulk-collection")).ToHaveCountAsync(0);
        }
    }

    [UiFact]
    public async Task CollectionPowerControlsPersistAcrossStateChangesAndReload()
    {
        await using var context = await fixture.CreateBrowserContextAsync();
        var page = await context.NewPageAsync();
        await fixture.SignInAsync(page, "admin@wlr.com", "Admin123!", "/admin/regulatory-statistics?state=Florida");
        var settings = page.Locator(".collection-power-settings");
        await settings.Locator("summary").ClickAsync();
        var ac = settings.GetByRole(AriaRole.Checkbox, new() { Name = "Prevent sleep and idle hibernation while plugged in", Exact = true });
        var battery = settings.GetByRole(AriaRole.Checkbox, new() { Name = "Prevent sleep and idle hibernation on battery", Exact = true });
        await Assertions.Expect(ac).ToBeEnabledAsync();
        var originalAc = await ac.IsCheckedAsync();
        var originalBattery = await battery.IsCheckedAsync();
        try
        {
            await ac.SetCheckedAsync(!originalAc);
            await battery.SetCheckedAsync(!originalBattery);
            await page.GetByLabel("Statistics state", new() { Exact = true }).SelectOptionAsync("Texas");
            await settings.Locator("summary").ClickAsync();
            await Assertions.Expect(ac).ToBeCheckedAsync(new() { Checked = !originalAc });
            await Assertions.Expect(battery).ToBeCheckedAsync(new() { Checked = !originalBattery });
            await page.ReloadAsync();
            await settings.Locator("summary").ClickAsync();
            await Assertions.Expect(ac).ToBeCheckedAsync(new() { Checked = !originalAc });
            await Assertions.Expect(battery).ToBeCheckedAsync(new() { Checked = !originalBattery });
            await Assertions.Expect(settings.GetByRole(AriaRole.Status)).ToContainTextAsync("active collections");
            await Assertions.Expect(settings.GetByRole(AriaRole.Alert)).ToHaveCountAsync(0);
        }
        finally
        {
            await ac.SetCheckedAsync(originalAc);
            await battery.SetCheckedAsync(originalBattery);
        }
    }
}
