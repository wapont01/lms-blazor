using Lms.Application.Data;
using Lms.Application.Services;
using Lms.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Playwright;
using Xunit;

namespace Lms.Web.UITests.Tests;

public sealed class BulkRosterDropUiTests(WebHostFixture fixture) : IClassFixture<WebHostFixture>
{
    [UiFact]
    public async Task InvalidManualImportShowsRetainedEvidenceAndLeavesPublishedRosterUnchanged()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"roster-failure-ui-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, MontanaRreBulkImportService.FileName);
        try
        {
            await File.WriteAllTextAsync(path, "Not the official source schema\n");
            await using var context = await fixture.CreateBrowserContextAsync();
            var page = await context.NewPageAsync();
            await fixture.SignInAsync(page, "admin@wlr.com", "Admin123!", "/admin/regulatory-directory?state=Montana");
            var collector = page.GetByRole(AriaRole.Region, new() { Name = "Montana bulk collection", Exact = true });
            await Assertions.Expect(collector.Locator("input[type=file]")).ToBeEnabledAsync();
            await Assertions.Expect(collector.GetByRole(AriaRole.Button, new() { Name = "Auto Collect", Exact = true })).ToBeDisabledAsync();
            await Assertions.Expect(collector).ToContainTextAsync("Unavailable (manual import only)");
            await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite($"Data Source={fixture.DatabasePath}").Options);
            var before = await RegulatoryRoster.Published(db.RegulatoryDataSnapshots.AsNoTracking()
                .Where(s => s.State == "Montana")).Select(s => (Guid?)s.Id).FirstOrDefaultAsync();
            var snapshots = await db.RegulatoryDataSnapshots.CountAsync(s => s.State == "Montana");
            await collector.Locator("input[type=file]").SetInputFilesAsync(folder);
            await Assertions.Expect(collector).ToContainTextAsync("Failed", new() { Timeout = 30_000 });
            await Assertions.Expect(collector).ToContainTextAsync("Captured evidence is retained in server archive");
            await Assertions.Expect(collector.Locator("input[type=file]")).ToBeEnabledAsync();
            Assert.Equal(snapshots, await db.RegulatoryDataSnapshots.CountAsync(s => s.State == "Montana"));
            Assert.Equal(before, await RegulatoryRoster.Published(db.RegulatoryDataSnapshots.AsNoTracking()
                .Where(s => s.State == "Montana")).Select(s => (Guid?)s.Id).FirstOrDefaultAsync());
        }
        finally
        {
            File.Delete(path);
            Directory.Delete(folder);
        }
    }

    [UiFact]
    public async Task HeldRosterCanBeComparedAndExplicitlyApprovedWithoutReplacingCurrentEarly()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"roster-drop-ui-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, MontanaRreBulkImportService.FileName);
        try
        {
            await using var context = await fixture.CreateBrowserContextAsync();
            var page = await context.NewPageAsync();
            await fixture.SignInAsync(page, "admin@wlr.com", "Admin123!", "/admin/regulatory-directory?state=Montana");
            var collector = page.GetByRole(AriaRole.Region, new() { Name = "Montana bulk collection", Exact = true });
            async Task UploadAsync(int count)
            {
                var header = "License Number,License Type,Status,Expiration Date,Business Name,Last Name,First Name,City,State,Zip\n";
                await File.WriteAllTextAsync(path, header + string.Concat(Enumerable.Range(1, count).Select(i =>
                    $"RRE-RBS-LIC-{900000 + i},Salesperson License,Active,10/31/2027,,Test,Licensee {i},HELENA,MT,59601\n")));
                var input = collector.Locator("input[type=file]");
                await Assertions.Expect(input).ToBeEnabledAsync();
                await input.SetInputFilesAsync(folder);
            }
            await UploadAsync(20);
            await Assertions.Expect(collector).ToContainTextAsync("Completed", new() { Timeout = 30_000 });
            await Assertions.Expect(collector.Locator("input[type=file]")).ToBeEnabledAsync();
            await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite($"Data Source={fixture.DatabasePath}").Options);
            var baseline = await RegulatoryRoster.Published(db.RegulatoryDataSnapshots.AsNoTracking()
                .Where(s => s.State == "Montana")).FirstAsync();

            await UploadAsync(18);

            await Assertions.Expect(collector).ToContainTextAsync("NeedsReview", new() { Timeout = 30_000 });
            await Assertions.Expect(collector).ToContainTextAsync("10.0%");
            Assert.Equal(baseline.Id, (await RegulatoryRoster.Published(db.RegulatoryDataSnapshots.AsNoTracking()
                .Where(s => s.State == "Montana")).FirstAsync()).Id);
            await collector.GetByRole(AriaRole.Link, new() { Name = "Review held roster", Exact = true }).ClickAsync();
            var snapshots = page.GetByRole(AriaRole.Region, new() { Name = "Regulatory snapshots", Exact = true });
            await snapshots.GetByRole(AriaRole.Link, new() { Name = "Compare held roster", Exact = true }).ClickAsync();
            await Assertions.Expect(page.Locator("[aria-label='State totals']"))
                .ToContainTextAsync("Held for review");
            await Assertions.Expect(page.Locator("[aria-label='State totals']"))
                .ToContainTextAsync("18");
            await page.GetByRole(AriaRole.Link, new() { Name = "Review snapshots", Exact = true }).ClickAsync();
            snapshots = page.GetByRole(AriaRole.Region, new() { Name = "Regulatory snapshots", Exact = true });
            await snapshots.GetByRole(AriaRole.Button, new() { Name = "Approve and publish held roster", Exact = true }).ClickAsync();
            await Assertions.Expect(page.GetByText("Snapshot approved.", new() { Exact = true })).ToBeVisibleAsync();
            var current = await RegulatoryRoster.Published(db.RegulatoryDataSnapshots.AsNoTracking()
                .Where(s => s.State == "Montana")).FirstAsync();
            Assert.NotEqual(baseline.Id, current.Id);
            Assert.Equal(18, await db.RegulatoryLicensees.CountAsync(r => r.SnapshotId == current.Id));
            Assert.NotNull(current.ReviewedByUserId);
        }
        finally
        {
            File.Delete(path);
            Directory.Delete(folder);
        }
    }
}
