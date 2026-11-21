using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lms.Application.Data;
using Lms.Application.Services;
using Lms.Domain.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Lms.Application.Tests.Services;

public sealed class GeorgiaGrecFirmImportServiceTests
{
    [Fact]
    public async Task PublishesActiveFirmsPreservesPeopleAndAllDbaEvidenceAndIsIdempotent()
    {
        using var archive = new Archive();
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        await db.Database.EnsureCreatedAsync();
        var old = new RegulatoryDataSnapshot
        {
            State = "Georgia", SourceName = "Older sample", SourceUrl = GeorgiaGrecFirmImportService.SourcePage,
            RetrievedAtUtc = DateTime.UtcNow.AddDays(-1), Status = RegulatorySnapshotStatuses.Approved
        };
        var person = new RegulatoryLicensee
        {
            SnapshotId = old.Id, State = "Georgia", LicenseNumber = "123", Name = "Reviewed Broker",
            LicenseIssuedDate = new(2000, 1, 2), LicenseStatus = "ACTIVE", LicenseType = "Broker"
        };
        db.AddRange(old, person, new RegulatoryFirm
        {
            SnapshotId = old.Id, State = "Georgia", LicenseNumber = "10", LegalName = "Firm LLC", LicenseStatus = "ACTIVE"
        });
        await db.SaveChangesAsync();
        var service = new GeorgiaGrecFirmImportService(db);
        var id = await service.ImportAsync(archive.Root);
        Assert.Equal(id, await service.ImportAsync(archive.Root));
        Assert.Equal(id, (await new RegulatoryDirectoryService(db, new AuditLogService(db))
            .GetLatestApprovedSnapshotAsync("Georgia"))!.Id);
        var firm = await db.RegulatoryFirms.SingleAsync(f => f.SnapshotId == id);
        Assert.Equal("10", firm.LicenseNumber);
        Assert.Null(firm.TradeName);
        Assert.Null(firm.Address);
        Assert.Null(firm.QualifyingBrokerName);
        Assert.Equal(new DateOnly(2028, 1, 31), firm.LicenseRenewalDate);
        Assert.Equal(4, await db.RegulatorySourceRecords.CountAsync(r => r.SnapshotId == id));
        Assert.Contains("DBA TWO", (await db.RegulatorySourceRecords
            .SingleAsync(r => r.SnapshotId == id && r.SourceRowNumber == 2)).SourceRecordJson);
        var inherited = await db.RegulatoryLicensees.SingleAsync(p => p.SnapshotId == id);
        Assert.Equal(person.Name, inherited.Name);
        Assert.Equal(person.LicenseIssuedDate, inherited.LicenseIssuedDate);
        Assert.True(await db.RegulatoryLicensees.AnyAsync(p => p.Id == person.Id));
        Assert.False(await db.RegulatoryFirmLicenseeAffiliations.AnyAsync(a => a.SnapshotId == id));
        var targets = await new RegulatoryDirectoryService(db, new AuditLogService(db)).GetCampaignFirmTargetsAsync("Georgia");
        Assert.Single(targets);
        Assert.Equal("Firm LLC", targets[0].FirmName);
    }

    [Theory]
    [InlineData("hash")]
    [InlineData("fields")]
    [InlineData("prefix")]
    [InlineData("headers")]
    [InlineData("missing-root")]
    [InlineData("saturated")]
    [InlineData("date")]
    public async Task InvalidCaptureCannotPublish(string failure)
    {
        using var archive = new Archive(failure);
        await Assert.ThrowsAsync<InvalidDataException>(() => GeorgiaGrecFirmImportService.ValidateAsync(archive.Root));
    }

    [Fact]
    public async Task ConflictsStayEvidenceOnlyAndLostFirmsHoldReplacement()
    {
        using var archive = new Archive("conflict");
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDb(connection);
        await db.Database.EnsureCreatedAsync();
        var baseline = new RegulatoryDataSnapshot
        {
            State = "Georgia", SourceName = "Earlier", SourceUrl = GeorgiaGrecFirmImportService.SourcePage,
            Status = RegulatorySnapshotStatuses.Approved, RetrievedAtUtc = DateTime.UtcNow.AddDays(-1)
        };
        db.AddRange(baseline, new RegulatoryFirm
        {
            SnapshotId = baseline.Id, State = "Georgia", LicenseNumber = "10", LegalName = "Firm LLC", LicenseStatus = "ACTIVE"
        });
        await db.SaveChangesAsync();
        var validated = await GeorgiaGrecFirmImportService.ValidateAsync(archive.Root);
        Assert.Equal(1, validated.Conflicts);
        var importer = new GeorgiaGrecFirmImportService(db);
        var id = await importer.ImportAsync(archive.Root);
        Assert.Equal(RegulatorySnapshotStatuses.PendingReview, (await db.RegulatoryDataSnapshots.SingleAsync(s => s.Id == id)).Status);
        Assert.Equal(id, await importer.ImportAsync(archive.Root));
        Assert.Equal(baseline.Id, (await new RegulatoryDirectoryService(db, new AuditLogService(db))
            .GetLatestApprovedSnapshotAsync("Georgia"))!.Id);
    }

    private static ApplicationDbContext CreateDb(SqliteConnection connection) =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);

    private sealed class Archive : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "ga-firms-" + Guid.NewGuid().ToString("N"));
        public Archive(string? failure = null)
        {
            Directory.CreateDirectory(Path.Combine(Root, "responses"));
            string[] Row(string number, string status, string dba) =>
                ["Firm LLC", "Atlanta", number, status, failure == "date" ? "99/99/2028" : "01/31/2028",
                    "", "", dba, "5", "123", "History"];
            var rows = new[] { Row("10", "ACTIVE", "DBA ONE"), Row("10", "ACTIVE", "DBA TWO"),
                Row("20", failure == "conflict" ? "ACTIVE" : "CLOSED", "") };
            if (failure == "conflict") rows[1][0] = "Different LLC";
            if (failure == "saturated") rows = Enumerable.Range(1, 50).Select(n => Row(n.ToString(), "ACTIVE", "")).ToArray();
            var headers = new[] { "Firm Name", "Firm Location", "License", "License Status", "Renewal Due Date",
                "Phone", "Email", "DBAName", "# of Active Agents", "Broker's License #", "History" };
            var html = "<table><thead><tr>" + string.Concat(headers.Select(h => "<th>" + h + "</th>")) + "</tr></thead><tbody>"
                + string.Concat(rows.Select(r => "<tr>" + string.Concat(r.Select(f => "<td>" + f + "</td>")) + "</tr>")) + "</tbody></table>";
            if (failure == "headers") html = html.Replace("Firm Location", "Changed");
            var bytes = Encoding.UTF8.GetBytes(html);
            var sha = Convert.ToHexString(SHA256.HashData(bytes));
            var prefix = failure == "prefix" ? "9" : failure == "missing-root" ? "1" : "";
            File.WriteAllBytes(Path.Combine(Root, "responses", prefix.Length == 0 ? "all.html" : prefix + ".html"), bytes);
            var now = DateTimeOffset.UtcNow;
            var query = new GeorgiaFirmQuery(prefix, now, failure == "hash" ? new string('0', 64) : sha,
                bytes.Length, GeorgiaGrecFirmImportService.SourcePage, new("Company", "RE-FM", prefix));
            var observations = rows.Select(r => new GeorgiaFirmObservation(prefix, now, sha, r.ToArray(),
                $"/Account/ViewHistoryCertification?pAuthorizationNumber={r[2]}&pAuthorizationType=BKFM")).ToArray();
            if (failure == "fields") observations[0].Fields[0] = "Tampered";
            File.WriteAllText(Path.Combine(Root, "capture.json"),
                JsonSerializer.Serialize(new GeorgiaFirmCapture([query], observations)));
        }
        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
