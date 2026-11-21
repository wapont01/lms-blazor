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

public sealed class IowaPlbBulkImportServiceTests
{
    [Theory]
    [InlineData("S12345678", "Real Estate Broker Associate")]
    [InlineData("B12345678", "Real Estate Branch")]
    [InlineData("T12345678", "Real Estate Branch")]
    [InlineData("F12345", "Real Estate Branch")]
    [InlineData("B12345678", "Real Estate Broker Officer")]
    public void PublishedTypeIsAuthoritativeForLegacyNumbers(string number, string type)
    {
        using var archive = Archive.Create([Row(number, type)]);
        var parsed = Assert.Single(IowaPlbBulkImportService.ReadRecords(Path.Combine(archive.Root, IowaPlbBulkImportService.AkFile)));
        Assert.Equal(number, parsed.Number);
        Assert.Equal(type, parsed.Type);
    }

    [Fact]
    public void OfficialUnescapedQuotesInNameArePreservedWithoutRelaxingOtherColumns()
    {
        using var archive = Archive.Create([Row()]);
        var path = Path.Combine(archive.Root, IowaPlbBulkImportService.AkFile);
        var header = string.Join(",", IowaPlbBulkImportService.Headers) + "\n";
        const string row = "\"S1\",\"Real Estate Salesperson\",\"Active\",\"Exam\",\"Published \"Nickname\" Name\",\"\",\"Individual\",\"2020-01-02\",\"12/31/2027\",\"Firm\",\n";
        File.WriteAllText(path, header + row + row.Replace("S1", "S2", StringComparison.Ordinal));
        var records = IowaPlbBulkImportService.ReadRecords(path);
        Assert.Equal(2, records.Count);
        Assert.All(records, record => Assert.Equal("Published \"Nickname\" Name", record.Name));
        File.WriteAllText(path, header + row.Replace("\"Exam\"", "\"Ex\"am\"", StringComparison.Ordinal));
        Assert.Throws<InvalidDataException>(() => IowaPlbBulkImportService.ReadRecords(path));
    }

    [Theory]
    [InlineData(0, "")]
    [InlineData(0, "invalid")]
    [InlineData(1, "Unknown Type")]
    [InlineData(2, "Inactive")]
    [InlineData(4, "")]
    [InlineData(7, "2026-02-30")]
    [InlineData(10, "unexpected")]
    public void ParserRejectsInvalidRows(int column, string value)
    {
        var row = Row();
        row[column] = value;
        using var archive = Archive.Create([row]);
        Assert.Throws<InvalidDataException>(() => IowaPlbBulkImportService.ReadRecords(
            Path.Combine(archive.Root, IowaPlbBulkImportService.AkFile)));
    }

    [Fact]
    public async Task ImportPreservesEvidenceQuarantinesConflictsAndDoesNotInferLinksFromFirmNames()
    {
        var conflicting = Row("S2");
        var other = Row("S2");
        other[4] = "Different published person";
        var legacyBranch = Row("B12345", "Real Estate Branch");
        var additional = Row("B3", "Real Estate Additional Broker Officer");
        using var archive = Archive.Create([Row(), conflicting, additional],
            [Row(), other, Row("F1", "Real Estate Firm"), Row("T1", "Real Estate Trade Name"),
                Row("B1", "Real Estate Broker Sole Proprietor"), legacyBranch]);
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        await db.Database.EnsureCreatedAsync();
        await RegulatoryLicenseeNameIndex.EnsureAsync(db);
        var service = new IowaPlbBulkImportService(db);
        var id = await service.ImportArchiveAsync(archive.Root);
        Assert.Equal(id, await service.ImportArchiveAsync(archive.Root));
        Assert.Equal(9, await db.RegulatorySourceRecords.CountAsync());
        Assert.Equal(2, await db.RegulatoryLicensees.CountAsync());
        Assert.Equal(4, await db.RegulatoryFirms.CountAsync());
        Assert.False(await db.RegulatoryFirmLicenseeAffiliations.AnyAsync());
        Assert.False(await db.RegulatoryFirmLocations.AnyAsync());
        Assert.False(await db.RegulatoryLicensees.AnyAsync(r => r.LicenseNumber == "S2"));
        Assert.Contains("1 conflicting license numbers", (await db.RegulatoryDataSnapshots.SingleAsync()).SourceName);
        var evidence = await db.RegulatorySourceRecords.Where(r => r.LicenseNumber == "S2").ToListAsync();
        Assert.Equal(2, evidence.Count);
        Assert.All(evidence, r => Assert.Contains("Conflicting license identity; source evidence only", r.SourceRecordJson));
        var person = await db.RegulatoryLicensees.SingleAsync(r => r.LicenseNumber == "B3");
        Assert.Equal("Real Estate Additional Broker Officer", person.LicenseType);
        Assert.Equal("Managing Broker", person.LicenseLevel);
        Assert.Equal(new DateOnly(2020, 1, 2), person.LicenseIssuedDate);
        var stats = await new RegulatoryStatisticsService(db).GetAsync("Iowa", bulkOnly: true);
        Assert.Null(stats.Baseline);
        Assert.Equal(6, stats.Professions.Sum(r => r.Collected));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("hash")]
    [InlineData("rows")]
    [InlineData("url")]
    [InlineData("columns")]
    public async Task ArchiveRejectsMissingFilesAndTamperedManifest(string change)
    {
        using var archive = Archive.Create([Row()]);
        var path = Path.Combine(archive.Root, "manifest.json");
        var entries = JsonSerializer.Deserialize<List<FloridaBulkManifestEntry>>(File.ReadAllText(path))!;
        if (change == "missing") entries.RemoveAt(1);
        else entries[0] = change switch
        {
            "hash" => entries[0] with { Sha256 = new string('0', 64) },
            "rows" => entries[0] with { Rows = 2, Columns = new() { ["11"] = 2 } },
            "url" => entries[0] with { SourceUrl = "https://example.invalid/" },
            _ => entries[0] with { Columns = new() { ["10"] = 1 } }
        };
        File.WriteAllText(path, JsonSerializer.Serialize(entries));
        await Assert.ThrowsAsync<InvalidDataException>(() => IowaPlbBulkImportService.ValidateArchiveAsync(archive.Root));
    }

    [Fact]
    public async Task DropGuardHoldsTenPercentDecreaseOnRetryAndCancellationRollsBack()
    {
        using var baseline = Archive.Create(Enumerable.Range(1, 20).Select(i => Row($"S{i}")).ToArray());
        using var smaller = Archive.Create(Enumerable.Range(1, 18).Select(i => Row($"S{i}")).ToArray());
        using var cancelled = Archive.Create([Row("S999")]);
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        await db.Database.EnsureCreatedAsync();
        var service = new IowaPlbBulkImportService(db);
        var publishedId = await service.ImportArchiveAsync(baseline.Root);
        var heldId = await service.ImportArchiveAsync(smaller.Root);
        Assert.Equal(heldId, await service.ImportArchiveAsync(smaller.Root));
        Assert.Equal(RegulatorySnapshotStatuses.PendingReview, (await db.RegulatoryDataSnapshots.SingleAsync(s => s.Id == heldId)).Status);
        Assert.Equal(publishedId, (await RegulatoryRoster.Published(db.RegulatoryDataSnapshots).FirstAsync()).Id);
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.ImportArchiveAsync(cancelled.Root, stop.Token, staged: _ => stop.Cancel()));
        Assert.Equal(2, await db.RegulatoryDataSnapshots.CountAsync());
        Assert.False(await db.RegulatoryLicensees.AnyAsync(r => r.LicenseNumber == "S999"));
    }

    private static ApplicationDbContext CreateDb(SqliteConnection connection) =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
    private static string[] Row(string number = "S1", string type = "Real Estate Salesperson") =>
        [number, type, "Active", "Exam", "Published Name", "", "Individual", "2020-01-02", "12/31/2027", "Published Firm", ""];
    private sealed class Archive : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), $"iowa-test-{Guid.NewGuid():N}");
        public static Archive Create(string[][] ak, string[][]? lz = null)
        {
            var archive = new Archive();
            Directory.CreateDirectory(archive.Root);
            var entries = new List<FloridaBulkManifestEntry>();
            foreach (var definition in IowaPlbBulkImportService.Definitions)
            {
                var rows = definition.Name == IowaPlbBulkImportService.AkFile ? ak : lz ?? [Row("F1", "Real Estate Firm")];
                static string Csv(IEnumerable<string> cells) =>
                    string.Join(",", cells.Select(s => "\"" + s.Replace("\"", "\"\"", StringComparison.Ordinal) + "\""));
                var path = Path.Combine(archive.Root, definition.Name);
                File.WriteAllText(path, Csv(IowaPlbBulkImportService.Headers) + "\n"
                    + string.Join("\n", rows.Select(Csv)) + "\n", new UTF8Encoding(true));
                var bytes = File.ReadAllBytes(path);
                entries.Add(new(definition.Name, rows.Length, bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)),
                    IowaPlbBulkImportService.SourcePage, DateTimeOffset.UtcNow, "synthetic fixture", new() { ["11"] = rows.Length }));
            }
            File.WriteAllText(Path.Combine(archive.Root, "manifest.json"), JsonSerializer.Serialize(entries));
            return archive;
        }
        public void Dispose()
        {
            foreach (var file in IowaPlbBulkImportService.Definitions.Select(d => d.Name).Append("manifest.json"))
                File.Delete(Path.Combine(Root, file));
            Directory.Delete(Root);
        }
    }
}
