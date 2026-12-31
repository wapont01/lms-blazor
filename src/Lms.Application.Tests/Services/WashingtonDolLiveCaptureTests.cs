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

public sealed class WashingtonDolLiveCaptureTests
{
    private const string Broker = "Real Estate Broker";
    private const string FirmType = "Real Estate Firm";
    private const string SchoolType = "Real Estate School";
    private const string BranchType = WashingtonDolLiveCapture.BranchType;

    [Fact]
    public async Task ImportsLicenseesFirmBranchAndDesignatedBrokerFromSourceAssociations()
    {
        using var capture = new Capture();
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = await Database(connection);
        var service = new WashingtonDolLiveCapture(db);

        var id = await service.ImportAsync(capture.Write());
        Assert.Equal(id, await service.ImportAsync(capture.Path));

        var snapshot = Assert.Single(await db.RegulatoryDataSnapshots.ToListAsync());
        Assert.Equal(RegulatorySnapshotStatuses.PendingReview, snapshot.Status);
        Assert.Equal(WashingtonDolLiveCapture.ParserVersion, snapshot.ParserVersion);
        Assert.Equal(["100", "101"], await db.RegulatoryLicensees.Select(row => row.LicenseNumber).OrderBy(n => n).ToListAsync());
        var firm = Assert.Single(await db.RegulatoryFirms.ToListAsync());
        Assert.Equal("Acme Realty", firm.LegalName);
        Assert.Equal("Ann Lee", firm.QualifyingBrokerName);
        var location = Assert.Single(await db.RegulatoryFirmLocations.ToListAsync());
        Assert.Equal(firm.Id, location.FirmId);
        Assert.Equal(RegulatoryLocationMatchMethods.SourceLink, location.MatchMethod);
        var links = await db.RegulatoryFirmLicenseeAffiliations.ToListAsync();
        Assert.Equal(2, links.Count);
        Assert.All(links, link => Assert.Equal(firm.Id, link.FirmId));
        Assert.Single(links, link => link.IsBrokerInCharge);
    }

    [Fact]
    public async Task RejectsResultSetsThatDoNotFormOneChain()
    {
        using var capture = new Capture();
        capture.Sets[Broker] = [(capture.Sets[Broker][0].Rows, "cursor-1"), ([], "wrong")];
        capture.BrokenCursor = true;
        await Assert.ThrowsAsync<InvalidDataException>(() => WashingtonDolLiveCapture.ValidateAsync(capture.Write()));
    }

    [Fact]
    public async Task RejectsMissingDetailButImportsDeclaredDeferral()
    {
        using var capture = new Capture();
        capture.Lines.RemoveAll(line => line.Contains("\"101-Real Estate Broker\"", StringComparison.Ordinal)
            && line.Contains("\"kind\":\"license\"", StringComparison.Ordinal));
        await Assert.ThrowsAsync<InvalidDataException>(() => WashingtonDolLiveCapture.ValidateAsync(capture.Write()));

        capture.Deferred.Add(new("101-" + Broker, WashingtonDolLiveCapture.LicenseLine, "HTTP 500 after retries."));
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = await Database(connection);
        await new WashingtonDolLiveCapture(db).ImportAsync(capture.Write());

        Assert.Equal(2, await db.RegulatoryLicensees.CountAsync());
        Assert.Single(await db.RegulatorySourceRecords.Where(row => row.LicenseNumber == "101"
            && row.SourceRecordJson.Contains("HTTP 500 after retries.")).ToListAsync());
    }

    [Fact]
    public async Task HoldsFirmAndSchoolSharingALicenseNumber()
    {
        using var capture = new Capture();
        var school = Listing("s1", "500-" + SchoolType, "Acme School");
        capture.Sets[SchoolType] = [([school], "")];
        capture.Lines.Add(Line("500-" + SchoolType, school, Detail("500-" + SchoolType, "Acme School"), []));
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = await Database(connection);

        await new WashingtonDolLiveCapture(db).ImportAsync(capture.Write());

        Assert.Empty(await db.RegulatoryFirms.ToListAsync());
        Assert.Equal(2, await db.RegulatorySourceRecords.CountAsync(row => row.LicenseNumber == "500"
            && row.SourceRecordJson.Contains("Multiple source records")));
    }

    private static async Task<ApplicationDbContext> Database(SqliteConnection connection)
    {
        var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        return db;
    }

    private static Dictionary<string, object> Listing(string id, string unique, string name) => new()
    {
        ["Id"] = id, ["License_Unique_Id__c"] = unique, ["License_Printable_Name__c"] = name, ["Status__c"] = "Active"
    };

    private static Dictionary<string, object> Detail(string unique, string name, string city = "Seattle") => new()
    {
        ["License_Unique_Id__c"] = unique, ["License_Printable_Name__c"] = name, ["Status__c"] = "Active",
        ["City__c"] = city, ["Expiration_Date__c"] = "2027-05-01"
    };

    private static Dictionary<string, object> Association(string side, string number, string type, string name, string role) => new()
    {
        [$"{side}_License_{(side == "Parent" ? "Name" : "Number")}__c"] = number, [$"{side}_License_Type__c"] = type,
        [$"{side}_License_Applicant_Full_Name__c"] = name, [$"{side}_License_Status__c"] = "Active",
        ["Association_Type__c"] = role
    };

    private static string Line(string unique, object? listing, object detail, object[]? associations)
    {
        var payload = associations is null
            ? JsonSerializer.Serialize(new { detail })
            : JsonSerializer.Serialize(new { detail, associations = new { records = associations } });
        return WashingtonDolLiveCapture.DetailLine(unique,
            listing is null ? WashingtonDolLiveCapture.BranchLine : WashingtonDolLiveCapture.LicenseLine,
            listing is null ? null : JsonSerializer.Serialize(listing), payload);
    }

    private sealed class Capture : IDisposable
    {
        private readonly string root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "wa-live-" + Guid.NewGuid().ToString("N"));
        public Dictionary<string, List<(object[] Rows, string Last)>> Sets { get; } = new();
        public List<string> Lines { get; } = [];
        public List<WashingtonDolDeferred> Deferred { get; } = [];
        public bool BrokenCursor { get; set; }
        public string Path => System.IO.Path.Combine(root, WashingtonDolLiveCapture.CaptureFileName);

        public Capture()
        {
            foreach (var (type, _) in WashingtonDolLiveCapture.Searches) Sets[type] = [([], "")];
            var ann = Listing("b1", "100-" + Broker, "Ann Lee");
            var bob = Listing("b2", "101-" + Broker, "Bob Ray");
            var acme = Listing("f1", "500-" + FirmType, "Acme Realty");
            Sets[Broker] = [([ann, bob], "")];
            Sets[FirmType] = [([acme], "")];
            Lines.Add(Line("100-" + Broker, ann, Detail("100-" + Broker, "Ann Lee"),
                [Association("Parent", "500", FirmType, "Acme Realty", WashingtonDolLiveCapture.DesignatedBroker)]));
            Lines.Add(Line("101-" + Broker, bob, Detail("101-" + Broker, "Bob Ray"),
                [Association("Parent", "700", BranchType, "Acme Realty Tacoma", "Broker")]));
            Lines.Add(Line("500-" + FirmType, acme, Detail("500-" + FirmType, "Acme Realty"),
            [
                Association("Child", "100", Broker, "Ann Lee", WashingtonDolLiveCapture.DesignatedBroker),
                Association("Child", "700", BranchType, "Acme Realty Tacoma", "Branch")
            ]));
            Lines.Add(Line("700-" + BranchType, null, Detail("700-" + BranchType, "Acme Realty Tacoma", "Tacoma"), null));
        }

        public string Write()
        {
            Directory.CreateDirectory(root);
            if (File.Exists(Path)) File.Delete(Path);
            using (var zip = ZipFile.Open(Path, ZipArchiveMode.Create))
            {
                var sets = new List<WashingtonDolSet>();
                foreach (var (type, chain) in Sets)
                    for (var index = 0; index < chain.Count; index++)
                    {
                        var more = index < chain.Count - 1;
                        var last = more ? "cursor-" + (index + 1) : chain[index].Last;
                        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
                        {
                            actions = new[] { new { id = "1;a", state = "SUCCESS",
                                returnValue = new { hasMore = more, lastRecordId = last, records = chain[index].Rows } } }
                        });
                        var file = WashingtonDolLiveCapture.SetFile(type, index + 1);
                        Write(zip, file, bytes);
                        var cursor = index == 0 ? "" : BrokenCursor ? "wrong" : sets[^1].LastRecordId;
                        sets.Add(new(type, index + 1, cursor, last, more, chain[index].Rows.Length, file, bytes.Length, Sha(bytes)));
                    }
                var parts = new List<WashingtonDolDetailPart>();
                if (Lines.Count > 0)
                {
                    var bytes = Encoding.UTF8.GetBytes(string.Join('\n', Lines) + "\n");
                    var file = WashingtonDolLiveCapture.PartFile(1);
                    Write(zip, file, bytes);
                    parts.Add(new(file, Lines.Count, bytes.Length, Sha(bytes)));
                }
                using var entry = zip.CreateEntry("manifest.json").Open();
                JsonSerializer.Serialize(entry, new WashingtonDolManifest(DateTime.UtcNow.AddMinutes(-1),
                    sets.ToArray(), parts.ToArray(), Deferred.ToArray()));
            }
            return Path;
        }

        private static void Write(ZipArchive zip, string file, byte[] bytes)
        {
            using var stream = zip.CreateEntry(file).Open();
            stream.Write(bytes);
        }

        private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

        public void Dispose()
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}
