using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lms.Application.Data;
using Lms.Application.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Lms.Application.Tests.Services;

public sealed class ArkansasArecBulkImportServiceTests
{
    [Fact]
    public async Task ImportArchive_PreservesPublishedStatusesAndDeduplicatesExactRowsIdempotently()
    {
        var broker = new
        {
            license_num = "PB00000001",
            fullname = "EXAMPLE BROKER",
            status = "Active",
            expiration_date = "2027-12-31",
            company = "EXAMPLE REALTY LLC",
            address1 = "1 MAIN ST",
            city = "LITTLE ROCK",
            zip = "72201",
            accrued_ce = "7",
            is_ce_filed = "Yes"
        };
        using var archive = Archive.Create(
            broker,
            new
            {
                license_num = "IB00000002",
                fullname = "EXAMPLE INSTRUCTOR",
                status = "Inactive",
                expiration_date = "2028-01-31",
                company = "",
                address1 = "",
                city = "",
                zip = "",
                accrued_ce = "0",
                is_ce_filed = "No"
            },
            new
            {
                license_num = "SA00000003",
                fullname = "EXAMPLE SALESPERSON",
                status = "Expired",
                expiration_date = "2025-12-31",
                company = "",
                address1 = "",
                city = "",
                zip = "",
                accrued_ce = "0",
                is_ce_filed = "No"
            },
            new
            {
                license_num = "TB00000004",
                fullname = "EXAMPLE VOID LICENSEE",
                status = "Void",
                expiration_date = "",
                company = "",
                address1 = "",
                city = "",
                zip = "",
                accrued_ce = "0",
                is_ce_filed = "No"
            },
            broker);
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var importer = new ArkansasArecBulkImportService(db);

        var id = await importer.ImportArchiveAsync(archive.Root);

        Assert.Equal(id, await importer.ImportArchiveAsync(archive.Root));
        var snapshot = await db.RegulatoryDataSnapshots.SingleAsync();
        Assert.Equal("Arkansas", snapshot.State);
        Assert.Equal(ArkansasArecBulkImportService.ParserVersion, snapshot.ParserVersion);
        Assert.Equal(4, await db.RegulatoryLicensees.CountAsync());
        var brokerRecord = await db.RegulatoryLicensees.SingleAsync(record => record.LicenseNumber == "PB00000001");
        Assert.Equal("Principal Broker", brokerRecord.LicenseType);
        Assert.Equal("PB", brokerRecord.SourceLicenseType);
        Assert.Equal("EXAMPLE REALTY LLC", brokerRecord.RelatedLicenseName);
        Assert.Equal("Company", brokerRecord.RelatedLicenseType);
        Assert.Equal("Inactive", (await db.RegulatoryLicensees.SingleAsync(record => record.LicenseNumber == "IB00000002")).LicenseStatus);
        var unclassified = await db.RegulatoryLicensees.SingleAsync(record => record.LicenseNumber == "IB00000002");
        Assert.Equal("Unclassified", unclassified.LicenseType);
        Assert.Equal("IB", unclassified.SourceLicenseType);
        Assert.Null(unclassified.LicenseLevel);
        Assert.Equal("Expired", (await db.RegulatoryLicensees.SingleAsync(record => record.LicenseNumber == "SA00000003")).LicenseStatus);
        var voidLicense = await db.RegulatoryLicensees.SingleAsync(record => record.LicenseNumber == "TB00000004");
        Assert.Equal("Void", voidLicense.LicenseStatus);
        Assert.Null(voidLicense.LicenseRenewalDate);
        Assert.True(RegulatoryRoster.HasBulkProvider("Arkansas"));
        Assert.Equal(ArkansasArecBulkImportService.ParserVersion, RegulatoryRoster.BulkParser("Arkansas"));
    }

    [Fact]
    public async Task ImportArchive_BuildsPrincipalBrokerFirmsAndLinksLicenseesIdempotently()
    {
        static object Row(string number, string name, string company, string? pbroker) => new
        {
            license_num = number, fullname = name, status = "Active", expiration_date = "2027-12-31",
            company, address1 = "1 MAIN ST", city = "LITTLE ROCK", zip = "72201", accrued_ce = "7", is_ce_filed = "Yes",
            detail = new
            {
                license_num = number, fullname = name, company, address1 = "1 MAIN ST", address2 = "STE 2",
                city = "LITTLE ROCK", state = "AR", zip = "72201", pbroker,
                retrievedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-1), responseSha256 = new string('A', 64)
            }
        };
        using var archive = Archive.Create(
            Row("PB00000001", "PRINCIPAL ONE", "ACME REALTY", "PB00000001"),
            Row("SA00000002", "SALES TWO", "ACME REALTY", "PB00000001"),
            Row("AB00000003", "ASSOCIATE THREE", "ACME REALTY", "PB00000001"),
            Row("SA00000004", "SALES FOUR", "ACME REALTY", ""),
            Row("SA00000005", "SALES FIVE", "UNKNOWN REALTY", "PB00000099"));
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var importer = new ArkansasArecBulkImportService(db);

        var id = await importer.ImportArchiveAsync(archive.Root);

        Assert.Equal(id, await importer.ImportArchiveAsync(archive.Root));
        var firm = await db.RegulatoryFirms.SingleAsync();
        Assert.Equal("PB00000001", firm.LicenseNumber);
        Assert.Equal("ACME REALTY", firm.LegalName);
        Assert.Equal("PRINCIPAL ONE", firm.QualifyingBrokerName);
        Assert.Equal("1 MAIN ST, STE 2, LITTLE ROCK, AR 72201", firm.Address);
        var links = await db.RegulatoryFirmLicenseeAffiliations.Include(link => link.Licensee).ToListAsync();
        Assert.Equal(["AB00000003", "PB00000001", "SA00000002", "SA00000004"],
            links.Select(link => link.Licensee!.LicenseNumber).Order().ToArray());
        Assert.All(links, link => Assert.Equal(firm.Id, link.FirmId));
        var brokerLink = Assert.Single(links, link => link.IsBrokerInCharge);
        Assert.Equal("PB00000001", brokerLink.Licensee!.LicenseNumber);
        Assert.Equal("PRINCIPAL ONE", brokerLink.BrokerInChargeName);
        Assert.Contains("1 firms", (await db.RegulatoryDataSnapshots.SingleAsync()).SourceName);
    }

    [Fact]
    public void CheckFile_RejectsConflictingDuplicateLicenses()
    {
        using var archive = Archive.Create(
            new
            {
                license_num = "PB00000001",
                fullname = "FIRST PERSON",
                status = "Active",
                expiration_date = "2027-12-31",
                company = "",
                address1 = "",
                city = "",
                zip = "",
                accrued_ce = "7",
                is_ce_filed = "Yes"
            },
            new
            {
                license_num = "PB00000001",
                fullname = "SECOND PERSON",
                status = "Active",
                expiration_date = "2027-12-31",
                company = "",
                address1 = "",
                city = "",
                zip = "",
                accrued_ce = "7",
                is_ce_filed = "Yes"
            });

        Assert.Throws<InvalidDataException>(() => ArkansasArecBulkImportService.CheckFile(archive.FilePath));
    }

    private sealed class Archive : IDisposable
    {
        private Archive(string root) => Root = root;
        public string Root { get; }
        public string FilePath => Path.Combine(Root, ArkansasArecBulkImportService.FileName);

        public static Archive Create(params object[] records)
        {
            var archive = new Archive(Path.Combine(Path.GetTempPath(), $"arkansas-arec-test-{Guid.NewGuid():N}"));
            Directory.CreateDirectory(archive.Root);
            var json = JsonSerializer.Serialize(new
            {
                source = ArkansasArecBulkImportService.SourcePage,
                recordsTotal = records.Length,
                recordsFiltered = records.Length,
                records
            });
            var bytes = new UTF8Encoding(false).GetBytes(json);
            File.WriteAllBytes(archive.FilePath, bytes);
            var manifest = new[]
            {
                new FloridaBulkManifestEntry(ArkansasArecBulkImportService.FileName, records.Length, bytes.Length,
                    Convert.ToHexString(SHA256.HashData(bytes)), ArkansasArecBulkImportService.SourcePage,
                    DateTimeOffset.UtcNow, "manual", new() { ["10"] = records.Length })
            };
            File.WriteAllText(Path.Combine(archive.Root, "manifest.json"), JsonSerializer.Serialize(manifest));
            return archive;
        }

        public void Dispose()
        {
            if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
        }
    }
}
