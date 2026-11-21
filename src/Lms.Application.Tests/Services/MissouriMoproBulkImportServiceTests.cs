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

public sealed class MissouriMoproBulkImportServiceTests
{
    [Fact]
    public async Task NamelessIndividualsAreEvidenceOnlyWithoutLosingTheirOriginalRows()
    {
        using var archive = new Archive(2, "missing-names");
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var id = await new MissouriMoproBulkImportService(db).ImportArchiveAsync(archive.Root);
        Assert.Equal(1, await db.RegulatoryLicensees.CountAsync(r => r.SnapshotId == id));
        Assert.Equal(5, await db.RegulatorySourceRecords.CountAsync(r => r.SnapshotId == id));
        Assert.Equal(2, await db.RegulatorySourceRecords.CountAsync(r => r.SnapshotId == id
            && r.SourceRecordJson.Contains("Missing individual name")));
    }

    [Fact]
    public async Task ImportsIndividualsOnceAndPreservesAllBusinessAndRelationshipEvidenceIdempotently()
    {
        using var archive = new Archive(2);
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var service = new MissouriMoproBulkImportService(db);
        var id = await service.ImportArchiveAsync(archive.Root);
        Assert.Equal(id, await service.ImportArchiveAsync(archive.Root));
        Assert.Equal(2, await db.RegulatoryLicensees.CountAsync(r => r.SnapshotId == id));
        Assert.Equal(5, await db.RegulatorySourceRecords.CountAsync(r => r.SnapshotId == id));
        var person = await db.RegulatoryLicensees.SingleAsync(r => r.SnapshotId == id && r.LicenseNumber == "1");
        Assert.Equal("Person 1", person.Name);
        Assert.Equal("Salesperson", person.LicenseType);
        Assert.Equal("Active", person.LicenseStatus);
        Assert.Equal(new DateOnly(2020, 1, 2), person.LicenseIssuedDate);
        Assert.Equal(new DateOnly(2028, 9, 30), person.LicenseRenewalDate);
        var firm = await db.RegulatoryFirms.SingleAsync(r => r.SnapshotId == id);
        Assert.Equal("999", firm.LicenseNumber);
        Assert.Equal("Published Firm", firm.LegalName);
        Assert.Equal("Active", firm.LicenseStatus);
        Assert.Equal(new DateOnly(2028, 9, 30), firm.LicenseRenewalDate);
        Assert.Equal(RegulatoryIndustries.RealEstate, firm.Industry);
        Assert.False(await db.RegulatoryFirmLicenseeAffiliations.AnyAsync());
        Assert.False(await db.RegulatoryFirmLocations.AnyAsync());
        var evidence = await db.RegulatorySourceRecords.SingleAsync(r => r.SnapshotId == id && r.LicenseNumber == "999");
        Assert.Contains("Imported firm; exact-license published name", evidence.SourceRecordJson);
        Assert.Contains("publishedName", evidence.SourceRecordJson);
        Assert.Contains("Designated Broker", evidence.SourceRecordJson);
    }

    [Fact]
    public async Task LosingFirmNameHoldsNewAndHistoricalImportsWithoutChangingCampaignTargets()
    {
        using var matched = new Archive(2);
        using var conflicting = new Archive(2, "firm-conflict");
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var importer = new MissouriMoproBulkImportService(db);
        var historical = await importer.ImportArchiveAsync(conflicting.Root);
        var published = await importer.ImportArchiveAsync(matched.Root);
        Assert.Equal(historical, await importer.ImportArchiveAsync(conflicting.Root));
        Assert.Equal(RegulatorySnapshotStatuses.PendingReview,
            (await db.RegulatoryDataSnapshots.SingleAsync(s => s.Id == historical)).Status);
        Assert.Equal(published, await RegulatoryRoster.Published(db.RegulatoryDataSnapshots.Where(s => s.State == "Missouri"))
            .Select(s => s.Id).FirstAsync());
        using var newConflict = new Archive(3, "firm-conflict");
        var held = await importer.ImportArchiveAsync(newConflict.Root);
        Assert.Equal(RegulatorySnapshotStatuses.PendingReview, (await db.RegulatoryDataSnapshots.SingleAsync(s => s.Id == held)).Status);
        Assert.Equal(held, await importer.ImportArchiveAsync(newConflict.Root));
        var targets = await new RegulatoryDirectoryService(db, new AuditLogService(db)).GetCampaignFirmTargetsAsync("Missouri");
        Assert.Single(targets);
        Assert.Equal("Published Firm", targets[0].FirmName);
    }

    [Theory]
    [InlineData("matched", 1)]
    [InlineData("case-whitespace", 1)]
    [InlineData("conflict", 0)]
    [InlineData("wrong-relation", 0)]
    [InlineData("leading-zero", 0)]
    [InlineData("individual-collision", 0)]
    [InlineData("business-collision", 0)]
    [InlineData("too-long", 0)]
    [InlineData("entity-conflict", 0)]
    public void BusinessNamesRequireExactUnambiguousLicenseIdentity(string mode, int expected)
    {
        MissouriMoproRow Row(string file, string code, string number, string name, string related)
        {
            var fields = Enumerable.Repeat("", 34).ToArray();
            fields[22] = "Professional Affiliation"; fields[27] = name; fields[28] = related;
            return new(file, 2, fields, number, code, "", null, null);
        }
        var firm = Row("rea.zip", "REA", "00999", "", "");
        var person = Row("individ.zip", "SAL", mode == "individual-collision" ? "00999" : "1",
            mode == "too-long" ? new string('x', 201) : "Published Firm", mode == "leading-zero" ? "999" : "00999");
        if (mode == "wrong-relation") person.Fields[22] = "Designated Broker";
        if (mode == "entity-conflict") firm.Fields[4] = "Different LLC";
        var rows = new List<MissouriMoproRow> { firm, person };
        if (mode is "conflict" or "case-whitespace")
            rows.Add(Row("individ.zip", "SAL", "2", mode == "conflict" ? "Other Firm" : " PUBLISHED   firm ", "00999"));
        if (mode == "business-collision") rows.Add(Row("rec.zip", "REC", "00999", "", ""));
        var matches = MissouriMoproBulkImportService.MatchBusinesses(rows);
        Assert.Equal(expected, matches.Count(m => m.Name is not null));
        Assert.All(matches, m => Assert.Equal("00999", m.Business.Number));
    }

    [Fact]
    public async Task CampaignTargetsOnlyUseCurrentMissouriSnapshot()
    {
        using var first = new Archive(1);
        using var second = new Archive(2);
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var importer = new MissouriMoproBulkImportService(db);
        await importer.ImportArchiveAsync(first.Root);
        await importer.ImportArchiveAsync(second.Root);
        Assert.Equal(2, await db.RegulatoryFirms.CountAsync());
        var targets = await new RegulatoryDirectoryService(db, new AuditLogService(db)).GetCampaignFirmTargetsAsync("Missouri");
        Assert.Single(targets);
        Assert.Equal("999", targets[0].FirmLicenseNumber);
    }

    [Fact]
    public async Task DecreaseIsHeldOnIdenticalRetryAndCancelledImportsDoNotPublish()
    {
        using var original = new Archive(20);
        using var smaller = new Archive(18);
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var service = new MissouriMoproBulkImportService(db);
        var baseline = await service.ImportArchiveAsync(original.Root);
        var held = await service.ImportArchiveAsync(smaller.Root);
        Assert.Equal(held, await service.ImportArchiveAsync(smaller.Root));
        Assert.Equal(RegulatorySnapshotStatuses.PendingReview, (await db.RegulatoryDataSnapshots.SingleAsync(s => s.Id == held)).Status);
        Assert.Equal(baseline, await RegulatoryRoster.Published(db.RegulatoryDataSnapshots.Where(s => s.State == "Missouri"))
            .Select(s => s.Id).FirstAsync());
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ImportArchiveAsync(original.Root, stop.Token));
    }

    [Theory]
    [InlineData("headers")]
    [InlineData("width")]
    [InlineData("status")]
    [InlineData("date")]
    [InlineData("type")]
    [InlineData("name")]
    [InlineData("zip")]
    [InlineData("disagreement")]
    [InlineData("duplicate")]
    [InlineData("missing")]
    [InlineData("hash")]
    public async Task InvalidSourcesFailBeforeImport(string mode)
    {
        using var archive = new Archive(1, mode);
        await Assert.ThrowsAsync<InvalidDataException>(() => MissouriMoproBulkImportService.ValidateArchiveAsync(archive.Root));
    }

    private sealed class Archive : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), $"mo-import-{Guid.NewGuid():N}");
        public Archive(int people, string? failure = null)
        {
            Directory.CreateDirectory(Root);
            var manifest = new List<FloridaBulkManifestEntry>();
            foreach (var file in MissouriMoproBulkImportService.Definitions)
            {
                var rows = new List<string[]>();
                if (file.Name is "individ.zip" or "sal.zip")
                    rows.AddRange(Enumerable.Range(1, people).Select(number => Row(number.ToString(), "SAL")));
                if (file.Name == "rea.zip") rows.Add(Row("999", "REA"));
                if (failure == "firm-conflict" && file.Name is "sal.zip" or "individ.zip")
                    rows[0][27] = "Different Firm";
                if (failure == "missing-names" && file.Name is "sal.zip" or "individ.zip")
                {
                    rows[0][0] = ""; rows[0][2] = "";
                }
                if (file.Name == "sal.zip" && failure == "disagreement") rows[0][0] = "Different";
                if (file.Name == "sal.zip" && failure == "duplicate") rows.Add(rows[0]);
                var headers = file.Name == "brk.zip" ? MissouriMoproBulkImportService.BrokerHeaders : MissouriMoproBulkImportService.Headers;
                var path = Path.Combine(Root, file.Name);
                using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
                {
                    if (failure == "zip" && file.Name == "sal.zip") zip.CreateEntry("unexpected.txt");
                    zip.CreateEntry(file.Name == "brk.zip" ? "FILEDESC.TXT" : "FILEREL.TXT");
                    var entry = zip.CreateEntry(Path.GetFileNameWithoutExtension(file.Name).ToUpperInvariant() + ".TXT");
                    using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
                    writer.WriteLine(string.Join("\t", failure == "headers" && file.Name == "sal.zip" ? headers.Reverse() : headers));
                    foreach (var row in rows)
                    {
                        if (file.Name == "sal.zip")
                        {
                            if (failure == "status") row[14] = "Inactive";
                            if (failure == "date") row[17] = "not a date";
                            if (failure == "type") row[12] = "REA";
                            if (failure == "name") row[0] = new string('x', 161);
                        }
                        var cells = headers.Select(h => row[Array.IndexOf(MissouriMoproBulkImportService.Headers, h)]);
                        writer.WriteLine(string.Join("\t", cells) + (failure == "width" && file.Name == "sal.zip" ? "\textra" : ""));
                    }
                }
                var bytes = File.ReadAllBytes(path);
                manifest.Add(new(file.Name, rows.Count, bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)),
                    MissouriMoproBulkImportService.SourcePage, DateTimeOffset.UtcNow, "synthetic fixture",
                    new() { [file.Columns.ToString()] = rows.Count }));
            }
            if (failure == "missing") manifest.RemoveAt(0);
            if (failure == "hash") File.AppendAllText(Path.Combine(Root, "sal.zip"), "changed");
            File.WriteAllText(Path.Combine(Root, "manifest.json"), JsonSerializer.Serialize(manifest));
        }

        private static string[] Row(string number, string code)
        {
            var row = Enumerable.Repeat("", 34).ToArray();
            row[0] = code == "REA" ? "" : "Person";
            row[2] = code == "REA" ? "" : number;
            row[12] = code; row[13] = number; row[14] = "Active"; row[15] = "Not Expired";
            row[17] = "2020-01-02"; row[19] = "2028-09-30";
            row[22] = code == "REA" ? "Designated Broker" : "Professional Affiliation";
            row[27] = code == "REA" ? "Person 1" : "Published Firm";
            row[28] = code == "REA" ? "1" : "999";
            return row;
        }
        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
