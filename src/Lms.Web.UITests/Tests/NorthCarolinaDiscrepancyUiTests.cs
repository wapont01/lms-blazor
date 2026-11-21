using Microsoft.Playwright;
using Xunit;

namespace Lms.Web.UITests.Tests;

public sealed class NorthCarolinaDiscrepancyUiTests : IAsyncLifetime
{
    private readonly WebHostFixture fixture = new() { StartupAttempts = 300 };

    public async Task InitializeAsync()
    {
        fixture.SkipRegulatoryCapturesBeforeStartup();
        try { await fixture.InitializeAsync(); }
        catch
        {
            await fixture.DisposeAsync();
            throw;
        }
    }

    public Task DisposeAsync() => fixture.DisposeAsync();

    [UiFact]
    public async Task AdminSeesUnresolvedResultsOnBothPagesAndTheyUpdateAutomatically()
    {
        var root = fixture.NorthCarolinaCaptureArchiveDirectory;
        try
        {
            await NorthCarolinaDiscrepancyTests.WriteEvidenceAsync(root);
            await using var context = await fixture.CreateBrowserContextAsync();
            var page = await context.NewPageAsync();
            await fixture.SignInAsync(page, "admin@wlr.com", "Admin123!",
                "/admin/regulatory-statistics?state=North%20Carolina");
            foreach (var route in new[] { "regulatory-statistics", "regulatory-directory" })
            {
                await page.GotoAsync($"{fixture.BaseUrl}/admin/{route}?state=North%20Carolina");
                var results = page.GetByRole(AriaRole.Region, new() { Name = "North Carolina unresolved collection results" });
                await Assertions.Expect(results).ToContainTextAsync("1 unresolved");
                await Assertions.Expect(results.GetByRole(AriaRole.Table)).ToContainTextAsync("SYNTHETIC, PERSON");
                await Assertions.Expect(results.GetByRole(AriaRole.Link, new() { Name = "Verify at NCREC" }))
                    .ToHaveAttributeAsync("href", "https://license.ncrec.gov/ncrec/oecgi3.exe/O4W_WRAPPER?ID=O4W_LIC_SHOW_DETAIL_CMP&LIC_NO=123");
                await Assertions.Expect(results.GetByRole(AriaRole.Button)).ToHaveCountAsync(0);
                var selection = page.GetByLabel(route == "regulatory-statistics" ? "Statistics state" : "Bulk roster state",
                    new() { Exact = true });
                await Assertions.Expect(selection).ToBeEnabledAsync();
                await NorthCarolinaDiscrepancyTests.WriteEvidenceAsync(root, resolved: true);
                await Assertions.Expect(results).ToContainTextAsync("No unresolved discrepancies",
                    new() { Timeout = 25_000 });
                await selection.SelectOptionAsync("");
                await Assertions.Expect(results).ToHaveCountAsync(0);
                await NorthCarolinaDiscrepancyTests.WriteEvidenceAsync(root);
            }
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
