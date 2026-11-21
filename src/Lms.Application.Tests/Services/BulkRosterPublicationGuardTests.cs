using Lms.Application.Data;
using Lms.Application.Services;
using Lms.Domain.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Lms.Application.Tests.Services;

public sealed class BulkRosterPublicationGuardTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CurrentRosterRerunStaysApprovedButPendingCannotUseThatExemption(bool approved)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        await db.Database.EnsureCreatedAsync();
        AddSnapshot(db, 100);
        var current = AddSnapshot(db, 80);
        current.Status = approved ? RegulatorySnapshotStatuses.Approved : RegulatorySnapshotStatuses.PendingReview;
        await db.SaveChangesAsync();
        await using var transaction = await db.Database.BeginTransactionAsync();

        await BulkRosterPublicationGuard.CommitAsync(db, transaction, current.Id, alreadyCurrent: true);

        Assert.Equal(approved ? RegulatorySnapshotStatuses.Approved : RegulatorySnapshotStatuses.PendingReview, current.Status);
        Assert.Equal(approved, current.ActivatedAtUtc.HasValue);
    }

    [Theory]
    [InlineData(100, 91, false)]
    [InlineData(100, 90, true)]
    [InlineData(100, 89, true)]
    [InlineData(100, 0, true)]
    [InlineData(100, 100, false)]
    [InlineData(100, 120, false)]
    [InlineData(11, 10, false)]
    [InlineData(11, 9, true)]
    [InlineData(0, 0, false)]
    public async Task CommitUsesExactTenPercentBoundaryBeforePublishing(int baselineCount, int incomingCount, bool held)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        await db.Database.EnsureCreatedAsync();
        var baseline = AddSnapshot(db, baselineCount);
        await db.SaveChangesAsync();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var incoming = AddSnapshot(db, incomingCount);
        await db.SaveChangesAsync();

        await BulkRosterPublicationGuard.CommitAsync(db, transaction, incoming.Id);

        Assert.Equal(held ? RegulatorySnapshotStatuses.PendingReview : RegulatorySnapshotStatuses.Approved, incoming.Status);
        Assert.Equal(held, incoming.ActivatedAtUtc is null);
        Assert.Equal(held ? baseline.Id : incoming.Id, (await RegulatoryRoster.Published(db.RegulatoryDataSnapshots).FirstAsync()).Id);
        Assert.Equal(incomingCount, await db.RegulatoryLicensees.CountAsync(r => r.SnapshotId == incoming.Id));
    }

    [Theory]
    [InlineData("North Dakota", "city-sample-v1")]
    [InlineData("North Dakota", "north-dakota-ndrec-directory-v0")]
    [InlineData("Minnesota", "north-dakota-ndrec-directory-v1")]
    public async Task SamplesOtherParsersAndOtherStatesCannotBeBaselines(string state, string parser)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        await db.Database.EnsureCreatedAsync();
        AddSnapshot(db, 100, state, parser);
        await db.SaveChangesAsync();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var incoming = AddSnapshot(db, 1);
        await db.SaveChangesAsync();

        await BulkRosterPublicationGuard.CommitAsync(db, transaction, incoming.Id);

        Assert.Equal(RegulatorySnapshotStatuses.Approved, incoming.Status);
    }

    [Fact]
    public async Task FirstCollectionAndLatestMatchingBaselineAreUsedRatherThanLargestHistoricalCount()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        await db.Database.EnsureCreatedAsync();
        var first = AddSnapshot(db, 200);
        await db.SaveChangesAsync();
        await using (var transaction = await db.Database.BeginTransactionAsync())
            await BulkRosterPublicationGuard.CommitAsync(db, transaction, first.Id);
        Assert.Equal(RegulatorySnapshotStatuses.Approved, first.Status);
        var latest = AddSnapshot(db, 100);
        await db.SaveChangesAsync();
        await using var nextTransaction = await db.Database.BeginTransactionAsync();
        var incoming = AddSnapshot(db, 95);
        await db.SaveChangesAsync();

        await BulkRosterPublicationGuard.CommitAsync(db, nextTransaction, incoming.Id);

        Assert.Equal(RegulatorySnapshotStatuses.Approved, incoming.Status);
        Assert.True(latest.ActivatedAtUtc > first.ActivatedAtUtc);
    }

    [Fact]
    public async Task HeldSnapshotStaysHeldOnRetryUntilAuditedHumanApprovalActivatesIt()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        await db.Database.EnsureCreatedAsync();
        var baseline = AddSnapshot(db, 100);
        await db.SaveChangesAsync();
        var incoming = AddSnapshot(db, 90);
        incoming.RetrievedAtUtc = DateTime.UtcNow.AddYears(-1);
        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            await db.SaveChangesAsync();
            await BulkRosterPublicationGuard.CommitAsync(db, transaction, incoming.Id);
        }
        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            incoming.ActivatedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync();
            await BulkRosterPublicationGuard.CommitAsync(db, transaction, incoming.Id);
        }
        Assert.Equal(RegulatorySnapshotStatuses.PendingReview, incoming.Status);
        Assert.Null(incoming.ActivatedAtUtc);
        Assert.Equal(baseline.Id, (await RegulatoryRoster.Published(db.RegulatoryDataSnapshots).FirstAsync()).Id);
        var comparison = await new RegulatoryStatisticsService(db).GetAsync("North Dakota", incoming.Id, bulkOnly: true);
        Assert.Equal(baseline.Id, comparison.Baseline!.Id);
        Assert.Equal(incoming.Id, comparison.Incoming!.Id);
        Assert.Contains(comparison.PendingSnapshots, snapshot => snapshot.Id == incoming.Id);
        var actorId = Guid.NewGuid();
        var service = new RegulatoryDirectoryService(db, new AuditLogService(db));

        Assert.True(await service.ApproveAsync(incoming.Id, actorId, "admin@example.test"));

        Assert.Equal(actorId, incoming.ReviewedByUserId);
        Assert.NotNull(incoming.ActivatedAtUtc);
        Assert.Equal(incoming.Id, (await RegulatoryRoster.Published(db.RegulatoryDataSnapshots).FirstAsync()).Id);
        Assert.Contains(await db.AuditLogs.ToListAsync(), log => log.Action == "regulatory-snapshot.approved" && log.TargetId == incoming.Id);
        await using (var transaction = await db.Database.BeginTransactionAsync())
            await BulkRosterPublicationGuard.CommitAsync(db, transaction, incoming.Id);
        Assert.Equal(RegulatorySnapshotStatuses.Approved, incoming.Status);
    }

    [Fact]
    public async Task NewMexicoDropGuardCountsSharedSnapshotMembers()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        await db.Database.EnsureCreatedAsync();
        var baseline = AddSnapshot(db, 10, "New Mexico", NewMexicoRldCapture.ParserVersion);
        await db.SaveChangesAsync();
        var incoming = AddSnapshot(db, 0, "New Mexico", NewMexicoRldCapture.ParserVersion);
        incoming.Status = RegulatorySnapshotStatuses.PendingReview;
        var ids = await db.RegulatoryLicensees.Where(row => row.SnapshotId == baseline.Id)
            .OrderBy(row => row.LicenseNumber).Select(row => row.Id).Take(9).ToListAsync();
        db.NewMexicoRosterSnapshots.Add(new() { SnapshotId = incoming.Id });
        db.NewMexicoRosterLicensees.AddRange(ids.Select(id => new NewMexicoRosterLicensee
            { SnapshotId = incoming.Id, LicenseeId = id }));
        await db.SaveChangesAsync();

        var review = await BulkRosterPublicationGuard.AssessAsync(db, incoming.Id);
        Assert.NotNull(review);
        Assert.Equal(10, review.BaselineLicensees);
        Assert.Equal(9, review.IncomingLicensees);
    }

    private static ApplicationDbContext CreateDb(SqliteConnection connection) =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);

    private static RegulatoryDataSnapshot AddSnapshot(ApplicationDbContext db, int count,
        string state = "North Dakota", string parser = NorthDakotaNdrecBulkImportService.ParserVersion)
    {
        var snapshot = new RegulatoryDataSnapshot
        {
            State = state, ParserVersion = parser, SourceName = "Test bulk roster",
            Status = RegulatorySnapshotStatuses.Approved, ActivatedAtUtc = DateTime.UtcNow,
            RetrievedAtUtc = DateTime.UtcNow
        };
        db.RegulatoryDataSnapshots.Add(snapshot);
        db.RegulatoryLicensees.AddRange(Enumerable.Range(1, count).Select(i => new RegulatoryLicensee
        {
            Snapshot = snapshot, State = state, LicenseNumber = i.ToString(), Name = $"Licensee {i}", LicenseType = "Salesperson"
        }));
        return snapshot;
    }
}
