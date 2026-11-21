using Lms.Application.Data;
using Lms.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Lms.Application.Services;

internal static class NewMexicoRosterQueries
{
    public static Task<bool> IsIncrementalAsync(ApplicationDbContext db, Guid snapshotId, CancellationToken ct = default) =>
        db.NewMexicoRosterSnapshots.AsNoTracking().AnyAsync(row => row.SnapshotId == snapshotId, ct);

    public static IQueryable<RegulatoryLicensee> Licensees(ApplicationDbContext db, Guid snapshotId, bool incremental) =>
        incremental
            ? db.RegulatoryLicensees.Where(row => db.NewMexicoRosterLicensees.Any(member =>
                member.SnapshotId == snapshotId && member.LicenseeId == row.Id))
            : db.RegulatoryLicensees.Where(row => row.SnapshotId == snapshotId);

    public static IQueryable<RegulatoryFirm> Firms(ApplicationDbContext db, Guid snapshotId, bool incremental) =>
        incremental
            ? db.RegulatoryFirms.Where(row => db.NewMexicoRosterFirms.Any(member =>
                member.SnapshotId == snapshotId && member.FirmId == row.Id))
            : db.RegulatoryFirms.Where(row => row.SnapshotId == snapshotId);
}
