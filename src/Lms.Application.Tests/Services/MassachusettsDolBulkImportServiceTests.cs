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

public sealed class MassachusettsDolBulkImportServiceTests
{
    [Fact]
    public async Task ImportsAcceptedCredentialsAndRetainsHeldRowsAsEvidence()
    {
        using var archive = new Archive();
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var service = new MassachusettsDolBulkImportService(db);

        var id = await service.ImportArchiveAsync(archive.Root);
        Assert.Equal(id, await service.ImportArchiveAsync(archive.Root));
        var snapshot = Assert.Single(await db.RegulatoryDataSnapshots.ToListAsync());
        Assert.Equal(RegulatorySnapshotStatuses.PendingReview, snapshot.Status);
        Assert.Equal(2, await db.RegulatoryLicensees.CountAsync());
        Assert.Equal(3, await db.RegulatorySourceRecords.CountAsync());
        Assert.Empty(await db.RegulatoryFirms.ToListAsync());
        var held = Assert.Single(await db.RegulatorySourceRecords
            .Where(row => row.LicenseNumber == "DUP-RE-S").ToListAsync());
        Assert.Contains("duplicate", held.SourceRecordJson, StringComparison.OrdinalIgnoreCase);
        var restricted = Assert.Single(await db.RegulatoryLicensees
            .Where(row => row.LicenseNumber == "2-RE-B").ToListAsync());
        Assert.True(restricted.IsRestricted);
        Assert.Equal("Broker", restricted.LicenseType);
    }

    [Fact]
    public void RejectsDuplicateAcceptedCredentialIdentity()
    {
        using var archive = new Archive();
        File.AppendAllText(archive.CandidatePath,
            "\"1-RE-S\",\"Different Name\",\"Real Estate Salesperson\",\"Active\",\"2020-01-01\","
            + "\"2028-01-01\",\"MASSACHUSETTS/example.xls\",99\n", new UTF8Encoding(false));
        Assert.Throws<InvalidDataException>(() =>
            MassachusettsDolBulkImportService.ReadRows(
                archive.CandidatePath, MassachusettsDolBulkImportService.CandidatesFile));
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
            () => new MassachusettsDolBulkImportService(db).ImportArchiveAsync(archive.Root));
    }

    private sealed class Archive : IDisposable
    {
        public string Root { get; } =
            Path.Combine(Path.GetTempPath(), "massachusetts-tests-" + Guid.NewGuid().ToString("N"));
        public string CandidatePath =>
            Path.Combine(Root, MassachusettsDolBulkImportService.CandidatesFile);
        public string HoldPath => Path.Combine(Root, MassachusettsDolBulkImportService.HoldsFile);

        public Archive()
        {
            Directory.CreateDirectory(Root);
            Write(CandidatePath, MassachusettsDolBulkImportService.CandidateHeaders,
            [
                ["1-RE-S", "Alex Person", "Real Estate Salesperson", "Active", "2020-01-01",
                    "2028-01-01", "MASSACHUSETTS/example.xls", "4"],
                ["2-RE-B", "Jamie Broker", "Real Estate Broker", "Suspended", "1990-01-01",
                    "2000-01-01", "MASSACHUSETTS/example.xls", "5"]
            ]);
            Write(HoldPath, MassachusettsDolBulkImportService.HoldHeaders,
            [
                ["DUP-RE-S", "First Person", "Real Estate Salesperson", "Active", "2024-01-01",
                    "2027-01-01", "MASSACHUSETTS/duplicate.xls", "9", "Duplicate credential"]
            ]);
            var entries = MassachusettsDolBulkImportService.Definitions.Select(definition =>
            {
                var path = Path.Combine(Root, definition.RelativePath);
                var bytes = File.ReadAllBytes(path);
                return new FloridaBulkManifestEntry(definition.Name,
                    definition.Name == MassachusettsDolBulkImportService.CandidatesFile ? 2 : 1,
                    bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)),
                    MassachusettsDolBulkImportService.SourcePage, DateTimeOffset.UtcNow.AddDays(-1),
                    "Synthetic Massachusetts capture", new()
                    {
                        [definition.Columns.ToString()] =
                            definition.Name == MassachusettsDolBulkImportService.CandidatesFile ? 2 : 1
                    });
            }).ToList();
            File.WriteAllText(Path.Combine(Root, "manifest.json"), JsonSerializer.Serialize(entries));
        }

        private static void Write(string path, string[] headers, string[][] rows)
        {
            File.WriteAllText(path, string.Join('\n', rows.Prepend(headers).Select(row =>
                string.Join(',', row.Select(value => "\"" + value.Replace("\"", "\"\"") + "\"")))) + "\n",
                new UTF8Encoding(false));
        }

        public void Dispose() => Directory.Delete(Root, true);
    }
}
