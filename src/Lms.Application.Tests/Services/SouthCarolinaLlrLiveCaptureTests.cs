using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lms.Application.Data;
using Lms.Application.Services;
using Lms.Domain.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Lms.Application.Tests.Services;

public sealed class SouthCarolinaLlrLiveCaptureTests
{
    private const string NoOrders = """<table class="DataGrid" id="gv_POCred"><tr><td colspan="5">No Orders Found</td></tr></table>""";

    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Services", "Fixtures", "SouthCarolina", name + ".html"));

    [Fact]
    public void CampaignSearchesCoverEveryTwoLetterNameExactlyOnce()
    {
        var searches = SouthCarolinaLlrLiveCapture.Prefixes;
        var names = from first in Enumerable.Range('A', 26) from second in Enumerable.Range('A', 26)
                    select $"{(char)first}{(char)second}";

        Assert.All(names, name => Assert.Single(searches, search => name.StartsWith(search, StringComparison.Ordinal)));
        Assert.Contains("Q", searches);
        Assert.Contains("AS", searches);
    }

    [Fact]
    public void ParsesResultsGridAndPager()
    {
        var first = SouthCarolinaLlrLiveCapture.ParseResults(Fixture("ad-1"));
        var last = SouthCarolinaLlrLiveCapture.ParseResults(Fixture("ad-3"));

        Assert.Equal((55, 1, 25), (first.Advertised, first.Page, first.Rows.Count));
        Assert.Equal(new SouthCarolinaLlrRow("44829", "255", "ADAMS", "ANGELIKA", "E", "TEGA CAY", "Inactive Broker"), first.Rows[0]);
        Assert.Equal(("113886", "ADAMS", "VICTORIA"), (first.Rows[2].LicenseNumber, first.Rows[2].Last, first.Rows[2].Middle));
        Assert.Equal((3, 5), (last.Page, last.Rows.Count));
    }

    [Fact]
    public void ParsesDetailsWithOfficeAndRawStatusCode()
    {
        var associate = SouthCarolinaLlrLiveCapture.ParseDetail(Fixture("detail-associate"));
        Assert.Equal(("WILLIAM (Glen) GLEN ADKINS", "GREENVILLE, SC", "3565249"),
            (associate.Name, associate.Address, associate.CredentialId));
        Assert.Equal(("112534", "Associate", "04/23/2019", "Active", "06/30/2028"),
            (associate.Field("License number"), associate.Field("License type"),
                associate.Field("Date of Initial Licensure"), associate.Field("Status"), associate.Field("Expiration")));
        Assert.Equal(("22226", "REAL BROKER, LLC"), (associate.Office!.LicenseNumber, associate.Office.Name));
        Assert.Empty(associate.Related);

        var inactive = SouthCarolinaLlrLiveCapture.ParseDetail(Fixture("detail-inactive"));
        Assert.Null(inactive.Office);
        var record = new SouthCarolinaLlrRecord(
            new("44829", "255", "ADAMS", "ANGELIKA", "E", "TEGA CAY", "Inactive Broker"), "AD", 1, inactive, null, null, null);
        Assert.Equal("Inactive", SouthCarolinaLlrLiveCapture.Status(record));
    }

    [Fact]
    public void ReadsPublicActionHistory()
    {
        Assert.Empty(SouthCarolinaLlrLiveCapture.ParseOrders(NoOrders).Rows);
        var orders = SouthCarolinaLlrLiveCapture.ParseOrders(
            """<table id="gv_POCred"><tr><th>Order</th><th>Date</th></tr><tr><td>Consent Order</td><td>01/02/2024</td></tr></table>""");
        Assert.Equal(["Consent Order", "01/02/2024"], Assert.Single(orders.Rows));
    }

    [Fact]
    public void CheckPageRejectsWrongPageAndKeepsFailedDetailsAsIssues()
    {
        var html = Fixture("ad-1");
        var rows = SouthCarolinaLlrLiveCapture.ParseResults(html).Rows;
        var details = rows.Select((row, index) => new SouthCarolinaLlrDetailCapture(row.LicenseNumber, row.Cdi,
            index == 0 ? Fixture("detail-inactive") : index == 1 ? Fixture("detail-associate") : null,
            index == 0 ? NoOrders : null, index > 1 ? "details request timed out (3/3)" : null)).ToArray();
        var page = new SouthCarolinaLlrPageCapture("AD", 1, 55, DateTime.UtcNow, html, details);

        var checkedPage = SouthCarolinaLlrLiveCapture.CheckPage(page, "AD", 1, 55);

        Assert.Null(checkedPage.Records[0].DetailIssue);
        Assert.Contains("showed license 112534", checkedPage.Records[1].DetailIssue);
        Assert.Null(checkedPage.Records[1].Detail);
        Assert.Equal("details request timed out (3/3)", checkedPage.Records[2].DetailIssue);
        Assert.Throws<InvalidDataException>(() => SouthCarolinaLlrLiveCapture.CheckPage(page, "AD", 2, 55));
        Assert.Throws<InvalidDataException>(() => SouthCarolinaLlrLiveCapture.CheckPage(page, "AD", 1, 56));
        Assert.Throws<InvalidDataException>(() => SouthCarolinaLlrLiveCapture.CheckPage(page with { Details = details[1..] }, "AD", 1));
    }

    [Fact]
    public async Task ImportsLicenseesOfficesAndAffiliationsIdempotently()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".zip");
        try
        {
            WriteCapture(path);
            await using var connection = new SqliteConnection("DataSource=:memory:");
            await connection.OpenAsync();
            await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite(connection).Options);
            await db.Database.EnsureCreatedAsync();
            var service = new SouthCarolinaLlrLiveCapture(db);

            var id = await service.ImportAsync(path, prefixes: ["AD", "RE"]);
            Assert.Equal(id, await service.ImportAsync(path, prefixes: ["AD", "RE"]));

            var snapshot = Assert.Single(await db.RegulatoryDataSnapshots.ToListAsync());
            Assert.Equal((RegulatorySnapshotStatuses.PendingReview, SouthCarolinaLlrLiveCapture.ParserVersion),
                (snapshot.Status, snapshot.ParserVersion));
            Assert.Equal(3, await db.RegulatorySourceRecords.CountAsync());
            var firm = Assert.Single(await db.RegulatoryFirms.ToListAsync());
            Assert.Equal(("22226", "REAL BROKER, LLC", "Active", "JANE Q DOE"),
                (firm.LicenseNumber, firm.LegalName, firm.LicenseStatus, firm.QualifyingBrokerName));
            var associate = await db.RegulatoryLicensees.SingleAsync(row => row.LicenseNumber == "112534");
            Assert.Equal(("Associate", "Active", new DateOnly(2019, 4, 23), new DateOnly(2028, 6, 30), "22226"),
                (associate.LicenseType, associate.LicenseStatus, associate.OriginalLicenseDate,
                    associate.LicenseRenewalDate, associate.RelatedLicenseNumber));
            var links = await db.RegulatoryFirmLicenseeAffiliations.Include(link => link.Licensee).ToListAsync();
            Assert.Equal(2, links.Count);
            Assert.True(links.Single(link => link.Licensee!.LicenseNumber == "500").IsBrokerInCharge);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task RequiresGapPassForLinkedRecordsNoSearchReturnedAndImportsThem()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".zip");
        const string linked = """<span id="lbl_name">O'NEAL, PAT</span><span id="lbl_add">AIKEN, SC</span><span id="lbl_info"><br><b>License number:</b> 600<br><b>License type:</b> Associate<br><b>Status:</b> Active<br><br></span><span id="lbl_links"></span>""";
        try
        {
            WriteCapture(path, extraLink: true);
            var gap = await Assert.ThrowsAsync<InvalidDataException>(() =>
                SouthCarolinaLlrLiveCapture.ValidateAsync(path, prefixes: ["AD", "RE"]));
            Assert.Contains("gap pass for 1 linked record", gap.Message);

            File.Delete(path);
            WriteCapture(path, extraLink: true, links: [new("600", "", "O'NEAL, PAT", DateTime.UtcNow, linked, null, null)]);
            await using var connection = new SqliteConnection("DataSource=:memory:");
            await connection.OpenAsync();
            await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite(connection).Options);
            await db.Database.EnsureCreatedAsync();
            await new SouthCarolinaLlrLiveCapture(db).ImportAsync(path, prefixes: ["AD", "RE"]);

            var person = await db.RegulatoryLicensees.SingleAsync(row => row.LicenseNumber == "600");
            Assert.Equal(("O'NEAL, PAT", "Associate", "Active"), (person.Name, person.LicenseType, person.LicenseStatus));
            Assert.Equal(3, await db.RegulatoryFirmLicenseeAffiliations.CountAsync());
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static void WriteCapture(string path, bool extraLink = false, SouthCarolinaLlrLinkCapture[]? links = null)
    {
        var associate = Fixture("detail-associate");
        const string bic = """<span id="lbl_name">JANE Q DOE</span><span id="lbl_add">COLUMBIA, SC</span><span id="lbl_info"><br><b>License number:</b> 500<br><b>License type:</b> Broker in Charge<br><b>Status:</b> Active<br><br></span><span id="lbl_links"></span>""";
        var office = """<span id="lbl_name">REAL BROKER, LLC</span><span id="lbl_add">1 MAIN ST COLUMBIA, SC 29201</span><span id="lbl_info"><br><b>License number:</b> 22226<br><b>License type:</b> Real Estate Office<br><b>Date of Initial Licensure:</b> 01/05/2010<br><b>Status:</b> Active<br><br></span><span id="lbl_links"><a href="Rec2.aspx?cdi=&amp;LicNum=500&amp;name=JANE Q DOE">JANE Q DOE</a> 06/30/2028<br>"""
            + (extraLink ? """<a href="Rec2.aspx?cdi=&amp;LicNum=600&amp;name=O'NEAL, PAT">O'NEAL, PAT</a> 06/30/2028<br>""" : "")
            + "</span>";
        var pages = new[]
        {
            Page("AD", (new("112534", "236", "ADKINS", "WILLIAM (Glen)", "GLEN", "GREENVILLE", "Associate"), associate)),
            Page("RE", (new("22226", "", "REAL BROKER, LLC", "", "", "COLUMBIA", "Real Estate Office"), office),
                (new("500", "238", "REYES", "JANE", "Q", "COLUMBIA", "Broker in Charge"), bic))
        };
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        var prefixes = new List<SouthCarolinaLlrPrefix>();
        foreach (var page in pages)
        {
            var file = SouthCarolinaLlrLiveCapture.PageFile(page.Prefix, 1);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(page);
            using (var stream = zip.CreateEntry(file).Open()) stream.Write(bytes);
            prefixes.Add(new(page.Prefix, page.Advertised,
                [new(1, file, bytes.LongLength, Convert.ToHexString(SHA256.HashData(bytes)))]));
        }
        SouthCarolinaLlrPrefixPage? linksEntry = null;
        if (links is not null)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(links);
            using (var stream = zip.CreateEntry(SouthCarolinaLlrLiveCapture.LinksFile).Open()) stream.Write(bytes);
            linksEntry = new(0, SouthCarolinaLlrLiveCapture.LinksFile, bytes.LongLength, Convert.ToHexString(SHA256.HashData(bytes)));
        }
        using var manifest = zip.CreateEntry("manifest.json").Open();
        JsonSerializer.Serialize(manifest, new SouthCarolinaLlrManifest(DateTime.UtcNow.AddMinutes(-1), prefixes.ToArray(), linksEntry));
    }

    private static SouthCarolinaLlrPageCapture Page(string prefix, params (SouthCarolinaLlrRow Row, string Detail)[] rows)
    {
        var html = new StringBuilder($"""<span id="ctl00_ContentPlaceHolder2_lbl_results">Your search returned: {rows.Length} record(s).</span><div><table id="ctl00_ContentPlaceHolder2_gv_results"><tr><th>Lic #</th><th>Last</th><th>First</th><th>Middle</th><th>City</th><th>Type</th></tr>""");
        foreach (var (row, _) in rows)
            html.Append($"""<tr><td><a href="javascript:spec_window = window.open('Rec2.aspx?cdi={row.Cdi}&amp;LicNum={row.LicenseNumber}&amp;Name=X', 'spec_window')">{row.LicenseNumber}</a></td><td>{row.Last}</td><td>{row.First}</td><td>{row.Middle}</td><td>{row.City}</td><td>{row.Type}</td></tr>""");
        html.Append("</table></div>");
        return new(prefix, 1, rows.Length, DateTime.UtcNow, html.ToString(),
            rows.Select(item => new SouthCarolinaLlrDetailCapture(item.Row.LicenseNumber, item.Row.Cdi, item.Detail,
                NoOrders, null)).ToArray());
    }
}
