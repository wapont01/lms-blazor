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

public sealed class LouisianaLrecBulkImportServiceTests
{
    [Fact]
    public async Task ImportsIndividualsAndEntitiesForReviewWithUnknownStatusPreserved()
    {
        using var archive = new Archive();
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var service = new LouisianaLrecBulkImportService(db);
        var id = await service.ImportArchiveAsync(archive.Root);
        Assert.Equal(id, await service.ImportArchiveAsync(archive.Root));
        Assert.Equal(RegulatorySnapshotStatuses.PendingReview,
            Assert.Single(await db.RegulatoryDataSnapshots.ToListAsync()).Status);
        Assert.Equal(2, await db.RegulatoryLicensees.CountAsync());
        Assert.Single(await db.RegulatoryFirms.ToListAsync());
        Assert.Equal(3, await db.RegulatorySourceRecords.CountAsync());
        var unknown = Assert.Single(await db.RegulatoryLicensees.Where(row => row.LicenseNumber == "SALE.2").ToListAsync());
        Assert.Null(unknown.LicenseStatus);
    }

    [Fact]
    public void RejectsWrongQueryCity()
    {
        using var archive = new Archive();
        var text = File.ReadAllText(archive.IndividualPath).Replace("Baton Rouge", "New Orleans");
        File.WriteAllText(archive.IndividualPath, text);
        Assert.Throws<InvalidDataException>(() =>
            LouisianaLrecBulkImportService.ReadRows(
                archive.IndividualPath, LouisianaLrecBulkImportService.IndividualsFile));
    }

    [Fact]
    public async Task RejectsHashMismatch()
    {
        using var archive = new Archive();
        var entries = JsonSerializer.Deserialize<List<FloridaBulkManifestEntry>>(
            await File.ReadAllTextAsync(Path.Combine(archive.Root, "manifest.json")))!;
        entries[0] = entries[0] with { Sha256 = new string('0', 64) };
        await File.WriteAllTextAsync(Path.Combine(archive.Root, "manifest.json"), JsonSerializer.Serialize(entries));
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection).Options);
        await Assert.ThrowsAsync<InvalidDataException>(
            () => new LouisianaLrecBulkImportService(db).ImportArchiveAsync(archive.Root));
    }

    private sealed class Archive : IDisposable
    {
        public string Root { get; } =
            System.IO.Path.Combine(Path.GetTempPath(), "louisiana-tests-" + Guid.NewGuid().ToString("N"));
        public string IndividualPath =>
            System.IO.Path.Combine(Root, LouisianaLrecBulkImportService.IndividualsFile);
        public string EntityPath => System.IO.Path.Combine(Root, LouisianaLrecBulkImportService.EntitiesFile);
        public Archive()
        {
            Directory.CreateDirectory(Root);
            string[] Row(string kind, string number, string type, string name, string status, string expiration) =>
            [
                "Louisiana", "Louisiana Real Estate Commission", kind, number, type, name, status,
                status.Length == 0 ? "Grid does not publish exact status" : "Exact status verified",
                number, expiration, "Baton Rouge", "2026-10-12", "capture:row=1", "1", "",
                LouisianaLrecBulkImportService.SourcePage, "Partial, not statewide", "Development only"
            ];
            Write(IndividualPath,
            [
                Row("Individual", "BROK.1", "Broker", "Broker One", "Active", "12/31/2027"),
                Row("Individual", "SALE.2", "Salesperson", "Salesperson Two", "", "")
            ]);
            Write(EntityPath,
            [
                Row("Business license", "BROK.3", "Broker Company", "Example Company\nAKA: Example", "Active",
                    "12/31/2027")
            ]);
            var entries = LouisianaLrecBulkImportService.Definitions.Select(definition =>
            {
                var path = System.IO.Path.Combine(Root, definition.RelativePath);
                var bytes = File.ReadAllBytes(path);
                var count = definition.Name == LouisianaLrecBulkImportService.IndividualsFile ? 2 : 1;
                return new FloridaBulkManifestEntry(definition.Name, count, bytes.Length,
                    Convert.ToHexString(SHA256.HashData(bytes)), LouisianaLrecBulkImportService.SourcePage,
                    DateTimeOffset.UtcNow.AddDays(-1), "Synthetic Louisiana capture",
                    new() { ["18"] = count });
            }).ToList();
            File.WriteAllText(System.IO.Path.Combine(Root, "manifest.json"), JsonSerializer.Serialize(entries));
        }
        private static void Write(string path, string[][] rows)
        {
            File.WriteAllText(path, string.Join('\n', rows.Prepend(LouisianaLrecBulkImportService.Headers)
                .Select(row => string.Join(',', row.Select(value => "\"" + value.Replace("\"", "\"\"") + "\"")))) + "\n",
                new UTF8Encoding(false));
        }
        public void Dispose() => Directory.Delete(Root, true);
    }
}
