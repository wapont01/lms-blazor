using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lms.Application.Data;
using Lms.Application.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Lms.Application.Tests.Services;

public sealed class OhioBulkImportServiceTests
{
    [Fact]
    public async Task Import_PreservesSourceRowsStatusesAndOnlyLinksPublishedFirmCredentials()
    {
        using var archive = Archive.Create();
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();

        var service = new OhioBulkImportService(db);
        var id = await service.ImportArchiveAsync(archive.Root);
        Assert.Equal(id, await service.ImportArchiveAsync(archive.Root));
        Assert.Single(await db.RegulatoryDataSnapshots.ToListAsync());
        Assert.Equal(7, await db.RegulatorySourceRecords.CountAsync());
        Assert.Equal(2, await db.RegulatoryLicensees.CountAsync());
        Assert.Single(await db.RegulatoryFirms.ToListAsync());
        Assert.Single(await db.RegulatoryFirmLocations.ToListAsync());
        Assert.Single(await db.RegulatoryFirmLicenseeAffiliations.ToListAsync());

        var salesperson = await db.RegulatoryLicensees.SingleAsync(row => row.LicenseNumber == "S1");
        Assert.Equal("Salesperson", salesperson.LicenseType);
        Assert.Equal("Real Estate Salesperson", salesperson.LicenseLevel);
        Assert.Equal("PENDING", salesperson.LicenseStatus);
        Assert.Equal(new DateOnly(2001, 2, 3), salesperson.OriginalLicenseDate);
        Assert.Equal(new DateOnly(2025, 2, 3), salesperson.LicenseIssuedDate);
        Assert.Equal(new DateOnly(2027, 2, 3), salesperson.LicenseRenewalDate);
        Assert.Equal("F1", salesperson.RelatedLicenseNumber);
        Assert.Equal("Real Estate Company", salesperson.RelatedLicenseType);
        Assert.False(salesperson.IsBicEligible);

        var branch = await db.RegulatoryFirmLocations.SingleAsync();
        Assert.Equal("B1", branch.RegistrationNumber);
        Assert.Equal("Licensed branch office", branch.Kind);
        Assert.Equal("Official employer/supervisor credential", branch.MatchMethod);
        Assert.NotNull(branch.FirmId);

        var affiliation = await db.RegulatoryFirmLicenseeAffiliations.SingleAsync();
        Assert.Equal(new DateOnly(2027, 2, 3), (await db.RegulatoryLicensees.SingleAsync(row => row.LicenseNumber == "Broker1"))
            .LicenseRenewalDate);
        Assert.False(affiliation.IsBrokerInCharge);
        Assert.Equal(id, affiliation.SnapshotId);
        Assert.Equal(id, (await RegulatoryRoster.Published(db.RegulatoryDataSnapshots).SingleAsync()).Id);
    }

    [Fact]
    public void Reader_AllowsOnlyAnEmptyTrailingSourceFieldAndRejectsChangedLayouts()
    {
        using var archive = Archive.Create();
        var path = archive.Path(OhioBulkImportService.FileName);
        var source = File.ReadAllText(path);
        Assert.Equal(7, OhioBulkImportService.ReadRecords(path).Count);
        File.AppendAllText(path, source.Split('\n')[1].TrimEnd('\r') + ",extra\n");
        Assert.Throws<InvalidDataException>(() => OhioBulkImportService.ReadRecords(path));
        File.WriteAllText(path, source.Replace("Credential Type", "Credential Kind", StringComparison.Ordinal));
        Assert.Throws<InvalidDataException>(() => OhioBulkImportService.ReadRecords(path));
    }

    [Fact]
    public async Task CancellationDuringImportRollsBackTheSnapshot()
    {
        using var archive = Archive.Create();
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        using var cancellation = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new OhioBulkImportService(db)
            .ImportArchiveAsync(archive.Root, cancellation.Token, staged: _ => cancellation.Cancel()));
        Assert.Empty(await db.RegulatoryDataSnapshots.ToListAsync());
        Assert.Empty(await db.RegulatorySourceRecords.ToListAsync());
        Assert.Empty(await db.RegulatoryLicensees.ToListAsync());
    }

    private sealed class Archive : IDisposable
    {
        public string Root { get; } = System.IO.Path.Combine(Directory.GetCurrentDirectory(), ".ohio-tests-" + Guid.NewGuid().ToString("N"));
        public string Path(string file) => System.IO.Path.Combine(Root, file);

        public static Archive Create()
        {
            var archive = new Archive();
            Directory.CreateDirectory(archive.Root);
            var rows = new List<string>
            {
                Row("Real Estate Company", "F1", company: "Sample Realty LLC"),
                Row("Real Estate Branch Office", "B1", company: "Sample Realty Branch", employer: "F1", employerName: "Sample Realty LLC"),
                Row("Real Estate Broker", "Broker1", first: "Casey", last: "Broker", expires: "2/3/2027"),
                Row("Real Estate Salesperson", "S1", first: "Taylor", last: "Agent", status: "PENDING",
                    employer: "F1", employerName: "Sample Realty LLC", firstIssued: "2/3/2001",
                    issued: "2/3/2025", expires: "2/3/2027"),
                Row("Real Estate Salesperson", "S1", first: "Taylor", last: "Agent", status: "PENDING",
                    employer: "F1", employerName: "Sample Realty LLC", firstIssued: "2/3/2001",
                    issued: "2/3/2025", expires: "2/3/2027"),
                Row("Real Estate Salesperson", "S2", first: "Alex", last: "Changed", status: "ACTIVE"),
                Row("Real Estate Salesperson", "S2", first: "Alex", last: "Changed", status: "INACTIVE")
            };
            File.WriteAllText(archive.Path(OhioBulkImportService.FileName),
                string.Join(',', OhioBulkImportService.Headers.Select(Escape)) + "\n" + string.Join('\n', rows) + "\n",
                new UTF8Encoding(false));
            archive.WriteManifest();
            return archive;
        }

        private static string Row(string type, string number, string first = "", string last = "", string company = "",
            string status = "ACTIVE", string employer = "", string employerName = "", string firstIssued = "",
            string issued = "", string expires = "")
        {
            var fields = new string[OhioBulkImportService.RecordColumns];
            Array.Fill(fields, "");
            fields[1] = first;
            fields[3] = last;
            fields[5] = company;
            fields[6] = number;
            fields[14] = type;
            fields[15] = status;
            fields[16] = firstIssued;
            fields[17] = expires;
            fields[19] = issued;
            fields[20] = "123 Main Street, Columbus, OH 43000";
            fields[21] = employer;
            fields[22] = employerName;
            return string.Join(',', fields.Select(Escape));
        }

        private static string Escape(string value) =>
            value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r')
                ? "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\""
                : value;

        private void WriteManifest()
        {
            var bytes = File.ReadAllBytes(Path(OhioBulkImportService.FileName));
            var manifest = new[]
            {
                new FloridaBulkManifestEntry(OhioBulkImportService.FileName, 7, bytes.LongLength,
                    Convert.ToHexString(SHA256.HashData(bytes)), OhioBulkImportService.SourcePage,
                    DateTimeOffset.UtcNow, "official HTTP download", new() { ["27"] = 7 })
            };
            File.WriteAllText(Path("manifest.json"), JsonSerializer.Serialize(manifest));
        }

        public void Dispose()
        {
            if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
        }
    }
}
