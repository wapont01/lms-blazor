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

public sealed class WashingtonDolBulkImportServiceTests
{
    [Fact]
    public async Task ImportsIndividualsAndFirmsForReviewAndKeepsTypedIdentitySeparate()
    {
        using var archive = new Archive();
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var service = new WashingtonDolBulkImportService(db);
        var id = await service.ImportArchiveAsync(archive.Root);
        Assert.Equal(id, await service.ImportArchiveAsync(archive.Root));
        Assert.Equal(RegulatorySnapshotStatuses.PendingReview,
            Assert.Single(await db.RegulatoryDataSnapshots.ToListAsync()).Status);
        Assert.Equal(2, await db.RegulatoryLicensees.CountAsync());
        Assert.Equal(1, await db.RegulatoryFirms.CountAsync());
        Assert.Equal(3, await db.RegulatorySourceRecords.CountAsync());
        Assert.Equal(new[] { "Broker", "Managing Broker" }, await db.RegulatoryLicensees
            .OrderBy(row => row.LicenseType).Select(row => row.LicenseType!).ToListAsync());
    }

    [Fact]
    public void RejectsDuplicateExactTypedIdentity()
    {
        using var archive = new Archive();
        var rows = File.ReadAllLines(archive.Path).ToList();
        rows.Add(rows[1]);
        File.WriteAllLines(archive.Path, rows, new UTF8Encoding(true));
        Assert.Throws<InvalidDataException>(() => WashingtonDolBulkImportService.ReadRows(archive.Path));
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
            () => new WashingtonDolBulkImportService(db).ImportArchiveAsync(archive.Root));
    }

    private sealed class Archive : IDisposable
    {
        public string Root { get; } =
            System.IO.Path.Combine(System.IO.Path.GetTempPath(), "washington-tests-" + Guid.NewGuid().ToString("N"));
        public string Path => System.IO.Path.Combine(Root, WashingtonDolBulkImportService.FileName);
        public Archive()
        {
            Directory.CreateDirectory(Root);
            string[] Row(string kind, string number, string name, string type, string tradeName, string ubi) =>
            [
                "Washington", kind, number, name, type, "Active", "None", "No", "Seattle", "Seattle",
                tradeName, "", ubi, "Seattle campaign", "Development only", "None inferred", "2026-10-11",
                "source.csv", WashingtonDolBulkImportService.SourcePage, "City-only; not statewide"
            ];
            var rows = new[]
            {
                WashingtonDolBulkImportService.Headers,
                Row("Individual", "100", "Same Broker", "Real Estate Broker", "", ""),
                Row("Individual", "100", "Different Manager", "Real Estate Managing Broker", "", ""),
                Row("Firm license", "F100", "Example Firm", "Real Estate Firm", "Example DBA", "123-456-789")
            };
            File.WriteAllText(Path, string.Join('\n', rows.Select(row =>
                string.Join(',', row.Select(value => "\"" + value.Replace("\"", "\"\"") + "\"")))) + "\n",
                new UTF8Encoding(true));
            var bytes = File.ReadAllBytes(Path);
            var entry = new FloridaBulkManifestEntry(WashingtonDolBulkImportService.FileName, 3,
                bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)), WashingtonDolBulkImportService.SourcePage,
                DateTimeOffset.UtcNow.AddDays(-1), "Synthetic Washington capture", new() { ["20"] = 3 });
            File.WriteAllText(System.IO.Path.Combine(Root, "manifest.json"), JsonSerializer.Serialize(new[] { entry }));
        }
        public void Dispose() => Directory.Delete(Root, true);
    }
}
