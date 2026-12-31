using Lms.Application.Data;
using Lms.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Lms.Application.Services;

public sealed record BulkRosterDropReview(Guid BaselineSnapshotId, int BaselineLicensees, int IncomingLicensees,
    string? PartialScope = null)
{
    public string Message => PartialScope is not null
        ? $"Roster held for review: partial collection of selected license types only ({PartialScope}); licensees "
          + $"went from {BaselineLicensees:N0} to {IncomingLicensees:N0}. Unselected types are absent from this "
          + "snapshot, so approving it would drop them. The current roster is unchanged."
        : $"Roster held for review: licensees decreased from {BaselineLicensees:N0} to {IncomingLicensees:N0} "
        + $"({(BaselineLicensees - IncomingLicensees) * 100m / BaselineLicensees:F1}% decrease; threshold 10%). "
        + "The current roster is unchanged. Review and explicitly approve the pending snapshot to publish it.";
}

public static class BulkRosterPublicationGuard
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> PartialScopes =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Marks a state's running collection as limited to some license types so it is always held for review.</summary>
    public static void SetPartialScope(string state, string? description)
    {
        if (description is null) PartialScopes.TryRemove(state, out _);
        else PartialScopes[state] = description;
    }

    public static async Task<BulkRosterDropReview?> AssessAsync(ApplicationDbContext db, Guid snapshotId,
        CancellationToken ct = default)
    {
        var incoming = await db.RegulatoryDataSnapshots.AsNoTracking().SingleAsync(s => s.Id == snapshotId, ct);
        if (incoming.ParserVersion is null || !RegulatoryRoster.HasBulkProvider(incoming.State)
            || incoming.ParserVersion != RegulatoryRoster.BulkParser(incoming.State))
            return null;
        var baselineId = await RegulatoryRoster.Published(db.RegulatoryDataSnapshots.AsNoTracking()
                .Where(s => s.State == incoming.State && s.ParserVersion == incoming.ParserVersion && s.Id != snapshotId))
            .Select(s => (Guid?)s.Id).FirstOrDefaultAsync(ct);
        if (baselineId is null) return null;
        var baselineIncremental = await NewMexicoRosterQueries.IsIncrementalAsync(db, baselineId.Value, ct);
        var baselineCount = await NewMexicoRosterQueries.Licensees(db, baselineId.Value, baselineIncremental).CountAsync(ct);
        if (baselineCount == 0) return null;
        var incomingIncremental = await NewMexicoRosterQueries.IsIncrementalAsync(db, snapshotId, ct);
        var incomingCount = await NewMexicoRosterQueries.Licensees(db, snapshotId, incomingIncremental).CountAsync(ct);
        if (PartialScopes.TryGetValue(incoming.State, out var partial))
            return new(baselineId.Value, baselineCount, incomingCount, partial);
        return incomingCount * 100L <= baselineCount * 90L
            ? new(baselineId.Value, baselineCount, incomingCount) : null;
    }

    public static async Task CommitAsync(ApplicationDbContext db, IDbContextTransaction transaction,
        Guid snapshotId, CancellationToken ct = default, bool alreadyCurrent = false)
    {
        var tracked = db.ChangeTracker.Entries<RegulatoryDataSnapshot>().SingleOrDefault(e => e.Entity.Id == snapshotId);
        var snapshot = tracked?.Entity
            ?? await db.RegulatoryDataSnapshots.AsNoTracking().SingleAsync(s => s.Id == snapshotId, ct);
        // Only a human approval may release a previously held snapshot.
        if (snapshot.Status == RegulatorySnapshotStatuses.PendingReview
            || !alreadyCurrent && snapshot.ReviewedByUserId is null && await AssessAsync(db, snapshotId, ct) is not null)
        {
            if (tracked is null) db.Attach(snapshot);
            snapshot.Status = RegulatorySnapshotStatuses.PendingReview;
            snapshot.ActivatedAtUtc = null;
            snapshot.ReviewedAtUtc = null;
            snapshot.ReviewedByUserId = null;
            await db.SaveChangesAsync(ct);
            if (tracked is null) db.Entry(snapshot).State = EntityState.Detached;
        }
        await transaction.CommitAsync(ct);
    }
}
