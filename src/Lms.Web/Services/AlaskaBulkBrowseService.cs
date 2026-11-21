using Lms.Application.Data;
using Lms.Application.Services;
using Microsoft.EntityFrameworkCore;

namespace Lms.Web.Services;

public sealed record AlaskaBulkBrowseQuery(string Type = "", string NameOrLicense = "", string Status = "", int Page = 0);
public sealed record AlaskaBulkBrowseRow(string Number, string Name, string Type, string? Status, DateOnly? Expires);
public sealed record AlaskaBulkBrowseResult(Guid SnapshotId, int Total, int Page, IReadOnlyList<AlaskaBulkBrowseRow> Records);

public sealed class AlaskaBulkBrowseService(IServiceScopeFactory scopes)
{
    public const int PageSize = 50;
    public async Task<AlaskaBulkBrowseResult?> GetAsync(AlaskaBulkBrowseQuery filters, CancellationToken ct = default)
    {
        if (filters.Type is not ("" or "Broker" or "Associate Broker" or "Salesperson")
            || filters.NameOrLicense.Length > 100 || filters.Status.Length > 40 || filters.Page < 0)
            throw new ArgumentException("Invalid Alaska lookup filters.");
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var snapshotId = await RegulatoryRoster.Published(db.RegulatoryDataSnapshots.Where(row => row.State == "Alaska"))
            .Select(row => (Guid?)row.Id).FirstOrDefaultAsync(ct);
        if (snapshotId is null) return null;
        var query = db.RegulatoryLicensees.AsNoTracking().Where(row => row.SnapshotId == snapshotId);
        if (filters.Type.Length > 0) query = query.Where(row => row.LicenseType == filters.Type);
        if (filters.NameOrLicense.Trim().Length > 0)
        {
            var term = filters.NameOrLicense.Trim().ToUpperInvariant();
            query = query.Where(row => row.Name.ToUpper().Contains(term) || row.LicenseNumber.ToUpper().Contains(term));
        }
        if (filters.Status.Trim().Length > 0)
        {
            var status = filters.Status.Trim().ToUpperInvariant();
            query = query.Where(row => row.LicenseStatus != null && row.LicenseStatus.ToUpper() == status);
        }
        var total = await query.CountAsync(ct);
        var page = Math.Min(filters.Page, Math.Max(0, (total - 1) / PageSize));
        var records = await query.OrderBy(row => row.LicenseNumber).ThenBy(row => row.Id)
            .Skip(page * PageSize).Take(PageSize)
            .Select(row => new AlaskaBulkBrowseRow(row.LicenseNumber, row.Name, row.LicenseType ?? "",
                row.LicenseStatus, row.LicenseRenewalDate)).ToListAsync(ct);
        return new(snapshotId.Value, total, page, records);
    }
}
