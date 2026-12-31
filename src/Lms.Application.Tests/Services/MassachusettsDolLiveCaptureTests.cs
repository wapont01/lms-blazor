using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Lms.Application.Data;
using Lms.Application.Services;
using Lms.Domain.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Lms.Application.Tests.Services;

public sealed class MassachusettsDolLiveCaptureTests
{
    private const string Salesperson = "Real Estate Salesperson";

    [Fact]
    public async Task ImportsIndividualsFirmsBrokerOfRecordAndShortNumberSweepForReview()
    {
        using var capture = new Capture();
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var service = new MassachusettsDolLiveCapture(db);

        var id = await service.ImportAsync(capture.Write());
        Assert.Equal(id, await service.ImportAsync(capture.Path));

        var snapshot = Assert.Single(await db.RegulatoryDataSnapshots.ToListAsync());
        Assert.Equal(RegulatorySnapshotStatuses.PendingReview, snapshot.Status);
        Assert.Equal(MassachusettsDolLiveCapture.ParserVersion, snapshot.ParserVersion);
        var numbers = await db.RegulatoryLicensees.Select(row => row.LicenseNumber).OrderBy(n => n).ToListAsync();
        Assert.Equal(["17-RE-S", "3-RE-S", "7-RE-S", "9505500-RE-B"], numbers);
        var firm = Assert.Single(await db.RegulatoryFirms.ToListAsync());
        Assert.Equal("Market Brokers Inc.", firm.LegalName);
        Assert.Equal("Edward Mazurkiewicz", firm.QualifyingBrokerName);
        Assert.Equal(new DateOnly(2027, 6, 30), firm.LicenseRenewalDate);
        var link = Assert.Single(await db.RegulatoryFirmLicenseeAffiliations.ToListAsync());
        Assert.True(link.IsBrokerInCharge);
        Assert.Equal(firm.Id, link.FirmId);
        var gap = Assert.Single(await db.RegulatorySourceRecords
            .Where(row => row.LicenseStatus == "Short number found").ToListAsync());
        Assert.Contains("7-RE-S", gap.SourceRecordJson);
    }

    [Fact]
    public async Task RejectsCappedPartitionWithoutAllChildren()
    {
        using var capture = new Capture();
        capture.Queries.RemoveAll(query => query.Query.Node == "57");
        await Assert.ThrowsAsync<InvalidDataException>(() => MassachusettsDolLiveCapture.ValidateAsync(capture.Write()));
    }

    [Fact]
    public async Task RejectsSweepReportThatDiffersFromEvidence()
    {
        using var capture = new Capture();
        capture.Gap = capture.Gap with { Found = [], Outcome = MassachusettsDolLiveCapture.GapUnresolved };
        await Assert.ThrowsAsync<InvalidDataException>(() => MassachusettsDolLiveCapture.ValidateAsync(capture.Write()));
    }

    [Fact]
    public async Task HoldsBusinessRecordsSharingANumberAcrossLicenseTypes()
    {
        using var capture = new Capture();
        const string llc = "Real Estate Limited Liability Company (LLC)";
        capture.Queries.RemoveAll(query => query.Query.LicenseType == llc);
        capture.Add(llc, "", [Capture.Row("l1", llc, "123-RE-C", "ZZZMarket Brokers Inc")]);
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();

        await new MassachusettsDolLiveCapture(db).ImportAsync(capture.Write());

        Assert.Empty(await db.RegulatoryFirms.ToListAsync());
        Assert.Equal(2, await db.RegulatorySourceRecords.CountAsync(row => row.LicenseNumber == "123-RE-C"
            && row.SourceRecordJson.Contains("Multiple source records")));
    }

    private sealed class Capture : IDisposable
    {
        private readonly string root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ma-live-" + Guid.NewGuid().ToString("N"));
        public List<(MassachusettsDolQuery Query, object[]? Rows)> Queries { get; } = [];
        public MassachusettsDolGap Gap { get; set; } = new(Salesperson, "7", ["7-RE-S"], 1, MassachusettsDolLiveCapture.GapFound);
        public string Path => System.IO.Path.Combine(root, MassachusettsDolLiveCapture.CaptureFileName);

        public Capture()
        {
            foreach (var type in MassachusettsDolLiveCapture.Types.Keys.Where(type => type != Salesperson))
                Add(type, "", type switch
                {
                    "Real Estate Broker" => [Row("b1", type, "9505500-RE-B", "Edward Mazurkiewicz")],
                    "Real Estate Corporation" => [new Dictionary<string, string>
                    {
                        ["Id"] = "c1", ["License_Type__c"] = type, ["License_Number__c"] = "123-RE-C",
                        ["Name__c"] = "Market Brokers Inc.", ["DBA__c"] = "Market Brokers Inc.",
                        ["StatusCalculation__c"] = "Current", ["Expiration_Date__c"] = "2027-06-30",
                        ["Affiliated_License_Number__c"] = "9505500-RE-B",
                        ["Affiliated_Person_Name__c"] = "Edward Mazurkiewicz", ["Affiliation_Type__c"] = "Broker of Record"
                    }],
                    _ => []
                });
            Add(Salesperson, "", null);
            foreach (var digit in MassachusettsDolLiveCapture.Children(""))
                if (digit == "7") Add(Salesperson, "7", null);
                else Add(Salesperson, digit, digit == "3" ? [Row("s3", Salesperson, "3-RE-S", "Short Three")] : []);
            foreach (var child in MassachusettsDolLiveCapture.Children("7"))
                Add(Salesperson, child, child == "17" ? [Row("s17", Salesperson, "17-RE-S", "Seventeen")] : []);
            Add(Salesperson, "7", [Row("s7", Salesperson, "7-RE-S", "Short Seven"),
                Row("s17", Salesperson, "17-RE-S", "Seventeen")], "lastName", "a");
        }

        public void Add(string type, string node, object[]? rows, string? field = null, string? value = null) =>
            Queries.Add((new(MassachusettsDolLiveCapture.QueryKey(type, node, field, value), type, node, field, value,
                rows?.Length ?? MassachusettsDolLiveCapture.ResultCap, rows is null, null, 0, null), rows));

        public static Dictionary<string, string> Row(string id, string type, string number, string name) => new()
        {
            ["Id"] = id, ["License_Type__c"] = type, ["License_Number__c"] = number, ["Name__c"] = name,
            ["StatusCalculation__c"] = "Active", ["License_Issue_Date__c"] = "2020-01-02"
        };

        public string Write()
        {
            Directory.CreateDirectory(root);
            if (File.Exists(Path)) File.Delete(Path);
            using (var zip = ZipFile.Open(Path, ZipArchiveMode.Create))
            {
                var manifest = new List<MassachusettsDolQuery>();
                foreach (var (query, rows) in Queries)
                {
                    if (rows is null) { manifest.Add(query); continue; }
                    var bytes = JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        actions = new[] { new { id = "1;a", state = "SUCCESS", returnValue = new { returnValue = rows } } }
                    });
                    var file = query.Key.Replace('/', '_') + ".json";
                    using (var stream = zip.CreateEntry(file).Open()) stream.Write(bytes);
                    manifest.Add(query with { File = file, Bytes = bytes.Length, Sha256 = Convert.ToHexString(SHA256.HashData(bytes)) });
                }
                using var entry = zip.CreateEntry("manifest.json").Open();
                JsonSerializer.Serialize(entry, new MassachusettsDolManifest(DateTime.UtcNow.AddMinutes(-1),
                    manifest.ToArray(), [Gap]));
            }
            return Path;
        }

        public void Dispose()
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}
