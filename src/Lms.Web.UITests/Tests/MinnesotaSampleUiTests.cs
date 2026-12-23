using Lms.Application.Data;
using Lms.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Playwright;
using Xunit;

namespace Lms.Web.UITests.Tests;

public sealed class MinnesotaSampleUiTests(WebHostFixture fixture) : IClassFixture<WebHostFixture>
{
    [UiFact]
    public async Task DirectoryLinksPartialSampleComparisonWithoutPublishingIt()
    {
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite($"Data Source={fixture.DatabasePath}").Options);
        await MinnesotaPulseCaptureSeed.SeedAsync(db);
        await MinnesotaPulsePartialSampleSeed.SeedAsync(db);
        var baseline = await db.RegulatoryDataSnapshots.SingleAsync(s => s.State == "Minnesota"
            && s.ParserVersion != MinnesotaPulsePartialSampleSeed.ParserVersion);
        baseline.Status = RegulatorySnapshotStatuses.Approved;
        await db.SaveChangesAsync();
        var sample = await db.RegulatoryDataSnapshots.SingleAsync(s =>
            s.ParserVersion == MinnesotaPulsePartialSampleSeed.ParserVersion);

        await using var context = await fixture.CreateBrowserContextAsync();
        var page = await context.NewPageAsync();
        await fixture.SignInAsync(page, "admin@wlr.com", "Admin123!", "/admin/regulatory-directory?state=Minnesota");
        var collection = page.GetByRole(AriaRole.Region, new() { Name = "Minnesota roster collection", Exact = true });
        await Assertions.Expect(collection.GetByRole(AriaRole.Button, new() { Name = "Auto Collect", Exact = true })).ToBeDisabledAsync();
        await Assertions.Expect(collection.Locator("input[webkitdirectory]")).ToBeEnabledAsync();
        await Assertions.Expect(collection).ToContainTextAsync("not a statewide roster");
        await page.GetByLabel("Snapshot state", new() { Exact = true }).SelectOptionAsync("Minnesota");
        var snapshots = page.GetByRole(AriaRole.Region, new() { Name = "Regulatory snapshots", Exact = true });
        await Assertions.Expect(snapshots).ToContainTextAsync("269 licensees");
        await snapshots.GetByRole(AriaRole.Link, new() { Name = "Compare sample", Exact = true }).ClickAsync();
        await Assertions.Expect(page.GetByLabel("Minnesota sample coverage", new() { Exact = true }))
            .ToContainTextAsync("not statewide totals");
        await Assertions.Expect(page.Locator("[aria-label='State totals'] strong").Nth(0)).ToHaveTextAsync("14");
        await Assertions.Expect(page.Locator("[aria-label='State totals'] strong").Nth(1)).ToHaveTextAsync("269");
        await Assertions.Expect(page.GetByLabel("Incoming snapshot", new() { Exact = true })).ToHaveValueAsync(sample.Id.ToString());
        await Assertions.Expect(page.GetByRole(AriaRole.Alert)).ToHaveCountAsync(0);
        Assert.Equal(RegulatorySnapshotStatuses.PendingReview,
            (await db.RegulatoryDataSnapshots.AsNoTracking().SingleAsync(s => s.Id == sample.Id)).Status);
    }
}
