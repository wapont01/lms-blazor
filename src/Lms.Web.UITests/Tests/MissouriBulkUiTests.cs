using System.IO.Compression;
using System.Text;
using Lms.Application.Services;
using Microsoft.Playwright;
using Xunit;

namespace Lms.Web.UITests.Tests;

public sealed class MissouriBulkUiTests(WebHostFixture fixture) : IClassFixture<WebHostFixture>
{
    [UiFact]
    public async Task ManualTwelveFileImportPublishesExactLicenseNamedFirmsForCampaigns()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"mo-ui-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        try
        {
            foreach (var file in MissouriMoproBulkImportService.Definitions)
            {
                using var zip = ZipFile.Open(Path.Combine(folder, file.Name), ZipArchiveMode.Create);
                zip.CreateEntry(file.Name == "brk.zip" ? "FILEDESC.TXT" : "FILEREL.TXT");
                using var writer = new StreamWriter(zip.CreateEntry(Path.GetFileNameWithoutExtension(file.Name).ToUpperInvariant() + ".TXT")
                    .Open(), new UTF8Encoding(false));
                writer.WriteLine(string.Join("\t", file.Name == "brk.zip"
                    ? MissouriMoproBulkImportService.BrokerHeaders : MissouriMoproBulkImportService.Headers));
                if (file.Name is "sal.zip" or "individ.zip" or "rea.zip")
                {
                    var fields = Enumerable.Repeat("", 34).ToArray();
                    var firm = file.Name == "rea.zip";
                    fields[0] = firm ? "" : "Test"; fields[2] = firm ? "" : "Person";
                    fields[12] = firm ? "REA" : "SAL"; fields[13] = firm ? "99" : "1";
                    fields[14] = "Active"; fields[15] = "Not Expired"; fields[17] = "2020-01-02"; fields[19] = "2028-09-30";
                    if (!firm)
                    {
                        fields[22] = "Professional Affiliation"; fields[27] = "Published Test Firm LLC"; fields[28] = "99";
                    }
                    writer.WriteLine(string.Join("\t", fields));
                }
            }
            await using var context = await fixture.CreateBrowserContextAsync();
            var page = await context.NewPageAsync();
            await fixture.SignInAsync(page, "admin@wlr.com", "Admin123!", "/admin/regulatory-directory?state=Missouri");
            var panel = page.GetByRole(AriaRole.Region, new() { Name = "Missouri bulk collection", Exact = true });
            await Assertions.Expect(panel).ToContainTextAsync("all twelve original MO PRO ZIPs are required");
            await Assertions.Expect(panel).Not.ToContainTextAsync("TREC roster");
            await Assertions.Expect(panel.Locator("input[type=file]")).ToBeEnabledAsync();
            await panel.Locator("input[type=file]").SetInputFilesAsync(folder);
            await Assertions.Expect(page.GetByRole(AriaRole.Region, new() { Name = "Missouri roster history", Exact = true }))
                .ToContainTextAsync("1 licensees, 1 firms", new() { Timeout = 30_000 });
            await Assertions.Expect(panel).ToContainTextAsync("Completed", new() { Timeout = 30_000 });
            var exported = await page.APIRequest.GetAsync($"{fixture.BaseUrl}/admin/missouri-bulk/exports/individ.zip");
            Assert.Equal(200, exported.Status);
            Assert.Equal(await File.ReadAllBytesAsync(Path.Combine(folder, "individ.zip")), await exported.BodyAsync());
            await panel.Locator("input[type=file]").SetInputFilesAsync(folder);
            await Assertions.Expect(panel).ToContainTextAsync("Completed", new() { Timeout = 30_000 });
            await page.Locator("#campaign-state-filter").SelectOptionAsync("Missouri");
            await Assertions.Expect(page.GetByText("Published Test Firm LLC", new() { Exact = true })).ToBeVisibleAsync();
            await page.GotoAsync($"{fixture.BaseUrl}/admin/regulatory-statistics?state=Missouri");
            await Assertions.Expect(page.Locator("[aria-label='State totals'] strong"))
                .ToHaveTextAsync(new[] { "0", "2", "0", "2", "0", "0" });
        }
        finally { Directory.Delete(folder, recursive: true); }
    }
}
