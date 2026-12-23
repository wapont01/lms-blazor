using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lms.Application.Data;
using Lms.Application.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Lms.Application.Tests.Services;

public sealed class NewJerseyNjdobiBulkImportServiceTests
{
    [Fact]
    public async Task Import_PreservesDetailsAndLinksLicenseeToCapturedFirm()
    {
        using var archive = Archive.Create(
            """
            LicenseReference,Name,EmployeeReference,BusinessAddress,LicenseType,LicenseStatus,Partition,StatusDate,Expiration,FirstLicensed,EmployerName,EmployerReference,EmployerAddress,EmployerPhone,ProfileError
            0123294,NICHOLAS REAL ESTATE AGENCY II,0123294,"REALTY 2000 1624 MAIN AVE CLIFTON NJ 07011",REAL ESTATE COMPANY,ACTIVELY LICENSED,REALTY,08/08/2001,06/30/2027,08/08/2001,,,,"",
            7830103,"AARON,AGNES F",0123294,"REALTY 2000 1624 MAIN AVE CLIFTON NJ 07011",SALESPERSON,ACTIVELY LICENSED,AARON,01/29/2021,06/30/2027,08/08/2001,REALTY 2000,0123294,"REALTY 2000 1624 MAIN AVE CLIFTON NJ 07011",973-340-1526,
            """);
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();

        var id = await new NewJerseyNjdobiBulkImportService(db).ImportArchiveAsync(archive.Root);

        Assert.Equal(id, await new NewJerseyNjdobiBulkImportService(db).ImportArchiveAsync(archive.Root));
        var licensee = await db.RegulatoryLicensees.SingleAsync();
        Assert.Equal(new DateOnly(2001, 8, 8), licensee.OriginalLicenseDate);
        Assert.Equal(new DateOnly(2027, 6, 30), licensee.LicenseRenewalDate);
        var firm = await db.RegulatoryFirms.SingleAsync();
        var affiliation = await db.RegulatoryFirmLicenseeAffiliations.SingleAsync();
        Assert.Equal(firm.Id, affiliation.FirmId);
        Assert.Equal(licensee.Id, affiliation.LicenseeId);
        Assert.False(affiliation.IsBrokerInCharge);
    }

    [Fact]
    public async Task Import_ResultsOnlyCaptureKeepsUnknownDatesAndUsesPublishedEmployerReference()
    {
        using var archive = Archive.Create(
            """
            LicenseReference,Name,EmployeeReference,BusinessAddress,LicenseType,LicenseStatus,Partition,StatusDate,Expiration,FirstLicensed,EmployerName,EmployerReference,EmployerAddress,EmployerPhone,ProfileError
            0123294,NICHOLAS REAL ESTATE AGENCY II,0123294,"REALTY 2000 1624 MAIN AVE CLIFTON NJ 07011",REAL ESTATE COMPANY,ACTIVELY LICENSED,CO:A,,,,,,,,
            7830103,"AARON,AGNES F",0123294,"REALTY 2000 1624 MAIN AVE CLIFTON NJ 07011",SALESPERSON,ACTIVELY LICENSED,SP:A,,,,,,,,
            """);
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();

        await new NewJerseyNjdobiBulkImportService(db).ImportArchiveAsync(archive.Root);

        var licensee = await db.RegulatoryLicensees.SingleAsync();
        Assert.Null(licensee.OriginalLicenseDate);
        Assert.Null(licensee.LicenseIssuedDate);
        Assert.Null(licensee.LicenseRenewalDate);
        var affiliation = await db.RegulatoryFirmLicenseeAffiliations.SingleAsync();
        Assert.Equal(licensee.Id, affiliation.LicenseeId);
        Assert.Equal((await db.RegulatoryFirms.SingleAsync()).Id, affiliation.FirmId);
    }

    private sealed class Archive : IDisposable
    {
        public string Root { get; } =
            Path.Combine(Path.GetTempPath(), $"nj-import-test-{Guid.NewGuid():N}");

        public static Archive Create(string csv)
        {
            var archive = new Archive();
            Directory.CreateDirectory(archive.Root);
            var bytes = Encoding.UTF8.GetBytes(csv.TrimStart() + "\n");
            var file = Path.Combine(archive.Root, NewJerseyNjdobiBulkImportService.CaptureFileName);
            File.WriteAllBytes(file, bytes);
            var manifest = new[]
            {
                new FloridaBulkManifestEntry(
                    NewJerseyNjdobiBulkImportService.CaptureFileName, 2, bytes.Length,
                    Convert.ToHexString(SHA256.HashData(bytes)), NewJerseyNjdobiBulkImportService.SourceUrl,
                    DateTimeOffset.UtcNow, "test", new() { ["15"] = 2 })
            };
            File.WriteAllText(Path.Combine(archive.Root, "manifest.json"), JsonSerializer.Serialize(manifest));
            return archive;
        }

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
