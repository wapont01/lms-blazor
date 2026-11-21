using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Lms.Application.Data;
using Lms.Application.Services;
using Lms.Domain.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Lms.Application.Tests.Services;

public sealed class TennesseeVerifyImportServiceTests
{
    [Fact]
    public async Task PublishesIndividualsFirstPreservesApprovedFirmsAndDoesNotDuplicateHistory()
    {
        using var archive = new Archive();
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        await db.Database.EnsureCreatedAsync();
        var old = new RegulatoryDataSnapshot
        {
            State = "Tennessee", SourceName = "Older sample", SourceUrl = TennesseeVerifyImportService.SourcePage,
            RetrievedAtUtc = DateTime.UtcNow.AddDays(-1), Status = RegulatorySnapshotStatuses.Approved
        };
        var firm = new RegulatoryFirm
        {
            SnapshotId = old.Id, State = "Tennessee", LicenseNumber = "123", LegalName = "Older Firm",
            LicenseStatus = "Active", Address = "Original address"
        };
        db.AddRange(old, firm, new RegulatoryLicensee
        {
            SnapshotId = old.Id, State = "Tennessee", LicenseNumber = "001", Name = "Older Name",
            LicenseType = "Affiliate Broker", LicenseStatus = "Active"
        });
        await db.SaveChangesAsync();
        var importer = new TennesseeVerifyImportService(db);
        var id = await importer.ImportAsync(archive.Root);
        Assert.Equal(id, await importer.ImportAsync(archive.Root));
        var person = await db.RegulatoryLicensees.SingleAsync(p => p.SnapshotId == id);
        Assert.Equal("001", person.LicenseNumber);
        Assert.Equal("SOURCE, INDIVIDUAL", person.Name);
        Assert.Equal("Affiliate Broker", person.LicenseType);
        Assert.Equal(TennesseeVerifyImportService.IndividualQueryType, person.SourceLicenseType);
        Assert.Equal(new DateOnly(2028, 1, 31), person.LicenseRenewalDate);
        Assert.Null(person.LicenseIssuedDate);
        Assert.Null(person.LicenseLevel);
        var inheritedFirm = await db.RegulatoryFirms.SingleAsync(f => f.SnapshotId == id);
        Assert.Equal(firm.Address, inheritedFirm.Address);
        Assert.Equal(2, await db.RegulatorySourceRecords.CountAsync(r => r.SnapshotId == id));
        Assert.False(await db.RegulatoryFirmLicenseeAffiliations.AnyAsync(a => a.SnapshotId == id));
        Assert.True(await db.RegulatoryFirms.AnyAsync(f => f.Id == firm.Id));
        var directory = new RegulatoryDirectoryService(db, new AuditLogService(db));
        Assert.Single(await directory.GetApprovedLicenseesAsync("Tennessee"));
        Assert.Single(await directory.GetApprovedLicenseesAsync());
        Assert.Single(await directory.GetCampaignFirmTargetsAsync("Tennessee"));
        Assert.Equal(id, (await directory.GetLatestApprovedSnapshotAsync("Tennessee"))!.Id);
    }

    [Theory]
    [InlineData("hash")]
    [InlineData("count")]
    [InlineData("filter")]
    [InlineData("offset")]
    [InlineData("path")]
    [InlineData("date")]
    [InlineData("duplicate")]
    [InlineData("type")]
    [InlineData("error")]
    [InlineData("stale")]
    [InlineData("name")]
    [InlineData("missing-page")]
    public async Task InvalidEvidenceCannotPublish(string failure)
    {
        using var archive = new Archive(failure);
        await Assert.ThrowsAsync<InvalidDataException>(() => TennesseeVerifyImportService.ValidateAsync(archive.Root));
    }

    [Fact]
    public async Task TenPercentIndividualLossIsHeldAndIdenticalRetryDoesNotReleaseIt()
    {
        using var archive = new Archive();
        archive.WriteSegment("individuals", TennesseeVerifyImportService.IndividualQueryType,
            "Affiliate Broker", "Individual", "001", "SOURCE, INDIVIDUAL", population: 9);
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        await db.Database.EnsureCreatedAsync();
        var old = new RegulatoryDataSnapshot
        {
            State = "Tennessee", SourceName = "Earlier complete query", SourceUrl = TennesseeVerifyImportService.SourcePage,
            ParserVersion = TennesseeVerifyImportService.ParserVersion,
            RetrievedAtUtc = DateTime.UtcNow.AddDays(-1), Status = RegulatorySnapshotStatuses.Approved
        };
        db.Add(old);
        db.AddRange(Enumerable.Range(1, 10).Select(n => new RegulatoryLicensee
        {
            SnapshotId = old.Id, State = "Tennessee", LicenseNumber = n.ToString(),
            Name = "Person " + n, LicenseType = "Affiliate Broker"
        }));
        await db.SaveChangesAsync();
        var importer = new TennesseeVerifyImportService(db);
        var id = await importer.ImportAsync(archive.Root);
        Assert.Equal(RegulatorySnapshotStatuses.PendingReview,
            (await db.RegulatoryDataSnapshots.SingleAsync(s => s.Id == id)).Status);
        Assert.Equal(id, await importer.ImportAsync(archive.Root));
        Assert.Equal(old.Id, (await new RegulatoryDirectoryService(db, new AuditLogService(db))
            .GetLatestApprovedSnapshotAsync("Tennessee"))!.Id);
    }

    [Fact]
    public async Task MissingSourceExpirationRemainsUnknown()
    {
        using var archive = new Archive("missing-date");
        var validated = await TennesseeVerifyImportService.ValidateAsync(archive.Root);
        Assert.Null(Assert.Single(validated.Rows).Renewal);
    }

    [Fact]
    public async Task MissingPreviouslyPublishedFirmHoldsReplacement()
    {
        using var archive = new Archive();
        archive.WriteSegment("firms", "Real Estate Firms", "Real Estate Firm", "Organization", "123", "SOURCE FIRM");
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        await db.Database.EnsureCreatedAsync();
        var old = new RegulatoryDataSnapshot
        {
            State = "Tennessee", SourceName = "Previous firm roster", SourceUrl = TennesseeVerifyImportService.SourcePage,
            RetrievedAtUtc = DateTime.UtcNow.AddDays(-1), Status = RegulatorySnapshotStatuses.Approved
        };
        db.AddRange(old, new RegulatoryFirm
        {
            SnapshotId = old.Id, State = "Tennessee", LicenseNumber = "999", LegalName = "Missing firm", LicenseStatus = "Active"
        });
        await db.SaveChangesAsync();
        var importer = new TennesseeVerifyImportService(db);
        var id = await importer.ImportAsync(archive.Root);
        var snapshot = await db.RegulatoryDataSnapshots.SingleAsync(s => s.Id == id);
        Assert.Equal(RegulatorySnapshotStatuses.PendingReview, snapshot.Status);
        Assert.Null(snapshot.ActivatedAtUtc);
        Assert.Equal(id, await importer.ImportAsync(archive.Root));
        Assert.Equal(old.Id, (await new RegulatoryDirectoryService(db, new AuditLogService(db))
            .GetLatestApprovedSnapshotAsync("Tennessee"))!.Id);
    }

    [Fact]
    public async Task FirmsRequireIndividualCaptureAndReplaceInheritedFirmsOnlyWhenCovered()
    {
        using var archive = new Archive();
        archive.WriteSegment("firms", "Real Estate Firms", "Real Estate Firm", "Organization", "123", "SOURCE FIRM");
        var validated = await TennesseeVerifyImportService.ValidateAsync(archive.Root);
        Assert.Equal(2, validated.Rows.Count);
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        await db.Database.EnsureCreatedAsync();
        var importer = new TennesseeVerifyImportService(db);
        var id = await importer.ImportAsync(archive.Root);
        Assert.Single(await db.RegulatoryLicensees.Where(p => p.SnapshotId == id).ToListAsync());
        Assert.Equal("SOURCE FIRM", (await db.RegulatoryFirms.SingleAsync(f => f.SnapshotId == id)).LegalName);
        Assert.Equal(2, await db.RegulatorySourceRecords.CountAsync(r => r.SnapshotId == id));
        Directory.Delete(Path.Combine(archive.Root, "individuals"), recursive: true);
        await Assert.ThrowsAsync<InvalidDataException>(() => TennesseeVerifyImportService.ValidateAsync(archive.Root));
    }

    private static ApplicationDbContext CreateDb(SqliteConnection connection) =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);

    [Fact]
    public async Task ZipAndDirectoryProduceTheSameSnapshotAndBulkImportIsIdempotent()
    {
        using var archive = new Archive();
        archive.WriteSegment("firms", "Real Estate Firms", "Real Estate Firm", "Organization", "123", "SOURCE FIRM");
        var folder = await TennesseeVerifyImportService.ValidateAsync(archive.Root);
        var zip = archive.CreateZip();
        var packaged = await TennesseeVerifyImportService.ValidateAsync(zip);
        Assert.Equal(folder.Hash, packaged.Hash);
        Assert.Equal(folder.Rows.Count, packaged.Rows.Count);
        await archive.WriteManifestAsync();
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        await db.Database.EnsureCreatedAsync();
        var importer = new TennesseeVerifyImportService(db);
        long staged = 0;
        var id = await importer.ImportBulkArchiveAsync(archive.Root, staged: count => staged = count);
        Assert.Equal(2, staged);
        Assert.Equal(id, await importer.ImportBulkArchiveAsync(archive.Root));
        Assert.Equal(id, await importer.ImportAsync(archive.Root));
        Assert.Single(await db.RegulatoryDataSnapshots.ToListAsync());
        Assert.Single(await db.RegulatoryLicensees.ToListAsync());
        Assert.Single(await db.RegulatoryFirms.ToListAsync());
        Assert.Empty(await db.RegulatoryFirmLicenseeAffiliations.ToListAsync());
        var stats = await new RegulatoryStatisticsService(db).GetAsync("Tennessee", bulkOnly: true);
        Assert.Equal(id, stats.Incoming!.Id);
        Assert.Null(stats.Baseline);
    }

    [Theory]
    [InlineData("../individuals/000000.json")]
    [InlineData("individuals\\000000.json")]
    [InlineData("individuals/000050.json")]
    [InlineData("unknown/verification.json")]
    [InlineData("individuals/000000.json")]
    public async Task ZipRejectsTraversalUnknownUnverifiedAndDuplicateEntries(string entry)
    {
        using var archive = new Archive();
        var zip = archive.CreateZip();
        using (var package = ZipFile.Open(zip, ZipArchiveMode.Update))
        {
            await using var stream = package.CreateEntry(entry).Open();
            await stream.WriteAsync(new byte[] { 1 });
        }
        await Assert.ThrowsAsync<InvalidDataException>(() => TennesseeVerifyImportService.ValidateAsync(zip));
    }

    [Theory]
    [InlineData("hash")]
    [InlineData("filter")]
    [InlineData("offset")]
    [InlineData("count")]
    [InlineData("missing-page")]
    public async Task ZipRetainsAllEvidenceValidation(string failure)
    {
        using var archive = new Archive(failure);
        var zip = archive.CreateZip();
        await Assert.ThrowsAsync<InvalidDataException>(() => TennesseeVerifyImportService.ValidateAsync(zip));
    }

    [Fact]
    public async Task PackagingValidatesEvidenceAndNeverOverwritesAnExistingPackage()
    {
        using var archive = new Archive();
        var expected = await TennesseeVerifyImportService.ValidateAsync(archive.Root);
        var path = await TennesseeVerifyImportService.PackageAsync(archive.Root);
        Assert.Equal(expected.Hash, (await TennesseeVerifyImportService.ValidateAsync(path)).Hash);
        var original = await File.ReadAllBytesAsync(path);
        await Assert.ThrowsAsync<IOException>(() => TennesseeVerifyImportService.PackageAsync(archive.Root));
        Assert.Equal(original, await File.ReadAllBytesAsync(path));
        Assert.Empty(Directory.GetFiles(archive.Root, "*.tmp"));
    }

    [Fact]
    public async Task BulkManifestRejectsAlteredZipAndIncorrectCounts()
    {
        using var archive = new Archive();
        archive.CreateZip();
        var entry = await archive.WriteManifestAsync();
        await File.WriteAllTextAsync(Path.Combine(archive.Root, "manifest.json"),
            JsonSerializer.Serialize(new[] { entry with { Rows = 2, Columns = new() { ["1"] = 2 } } }));
        await Assert.ThrowsAsync<InvalidDataException>(() => TennesseeVerifyImportService.ValidateBulkArchiveAsync(archive.Root));
        await archive.WriteManifestAsync();
        await File.AppendAllTextAsync(Path.Combine(archive.Root, TennesseeVerifyImportService.CaptureFileName), "altered");
        await Assert.ThrowsAsync<InvalidDataException>(() => TennesseeVerifyImportService.ValidateBulkArchiveAsync(archive.Root));
    }

    private sealed class Archive : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "tn-verify-" + Guid.NewGuid().ToString("N"));
        public Archive(string? failure = null) =>
            WriteSegment("individuals", TennesseeVerifyImportService.IndividualQueryType,
                "Affiliate Broker", "Individual", "001", "SOURCE, INDIVIDUAL", failure);

        public void WriteSegment(string segment, string queryType, string subtype, string entityType,
            string number, string name, string? failure = null, int population = 1)
        {
            var directory = Path.Combine(Root, segment);
            Directory.CreateDirectory(directory);
            var now = DateTime.UtcNow;
            var row = new TennesseeSearchRow("C123", failure == "name" ? "" : name, entityType,
                [new("License Details", [queryType, failure == "type" ? new string('x', 41) : subtype, number,
                    "Active", failure == "date" ? "99/99/2028" : "01/31/2028"])]);
            if (segment == "firms") row = row with { Id = "C456" };
            if (failure == "missing-date")
                row = row with { Details = [new("License Details", [queryType, subtype, number, "Active"])] };
            string[] filters = ["board:Real Estate", $"licenseType:{queryType}", "licenseStatus:Active"];
            if (failure == "filter") filters[2] = "licenseStatus:Expired";
            var count = failure == "duplicate" ? 2 : population;
            var rows = population == 1 ? new[] { row } : Enumerable.Range(1, population)
                .Select(n => row with
                {
                    Id = "C" + n,
                    Details = [new("License Details", [queryType, subtype, n.ToString(), "Active", "01/31/2028"])]
                }).ToArray();
            var response = new TennesseeSearchResponse(failure == "count" ? 100 : count, filters,
                failure == "duplicate" ? [row, row] : rows, JsonSerializer.SerializeToElement(new
                {
                    errors = failure == "error" ? new[] { "Source error" } : [],
                    genericErrors = Array.Empty<string>()
                }));
            var bytes = JsonSerializer.SerializeToUtf8Bytes(response);
            File.WriteAllBytes(Path.Combine(directory, "000000.json"), bytes);
            var page = new TennesseePage(failure == "path" ? "..\\000000.json" : "000000.json",
                failure == "offset" ? 50 : 0, count, count, queryType,
                failure == "hash" ? new string('0', 64) : Convert.ToHexString(SHA256.HashData(bytes)),
                bytes.Length, failure == "stale" ? now.AddDays(-2) : now, TennesseeVerifyImportService.SearchEndpoint);
            var verification = new TennesseeVerification("Tennessee", segment, TennesseeVerifyImportService.SourcePage,
                TennesseeVerifyImportService.SearchEndpoint, new()
                {
                    ["board"] = "Real Estate", ["licenseType"] = queryType, ["licenseStatus"] = "Active"
                }, now.AddMinutes(-1), now.AddSeconds(1), count, 1, count, count,
                failure == "missing-page" ? [] : [page]);
            File.WriteAllText(Path.Combine(directory, "verification.json"), JsonSerializer.Serialize(verification));
        }

        public string CreateZip()
        {
            var path = Path.Combine(Root, TennesseeVerifyImportService.CaptureFileName);
            using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
            foreach (var segment in Directory.GetDirectories(Root))
                foreach (var file in Directory.GetFiles(segment))
                    zip.CreateEntryFromFile(file, Path.GetFileName(segment) + "/" + Path.GetFileName(file));
            return path;
        }

        public async Task<FloridaBulkManifestEntry> WriteManifestAsync()
        {
            var path = Path.Combine(Root, TennesseeVerifyImportService.CaptureFileName);
            var rows = (await TennesseeVerifyImportService.ValidateAsync(path)).Rows.Count;
            await using var stream = File.OpenRead(path);
            var entry = new FloridaBulkManifestEntry(TennesseeVerifyImportService.CaptureFileName, rows,
                stream.Length, Convert.ToHexString(await SHA256.HashDataAsync(stream)),
                TennesseeVerifyImportService.SourcePage, DateTimeOffset.UtcNow, "Verified capture",
                new() { ["1"] = rows });
            await File.WriteAllTextAsync(Path.Combine(Root, "manifest.json"), JsonSerializer.Serialize(new[] { entry }));
            return entry;
        }

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
