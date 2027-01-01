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

public sealed class LouisianaLrecLiveCaptureTests
{
    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Services", "Fixtures", "Louisiana", name + ".html"));

    [Theory]
    [InlineData("salesperson-active", "Salesperson", LouisianaLrecLiveCapture.Individual)]
    [InlineData("salesperson-not-active", "Salesperson", LouisianaLrecLiveCapture.Individual)]
    [InlineData("salesperson-ina", "Salesperson - INA", LouisianaLrecLiveCapture.Individual)]
    [InlineData("salesperson-ina-not-active", "Salesperson - INA", LouisianaLrecLiveCapture.Individual)]
    [InlineData("broker-active", "Broker", LouisianaLrecLiveCapture.Individual)]
    [InlineData("broker-not-active", "Broker", LouisianaLrecLiveCapture.Individual)]
    [InlineData("broker-ina", "Broker - INA", LouisianaLrecLiveCapture.Individual)]
    [InlineData("associate-broker", "Associate Broker", LouisianaLrecLiveCapture.Individual)]
    [InlineData("company", "Broker Company", LouisianaLrecLiveCapture.Firm)]
    [InlineData("branch", "Broker Branch", LouisianaLrecLiveCapture.Branch)]
    [InlineData("branch-sponsored", "Broker Branch", LouisianaLrecLiveCapture.Branch)]
    [InlineData("time-share", "Time Share Developer", LouisianaLrecLiveCapture.Firm)]
    public void ParsesEveryPublishedProfileType(string fixture, string accountType, string kind)
    {
        var record = LouisianaLrecLiveCapture.ParseProfile("k", Fixture(fixture));

        Assert.Null(record.HoldReason);
        Assert.Equal(accountType, record.AccountType);
        Assert.Equal(kind, record.Kind);
        Assert.NotEmpty(record.Name);
        Assert.NotEmpty(record.Status);
        Assert.NotNull(record.Expires);
    }

    [Fact]
    public void ParsesProfileDetailsSupervisionAndStatusEvidence()
    {
        var company = LouisianaLrecLiveCapture.ParseProfile("k", Fixture("company"));
        Assert.Equal("BROK.03393.A-CORP", company.Account);
        Assert.Equal(LouisianaLrecLiveCapture.Sponsor, company.SupervisorRole);
        Assert.Equal("o6FltLfSKS27zLZwWJlx6Q==", company.SupervisorKey);
        Assert.Equal("Baton Rouge", company.City);
        Assert.Equal(3, company.Supervision.Length);
        Assert.Equal("SALE.995698959-ACT", company.Supervision[0].Account);
        Assert.Equal(new DateOnly(2027, 1, 1), company.Supervision[0].Effective);

        var upgraded = LouisianaLrecLiveCapture.ParseProfile("k", Fixture("salesperson-not-active"));
        Assert.Equal("UPGRADED", upgraded.Status);
        Assert.True(upgraded.NotValid);
        Assert.Null(upgraded.SupervisorKey);

        var branch = LouisianaLrecLiveCapture.ParseProfile("k", Fixture("branch"));
        Assert.Equal("Real Broker, LLC", branch.Name);
        Assert.Equal("Real", branch.Aka);
        Assert.Equal("BROK.08097.A-CORP", LouisianaLrecLiveCapture.ParentAccount("BROK.08097.A01-BRNC"));
        Assert.Null(LouisianaLrecLiveCapture.ParentAccount(branch.Account));

        var sponsored = LouisianaLrecLiveCapture.ParseProfile("k", Fixture("branch-sponsored"));
        Assert.Equal(LouisianaLrecLiveCapture.Sponsor, sponsored.SupervisorRole);
        Assert.Equal("G6ORpB2Ed9IAMjPh1Sa2kA==", sponsored.SupervisorKey);
        Assert.Equal("David Michael Favret", sponsored.SupervisorName);
    }

    [Fact]
    public void RejectsPagesThatAreNotProfiles()
    {
        Assert.Throws<InvalidDataException>(() => LouisianaLrecLiveCapture.ParseProfile("k", "<html>Bad Request</html>"));
        Assert.Throws<InvalidDataException>(() => LouisianaLrecLiveCapture.ParseListing("<html>Bad Request</html>"));
    }

    [Fact]
    public void ParsesSearchAndNearMeResultPages()
    {
        var rows = LouisianaLrecLiveCapture.ParseListing(Fixture("search-multiple"));
        Assert.Contains(rows, row => row.Account == "SALE.09213-ACT" && row.Name == "Laura J Smith");
        Assert.Contains(rows, row => row.Account == "SALE.09268-ACT" && row.NotActive);
        Assert.All(rows, row => Assert.NotNull(row.AccountType));

        var near = LouisianaLrecLiveCapture.ParseListing(Fixture("near-associate-broker"), "Associate Broker");
        Assert.Contains(near, row => row.Account == "BROK.32846.A-ASA" && row.Name == "Richard B Hymel");
        Assert.All(near, row => Assert.Equal("Associate Broker", row.AccountType));
        Assert.Empty(LouisianaLrecLiveCapture.ParseListing(Fixture("near-empty")));
        Assert.Equal(9164, LouisianaLrecLiveCapture.AccountNumber("SALE.09164-ACT"));
    }

    [Fact]
    public async Task ImportsLicenseesFirmBranchAndSupervisionAffiliations()
    {
        using var capture = new Capture();
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = await Database(connection);
        var service = new LouisianaLrecLiveCapture(db);

        var id = await service.ImportAsync(capture.Write());
        Assert.Equal(id, await service.ImportAsync(capture.Path));

        var snapshot = Assert.Single(await db.RegulatoryDataSnapshots.ToListAsync());
        Assert.Equal(RegulatorySnapshotStatuses.PendingReview, snapshot.Status);
        Assert.Equal(LouisianaLrecLiveCapture.ParserVersion, snapshot.ParserVersion);
        var licensees = await db.RegulatoryLicensees.OrderBy(row => row.LicenseNumber).ToListAsync();
        Assert.Equal(["BROK.00101.A-ACT", "SALE.00200-ACT"], licensees.Select(row => row.LicenseNumber));
        Assert.Equal("BROK.00101.A-ACT", licensees[1].RelatedLicenseNumber);
        var firm = Assert.Single(await db.RegulatoryFirms.ToListAsync());
        Assert.Equal(("Acme Realty, LLC", "Acme", "Bob Broker"), (firm.LegalName, firm.TradeName, firm.QualifyingBrokerName));
        var location = Assert.Single(await db.RegulatoryFirmLocations.ToListAsync());
        Assert.Equal((firm.Id, RegulatoryLocationMatchMethods.SourceLink), (location.FirmId!.Value, location.MatchMethod));
        var links = await db.RegulatoryFirmLicenseeAffiliations.ToListAsync();
        Assert.Equal(2, links.Count);
        Assert.Single(links, link => link.IsBrokerInCharge && link.LicenseeId == licensees[0].Id);
        Assert.Single(links, link => !link.IsBrokerInCharge && link.RelationshipEffectiveDate == new DateOnly(2027, 1, 1));
        Assert.Equal(4, await db.RegulatorySourceRecords.CountAsync());
    }

    [Fact]
    public async Task RejectsMissingProfileButKeepsDeclaredDeferralForReview()
    {
        using var capture = new Capture();
        capture.Profiles.Remove("s1");
        await Assert.ThrowsAsync<InvalidDataException>(() => LouisianaLrecLiveCapture.ValidateAsync(capture.Write()));

        capture.Deferred.Add(new("s1", "HTTP 500 after retries."));
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = await Database(connection);
        await new LouisianaLrecLiveCapture(db).ImportAsync(capture.Write());

        Assert.Equal(["BROK.00101.A-ACT"], await db.RegulatoryLicensees.Select(row => row.LicenseNumber).ToListAsync());
        Assert.Single(await db.RegulatorySourceRecords.Where(row => row.LicenseNumber == "SALE.00200-ACT"
            && row.SourceRecordJson.Contains("HTTP 500 after retries.")).ToListAsync());
    }

    [Fact]
    public async Task RejectsMissingDeclaredQuery()
    {
        using var capture = new Capture();
        capture.Queries.Remove(LouisianaLrecLiveCapture.NumberQuery(200));
        await Assert.ThrowsAsync<InvalidDataException>(() => LouisianaLrecLiveCapture.ValidateAsync(capture.Write()));
    }

    [Fact]
    public async Task HoldsProfilesWhoseListingShowsAnotherAccount()
    {
        using var capture = new Capture();
        capture.Queries[LouisianaLrecLiveCapture.NumberQuery(200)] = SearchPage(("s1", "SALE.00201-ACT", "Salesperson", "Sam Sales"));

        var archive = await LouisianaLrecLiveCapture.ValidateAsync(capture.Write());

        Assert.Contains("another license number", Assert.Single(archive.Records, row => row.Key == "s1").HoldReason);
        Assert.Null(Assert.Single(archive.Records, row => row.Key == "b1").HoldReason);
    }

    private static async Task<ApplicationDbContext> Database(SqliteConnection connection)
    {
        var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        return db;
    }

    private static string Link(string key, string text) =>
        $"<a onclick=\"ShowAccountDetails( '{key}' );\" title=\"View Account Details\" href=\"#void\">{text}</a>";

    private static string SearchPage(params (string Key, string Account, string Type, string Name)[] rows) =>
        "<fieldset><legend>Search Results</legend><table id=\"AccountSearchTable\"><thead><tr><th>Account #</th>"
        + "<th>Type</th><th>Owner</th></tr></thead><tbody>"
        + string.Concat(rows.Select(row => $"<tr><td>{Link(row.Key, row.Account)}</td><td style=\"\">{row.Type}</td><td>{row.Name}</td></tr>"))
        + "</tbody></table></fieldset>";

    private static string NearPage(params (string Key, string Account, string Name)[] rows) => rows.Length == 0
        ? "<p>No results found for search criteria.</p>"
        : "<fieldset><legend>Search Results</legend><table id=\"AccountSearchTable\"><thead><tr><th>License #</th>"
            + "<th>Name</th><th>City, State</th><th>Distance</th></tr></thead><tbody>"
            + string.Concat(rows.Select(row => $"<tr><td>{Link(row.Key, row.Account)}</td><td>{row.Name}</td>"
                + "<td>Baton Rouge, LA</td><td align=\"right\">0 Miles</td></tr>"))
            + "</tbody></table></fieldset>";

    private static string Profile(string name, string type, string account, string extra = "", string? address = null) =>
        $"<fieldset><legend>Contact</legend><div class=\"display-label\">Name</div><div class=\"display-field\">{name}</div>"
        + (address is null ? "" : $"<div class=\"display-label\">Address</div><div class=\"display-field\">{address}</div>")
        + "</fieldset><fieldset><legend>License</legend>"
        + $"<div class=\"display-label\">Account Type</div><div class=\"display-field\">{type}</div>"
        + "<div class=\"display-label\">Status</div><div class=\"display-field\"> Active </div>"
        + $"<div class=\"display-label\">License #</div><div class=\"display-field\">{account}</div>"
        + "<div class=\"display-label\">First Issued Date</div><div class=\"display-field\">01/02/2010</div>"
        + "<div class=\"display-label\">Expiration Date</div><div class=\"display-field\">12/31/2027</div>"
        + "</fieldset>" + extra;

    private static string Supervision(params (string Key, string Account, string Name)[] rows) =>
        "<fieldset><legend>Current Supervision</legend><table><thead><tr><th>Name</th></tr></thead><tbody>"
        + string.Concat(rows.Select(row => $"<tr><td>{Link(row.Key, row.Name)}</td>"
            + $"<td>{row.Account.Replace("-", "&#8209;")}</td><td>01/01/2027</td><td>12/31/2027</td><td>Active</td><td></td></tr>"))
        + "</tbody></table></fieldset>";

    private static string Superior(string legend, string key, string name) =>
        $"<fieldset><legend>{legend}</legend><div class=\"display-field\">{Link(key, name)}</div></fieldset>";

    private sealed class Capture : IDisposable
    {
        private readonly string directory = Directory.CreateTempSubdirectory("la-live-").FullName;
        public string Path => System.IO.Path.Combine(directory, LouisianaLrecLiveCapture.CaptureFileName);
        public Dictionary<string, string> Queries { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> Profiles { get; } = new(StringComparer.Ordinal);
        public List<LouisianaLrecDeferred> Deferred { get; } = [];

        public Capture()
        {
            foreach (var query in LouisianaLrecLiveCapture.ExpectedQueries(["70809"], [[200, 200]]))
                Queries[query] = NearPage();
            Queries[LouisianaLrecLiveCapture.NearQuery(3, "70809", 0)] = NearPage(("s1", "SALE.00200-ACT", "Sam Sales"));
            Queries[LouisianaLrecLiveCapture.NearQuery(2, "70809", 0)] = NearPage(("b1", "BROK.00101.A-ACT", "Bob Broker"));
            Queries[LouisianaLrecLiveCapture.NearQuery(42, "70809", 0)] = NearPage(("c1", "BROK.00100.A-CORP", "Acme Realty, LLC"));
            Queries[LouisianaLrecLiveCapture.NearQuery(43, "70809", 1000)] = NearPage(("r1", "BROK.00100.A01-BRNC", "Acme Realty, LLC"));
            Queries[LouisianaLrecLiveCapture.NumberQuery(200)] = SearchPage(("s1", "SALE.00200-ACT", "Salesperson", "Sam Sales"));
            Profiles["c1"] = Profile("Acme Realty, LLC<br />AKA: Acme", "Broker Company", "BROK.00100.A  -CORP",
                Superior(LouisianaLrecLiveCapture.Sponsor, "b1", "Bob Broker")
                + Supervision(("s1", "SALE.00200-ACT", "Sam Sales")), "1 Main St<br />Baton Rouge, LA  70809");
            Profiles["b1"] = Profile("Bob Broker", "Broker", "BROK.00101.A-ACT",
                Supervision(("c1", "BROK.00100.A-CORP", "Acme Realty, LLC")));
            Profiles["s1"] = Profile("Sam Sales", "Salesperson", "SALE.00200-ACT",
                Superior(LouisianaLrecLiveCapture.Supervisor, "b1", "Bob Broker"));
            Profiles["r1"] = Profile("Acme Realty, LLC", "Broker Branch", "BROK.00100.A01-BRNC", "",
                "9 Side St<br />Lafayette, LA  70501");
        }

        public string Write()
        {
            File.Delete(Path);
            using var zip = ZipFile.Open(Path, ZipArchiveMode.Create);
            var queries = Part(zip, LouisianaLrecLiveCapture.QueryPartFile(1),
                Queries.Select(pair => LouisianaLrecLiveCapture.QueryLine(pair.Key, pair.Value)));
            var profiles = Part(zip, LouisianaLrecLiveCapture.ProfilePartFile(1),
                Profiles.Select(pair => LouisianaLrecLiveCapture.ProfileLine(pair.Key, pair.Value)));
            var manifest = new LouisianaLrecManifest(DateTime.UtcNow.AddMinutes(-1), ["70809"], [[200, 200]],
                [queries!], profiles is null ? [] : [profiles], Deferred.ToArray());
            using (var stream = zip.CreateEntry("manifest.json").Open())
                JsonSerializer.Serialize(stream, manifest);
            return Path;
        }

        private static LouisianaLrecPart? Part(ZipArchive zip, string name, IEnumerable<string> lines)
        {
            var list = lines.ToList();
            if (list.Count == 0) return null;
            var bytes = Encoding.UTF8.GetBytes(string.Join('\n', list) + "\n");
            using (var stream = zip.CreateEntry(name).Open()) stream.Write(bytes);
            return new(name, list.Count, bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)));
        }

        public void Dispose() => Directory.Delete(directory, true);
    }
}
