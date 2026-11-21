using System.Security.Cryptography;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Lms.Application.Data;
using Lms.Application.Services;
using Lms.Domain.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Lms.Application.Tests.Services;

public sealed class SouthDakotaSdrecBulkImportServiceTests
{
    [Theory]
    [InlineData("Broker Associate (additional)", "Broker Associate", true)]
    [InlineData("Property Manager (additional)", "Property Manager", true)]
    [InlineData("Reg. Home Inspector", "Reg. Home Inspector", false)]
    [InlineData("Lic. Home Inspector", "Lic. Home Inspector", false)]
    public void PublishedOfficeSuffixesAndInspectorLabelAreRecognized(string published, string normalized, bool realEstate)
    {
        var parsed = SouthDakotaSdrecBulkImportService.ParseRow(Row(1, published));
        Assert.Equal(published, parsed.Type);
        Assert.Equal(normalized, SouthDakotaSdrecBulkImportService.CredentialType(parsed.Type));
        Assert.Equal(realEstate, SouthDakotaSdrecBulkImportService.IsRealEstate(parsed.Type));
    }

    [Fact]
    public async Task ReimportingAnOlderApprovedArchiveCannotBypassFirmLossReview()
    {
        using var archive = Archive.Create([Row(1)]);
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        await db.Database.EnsureCreatedAsync();
        var service = new SouthDakotaSdrecBulkImportService(db);
        var old = new SouthDakotaFirmCitySupplement(DateTimeOffset.Parse("2026-11-06T23:25:46Z"),
            ["Pierre"], ["Sioux Falls"], [FirmEvidence("500")]);
        var oldId = await service.ImportArchiveAsync(archive.Root, firmCities: old);
        var current = await service.ImportArchiveAsync(archive.Root, firmCities: old with
        {
            Rows = [FirmEvidence("500"), FirmEvidence("600")]
        });
        Assert.Equal(oldId, await service.ImportArchiveAsync(archive.Root, firmCities: old));
        Assert.Equal(RegulatorySnapshotStatuses.PendingReview,
            (await db.RegulatoryDataSnapshots.SingleAsync(s => s.Id == oldId)).Status);
        Assert.Equal(current, (await RegulatoryRoster.Published(db.RegulatoryDataSnapshots
            .Where(s => s.State == "South Dakota")).FirstAsync()).Id);
    }

    [Fact]
    public async Task LosingAnyPreviouslyPublishedFirmHoldsReplacementWithoutChangingPublishedRoster()
    {
        using var archive = Archive.Create([Row(1), Row(2)]);
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        await db.Database.EnsureCreatedAsync();
        var service = new SouthDakotaSdrecBulkImportService(db);
        var baseline = new SouthDakotaFirmCitySupplement(DateTimeOffset.Parse("2026-11-06T23:25:46Z"),
            ["Pierre"], ["Sioux Falls"], [FirmEvidence("500"), FirmEvidence("600")]);
        var publishedId = await service.ImportArchiveAsync(archive.Root, firmCities: baseline);
        // Even a same-count replacement cannot silently lose known licenses when cities fail.
        var replacement = baseline with { Rows = [FirmEvidence("500"), FirmEvidence("700")] };
        var heldId = await service.ImportArchiveAsync(archive.Root, firmCities: replacement);
        Assert.NotEqual(publishedId, heldId);
        Assert.Equal(RegulatorySnapshotStatuses.PendingReview,
            (await db.RegulatoryDataSnapshots.SingleAsync(s => s.Id == heldId)).Status);
        Assert.Equal(publishedId, (await RegulatoryRoster.Published(db.RegulatoryDataSnapshots
            .Where(s => s.State == "South Dakota")).SingleAsync()).Id);
        Assert.Equal(2, await db.RegulatoryFirms.CountAsync(r => r.SnapshotId == publishedId));
        Assert.Equal(heldId, await service.ImportArchiveAsync(archive.Root, firmCities: replacement));
        Assert.Equal(publishedId, await service.ImportArchiveAsync(archive.Root));
        Assert.False(await db.RegulatoryFirmLicenseeAffiliations.AnyAsync());
    }

    [Fact]
    public async Task ImportPreservesAllEvidenceCollapsesAdditionalOfficesAndDoesNotInventFirmsOrExpiry()
    {
        using var archive = Archive.Create([Row(1, "Broker"), Row(1, "Broker (additional)", "Other Office"),
            Row(2), Row(3, "Home Inspector"), Row(4, "Property Manager"), Row(5, "Res. Rental Agent"),
            Row(6, "Salesperson"), Row(7, "Timeshare Agent"), Row(8, "Auctioneer")]);
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        await db.Database.EnsureCreatedAsync();
        await RegulatoryLicenseeNameIndex.EnsureAsync(db);
        var service = new SouthDakotaSdrecBulkImportService(db);
        var id = await service.ImportArchiveAsync(archive.Root);
        Assert.Equal(id, await service.ImportArchiveAsync(archive.Root));
        Assert.Equal(9, await db.RegulatorySourceRecords.CountAsync());
        Assert.Equal(7, await db.RegulatoryLicensees.CountAsync());
        Assert.False(await db.RegulatoryFirms.AnyAsync());
        Assert.False(await db.RegulatoryFirmLicenseeAffiliations.AnyAsync());
        Assert.False(await db.RegulatoryFirmLocations.AnyAsync());
        Assert.False(await db.RegulatoryLicensees.AnyAsync(r => r.LicenseType == "Home Inspector"));
        Assert.Equal(2, await db.RegulatorySourceRecords.CountAsync(r => r.LicenseNumber == "1"));
        Assert.Contains("source_html", (await db.RegulatorySourceRecords.FirstAsync()).SourceRecordJson);
        Assert.All(await db.RegulatoryLicensees.ToListAsync(), person =>
        {
            Assert.Null(person.LicenseRenewalDate);
            Assert.Equal(new DateOnly(2020, 1, 2), person.LicenseIssuedDate);
        });
        var stats = await new RegulatoryStatisticsService(db).GetAsync("South Dakota", bulkOnly: true);
        Assert.Null(stats.Baseline);
        Assert.Equal(7, stats.Professions.Sum(r => r.Collected));
    }

    [Theory]
    [InlineData("missing-page")]
    [InlineData("page-index")]
    [InlineData("count")]
    [InlineData("schema")]
    [InlineData("number")]
    [InlineData("type")]
    [InlineData("date")]
    public void CaptureRejectsIncompleteOrInvalidSource(string change)
    {
        using var archive = Archive.Create(Enumerable.Range(1, 26).Select(i => Row(i)).ToArray());
        var path = Path.Combine(archive.Root, SouthDakotaSdrecBulkImportService.FileName);
        var capture = JsonSerializer.Deserialize<SouthDakotaSdrecCapture>(File.ReadAllText(path))!;
        var pages = capture.Pages;
        capture = change switch
        {
            "missing-page" => capture with { Pages = pages.Take(1).ToArray() },
            "page-index" => capture with { Pages = [pages[0], pages[1] with { Index = 0 }] },
            "count" => capture with { TotalRows = 27 },
            _ => capture
        };
        if (change is "schema" or "number" or "type" or "date")
            capture.Pages[0].RowsHtml[0] = change switch
            {
                "schema" => "<tr><td>1</td></tr>",
                "number" => Row(1).Replace("<td>1</td>", "<td>not-a-number</td>", StringComparison.Ordinal),
                "type" => Row(1).Replace("Broker Associate", "Unknown Type", StringComparison.Ordinal),
                _ => Row(1).Replace("1/2/2020", "2/30/2020", StringComparison.Ordinal)
            };
        File.WriteAllText(path, JsonSerializer.Serialize(capture));
        Assert.Throws<InvalidDataException>(() => SouthDakotaSdrecBulkImportService.ReadCapture(path));
    }

    [Fact]
    public async Task ConflictsRemainEvidenceAndDoNotPreventOtherCredentialsFromImporting()
    {
        using var archive = Archive.Create([Row(1), Row(1).Replace("Person 1", "Other Person", StringComparison.Ordinal), Row(2)]);
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        await db.Database.EnsureCreatedAsync();
        var service = new SouthDakotaSdrecBulkImportService(db);
        await service.ImportArchiveAsync(archive.Root);
        Assert.Equal(3, await db.RegulatorySourceRecords.CountAsync());
        Assert.Equal("2", (await db.RegulatoryLicensees.SingleAsync()).LicenseNumber);
        Assert.Equal(2, await db.RegulatorySourceRecords.CountAsync(r => r.SourceRecordJson.Contains("Conflicting license identity")));
        Assert.Contains("1 conflicting identities", (await db.RegulatoryDataSnapshots.SingleAsync()).SourceName);
        var manifest = Path.Combine(archive.Root, "manifest.json");
        var entries = JsonSerializer.Deserialize<List<FloridaBulkManifestEntry>>(File.ReadAllText(manifest))!;
        File.WriteAllText(manifest, JsonSerializer.Serialize(new[] { entries[0] with { Sha256 = new string('0', 64) } }));
        await Assert.ThrowsAsync<InvalidDataException>(() => SouthDakotaSdrecBulkImportService.ValidateArchiveAsync(archive.Root));
    }

    [Fact]
    public async Task DuplicatesCollapseAndLatestObservedStatusWinsWithoutLosingEvidence()
    {
        using var archive = Archive.Create([Row(1), Row(1), Row(1).Replace("Active", "Inactive", StringComparison.Ordinal), Row(2)]);
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        await db.Database.EnsureCreatedAsync();
        var service = new SouthDakotaSdrecBulkImportService(db);
        var id = await service.ImportArchiveAsync(archive.Root);
        Assert.Equal(id, await service.ImportArchiveAsync(archive.Root));
        Assert.Equal(4, await db.RegulatorySourceRecords.CountAsync());
        Assert.Equal(2, await db.RegulatoryLicensees.CountAsync());
        Assert.Equal("Inactive", (await db.RegulatoryLicensees.SingleAsync(r => r.LicenseNumber == "1")).LicenseStatus);
    }

    [Fact]
    public void CaptureAcceptsDynamicTotalsAcrossTwoPassesButRejectsMissingPass()
    {
        using var archive = Archive.Create(Enumerable.Range(1, 26).Select(i => Row(i)).ToArray());
        var path = Path.Combine(archive.Root, SouthDakotaSdrecBulkImportService.FileName);
        var first = JsonSerializer.Deserialize<SouthDakotaSdrecCapture>(File.ReadAllText(path))!;
        SouthDakotaSdrecPage[] pages =
        [
            first.Pages[0],
            new(1, 27, 2, [Row(26), Row(27)]),
            new(0, 27, 2, first.Pages[0].RowsHtml, 2),
            new(1, 27, 2, [Row(26), Row(27)], 2)
        ];
        var capture = first with { TotalRows = 54, Pages = pages, Passes = 2 };
        File.WriteAllText(path, JsonSerializer.Serialize(capture));
        Assert.Equal(54, SouthDakotaSdrecBulkImportService.ReadCapture(path).TotalRows);
        File.WriteAllText(path, JsonSerializer.Serialize(capture with { Pages = pages.Take(2).ToArray(), TotalRows = 27 }));
        Assert.Throws<InvalidDataException>(() => SouthDakotaSdrecBulkImportService.ReadCapture(path));
    }

    [Fact]
    public async Task DecreaseRequiresReviewOnRetryAndCancellationRollsBack()
    {
        using var baseline = Archive.Create(Enumerable.Range(1, 20).Select(i => Row(i)).ToArray());
        using var smaller = Archive.Create(Enumerable.Range(1, 18).Select(i => Row(i)).ToArray());
        using var cancelled = Archive.Create([Row(999)]);
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        await db.Database.EnsureCreatedAsync();
        var service = new SouthDakotaSdrecBulkImportService(db);
        var publishedId = await service.ImportArchiveAsync(baseline.Root);
        var heldId = await service.ImportArchiveAsync(smaller.Root);
        Assert.Equal(heldId, await service.ImportArchiveAsync(smaller.Root));
        Assert.Equal(RegulatorySnapshotStatuses.PendingReview, (await db.RegulatoryDataSnapshots.SingleAsync(s => s.Id == heldId)).Status);
        Assert.Equal(publishedId, (await RegulatoryRoster.Published(db.RegulatoryDataSnapshots).FirstAsync()).Id);
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.ImportArchiveAsync(cancelled.Root, stop.Token, staged: _ => stop.Cancel()));
        Assert.Equal(2, await db.RegulatoryDataSnapshots.CountAsync());
        Assert.False(await db.RegulatoryLicensees.AnyAsync(r => r.LicenseNumber == "999"));
    }

    private static ApplicationDbContext CreateDb(SqliteConnection connection) =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
    private static string Row(int number, string type = "Broker Associate", string firm = "Published Office") =>
        $"<tr><td>{number}</td><td>Person {number}</td><td>{type}</td><td>Active</td><td>Pierre</td><td>SD</td><td>{firm}</td><td></td><td>{number}</td><td>2027</td><td>1/2/2020</td></tr>";

    [Fact]
    public async Task PartialCityFirmsPreserveIndividualsEvidenceAndFutureIndividualRefreshes()
    {
        using var archive = Archive.Create([Row(1), Row(2)]);
        using var refresh = Archive.Create([Row(1), Row(2), Row(3)]);
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        await db.Database.EnsureCreatedAsync();
        var service = new SouthDakotaSdrecBulkImportService(db);
        var original = await service.ImportArchiveAsync(archive.Root);
        var supplement = new SouthDakotaFirmCitySupplement(DateTimeOffset.Parse("2026-11-06T23:25:46Z"),
            ["Pierre"], ["Sioux Falls"],
            [FirmEvidence("500"), FirmEvidence("500"), FirmEvidence("600"),
                FirmEvidence("600", "Branch office"), FirmEvidence("0")]);
        var id = await service.ImportArchiveAsync(archive.Root, firmCities: supplement);
        Assert.NotEqual(original, id);
        Assert.Equal(id, await service.ImportArchiveAsync(archive.Root));
        Assert.Equal(2, await db.RegulatoryLicensees.CountAsync(r => r.SnapshotId == original));
        Assert.False(await db.RegulatoryFirms.AnyAsync(r => r.SnapshotId == original));
        Assert.Equal(2, await db.RegulatoryLicensees.CountAsync(r => r.SnapshotId == id));
        var firm = await db.RegulatoryFirms.SingleAsync(r => r.SnapshotId == id);
        Assert.Equal("500", firm.LicenseNumber);
        Assert.Equal(SouthDakotaFirmCitySupplement.UnpublishedStatus, firm.LicenseStatus);
        Assert.Null(firm.LicenseRenewalDate);
        Assert.Equal(new DateOnly(2020, 1, 2), firm.LicenseIssuedDate);
        Assert.Equal("1 Main St, Pierre, SD", firm.Address);
        Assert.Equal(8, await db.RegulatorySourceRecords.CountAsync(r => r.SnapshotId == id));
        Assert.False(await db.RegulatoryFirmLicenseeAffiliations.AnyAsync());
        Assert.False(await db.RegulatoryFirmLocations.AnyAsync());
        var refreshed = await service.ImportArchiveAsync(refresh.Root);
        Assert.Equal(3, await db.RegulatoryLicensees.CountAsync(r => r.SnapshotId == refreshed));
        Assert.Equal(1, await db.RegulatoryFirms.CountAsync(r => r.SnapshotId == refreshed));
        var metadata = await db.RegulatorySourceRecords.SingleAsync(r =>
            r.SnapshotId == refreshed && r.LicenseType == SouthDakotaFirmCitySupplement.MetadataType);
        var saved = JsonSerializer.Deserialize<SouthDakotaFirmCitySupplement>(metadata.SourceRecordJson)!;
        Assert.Equal(supplement.AcquiredAtUtc, saved.AcquiredAtUtc);
        Assert.Equal(supplement.FailedCities, saved.FailedCities);
        Assert.Equal(refreshed, await service.ImportArchiveAsync(refresh.Root));
        var stats = await new RegulatoryStatisticsService(db).GetAsync("South Dakota", bulkOnly: true);
        Assert.Equal(refreshed, stats.Incoming!.Id);
        Assert.Equal(3, stats.Professions.Where(r => r.Kind == "Licensees").Sum(r => r.Collected));
        Assert.Equal(1, stats.Professions.Where(r => r.Kind == "Firms / offices").Sum(r => r.Collected));
    }

    [Fact]
    public void CityArchiveVerifiesSinglePageResponsesAndRejectsTamperedEvidence()
    {
        var root = Path.Combine(Path.GetTempPath(), $"sd-city-fixture-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "cities", "0000"));
        try
        {
            static string SaveGzip(string path, string value)
            {
                var bytes = Encoding.UTF8.GetBytes(value);
                using var output = File.Create(path);
                using var gzip = new GZipStream(output, CompressionMode.Compress);
                gzip.Write(bytes);
                return Convert.ToHexString(SHA256.HashData(bytes));
            }
            var initial = "<select name=\"ctl00$ContentPlaceHolder1$ddlCity\"><option value=\"\"></option><option value=\"Pierre\">Pierre</option></select>";
            var hash = SaveGzip(Path.Combine(root, "initial-form.html.gz"), initial);
            File.WriteAllText(Path.Combine(root, "city-options.json"), JsonSerializer.Serialize(new
            {
                sourceUrl = SouthDakotaSdrecBulkImportService.FirmSourcePage,
                retrievedAtUtc = DateTimeOffset.UtcNow, cities = new[] { "Pierre" }, sha256 = hash
            }));
            var row = FirmEvidence("500").Html.Replace("<tr>", "<tr class=\"rgRow\">", StringComparison.Ordinal);
            var pageHash = SaveGzip(Path.Combine(root, "cities", "0000", "page-0000.html.gz"),
                row + "\"_currentPageIndex\":0");
            var capture = new
            {
                city = "Pierre", firmNameFilter = "", state = "Completed", finishedAtUtc = DateTimeOffset.UtcNow,
                pages = new[] { new { index = 0, reportedRows = 1, reportedPages = 1,
                    sha256 = pageHash, responseFile = "page-0000.html.gz",
                    retrievedAtUtc = DateTimeOffset.UtcNow, rowsHtml = new[] { row } } }
            };
            File.WriteAllText(Path.Combine(root, "cities", "0000", "capture.json"), JsonSerializer.Serialize(capture));
            var supplement = SouthDakotaFirmCitySupplement.ReadArchive(root);
            Assert.Single(supplement.ValidatedFirms());
            SaveGzip(Path.Combine(root, "cities", "0000", "page-0000.html.gz"), "changed source");
            Assert.Throws<InvalidDataException>(() => SouthDakotaFirmCitySupplement.ReadArchive(root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static SouthDakotaFirmCityEvidence FirmEvidence(string number, string name = "Published Firm") =>
        new("Pierre", 0, new string('a', 64),
            $"<tr><td>{number}</td><td>{name}</td><td>1 Main St</td><td>Pierre</td><td>SD</td><td></td><td>{number}</td><td>2027</td><td>1/2/2020</td></tr>",
            DateTimeOffset.Parse("2026-11-06T23:25:46Z"));
    private sealed class Archive : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), $"sd-import-test-{Guid.NewGuid():N}");
        public static Archive Create(string[] rows)
        {
            var archive = new Archive();
            Directory.CreateDirectory(archive.Root);
            var pages = rows.Chunk(25).Select((batch, index) =>
                new SouthDakotaSdrecPage(index, rows.Length, (rows.Length + 24) / 25, batch)).ToArray();
            var capture = new SouthDakotaSdrecCapture(SouthDakotaSdrecBulkImportService.SourcePage, DateTimeOffset.UtcNow, 25, rows.Length, pages);
            var path = Path.Combine(archive.Root, SouthDakotaSdrecBulkImportService.FileName);
            File.WriteAllText(path, JsonSerializer.Serialize(capture));
            var bytes = File.ReadAllBytes(path);
            var entry = new FloridaBulkManifestEntry(SouthDakotaSdrecBulkImportService.FileName, rows.Length, bytes.Length,
                Convert.ToHexString(SHA256.HashData(bytes)), SouthDakotaSdrecBulkImportService.SourcePage,
                DateTimeOffset.UtcNow, "synthetic fixture", new() { ["11"] = rows.Length });
            File.WriteAllText(Path.Combine(archive.Root, "manifest.json"), JsonSerializer.Serialize(new[] { entry }));
            return archive;
        }
        public void Dispose()
        {
            File.Delete(Path.Combine(Root, SouthDakotaSdrecBulkImportService.FileName));
            File.Delete(Path.Combine(Root, "manifest.json"));
            Directory.Delete(Root);
        }
    }
}
