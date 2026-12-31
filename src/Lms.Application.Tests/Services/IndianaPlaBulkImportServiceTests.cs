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

public sealed class IndianaPlaBulkImportServiceTests
{
    [Fact]
    public async Task ImportsAcceptedRowsAndRetainsHeldRowsAsEvidence()
    {
        using var archive = new Archive();
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var service = new IndianaPlaBulkImportService(db);
        var id = await service.ImportArchiveAsync(archive.Root);
        Assert.Equal(id, await service.ImportArchiveAsync(archive.Root));
        Assert.Equal(RegulatorySnapshotStatuses.PendingReview,
            Assert.Single(await db.RegulatoryDataSnapshots.ToListAsync()).Status);
        Assert.Equal(2, await db.RegulatoryLicensees.CountAsync());
        Assert.Equal(6, await db.RegulatorySourceRecords.CountAsync());
        Assert.Equal("CO1", Assert.Single(await db.RegulatoryFirms.ToListAsync()).LicenseNumber);
        Assert.Equal("Broker", Assert.Single(await db.RegulatoryLicensees
            .Where(row => row.LicenseNumber == "RB1").ToListAsync()).LicenseType);
        var held = Assert.Single(await db.RegulatorySourceRecords
            .Where(row => row.LicenseNumber == "RB-MISSING").ToListAsync());
        Assert.Contains("unavailable", held.SourceRecordJson, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ImportsPublishedFirmLicensesAndLinksTheirLicensees()
    {
        using var archive = new Archive();
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        await new IndianaPlaBulkImportService(db).ImportArchiveAsync(archive.Root);

        var firm = Assert.Single(await db.RegulatoryFirms.ToListAsync());
        Assert.Equal(("Acme Realty, Inc.", "Active", "Broker, One"),
            (firm.LegalName, firm.LicenseStatus, firm.QualifyingBrokerName));
        var link = Assert.Single(await db.RegulatoryFirmLicenseeAffiliations.Include(row => row.Licensee).ToListAsync());
        Assert.Equal(firm.Id, link.FirmId);
        Assert.Equal("RB1", link.Licensee!.LicenseNumber);
        Assert.True(link.IsBrokerInCharge);
    }

    [Fact]
    public void RejectsDuplicateAcceptedIdentity()
    {
        using var archive = new Archive();
        File.AppendAllText(archive.CandidatePath,
            "\"rb1\",\"Duplicate\",\"Real Estate Broker\",\"Active\",\"2020-01-01\","
            + "\"2028-01-01\",\"INDIANA/page.json\",99,RB1\n", new UTF8Encoding(false));
        Assert.Throws<InvalidDataException>(() =>
            IndianaPlaBulkImportService.ReadRows(
                archive.CandidatePath, IndianaPlaBulkImportService.CandidatesFile));
    }

    [Fact]
    public async Task RejectsHashMismatchWithoutImporting()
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
        await db.Database.EnsureCreatedAsync();
        await Assert.ThrowsAsync<InvalidDataException>(
            () => new IndianaPlaBulkImportService(db).ImportArchiveAsync(archive.Root));
        Assert.Empty(await db.RegulatoryDataSnapshots.ToListAsync());
    }

    private sealed class Archive : IDisposable
    {
        public string Root { get; } =
            Path.Combine(Path.GetTempPath(), "indiana-tests-" + Guid.NewGuid().ToString("N"));
        public string CandidatePath => Path.Combine(Root, IndianaPlaBulkImportService.CandidatesFile);
        public string HoldPath => Path.Combine(Root, IndianaPlaBulkImportService.HoldsFile);

        public Archive()
        {
            Directory.CreateDirectory(Root);
            Write(CandidatePath, IndianaPlaBulkImportService.CandidateHeaders,
            [
                ["RB1", "Broker, One", "Real Estate Broker", "Active", "2020-01-01",
                    "2029-01-01", "INDIANA/page-1.json", "1", "RB1"],
                ["IP1", "Instructor, One", "Real Estate Instructor Permit", "Active", "2010-01-01",
                    "2027-01-01", "INDIANA/page-2.json", "2", "IP1"]
            ]);
            Write(HoldPath, IndianaPlaBulkImportService.HoldHeaders,
            [
                ["RB-MISSING", "Missing, Detail", "Real Estate Broker", "Active", "2020-01-01",
                    "", "INDIANA/page-3.json", "3", "RB-MISSING", "Official detail unavailable"]
            ]);
            Write(Path.Combine(Root, IndianaPlaBulkImportService.RelationsFile),
                IndianaPlaBulkImportService.RelationHeaders,
            [
                ["RB1", "CO1", "Acme Realty, Inc.", "Real Estate Broker Company", "Active", "Employer/Employee"],
                ["RB1", "CO1", "Acme Realty, Inc.", "Real Estate Broker Company", "Active", "Manager"],
                ["IP1", "RB9", "Sole, Broker", "Real Estate Broker", "Active", "Employer/Employee"]
            ]);
            var entries = IndianaPlaBulkImportService.Definitions.Select(definition =>
            {
                var path = Path.Combine(Root, definition.RelativePath);
                var bytes = File.ReadAllBytes(path);
                var rows = definition.Name == IndianaPlaBulkImportService.CandidatesFile ? 2
                    : definition.Name == IndianaPlaBulkImportService.RelationsFile ? 3 : 1;
                return new FloridaBulkManifestEntry(definition.Name, rows, bytes.Length,
                    Convert.ToHexString(SHA256.HashData(bytes)), IndianaPlaBulkImportService.SourcePage,
                    DateTimeOffset.UtcNow.AddDays(-1), "Synthetic Indiana capture",
                    new() { [definition.Columns.ToString()] = rows });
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
