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

public sealed class UtahDreBulkImportServiceTests
{
    [Theory]
    [InlineData(0, "")]
    [InlineData(1, "Unknown Type")]
    [InlineData(5, "")]
    [InlineData(6, "02/30/2026")]
    [InlineData(7, "=1+1")]
    public void ParserRejectsInvalidRows(int column, string value)
    {
        var row = Person();
        row[column] = value;
        using var archive = Archive.Create([row]);
        Assert.Throws<InvalidDataException>(() => UtahDreBulkImportService.ReadRecords(
            Path.Combine(archive.Root, UtahDreBulkImportService.IndividualsFile), UtahDreBulkImportService.IndividualsFile));
    }

    [Fact]
    public void ParserRejectsConflictingDuplicateAndCompanyIdentityMismatch()
    {
        using var conflict = Archive.Create([Person(), Person(status: "Inactive")]);
        Assert.Throws<InvalidDataException>(() => UtahDreBulkImportService.ReadRecords(
            Path.Combine(conflict.Root, UtahDreBulkImportService.IndividualsFile), UtahDreBulkImportService.IndividualsFile));
        var company = Company();
        company[9] = "OTHER";
        using var mismatch = Archive.Create([Person()], [company]);
        Assert.Throws<InvalidDataException>(() => UtahDreBulkImportService.ReadRecords(
            Path.Combine(mismatch.Root, UtahDreBulkImportService.CompaniesFile), UtahDreBulkImportService.CompaniesFile));
    }

    [Fact]
    public async Task ImportRetainsAllStatusesEvidenceAndUnambiguousCurrentAffiliationsOnly()
    {
        var broker = Person("B1", "Principal Broker");
        var ambiguous = Person();
        ambiguous[10] = "B2";
        var unmatched = Person("S2");
        unmatched[9] = "MISSING";
        var designated = Person("S3", "Sales Agent - Property Mgnt Sales Agent Designation", "Active On Probation");
        using var archive = Archive.Create([Person(), ambiguous, broker, Person("B2", "Associate Broker"),
            Person("OLD", status: "Expired"), Person("I1", "Continuing Education Instructor"), unmatched, designated],
            [Company(), Company(broker: "B2")]);
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        await db.Database.EnsureCreatedAsync();
        await RegulatoryLicenseeNameIndex.EnsureAsync(db);
        var service = new UtahDreBulkImportService(db);
        var id = await service.ImportArchiveAsync(archive.Root);
        Assert.Equal(id, await service.ImportArchiveAsync(archive.Root));
        Assert.Equal(10, await db.RegulatorySourceRecords.CountAsync());
        Assert.Equal(6, await db.RegulatoryLicensees.CountAsync());
        Assert.Equal(4, await db.RegulatoryFirmLicenseeAffiliations.CountAsync());
        Assert.Single(await db.RegulatoryFirms.ToListAsync());
        Assert.False(await db.RegulatoryFirmLocations.AnyAsync());
        Assert.Null((await db.RegulatoryFirms.SingleAsync()).QualifyingBrokerName);
        var agent = await db.RegulatoryLicensees.SingleAsync(r => r.LicenseNumber == "S1");
        var affiliation = await db.RegulatoryFirmLicenseeAffiliations.SingleAsync(a => a.LicenseeId == agent.Id);
        Assert.Null(affiliation.BrokerInChargeName);
        Assert.False(affiliation.IsBrokerInCharge);
        Assert.Single(await db.RegulatoryFirmLicenseeAffiliations.Where(a => a.IsBrokerInCharge).ToListAsync());
        Assert.Equal("Expired", (await db.RegulatoryLicensees.SingleAsync(r => r.LicenseNumber == "OLD")).LicenseStatus);
        var designation = await db.RegulatoryLicensees.SingleAsync(r => r.LicenseNumber == "S3");
        Assert.Equal("Sales Agent - Property Management", designation.LicenseType);
        Assert.Equal("Sales Agent", designation.LicenseLevel);
        Assert.Equal(new DateOnly(2020, 1, 2), designation.LicenseIssuedDate);
        var stats = await new RegulatoryStatisticsService(db).GetAsync("Utah", bulkOnly: true);
        Assert.Null(stats.Baseline);
        Assert.Equal(7, stats.Professions.Sum(r => r.Collected));
        var match = RegulatoryLicenseeNameIndex.BuildMatchExpression("Jane", id);
        Assert.Equal(6, (await db.RegulatoryLicensees.FromSqlInterpolated($"""
            SELECT l.* FROM RegulatoryLicenseeNameSearch f CROSS JOIN RegulatoryLicensees l ON l.rowid=f.rowid
            WHERE f.RegulatoryLicenseeNameSearch MATCH {match}
            """).ToListAsync()).Count);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("hash")]
    [InlineData("rows")]
    [InlineData("url")]
    [InlineData("columns")]
    public async Task ArchiveRejectsMissingFilesAndTamperedManifest(string change)
    {
        using var archive = Archive.Create([Person()]);
        var path = Path.Combine(archive.Root, "manifest.json");
        var entries = JsonSerializer.Deserialize<List<FloridaBulkManifestEntry>>(File.ReadAllText(path))!;
        if (change == "missing") entries.RemoveAt(1);
        else entries[0] = change switch
        {
            "hash" => entries[0] with { Sha256 = new string('0', 64) },
            "rows" => entries[0] with { Rows = 2, Columns = new() { ["11"] = 2 } },
            "url" => entries[0] with { SourceUrl = "https://example.invalid/" },
            _ => entries[0] with { Columns = new() { ["12"] = 1 } }
        };
        File.WriteAllText(path, JsonSerializer.Serialize(entries));
        await Assert.ThrowsAsync<InvalidDataException>(() => UtahDreBulkImportService.ValidateArchiveAsync(archive.Root));
    }

    [Fact]
    public async Task DropGuardHoldsTenPercentDecreaseOnIdenticalRetryAndCancellationRollsBack()
    {
        using var baseline = Archive.Create(Enumerable.Range(1, 20).Select(i => Person($"S{i}")).ToArray());
        using var smaller = Archive.Create(Enumerable.Range(1, 18).Select(i => Person($"S{i}")).ToArray());
        using var cancelled = Archive.Create([Person("CANCEL")]);
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        await db.Database.EnsureCreatedAsync();
        var service = new UtahDreBulkImportService(db);
        var publishedId = await service.ImportArchiveAsync(baseline.Root);
        var heldId = await service.ImportArchiveAsync(smaller.Root);
        Assert.Equal(heldId, await service.ImportArchiveAsync(smaller.Root));
        Assert.Equal(RegulatorySnapshotStatuses.PendingReview, (await db.RegulatoryDataSnapshots.SingleAsync(s => s.Id == heldId)).Status);
        Assert.Equal(publishedId, (await RegulatoryRoster.Published(db.RegulatoryDataSnapshots).FirstAsync()).Id);
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.ImportArchiveAsync(cancelled.Root, stop.Token, staged: _ => stop.Cancel()));
        Assert.Equal(2, await db.RegulatoryDataSnapshots.CountAsync());
        Assert.False(await db.RegulatoryLicensees.AnyAsync(r => r.LicenseNumber == "CANCEL"));
    }

    private static ApplicationDbContext CreateDb(SqliteConnection connection) =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
    private static string[] Person(string number = "S1", string type = "Sales Agent", string status = "Active") =>
        [number, type, "Smith", "Jane", "", status, "=\"01/02/2020\"", "=\"11/01/2027\"", "Published, Realty", "C1", "B1"];
    private static string[] Company(string broker = "B1") =>
        ["C1", "Real Estate Company", "", "", "", "Active", "=\"01/02/2020\"", "", "Published, Realty", "C1", broker];

    private sealed class Archive : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), $"utah-test-{Guid.NewGuid():N}");
        public static Archive Create(string[][] people, string[][]? companies = null)
        {
            var archive = new Archive();
            Directory.CreateDirectory(archive.Root);
            var entries = new List<FloridaBulkManifestEntry>();
            foreach (var definition in UtahDreBulkImportService.Definitions)
            {
                var rows = definition.Name == UtahDreBulkImportService.IndividualsFile ? people : companies ?? [Company()];
                static string Csv(IEnumerable<string> cells) =>
                    string.Join(",", cells.Select(s => "\"" + s.Replace("\"", "\"\"", StringComparison.Ordinal) + "\""));
                var path = Path.Combine(archive.Root, definition.Name);
                File.WriteAllText(path, Csv(UtahDreBulkImportService.Headers) + "\n"
                    + string.Join("\n", rows.Select(Csv)) + "\n", new UTF8Encoding(true));
                var bytes = File.ReadAllBytes(path);
                entries.Add(new(definition.Name, rows.Length, bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)),
                    UtahDreBulkImportService.SourcePage, DateTimeOffset.UtcNow, "synthetic fixture", new() { ["11"] = rows.Length }));
            }
            File.WriteAllText(Path.Combine(archive.Root, "manifest.json"), JsonSerializer.Serialize(entries));
            return archive;
        }
        public void Dispose()
        {
            foreach (var file in UtahDreBulkImportService.Definitions.Select(d => d.Name).Append("manifest.json"))
                File.Delete(Path.Combine(Root, file));
            Directory.Delete(Root);
        }
    }
}
