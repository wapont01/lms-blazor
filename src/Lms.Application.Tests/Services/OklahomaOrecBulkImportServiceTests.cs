using System.Security.Cryptography;
using System.Text.Json;
using Lms.Application.Data;
using Lms.Application.Services;
using Lms.Domain.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Lms.Application.Tests.Services;

public sealed class OklahomaOrecBulkImportServiceTests
{
    [Fact]
    public async Task Import_MapsRecordsAndMergesRepeatedEmployerPlacesIntoOneAffiliation()
    {
        var facility = Facility("174404", "Erin Catron & Company LLC");
        var registrant = Registrant("211736") with
        {
            PlacesOfPractice =
            [
                Place("Erin Catron & Company LLC - LLC/Association - 174404 - 174404", "May-15-2026", "Sales Associate"),
                Place("Erin Catron & Company LLC - LLC/Association - 174404 - 174404", "Jul-28-2025", "Managing Broker"),
                Place("Unknown Firm - Corporation - 999999 - 999999", "Jan-01-2020", "")
            ]
        };
        using var archive = Archive.Create([registrant], [facility]);
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var importer = new OklahomaOrecBulkImportService(db);

        var id = await importer.ImportArchiveAsync(archive.Root);

        Assert.Equal(id, await importer.ImportArchiveAsync(archive.Root));
        var licensee = await db.RegulatoryLicensees.SingleAsync();
        Assert.Equal("Rawan Aamer", licensee.Name);
        Assert.Equal("Sales Associate", licensee.LicenseType);
        Assert.Equal(new DateOnly(2025, 7, 28), licensee.LicenseIssuedDate);
        Assert.Equal(new DateOnly(2029, 5, 31), licensee.LicenseRenewalDate);
        var firm = await db.RegulatoryFirms.SingleAsync();
        Assert.Equal("Expired", firm.LicenseStatus);
        var affiliation = await db.RegulatoryFirmLicenseeAffiliations.SingleAsync();
        Assert.Equal(firm.Id, affiliation.FirmId);
        Assert.Equal(new DateOnly(2025, 7, 28), affiliation.RelationshipEffectiveDate);
        Assert.True(affiliation.IsBrokerInCharge);
        Assert.Equal(2, await db.RegulatorySourceRecords.CountAsync());
        Assert.True(RegulatoryRoster.HasBulkProvider("Oklahoma"));
        Assert.Equal(OklahomaOrecBulkImportService.ParserVersion, RegulatoryRoster.BulkParser("Oklahoma"));
    }

    [Fact]
    public void ReadCapture_RequiresDeclaredDeferralForUnresolvedDetails()
    {
        var deferred = Registrant("300001") with { DetailError = "http 500" };
        using var undeclared = Archive.Create([deferred], [Facility("1", "F")]);
        Assert.Throws<InvalidDataException>(() => OklahomaOrecBulkImportService.ReadCapture(undeclared.Path));

        using var declared = Archive.Create([deferred], [Facility("1", "F")],
            [$"{OklahomaOrecBulkImportService.DeferredDetailPrefix}registrant 300001: http 500"]);
        Assert.Equal(2, OklahomaOrecBulkImportService.CheckFile(declared.Path));
    }

    [Fact]
    public async Task NamelessRegistrantIsRetainedAsDeferredEvidenceButNotAStagedLicensee()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var importer = new OklahomaOrecBulkImportService(db);
        var deferred = Registrant("300001") with
        {
            FirstName = null,
            MiddleName = null,
            LastName = null,
            OtherName = null,
            DetailError = "Registrant detail has no name."
        };
        using var archive = Archive.Create([deferred], [Facility("1", "F")],
            [$"{OklahomaOrecBulkImportService.DeferredDetailPrefix}registrant 300001: Registrant detail has no name."]);

        var snapshot = await importer.ImportArchiveAsync(archive.Root, CancellationToken.None);

        Assert.Empty(await db.RegulatoryLicensees.Where(row => row.SnapshotId == snapshot).ToListAsync());
        Assert.Single(await db.RegulatoryFirms.Where(row => row.SnapshotId == snapshot).ToListAsync());
        Assert.Equal(2, await db.RegulatorySourceRecords.CountAsync(row => row.SnapshotId == snapshot));
    }

    [Fact]
    public async Task DeferredRegistrantMayRetainBlankSourceLicenseNumber()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var importer = new OklahomaOrecBulkImportService(db);
        var deferred = Registrant("") with
        {
            Id = "source-only-id",
            DetailError = "Registrant detail has no registration number."
        };
        using var archive = Archive.Create([deferred], [Facility("1", "F")],
            [$"{OklahomaOrecBulkImportService.DeferredDetailPrefix}registrant : Registrant detail has no registration number."]);

        var snapshot = await importer.ImportArchiveAsync(archive.Root, CancellationToken.None);

        Assert.Empty(await db.RegulatoryLicensees.Where(row => row.SnapshotId == snapshot).ToListAsync());
        Assert.Equal(2, await db.RegulatorySourceRecords.CountAsync(row => row.SnapshotId == snapshot));
    }

    [Fact]
    public async Task NamelessFacilityIsRetainedAsDeferredEvidence()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var importer = new OklahomaOrecBulkImportService(db);
        var deferred = Facility("1", "unused") with
        {
            Name = null!,
            DetailError = "Facility detail is missing its name."
        };
        using var archive = Archive.Create([Registrant("300001")], [deferred],
            [$"{OklahomaOrecBulkImportService.DeferredDetailPrefix}facility 1: Facility detail is missing its name."]);

        var snapshot = await importer.ImportArchiveAsync(archive.Root, CancellationToken.None);

        Assert.Empty(await db.RegulatoryFirms.Where(row => row.SnapshotId == snapshot).ToListAsync());
        Assert.Equal(2, await db.RegulatorySourceRecords.CountAsync(row => row.SnapshotId == snapshot));
    }

    [Fact]
    public async Task DuplicateFacilityLicensesStageOnePreferredFirmAndRetainAllEvidence()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var importer = new OklahomaOrecBulkImportService(db);
        var closed = Facility("1", "Old Name") with { FacilityStatus = "Closed" };
        var active = Facility("1", "Current Name") with { Id = "fid-1-active", FacilityStatus = "Active" };
        using var archive = Archive.Create([Registrant("300001")], [closed, active]);

        var snapshot = await importer.ImportArchiveAsync(archive.Root, CancellationToken.None);

        var firm = await db.RegulatoryFirms.SingleAsync(row => row.SnapshotId == snapshot);
        Assert.Equal("Current Name", firm.LegalName);
        Assert.Equal("Active", firm.LicenseStatus);
        Assert.Equal(3, await db.RegulatorySourceRecords.CountAsync(row => row.SnapshotId == snapshot));
    }

    [Fact]
    public async Task DuplicateRegistrantLicensesStageOnePreferredLicenseeAndMergeAffiliations()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var importer = new OklahomaOrecBulkImportService(db);
        var inactive = Registrant("300001") with
        {
            LicenseStatus = "Inactive",
            PlacesOfPractice = Array.Empty<OklahomaPlaceOfPractice>()
        };
        var active = Registrant("300001") with
        {
            Id = "registrant-active",
            LicenseStatus = "Active",
            PlacesOfPractice = [Place("Firm - 1", "Jan-02-2024", "Sales Associate")]
        };
        using var archive = Archive.Create([inactive, active], [Facility("1", "F")]);

        var snapshot = await importer.ImportArchiveAsync(archive.Root, CancellationToken.None);

        var licensee = await db.RegulatoryLicensees.SingleAsync(row => row.SnapshotId == snapshot);
        Assert.Equal("Active", licensee.LicenseStatus);
        Assert.Single(await db.RegulatoryFirmLicenseeAffiliations
            .Where(row => row.SnapshotId == snapshot && row.LicenseeId == licensee.Id)
            .ToListAsync());
        Assert.Equal(3, await db.RegulatorySourceRecords.CountAsync(row => row.SnapshotId == snapshot));
    }

    [Fact]
    public async Task ExistingSnapshotRepairRebuildsCanonicalRowsWithoutDuplicatingSourceEvidence()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var importer = new OklahomaOrecBulkImportService(db);
        using var archive = Archive.Create([Registrant("300001")], [Facility("1", "F")]);
        var snapshot = await importer.ImportArchiveAsync(archive.Root, CancellationToken.None);
        db.RegulatoryLicensees.Add(new RegulatoryLicensee
        {
            SnapshotId = snapshot,
            State = "Oklahoma",
            LicenseNumber = "300001",
            Name = "Duplicate",
            LicenseType = "Sales Associate",
            LicenseStatus = "Inactive"
        });
        await db.SaveChangesAsync();

        var repaired = await importer.ImportArchiveAsync(archive.Root, CancellationToken.None);

        Assert.Equal(snapshot, repaired);
        Assert.Single(await db.RegulatoryLicensees.Where(row => row.SnapshotId == snapshot).ToListAsync());
        Assert.Equal(2, await db.RegulatorySourceRecords.CountAsync(row => row.SnapshotId == snapshot));
    }

    [Fact]
    public void ReadCapture_PreservesRegistrationDetailsWithNumericAndStringLicenseNumbers()
    {
        var registrant = Registrant("300001") with
        {
            RegistrationRecords =
            [
                JsonSerializer.Deserialize<JsonElement>(
                    """{"licenseNumber":134330,"additionalDetail":"retained"}"""),
                JsonSerializer.Deserialize<JsonElement>("""{"licenseNumber":"001234"}""")
            ]
        };
        using var archive = Archive.Create([registrant], [Facility("1", "F")]);

        var details = OklahomaOrecBulkImportService.ReadCapture(archive.Path).Registrants[0].RegistrationRecords;

        Assert.Equal(134330, details[0].GetProperty("licenseNumber").GetInt32());
        Assert.Equal("retained", details[0].GetProperty("additionalDetail").GetString());
        Assert.Equal("001234", details[1].GetProperty("licenseNumber").GetString());
    }

    [Theory]
    [InlineData("Erin Catron & Company LLC - LLC/Association - 174404 - 174404", "174404")]
    [InlineData("Solo Broker - Sole Proprietor - 88", "88")]
    [InlineData("No Number Here - Corporation - ABC", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void EmployerLicenseNumberIsTheTrailingNumericSegment(string? employerName, string? expected) =>
        Assert.Equal(expected, OklahomaOrecBulkImportService.EmployerLicenseNumber(employerName));

    [Theory]
    [InlineData("2025-07-28", 2025, 7, 28)]
    [InlineData("May-15-2026", 2026, 5, 15)]
    [InlineData("Jul-31-2012", 2012, 7, 31)]
    public void ParseDateHandlesBothRegistryFormats(string value, int year, int month, int day) =>
        Assert.Equal(new DateOnly(year, month, day), OklahomaOrecBulkImportService.ParseDate(value));

    [Fact]
    public void ParseDateRejectsBlankAndUnknownFormats()
    {
        Assert.Null(OklahomaOrecBulkImportService.ParseDate(""));
        Assert.Null(OklahomaOrecBulkImportService.ParseDate(null));
        Assert.Null(OklahomaOrecBulkImportService.ParseDate("07/28/2025"));
    }

    private static OklahomaRegistrant Registrant(string licenseNumber) => new(
        "id-" + licenseNumber, "Rawan", null, "Aamer", null, licenseNumber, "Sales Associate", "Active",
        "Tulsa", "2025-07-28", "2029-05-31", false, [], [Record("Active")], [Record("Active")],
        null, null, null, null);

    private static JsonElement Record(string status) => JsonSerializer.SerializeToElement(new
    {
        LicenseNumber = "211736", ClassOfRegistration = "Sales Associate", RegistrationStatus = status,
        EffectiveDate = "May-15-2026", InitialRegistrationDate = "Jul-28-2025", ExpiryDate = "May-31-2029"
    });

    private static OklahomaPlaceOfPractice Place(string employerName, string startDate, string position) =>
        new("", employerName, startDate, "", false, true, position, "", "", "5334 E 46th St", "Tulsa",
            "Oklahoma", "74135", false);

    private static OklahomaFacility Facility(string licenseNumber, string name) => new(
        "fid-" + licenseNumber, name, licenseNumber, "Lapsed", "LLC/Association", "2001-04-13", null,
        "Jul-31-2012", "Jane Manager", null, "5334 E 46th St", null, "Tulsa", "Oklahoma", "74135",
        "(918) 555-0100", null, null, "N/A", "Catron Homes", "", null);

    private sealed class Archive : IDisposable
    {
        public string Root { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"ok-import-test-{Guid.NewGuid():N}");
        public string Path => System.IO.Path.Combine(Root, OklahomaOrecBulkImportService.CaptureFileName);
        public static Archive Create(OklahomaRegistrant[] registrants, OklahomaFacility[] facilities,
            string[]? warnings = null)
        {
            var archive = new Archive();
            Directory.CreateDirectory(archive.Root);
            var capture = new OklahomaOrecCapture(OklahomaOrecBulkImportService.State,
                OklahomaOrecBulkImportService.ParserVersion, OklahomaOrecBulkImportService.SourceUrl,
                DateTime.UtcNow.ToString("O"), registrants, facilities,
                new()
                {
                    [OklahomaOrecBulkImportService.RegistrantsTotalKey] = registrants.Length,
                    [OklahomaOrecBulkImportService.FacilitiesTotalKey] = facilities.Length
                }, warnings ?? []);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(capture);
            File.WriteAllBytes(archive.Path, bytes);
            var manifest = new[] { new FloridaBulkManifestEntry(OklahomaOrecBulkImportService.CaptureFileName,
                registrants.Length + facilities.Length, bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)),
                OklahomaOrecBulkImportService.SourceUrl, DateTimeOffset.UtcNow, "manual",
                new() { ["1"] = registrants.Length + facilities.Length }) };
            File.WriteAllText(System.IO.Path.Combine(archive.Root, "manifest.json"), JsonSerializer.Serialize(manifest));
            return archive;
        }
        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
