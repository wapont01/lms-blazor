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

public sealed class KansasKrecBulkImportServiceTests
{
    [Theory]
    [InlineData(2, "")]
    [InlineData(3, "Other")]
    [InlineData(4, "02/30/2026")]
    [InlineData(6, "not a date")]
    [InlineData(7, "")]
    public void ParserRejectsInvalidIdentitiesTypesStatusesAndDates(int column, string value)
    {
        var row = Row();
        row[column] = value;
        using var archive = Archive.Create([row]);
        Assert.Throws<InvalidDataException>(() => KansasKrecBulkImportService.CheckFile(archive.File));
    }

    [Fact]
    public void ParserRetainsAllStatusesAndMissingHistoricalDatesAndRejectsConflictingDuplicates()
    {
        var expired = Row("S2", status: "Expired");
        expired[4] = expired[6] = "-";
        using var archive = Archive.Create([Row(), expired]);
        var records = KansasKrecBulkImportService.ReadRecords(archive.File);
        Assert.Equal("Published, Realty LLC", records[0].CompanyName);
        Assert.Equal("Jane Smith", records[0].Name);
        Assert.Equal("Expired", records[1].Status);
        Assert.Null(records[1].Issued);
        Assert.Null(records[1].Expires);
        var conflict = Row();
        conflict[7] = "Inactive";
        using var duplicates = Archive.Create([Row(), conflict]);
        Assert.Throws<InvalidDataException>(() => KansasKrecBulkImportService.CheckFile(duplicates.File));
        File.WriteAllText(archive.File, File.ReadAllText(archive.File).Replace("last_name", "changed_header", StringComparison.Ordinal));
        Assert.Throws<InvalidDataException>(() => KansasKrecBulkImportService.CheckFile(archive.File));
        using var columns = Archive.Create([Row()[..^1]]);
        Assert.Throws<InvalidDataException>(() => KansasKrecBulkImportService.CheckFile(columns.File));
    }

    [Theory]
    [InlineData(10, 201)]
    [InlineData(11, 501)]
    public void ParserRejectsOversizeCompanyNamesAndAddresses(int column, int length)
    {
        var row = Row();
        row[column] = new string('x', length);
        using var archive = Archive.Create([row]);
        Assert.Throws<InvalidDataException>(() => KansasKrecBulkImportService.CheckFile(archive.File));
    }

    [Fact]
    public async Task ImportPreservesAllEvidenceAndOnlyExplicitActiveAffiliationsAndIsIdempotent()
    {
        var broker = Row("B1", type: "Broker", supervisor: "B1");
        var duplicate = Row();
        duplicate[9] = "C2";
        duplicate[10] = "Second Company";
        var inactive = Row("S2", status: "Inactive");
        inactive[9] = "OLD";
        var unnamed = Row("S3");
        unnamed[10] = "-";
        using var archive = Archive.Create([Row(), Row(), duplicate, broker, inactive, unnamed]);
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        await db.Database.EnsureCreatedAsync();
        await RegulatoryLicenseeNameIndex.EnsureAsync(db);
        var importer = new KansasKrecBulkImportService(db);
        var id = await importer.ImportArchiveAsync(archive.Root);
        Assert.Equal(id, await importer.ImportArchiveAsync(archive.Root));
        Assert.Equal(6, await db.RegulatorySourceRecords.CountAsync());
        Assert.Equal(4, await db.RegulatoryLicensees.CountAsync());
        Assert.Equal(2, await db.RegulatoryFirms.CountAsync());
        Assert.Equal(3, await db.RegulatoryFirmLicenseeAffiliations.CountAsync());
        Assert.All(await db.RegulatoryFirms.ToListAsync(), f => Assert.Null(f.LicenseStatus));
        Assert.Single(await db.RegulatoryFirmLicenseeAffiliations.Where(a => a.IsBrokerInCharge).ToListAsync());
        var historical = await db.RegulatoryLicensees.SingleAsync(r => r.LicenseNumber == "S2");
        Assert.Equal("Inactive", historical.LicenseStatus);
        Assert.Null(historical.RelatedLicenseNumber);
        var person = await db.RegulatoryLicensees.SingleAsync(r => r.LicenseNumber == "S1");
        Assert.Equal("B1", person.RelatedLicenseNumber);
        Assert.Equal("Supervising Broker", person.RelatedLicenseType);
        Assert.Equal(new DateOnly(2020, 1, 2), person.LicenseIssuedDate);
        Assert.False(await db.RegulatoryFirmLocations.AnyAsync());
        var evidence = await db.RegulatorySourceRecords.OrderBy(r => r.SourceRowNumber).FirstAsync();
        using var json = JsonDocument.Parse(evidence.SourceRecordJson);
        Assert.Equal("123 Main St", json.RootElement.GetProperty("fields").GetProperty("business_address").GetString());
        var match = RegulatoryLicenseeNameIndex.BuildMatchExpression("Jane", id);
        Assert.Equal(4, (await db.RegulatoryLicensees.FromSqlInterpolated($"""
            SELECT l.* FROM RegulatoryLicenseeNameSearch f CROSS JOIN RegulatoryLicensees l ON l.rowid=f.rowid
            WHERE f.RegulatoryLicenseeNameSearch MATCH {match}
            """).ToListAsync()).Count);
    }

    [Theory]
    [InlineData("hash")]
    [InlineData("rows")]
    [InlineData("url")]
    [InlineData("columns")]
    public async Task ArchiveRejectsTamperedManifest(string change)
    {
        using var archive = Archive.Create([Row()]);
        var entries = JsonSerializer.Deserialize<List<FloridaBulkManifestEntry>>(File.ReadAllText(archive.Manifest))!;
        entries[0] = change switch
        {
            "hash" => entries[0] with { Sha256 = new string('0', 64) },
            "rows" => entries[0] with { Rows = 2, Columns = new() { ["17"] = 2 } },
            "url" => entries[0] with { SourceUrl = "https://example.invalid/" },
            _ => entries[0] with { Columns = new() { ["18"] = 1 } }
        };
        File.WriteAllText(archive.Manifest, JsonSerializer.Serialize(entries));
        await Assert.ThrowsAsync<InvalidDataException>(() => KansasKrecBulkImportService.ValidateArchiveAsync(archive.Root));
    }

    [Fact]
    public async Task DropGuardHoldsTenPercentDecreaseAndKeepsPendingOnRetry()
    {
        using var baseline = Archive.Create(Enumerable.Range(1, 20).Select(i => Row($"S{i}")).ToArray());
        using var smaller = Archive.Create(Enumerable.Range(1, 18).Select(i => Row($"S{i}")).ToArray());
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        await db.Database.EnsureCreatedAsync();
        var importer = new KansasKrecBulkImportService(db);
        var baselineId = await importer.ImportArchiveAsync(baseline.Root);
        var smallerId = await importer.ImportArchiveAsync(smaller.Root);
        Assert.Equal(smallerId, await importer.ImportArchiveAsync(smaller.Root));
        Assert.Equal(RegulatorySnapshotStatuses.PendingReview,
            (await db.RegulatoryDataSnapshots.SingleAsync(s => s.Id == smallerId)).Status);
        Assert.Equal(baselineId, (await RegulatoryRoster.Published(db.RegulatoryDataSnapshots).FirstAsync()).Id);
        var stats = await new RegulatoryStatisticsService(db).GetAsync("Kansas", smallerId, bulkOnly: true);
        Assert.Equal(baselineId, stats.Baseline!.Id);
        Assert.Equal(18, stats.Professions.Where(r => r.Kind == "Licensees").Sum(r => r.Collected));
    }

    [Fact]
    public async Task CancellationRollsBackStagedRecords()
    {
        using var archive = Archive.Create([Row()]);
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        await db.Database.EnsureCreatedAsync();
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new KansasKrecBulkImportService(db).ImportArchiveAsync(archive.Root, stop.Token, staged: _ => stop.Cancel()));
        Assert.False(await db.RegulatoryDataSnapshots.AnyAsync());
        Assert.False(await db.RegulatorySourceRecords.AnyAsync());
    }

    internal static string[] Row(string number = "S1", string type = "Salesperson", string status = "Active", string supervisor = "B1") =>
        ["Smith", "Jane", number, type, "1/2/2020", "11/1/2026", "11/1/2027", status, "Y", "C1",
            "Published, Realty LLC", "123 Main St", "Topeka", "KS", "66603", "-", supervisor];
    private static ApplicationDbContext CreateDb(SqliteConnection connection) =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);

    private sealed class Archive : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), $"kansas-test-{Guid.NewGuid():N}");
        public string File => Path.Combine(Root, KansasKrecBulkImportService.FileName);
        public string Manifest => Path.Combine(Root, "manifest.json");
        public static Archive Create(string[][] rows)
        {
            var archive = new Archive();
            Directory.CreateDirectory(archive.Root);
            static string Csv(IEnumerable<string> cells) =>
                string.Join(",", cells.Select(s => "\"" + s.Replace("\"", "\"\"", StringComparison.Ordinal) + "\""));
            System.IO.File.WriteAllText(archive.File, Csv(KansasKrecBulkImportService.Headers) + "\n"
                + string.Join("\n", rows.Select(Csv)) + "\n", new UTF8Encoding(true));
            var bytes = System.IO.File.ReadAllBytes(archive.File);
            var entry = new FloridaBulkManifestEntry(KansasKrecBulkImportService.FileName, rows.Length,
                bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)), KansasKrecBulkImportService.SourcePage,
                DateTimeOffset.UtcNow, "synthetic test fixture", new() { ["17"] = rows.Length });
            System.IO.File.WriteAllText(archive.Manifest, JsonSerializer.Serialize(new[] { entry }));
            return archive;
        }
        public void Dispose()
        {
            System.IO.File.Delete(File);
            System.IO.File.Delete(Manifest);
            Directory.Delete(Root);
        }
    }
}
