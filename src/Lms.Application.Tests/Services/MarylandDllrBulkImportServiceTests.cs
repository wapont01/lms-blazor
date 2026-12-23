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

public sealed class MarylandDllrBulkImportServiceTests
{
    [Fact]
    public async Task ImportsActiveQueryRowsForReviewAndPreservesRestrictionsAndLocation()
    {
        using var archive = new Archive();
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var service = new MarylandDllrBulkImportService(db);
        var id = await service.ImportArchiveAsync(archive.Root);
        Assert.Equal(id, await service.ImportArchiveAsync(archive.Root));
        Assert.Equal(RegulatorySnapshotStatuses.PendingReview,
            Assert.Single(await db.RegulatoryDataSnapshots.ToListAsync()).Status);
        Assert.Equal(2, await db.RegulatoryLicensees.CountAsync());
        Assert.Equal(2, await db.RegulatorySourceRecords.CountAsync());
        var restricted = Assert.Single(await db.RegulatoryLicensees.Where(row => row.LicenseNumber == "2").ToListAsync());
        Assert.True(restricted.IsRestricted);
        Assert.Equal("OFFICE-1", restricted.RelatedLicenseNumber);
        Assert.Equal("Salesperson", restricted.LicenseType);
    }

    [Fact]
    public void RejectsDuplicateRegistrationIdentity()
    {
        using var archive = new Archive();
        var rows = File.ReadAllLines(archive.Path).ToList();
        rows.Add(rows[1]);
        File.WriteAllLines(archive.Path, rows, new UTF8Encoding(true));
        Assert.Throws<InvalidDataException>(() => MarylandDllrBulkImportService.ReadRows(archive.Path));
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
            () => new MarylandDllrBulkImportService(db).ImportArchiveAsync(archive.Root));
    }

    private sealed class Archive : IDisposable
    {
        public string Root { get; } =
            System.IO.Path.Combine(System.IO.Path.GetTempPath(), "maryland-tests-" + Guid.NewGuid().ToString("N"));
        public string Path => System.IO.Path.Combine(Root, MarylandDllrBulkImportService.FileName);
        public Archive()
        {
            Directory.CreateDirectory(Root);
            string[] Row(string number, string category, string restriction) =>
            [
                "NAME " + number, "Example Firm", "1 Main St", "BALTIMORE", "MD", "21201", "2028-11-15",
                category, number, "Blank", "Blank", restriction, "OFFICE-1", "N/A", "Example Firm",
                "1 Main St", "Active-license public query; inactive licensees excluded",
                MarylandDllrBulkImportService.SourcePage + "&regnum=OFFICE-1&suffix=", "1", "2026-10-11"
            ];
            var rows = new[]
            {
                MarylandDllrBulkImportService.Headers,
                Row("1", "BROKER", ""),
                Row("2", "SALESPERSON", "CANNOT PRACTICE")
            };
            File.WriteAllText(Path, string.Join('\n', rows.Select(row =>
                string.Join(',', row.Select(value => "\"" + value.Replace("\"", "\"\"") + "\"")))) + "\n",
                new UTF8Encoding(true));
            var bytes = File.ReadAllBytes(Path);
            var entry = new FloridaBulkManifestEntry(MarylandDllrBulkImportService.FileName, 2,
                bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)), MarylandDllrBulkImportService.SourcePage,
                DateTimeOffset.UtcNow.AddDays(-1), "Synthetic Maryland capture", new() { ["20"] = 2 });
            File.WriteAllText(System.IO.Path.Combine(Root, "manifest.json"), JsonSerializer.Serialize(new[] { entry }));
        }
        public void Dispose() => Directory.Delete(Root, true);
    }
}
