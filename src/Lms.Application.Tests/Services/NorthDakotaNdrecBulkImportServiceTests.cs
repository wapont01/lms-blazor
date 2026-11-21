using System.Security.Cryptography;
using System.Text.Json;
using Lms.Application.Data;
using Lms.Application.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Lms.Application.Tests.Services;

public sealed class NorthDakotaNdrecBulkImportServiceTests
{
    [Fact]
    public async Task Import_PreservesOfficeRowsAndDistinctFirmRelationshipsIdempotently()
    {
        var first = Record(0);
        using var archive = Archive.Create(first,
            first with { Index = 1, City = "Rugby", Address = "2 Main St Rugby ND" },
            first with { Index = 2, FirmNumber = "81", Company = "Other Realty", AddressState = "MN" },
            Record(3) with { LicenseNumber = "100", LicenseType = "Salesperson", Status = "Inactive",
                FirmNumber = "", Company = "", IssuedDate = "", ExpirationDate = "" });
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var importer = new NorthDakotaNdrecBulkImportService(db);

        var id = await importer.ImportArchiveAsync(archive.Root);

        Assert.Equal(id, await importer.ImportArchiveAsync(archive.Root));
        Assert.Equal(2, await db.RegulatoryLicensees.CountAsync());
        Assert.Equal(2, await db.RegulatoryFirms.CountAsync());
        Assert.Equal(2, await db.RegulatoryFirmLicenseeAffiliations.CountAsync());
        Assert.Equal(4, await db.RegulatorySourceRecords.CountAsync());
        Assert.Equal(NorthDakotaNdrecBulkImportService.ParserVersion, (await db.RegulatoryDataSnapshots.SingleAsync()).ParserVersion);
        var broker = await db.RegulatoryLicensees.SingleAsync(r => r.LicenseNumber == "7065");
        Assert.Equal("Broker", broker.LicenseType);
        Assert.Equal(new DateOnly(2026, 12, 31), broker.LicenseRenewalDate);
        Assert.Null(broker.RelatedLicenseNumber);
        Assert.Null(broker.RelatedLicenseName);
        var inactive = await db.RegulatoryLicensees.SingleAsync(r => r.LicenseNumber == "100");
        Assert.Equal("Inactive", inactive.LicenseStatus);
        Assert.Null(inactive.LicenseRenewalDate);
        Assert.All(await db.RegulatoryFirms.ToListAsync(), f => { Assert.Null(f.LicenseStatus); Assert.Null(f.Address); });
        Assert.Empty(await db.RegulatoryFirmLocations.ToListAsync());
        Assert.Contains(await db.RegulatorySourceRecords.ToListAsync(), r => r.SourceRecordJson.Contains("Rugby"));
        Assert.True(RegulatoryRoster.HasBulkProvider("North Dakota"));
        Assert.Equal(NorthDakotaNdrecBulkImportService.ParserVersion, RegulatoryRoster.BulkParser("North Dakota"));
    }

    [Theory]
    [InlineData("01/02/2020")]
    [InlineData("1/2/2020")]
    [InlineData("01/2/2020")]
    [InlineData("1/02/2020")]
    public async Task Import_SingleFirmSetsRelatedLicenseWithoutDuplicatingOfficeAffiliations(string sourceDate)
    {
        using var archive = Archive.Create(Record(0) with { IssuedDate = sourceDate, ExpirationDate = sourceDate },
            Record(1) with { City = "Rugby", IssuedDate = sourceDate, ExpirationDate = sourceDate });
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();

        await new NorthDakotaNdrecBulkImportService(db).ImportArchiveAsync(archive.Root);

        var licensee = await db.RegulatoryLicensees.SingleAsync();
        Assert.Equal("80", licensee.RelatedLicenseNumber);
        Assert.Equal("Firm", licensee.RelatedLicenseType);
        Assert.Equal(new DateOnly(2020, 1, 2), licensee.LicenseIssuedDate);
        Assert.Equal(new DateOnly(2020, 1, 2), licensee.LicenseRenewalDate);
        Assert.Single(await db.RegulatoryFirmLicenseeAffiliations.ToListAsync());
    }

    [Theory]
    [InlineData("name")]
    [InlineData("status")]
    [InlineData("date")]
    public void CheckFile_RejectsConflictingLicenseDetails(string conflict)
    {
        var duplicate = conflict switch
        {
            "name" => Record(1) with { Name = "Another Person" },
            "status" => Record(1) with { Status = "Inactive" },
            _ => Record(1) with { ExpirationDate = "12/31/2025" }
        };
        using var archive = Archive.Create(Record(0), duplicate);
        Assert.Throws<InvalidDataException>(() => NorthDakotaNdrecBulkImportService.CheckFile(archive.Path));
    }

    [Theory]
    [InlineData("filtered")]
    [InlineData("count")]
    [InlineData("pages")]
    [InlineData("index")]
    [InlineData("detail")]
    [InlineData("date")]
    [InlineData("type")]
    [InlineData("null")]
    public void CheckFile_RejectsIncompleteOrInvalidCapture(string failure)
    {
        var capture = Capture(Record(0));
        capture = failure switch
        {
            "filtered" => capture with { SearchAddressState = "ND" },
            "count" => capture with { RecordsTotal = 2 },
            "pages" => capture with { PageCount = 2 },
            "index" => capture with { Records = [Record(1)] },
            "detail" => capture with { Records = [Record(0) with { DetailSha256 = "" }] },
            "date" => capture with { Records = [Record(0) with { ExpirationDate = "not-a-date" }] },
            "type" => capture with { Records = [Record(0) with { LicenseType = "Unknown" }] },
            _ => capture with { Records = [Record(0) with { FirmNumber = null! }] }
        };
        using var archive = Archive.Create(capture);
        Assert.Throws<InvalidDataException>(() => NorthDakotaNdrecBulkImportService.CheckFile(archive.Path));
    }

    [Fact]
    public async Task ValidateArchive_RejectsTamperedContent()
    {
        using var archive = Archive.Create(Record(0));
        await File.AppendAllTextAsync(archive.Path, " ");
        await Assert.ThrowsAsync<InvalidDataException>(() => NorthDakotaNdrecBulkImportService.ValidateArchiveAsync(archive.Root));
    }

    private static NorthDakotaNdrecRecord Record(int index) => new(index, "Zimmerman, Example", "Broker", "7065",
        "Brokers Realty", "80", "Minot", "ND", "Active", "01/02/2017", "12/31/2026",
        "1 Main St Minot ND", new string('A', 64));
    private static NorthDakotaNdrecCapture Capture(params NorthDakotaNdrecRecord[] records) =>
        new(NorthDakotaNdrecBulkImportService.SourcePage, DateTimeOffset.UtcNow, "%%", "", 20,
            (records.Length + 19) / 20, records.Length, records.ToList());

    private sealed class Archive : IDisposable
    {
        public string Root { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"ndrec-test-{Guid.NewGuid():N}");
        public string Path => System.IO.Path.Combine(Root, NorthDakotaNdrecBulkImportService.FileName);
        public static Archive Create(params NorthDakotaNdrecRecord[] records) => Create(Capture(records));
        public static Archive Create(NorthDakotaNdrecCapture capture)
        {
            var archive = new Archive();
            Directory.CreateDirectory(archive.Root);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(capture);
            File.WriteAllBytes(archive.Path, bytes);
            var manifest = new[] { new FloridaBulkManifestEntry(NorthDakotaNdrecBulkImportService.FileName,
                capture.RecordsTotal, bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)),
                NorthDakotaNdrecBulkImportService.SourcePage, DateTimeOffset.UtcNow, "manual",
                new() { ["13"] = capture.RecordsTotal }) };
            File.WriteAllText(System.IO.Path.Combine(archive.Root, "manifest.json"), JsonSerializer.Serialize(manifest));
            return archive;
        }
        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
