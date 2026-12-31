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

public sealed class NorthCarolinaNcrecBulkImportServiceTests
{
    [Fact]
    public async Task ImportsValidatedDetailRowsForReview()
    {
        using var archive = new Archive();
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var service = new NorthCarolinaNcrecBulkImportService(db);
        var id = await service.ImportArchiveAsync(archive.Root);
        Assert.Equal(id, await service.ImportArchiveAsync(archive.Root));
        Assert.Equal(RegulatorySnapshotStatuses.PendingReview,
            Assert.Single(await db.RegulatoryDataSnapshots.ToListAsync()).Status);
        Assert.Equal(3, await db.RegulatoryLicensees.CountAsync());
        Assert.Equal(3, await db.RegulatorySourceRecords.CountAsync());
        Assert.Equal(["1003", "C100"], await db.RegulatoryFirms.OrderBy(row => row.LicenseNumber)
            .Select(row => row.LicenseNumber).ToListAsync());
        var broker = Assert.Single(await db.RegulatoryLicensees.Where(row => row.LicenseNumber == "1001").ToListAsync());
        Assert.True(broker.IsBicEligible);
        Assert.Equal("B", broker.LicenseLevel);
    }

    [Fact]
    public async Task ImportsPrimaryFirmLicensesAndLinksTheirBrokers()
    {
        using var archive = new Archive();
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        await new NorthCarolinaNcrecBulkImportService(db).ImportArchiveAsync(archive.Root);

        var firm = Assert.Single(await db.RegulatoryFirms.Where(row => row.LicenseNumber == "C100").ToListAsync());
        Assert.Equal(("ACME REALTY LLC", "BROKER, ONE"), (firm.LegalName, firm.QualifyingBrokerName));
        var links = await db.RegulatoryFirmLicenseeAffiliations.Include(row => row.Licensee)
            .Where(row => row.FirmId == firm.Id).OrderBy(row => row.Licensee!.LicenseNumber).ToListAsync();
        Assert.Equal(["1001", "1002"], links.Select(row => row.Licensee!.LicenseNumber));
        Assert.All(links, row => Assert.Equal(firm.Id, row.FirmId));
        Assert.Equal([true, false], links.Select(row => row.IsBrokerInCharge));
        Assert.All(links, row => Assert.Equal("BROKER, ONE", row.BrokerInChargeName));
    }

    [Fact]
    public void RejectsDuplicateCredential()
    {
        using var archive = new Archive();
        File.AppendAllText(archive.Path,
            "\"1001\",\"DUPLICATE\",\"BROKER\",\"ACTIVE\",\"10/09/1986\",\"B\",\"No\","
            + "\"2026-11-19T08:41:35Z\",\"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA\","
            + "\"detail.json\",\"\",\"\"\n", new UTF8Encoding(false));
        Assert.Throws<InvalidDataException>(() =>
            NorthCarolinaNcrecBulkImportService.ReadRows(archive.Path));
    }

    [Fact]
    public async Task RejectsArchiveHashMismatch()
    {
        using var archive = new Archive();
        var entries = JsonSerializer.Deserialize<List<FloridaBulkManifestEntry>>(
            await File.ReadAllTextAsync(Path.Combine(archive.Root, "manifest.json")))!;
        entries[0] = entries[0] with { Sha256 = new string('0', 64) };
        await File.WriteAllTextAsync(Path.Combine(archive.Root, "manifest.json"),
            JsonSerializer.Serialize(entries));
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection).Options);
        await Assert.ThrowsAsync<InvalidDataException>(
            () => new NorthCarolinaNcrecBulkImportService(db).ImportArchiveAsync(archive.Root));
    }

    private sealed class Archive : IDisposable
    {
        public string Root { get; } =
            System.IO.Path.Combine(System.IO.Path.GetTempPath(), "north-carolina-tests-" + Guid.NewGuid().ToString("N"));
        public string Path => System.IO.Path.Combine(Root, NorthCarolinaNcrecBulkImportService.FileName);
        public Archive()
        {
            Directory.CreateDirectory(Root);
            var hash = new string('A', 64);
            var rows = new[]
            {
                NorthCarolinaNcrecBulkImportService.Headers,
                ["1001", "BROKER, ONE", "BROKER", "ACTIVE", "10/09/1986", "B", "Yes",
                    "2026-11-19T08:41:35Z", hash, "details/1001.json", "C100   ACME REALTY LLC", "Yes"],
                ["1002", "BROKER, TWO", "BROKER", "INACTIVE", "10/10/1986", "B", "No",
                    "2026-11-19T08:42:35Z", hash, "details/1002.json", "C100 ACME REALTY LLC", "1001 BROKER, ONE"],
                ["1003", "SOLE, OWNER", "BROKER", "ACTIVE", "10/11/1986", "B", "Yes",
                    "2026-11-19T08:43:35Z", hash, "details/1003.json", "OWNER SOLE", "Yes"]
            };
            File.WriteAllText(Path, string.Join('\n', rows.Select(row =>
                string.Join(',', row.Select(value => "\"" + value.Replace("\"", "\"\"") + "\"")))) + "\n",
                new UTF8Encoding(false));
            var bytes = File.ReadAllBytes(Path);
            var entry = new FloridaBulkManifestEntry(NorthCarolinaNcrecBulkImportService.FileName, 3,
                bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)),
                NorthCarolinaNcrecBulkImportService.SourcePage, DateTimeOffset.UtcNow.AddDays(-1),
                "Synthetic North Carolina review capture", new() { ["12"] = 3 });
            File.WriteAllText(System.IO.Path.Combine(Root, "manifest.json"), JsonSerializer.Serialize(new[] { entry }));
        }
        public void Dispose() => Directory.Delete(Root, true);
    }
}
