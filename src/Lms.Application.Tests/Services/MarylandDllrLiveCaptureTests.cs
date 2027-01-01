using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lms.Application.Data;
using Lms.Application.Services;
using Lms.Domain.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Lms.Application.Tests.Services;

public sealed class MarylandDllrLiveCaptureTests
{
    private static readonly string[] Smith = ["Smith"];

    private static string Fixture(int page) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Services", "Fixtures", "Maryland", $"smith-{page}.html"));

    [Fact]
    public void ParsesFirstResultsPage()
    {
        var page = MarylandDllrLiveCapture.ParsePage(Fixture(1));

        Assert.Equal(("Smith", 352, 0, true, 50), (page.LastName, page.Advertised, page.ResultsIndex, page.HasNext, page.Rows.Count));
        var first = page.Rows[0];
        Assert.Equal(("AKUA P SMITH (PILI)", "625389"), (first.Name, first.RegistrationNumber));
        Assert.Equal(["12230 CLARKSVILLE PIKE", "SUITE A & B"], first.AddressLines);
        MarylandDllrLiveCapture.CheckPage(page, "Smith", 1);
    }

    [Fact]
    public void ReadsManagerTeamLeaderAndPracticeNotices()
    {
        var two = MarylandDllrLiveCapture.ParsePage(Fixture(2)).Rows;
        Assert.True(Assert.Single(two, row => row.RegistrationNumber == "517586").BranchOfficeManager);
        Assert.True(Assert.Single(two, row => row.RegistrationNumber == "671019").TeamLeader);

        var restricted = Assert.Single(MarylandDllrLiveCapture.ParsePage(Fixture(4)).Rows, row => row.RegistrationNumber == "665994");
        Assert.Null(restricted.TradeName);
        Assert.Equal("CURRENTLY NOT AFFILIATED WITH A BROKER ** CANNOT PRACTICE **", restricted.Restriction);
    }

    [Fact]
    public void LastPageHasNoNextButton()
    {
        var page = MarylandDllrLiveCapture.ParsePage(Fixture(8));

        Assert.Equal((350, false, 2), (page.ResultsIndex, page.HasNext, page.Rows.Count));
        MarylandDllrLiveCapture.CheckPage(page, "Smith", 8, 352);
        Assert.Throws<InvalidDataException>(() => MarylandDllrLiveCapture.CheckPage(page, "Smith", 7, 352));
    }

    [Fact]
    public async Task ImportsEveryActiveLicenseeForReviewIdempotently()
    {
        using var capture = new Capture();
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        await using var db = await Database(connection);
        var service = new MarylandDllrLiveCapture(db);

        var id = await service.ImportAsync(capture.Write(), searches: Smith);
        Assert.Equal(id, await service.ImportAsync(capture.Path, searches: Smith));

        var snapshot = Assert.Single(await db.RegulatoryDataSnapshots.ToListAsync());
        Assert.Equal((RegulatorySnapshotStatuses.PendingReview, MarylandDllrLiveCapture.ParserVersion),
            (snapshot.Status, snapshot.ParserVersion));
        Assert.Equal(352, await db.RegulatoryLicensees.CountAsync());
        Assert.Equal(352, await db.RegulatorySourceRecords.CountAsync());
        Assert.True((await db.RegulatoryLicensees.SingleAsync(row => row.LicenseNumber == "665994")).IsRestricted);
        Assert.Equal(10, await db.RegulatoryLicensees.CountAsync(row => row.SourceLicenseType.StartsWith("RECIPROCAL")));
        Assert.Equal(0, await db.RegulatoryLicensees.CountAsync(row => row.LicenseType == null));
        Assert.True(await db.RegulatoryFirms.CountAsync() > 0);
        Assert.Equal(await db.RegulatoryFirms.CountAsync(),
            await db.RegulatoryFirmLicenseeAffiliations.CountAsync(link => link.IsBrokerInCharge));
    }

    [Fact]
    public void BuildsFirmsFromBrokerRowsAndLinksLicenseesByTradeName()
    {
        static MarylandDllrListing Row(string name, string? trade, string category, string number, string street = "1 MAIN ST") =>
            new(name, trade, [street], "BALTIMORE", "MD", "21201", null, category, number, false, false, null, []);
        var rows = new[]
        {
            Row("ANN BROKER", "ACME REALTY", "BROKER", "100"),
            Row("SAM AGENT", "Acme Realty", "SALESPERSON", "101"),
            Row("BOB BROKER", "BIG HOMES", "BROKER", "200", "5 NORTH ST"),
            Row("CAL BROKER", "BIG HOMES", "RECIPROCAL BROKER", "300", "9 SOUTH ST"),
            Row("DEE AGENT", "BIG HOMES", "SALESPERSON", "201", "9 SOUTH ST"),
            Row("EVE AGENT", "BIG HOMES", "SALESPERSON", "202", "77 WEST ST"),
            Row("FAY AGENT", "ENTURY 21", "SALESPERSON", "400"),
            Row("GUS AGENT", null, "SALESPERSON", "500")
        };

        var built = MarylandDllrLiveCapture.BuildFirms(rows);

        Assert.Equal(["100", "200", "300"], built.Firms.Select(firm => firm.LicenseNumber));
        Assert.Equal(("ANN BROKER", "1 MAIN ST, BALTIMORE, MD 21201"), (built.Firms[0].BrokerName, built.Firms[0].Address));
        Assert.Equal([(0, 0, true), (0, 1, false), (1, 2, true), (2, 3, true), (2, 4, false)],
            built.Links.Select(link => (link.Firm, link.Listing, link.IsBroker)));
        Assert.Equal((1, 1, 1), (built.UnbrokeredTradeNames, built.UnbrokeredLicensees, built.AmbiguousLicensees));
    }

    [Fact]
    public async Task RejectsMissingPageAndTamperedPage()
    {
        using var capture = new Capture();
        capture.Pages.RemoveAt(7);
        await Assert.ThrowsAsync<InvalidDataException>(() => MarylandDllrLiveCapture.ValidateAsync(capture.Write(), searches: Smith));

        using var tampered = new Capture { Tamper = true };
        await Assert.ThrowsAsync<InvalidDataException>(() => MarylandDllrLiveCapture.ValidateAsync(tampered.Write(), searches: Smith));
    }

    [Fact]
    public async Task HoldsUnreadableExpirationInsteadOfFailingTheSearch()
    {
        using var capture = new Capture();
        const string cell = "<td nowrap=\"\">2028-02-02</td>";
        var at = capture.Pages[0].IndexOf(cell, StringComparison.Ordinal);
        capture.Pages[0] = capture.Pages[0][..at] + "<td nowrap=\"\">0000-00-00</td>" + capture.Pages[0][(at + cell.Length)..];
        at = capture.Pages[1].IndexOf("<td nowrap=\"\">20", StringComparison.Ordinal);
        capture.Pages[1] = capture.Pages[1][..at] + "<td nowrap=\"\">--</td>"
            + capture.Pages[1][(capture.Pages[1].IndexOf("</td>", at, StringComparison.Ordinal) + 5)..];
        Assert.Null(MarylandDllrLiveCapture.ParsePage(capture.Pages[1]).Rows[0].Expiration);
        var listing = MarylandDllrLiveCapture.ParsePage(capture.Pages[0]).Rows[0];
        Assert.Null(listing.Expiration);

        var archive = await MarylandDllrLiveCapture.ValidateAsync(capture.Write(), searches: Smith);
        var held = Assert.Single(archive.Records, record => record.HoldReason is not null);
        Assert.Equal(("625389", "Unreadable expiration '0000-00-00'."), (held.Listing.RegistrationNumber, held.HoldReason));
    }

    [Fact]
    public async Task KeepsBranchOfficeSharingABrokerRegistrationAsSourceRecordOnly()
    {
        using var capture = new Capture();
        capture.Pages[0] = System.Text.RegularExpressions.Regex.Replace(capture.Pages[0],
            @"<td>SALESPERSON</td>(\s*)<td>(5004701|5017495)</td>", "<td>RECIPROCAL BRANCH OFFICE</td>$1<td>625389</td>");
        Assert.Equal(3, MarylandDllrLiveCapture.ParsePage(capture.Pages[0]).Rows.Count(row => row.RegistrationNumber == "625389"));
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        await using var db = await Database(connection);

        await new MarylandDllrLiveCapture(db).ImportAsync(capture.Write(), searches: Smith);

        Assert.Equal(352, await db.RegulatorySourceRecords.CountAsync());
        Assert.Equal(3, await db.RegulatorySourceRecords.CountAsync(row => row.LicenseNumber == "625389"));
        Assert.Equal("SALESPERSON", (await db.RegulatoryLicensees.SingleAsync(row => row.LicenseNumber == "625389")).SourceLicenseType);
        Assert.Equal(350, await db.RegulatoryLicensees.CountAsync());
    }

    [Fact]
    public void ParsesTradeNameResultsPageWithoutManagerColumns()
    {
        var page = MarylandDllrLiveCapture.ParsePage(File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "Services", "Fixtures", "Maryland", "trade-rea-1.html")));

        Assert.Equal(("trade:REA", 2450, 0, true, 50), (page.LastName, page.Advertised, page.ResultsIndex, page.HasNext, page.Rows.Count));
        var first = page.Rows[0];
        Assert.Equal(("JAMES LLOYD HELSEL JR", "TURN KEY REALTY GROUP LLC", "RECIPROCAL BROKER", "5000787"),
            (first.Name, first.TradeName, first.Category, first.RegistrationNumber));
        Assert.DoesNotContain(page.Rows, row => row.BranchOfficeManager || row.TeamLeader);
        MarylandDllrLiveCapture.CheckPage(page, "trade:REA", 1);

        // "Next 50" pages drop the agents link and print the plain "Trade Name" header.
        var next = MarylandDllrLiveCapture.ParsePage(File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "Services", "Fixtures", "Maryland", "trade-rea-2.html")));
        Assert.Equal(("ROBERT BRUCE MUNSON", "ADVANCE REALTY", "5080"),
            (next.Rows[0].Name, next.Rows[0].TradeName, next.Rows[0].RegistrationNumber));
        MarylandDllrLiveCapture.CheckPage(next, "trade:REA", 2);
    }

    [Fact]
    public void ParsesTradeNameSearchWithNoResultsAsEmptyPage()
    {
        var page = MarylandDllrLiveCapture.ParsePage(File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "Services", "Fixtures", "Maryland", "trade-none.html")));

        Assert.Equal(("trade:CURRENTLY NOT AFFILIATED", 0, 0, false, 0),
            (page.LastName, page.Advertised, page.ResultsIndex, page.HasNext, page.Rows.Count));
        MarylandDllrLiveCapture.CheckPage(page, "trade:CURRENTLY NOT AFFILIATED", 1);
    }

    // The trade-name search prints "(Click on Name to see Agents)" and drops the manager and team-leader columns.
    private static string TradeLayout(string page) =>
        Regex.Replace(page.Replace("<td><b>Trade Name</b></td>", "<td><b>Trade Name<br>(Click on Name to see Agents)</b></td>")
                .Replace("<td><b>Branch Officer Manager</b></td><td><b>Team Leader</b></td>", ""),
            @"<th>.*?</th>\s*<th>.*?</th>\s*", "", RegexOptions.Singleline);

    [Fact]
    public async Task TradeNameCrossCheckOnlyAddsLicensesTheNameSearchesMissed()
    {
        var page = TradeLayout(Fixture(8)).Replace("name=\"lastname\" value=\"Smith\"", "name=\"businessname\" value=\"REA\"")
            .Replace("Real Estate: 352", "Real Estate: 3").Replace("name=\"results_index\" value=\"350\"", "name=\"results_index\" value=\"0\"");
        var rows = MarylandDllrLiveCapture.ParsePage(page).Rows;
        var start = page.IndexOf("<b>Name</b>", StringComparison.Ordinal);
        var end = page.IndexOf("</table>", start, StringComparison.OrdinalIgnoreCase);
        var second = page.LastIndexOf("<tr", page.IndexOf(">" + rows[1].RegistrationNumber + "<", start, StringComparison.Ordinal),
            StringComparison.OrdinalIgnoreCase);
        var secondRow = page[second..(page.IndexOf("</tr>", second, StringComparison.OrdinalIgnoreCase) + 5)];
        // One unchanged repeat, one repeat listed with another city (kept from the name search), one new license.
        page = page[..end] + secondRow.Replace(">" + rows[1].RegistrationNumber + "<", ">999999<") + page[end..];
        page = page.Replace(secondRow, secondRow.Replace(">" + rows[1].City + "<", ">ELSEWHERE<"));
        using var capture = new Capture { Extra = [("trade:REA", [page])] };

        var archive = await MarylandDllrLiveCapture.ValidateAsync(capture.Write(), searches: [.. Smith, "trade:REA"]);

        Assert.Equal((353, 1, 1), (archive.Records.Count, archive.CrossCheckAdded, archive.CrossCheckDiffering));
        Assert.DoesNotContain(archive.Records, record => record.HoldReason is not null);
        Assert.Equal("trade:REA", Assert.Single(archive.Records, record => record.Listing.RegistrationNumber == "999999").LastName);
        Assert.Equal(rows[1].City, Assert.Single(archive.Records, record => record.Listing.LicenseKey == rows[1].LicenseKey).Listing.City);
    }

    private static async Task<ApplicationDbContext> Database(SqliteConnection connection)
    {
        var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        return db;
    }

    private sealed class Capture : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".zip");
        public List<string> Pages { get; } = Enumerable.Range(1, 8).Select(Fixture).ToList();
        public bool Tamper { get; init; }
        public List<(string Search, List<string> Pages)> Extra { get; init; } = [];

        public string Write()
        {
            using var zip = ZipFile.Open(Path, ZipArchiveMode.Create);
            var pages = new List<MarylandDllrPage>();
            for (var index = 0; index < Pages.Count; index++)
            {
                var parsed = MarylandDllrLiveCapture.ParsePage(Pages[index]);
                var file = MarylandDllrLiveCapture.PageFile("Smith", index + 1);
                var bytes = Encoding.UTF8.GetBytes(Pages[index]);
                pages.Add(new(index + 1, parsed.ResultsIndex, parsed.Rows.Count, parsed.HasNext, file, bytes.LongLength,
                    Convert.ToHexString(SHA256.HashData(bytes))));
                if (Tamper && index == 3) bytes = Encoding.UTF8.GetBytes(Pages[index].Replace("665994", "665995"));
                using var entry = zip.CreateEntry(file).Open();
                entry.Write(bytes);
            }
            var searches = new List<MarylandDllrSearch> { new("Smith", 352, pages.ToArray()) };
            foreach (var (search, extra) in Extra)
            {
                var extraPages = new List<MarylandDllrPage>();
                for (var index = 0; index < extra.Count; index++)
                {
                    var parsed = MarylandDllrLiveCapture.ParsePage(extra[index]);
                    var file = MarylandDllrLiveCapture.PageFile(search, index + 1);
                    var bytes = Encoding.UTF8.GetBytes(extra[index]);
                    extraPages.Add(new(index + 1, parsed.ResultsIndex, parsed.Rows.Count, parsed.HasNext, file, bytes.LongLength,
                        Convert.ToHexString(SHA256.HashData(bytes))));
                    using var entry = zip.CreateEntry(file).Open();
                    entry.Write(bytes);
                }
                searches.Add(new(search, MarylandDllrLiveCapture.ParsePage(extra[0]).Advertised, extraPages.ToArray()));
            }
            using var manifest = zip.CreateEntry("manifest.json").Open();
            JsonSerializer.Serialize(manifest, new MarylandDllrManifest(DateTime.UtcNow.AddMinutes(-1), searches.ToArray()));
            return Path;
        }

        public void Dispose()
        {
            if (File.Exists(Path)) File.Delete(Path);
        }
    }
}
