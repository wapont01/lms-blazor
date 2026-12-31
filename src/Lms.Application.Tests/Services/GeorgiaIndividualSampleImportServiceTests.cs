using Lms.Application.Data;
using Lms.Application.Services;
using Lms.Domain.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Lms.Application.Tests.Services;

public sealed class GeorgiaIndividualSampleImportServiceTests
{
    private static string CaptureRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var path = Path.Combine(directory.FullName, "docs", "GEORGIA", "sample-20261107");
            if (Directory.Exists(path)) return path;
        }
        throw new DirectoryNotFoundException("Verified Georgia sample evidence is required.");
    }

    [Fact]
    public async Task VerifiedSamplePublishesTwoHundredIndividualsPreservesFirmsAndIsIdempotent()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var baseline = new RegulatoryDataSnapshot
        {
            State = "Georgia", SourceName = "Previous firms", SourceUrl = GeorgiaGrecFirmImportService.SourcePage,
            RetrievedAtUtc = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc), Status = RegulatorySnapshotStatuses.Approved
        };
        db.AddRange(baseline, new RegulatoryFirm { SnapshotId = baseline.Id, State = "Georgia",
            LicenseNumber = "00123", LegalName = "Reviewed firm", LicenseStatus = "ACTIVE", TradeName = "Original DBA" });
        await db.SaveChangesAsync();
        var importer = new GeorgiaIndividualSampleImportService(db);
        var id = await importer.ImportAsync(CaptureRoot());
        Assert.Equal(id, await importer.ImportAsync(CaptureRoot()));
        Assert.Equal(200, await db.RegulatoryLicensees.CountAsync(person => person.SnapshotId == id));
        Assert.Equal(150, await db.RegulatoryLicensees.CountAsync(person => person.SnapshotId == id && person.LicenseStatus == "ACTIVE"));
        Assert.Equal(3, await db.RegulatoryLicensees.CountAsync(person => person.SnapshotId == id && person.SourceLicenseType == "CAM"));
        var firm = await db.RegulatoryFirms.SingleAsync(firm => firm.SnapshotId == id);
        Assert.Equal("00123", firm.LicenseNumber);
        Assert.Equal("Original DBA", firm.TradeName);
        Assert.Equal(201, await db.RegulatorySourceRecords.CountAsync(row => row.SnapshotId == id));
        Assert.Equal(2, await db.RegulatoryDataSnapshots.CountAsync());
        Assert.Empty(await db.RegulatoryFirmLicenseeAffiliations.Where(row => row.SnapshotId == id).ToListAsync());
        Assert.Equal(id, (await RegulatoryRoster.Published(db.RegulatoryDataSnapshots).FirstAsync()).Id);
        Assert.Single(await new RegulatoryDirectoryService(db, new AuditLogService(db)).GetCampaignFirmTargetsAsync("Georgia"));
        var stats = await new RegulatoryStatisticsService(db).GetAsync("Georgia");
        Assert.Equal(id, stats.Baseline!.Id);
        Assert.Equal(201, stats.Professions.Sum(row => row.Current));
    }

    [Fact]
    public async Task ValidationHonorsCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            GeorgiaIndividualSampleImportService.ValidateAsync(CaptureRoot(), cancellation.Token));
    }
}
