using System.IO.Compression;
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

public sealed class MississippiMrecImportServiceTests
{
    [Fact]
    public async Task UnnumberedCompanyIsRetainedAsExcludedEvidenceWithoutCreatingFirm()
    {
        using var capture = new Capture("excluded");
        var verified = await MississippiMrecImportService.ValidateAsync(capture.Path);
        Assert.Single(verified.Excluded!);
        Assert.Equal(3, verified.Rows.Count);
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var importer = new MississippiMrecImportService(db);
        var id = await importer.ImportAsync(capture.Path);
        Assert.Equal(id, await importer.ImportAsync(capture.Path));
        Assert.Equal(1, await db.RegulatoryFirms.CountAsync());
        Assert.Equal(4, await db.RegulatorySourceRecords.CountAsync());
        Assert.Equal(1, (await new RegulatoryStatisticsService(db).GetAsync("Mississippi", bulkOnly: true)).ExcludedCollected);
    }

    [Fact]
    public void MissingActiveLicenseStatusRequiresCompleteUnambiguousEvidence()
    {
        var row = new MississippiRow(["View Details", "Office", "C-123", "Expired", "Jackson MS"], "detail");
        var form = new MississippiForm([], [], MississippiMrecCapture.Headers("C"), [row], 1, 1, 1, []);
        Assert.Equal("Expired", MississippiMrecCapture.VerifyStatusLookup("C", "C-123", form));
        Assert.Null(MississippiMrecCapture.VerifyStatusLookup("C", "C-123",
            form with { Rows = [], Total = 0 }));
        Assert.Throws<InvalidDataException>(() => MississippiMrecCapture.VerifyStatusLookup("C", "C-123",
            form with { Rows = [], Total = null }));
        Assert.Throws<InvalidDataException>(() => MississippiMrecCapture.VerifyStatusLookup("C", "C-123",
            form with { Rows = [row, row], Total = 2 }));
        Assert.Throws<InvalidDataException>(() => MississippiMrecCapture.VerifyStatusLookup("C", "C-123",
            form with { PageCount = 2 }));
        row.Fields[3] = "Active";
        Assert.Throws<InvalidDataException>(() => MississippiMrecCapture.VerifyStatusLookup("C", "C-123", form));
    }
    [Fact]
    public void SubstringLicenseSearchSelectsUniqueExactMatchAndRejectsAmbiguity()
    {
        var row = new MississippiRow(["View Details", "Exact Office", "C-4423", "Active", "Jackson MS"], "exact");
        var other = new MississippiRow(["View Details", "Other Office", "C-24423", "Active", "Meridian MS"], "other");
        var form = new MississippiForm([], [], MississippiMrecCapture.Headers("C"), [other, row], 2, 1, 1, []);
        Assert.Equal(row, MississippiMrecCapture.ValidateLookup("C", row, form));
        Assert.Throws<InvalidDataException>(() => MississippiMrecCapture.ValidateLookup("C", row,
            form with { Rows = [row, row] }));
        Assert.Throws<InvalidDataException>(() => MississippiMrecCapture.ValidateLookup("C", row,
            form with { Total = 51, PageCount = 2 }));
    }
    [Fact]
    public async Task CompleteCapturePublishesDatesAndCountsWithoutDuplicatingHistory()
    {
        using var capture = new Capture();
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        db.RegulatoryDataSnapshots.Add(new()
        {
            State = "Mississippi", SourceName = "Historical sample", SourceUrl = MississippiMrecCapture.SourcePage,
            RetrievedAtUtc = DateTime.UtcNow.AddDays(-1), Status = RegulatorySnapshotStatuses.Approved
        });
        await db.SaveChangesAsync();
        var importer = new MississippiMrecImportService(db);
        var id = await importer.ImportAsync(capture.Path);
        Assert.Equal(id, await importer.ImportAsync(capture.Path));
        Assert.Equal(2, await db.RegulatoryLicensees.CountAsync(r => r.SnapshotId == id));
        Assert.Equal(2, await db.RegulatoryFirms.CountAsync(r => r.SnapshotId == id));
        Assert.Equal(4, await db.RegulatorySourceRecords.CountAsync(r => r.SnapshotId == id));
        var salesperson = await db.RegulatoryLicensees.SingleAsync(r => r.SnapshotId == id && r.LicenseNumber == "S-123");
        Assert.Equal("Example S", salesperson.Name);
        Assert.Equal(new DateOnly(2028, 12, 31), salesperson.LicenseRenewalDate);
        Assert.Equal(new DateOnly(2020, 1, 1), salesperson.LicenseIssuedDate);
        Assert.False(await db.RegulatoryFirmLicenseeAffiliations.AnyAsync());
        var directory = new RegulatoryDirectoryService(db, new AuditLogService(db));
        Assert.Equal(2, (await directory.GetApprovedLicenseesAsync("Mississippi")).Count);
        Assert.Equal(id, (await directory.GetLatestApprovedSnapshotAsync("Mississippi"))!.Id);
        Assert.Equal(RegulatorySnapshotStatuses.Approved, (await db.RegulatoryDataSnapshots.FindAsync(id))!.Status);
        var statistics = await new RegulatoryStatisticsService(db).GetAsync("Mississippi", bulkOnly: true);
        Assert.Equal(id, statistics.Incoming!.Id);
        Assert.Null(statistics.Baseline);
    }

    [Fact]
    public async Task MissingPreviousFirmHoldsReplacementWithoutChangingPublication()
    {
        using var capture = new Capture();
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var baseline = new RegulatoryDataSnapshot
        {
            State = "Mississippi", SourceName = "Previous roster", SourceUrl = MississippiMrecCapture.SourcePage,
            RetrievedAtUtc = DateTime.UtcNow.AddDays(-1), ActivatedAtUtc = DateTime.UtcNow.AddDays(-1),
            Status = RegulatorySnapshotStatuses.Approved, ParserVersion = MississippiMrecCapture.ParserVersion
        };
        db.AddRange(baseline, new RegulatoryFirm
        {
            SnapshotId = baseline.Id, State = "Mississippi", LicenseNumber = "C-999", LegalName = "Missing firm"
        });
        await db.SaveChangesAsync();
        var id = await new MississippiMrecImportService(db).ImportAsync(capture.Path);
        Assert.Equal(RegulatorySnapshotStatuses.PendingReview, (await db.RegulatoryDataSnapshots.FindAsync(id))!.Status);
        Assert.Equal(baseline.Id, (await RegulatoryRoster.Published(db.RegulatoryDataSnapshots).FirstAsync()).Id);
    }

    [Theory]
    [InlineData("missing-scope")]
    [InlineData("incomplete")]
    [InlineData("hash")]
    [InlineData("number")]
    [InlineData("lookup")]
    [InlineData("count")]
    [InlineData("extra")]
    [InlineData("invalid-excluded")]
    public async Task InvalidEvidenceCannotPublish(string failure)
    {
        using var capture = new Capture(failure);
        await Assert.ThrowsAsync<InvalidDataException>(() => MississippiMrecImportService.ValidateAsync(capture.Path));
    }

    [Fact]
    public void CompactConversionPreservesSourceContentAndRemovesSessionPayload()
    {
        var source = "<input type='hidden' name='__VIEWSTATE' value='" + new string('x', 100000)
            + "'><span id='ctl00_Main_lblIndvLicenseNumber'>S-123</span>";
        var data = MississippiMrecCapture.Compact(Encoding.UTF8.GetBytes(source));
        using var doc = JsonDocument.Parse(data);
        var parsed = MississippiMrecCapture.Parse(doc.RootElement.GetProperty("html").GetString()!);
        Assert.Empty(parsed.Hidden);
        Assert.Equal("S-123", parsed.Values["ctl00_Main_lblIndvLicenseNumber"]);
        Assert.True(data.Length < 1000);
    }

    private sealed class Capture : IDisposable
    {
        private readonly string root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "mrec-test-" + Guid.NewGuid().ToString("N"));
        public string Path => System.IO.Path.Combine(root, MississippiMrecCapture.FileName);

        public Capture(string? failure = null)
        {
            Directory.CreateDirectory(root);
            using var zip = ZipFile.Open(Path, ZipArchiveMode.Create);
            foreach (var kind in MississippiMrecCapture.Kinds)
            {
                if (failure == "missing-scope" && kind == "BR") continue;
                var prefix = kind is "S" or "B" ? "ctl00_Main_lblIndvLicense"
                    : kind == "C" ? "ctl00_Main_lblRealEstateCompanyLicense" : "ctl00_Main_lblRealEstateBranchLicense";
                var type = kind == "S" ? "Real Estate Salesperson" : "Real Estate Broker";
                var fields = kind is "S" or "B"
                    ? new[] { "View Details", "Example " + kind, "123", type, "Active", "Resident", "Jackson", "MS", "Hinds" }
                    : new[] { "View Details", "Example " + kind, "123", "Active", "Jackson MS" };
                if (failure is "excluded" or "invalid-excluded" && kind == "C")
                {
                    if (failure == "excluded") fields[2] = "";
                    var excludedHtml = "<span>1 records found - Page 1 of 1</span><table id='ctl00_Main_gvLicensees'><tr>"
                        + string.Concat(MississippiMrecCapture.Headers(kind).Select(h => $"<th>{h}</th>"))
                        + "</tr><tr><td><a href=\"javascript:__doPostBack('x$lnkBtnDetails','')\">View Details</a></td>"
                        + string.Concat(fields.Skip(1).Select(v => $"<td>{v}</td>")) + "</tr></table>";
                    var excludedPage = Save(zip, kind, "page-0001", excludedHtml);
                    var excludedManifest = new MississippiManifest(MississippiMrecCapture.Url(kind),
                        new(kind, "ACTIVE", "", "", "", ""), true, [new(excludedPage, 1, 1, 1, 1)], [],
                        [new(1, 1, fields, "Missing license number")]);
                    using var excludedStream = zip.CreateEntry(kind + "/manifest.json").Open();
                    JsonSerializer.Serialize(excludedStream, excludedManifest, MississippiMrecCapture.JsonOptions);
                    continue;
                }
                string Page(string name) => "<span>1 records found - Page 1 of 1</span><table id='ctl00_Main_gvLicensees'><tr>"
                    + string.Concat(MississippiMrecCapture.Headers(kind).Select(h => "<th>" + h + "</th>"))
                    + "</tr><tr><td><a href=\"javascript:__doPostBack('x$lnkBtnDetails','')\">View Details</a></td>"
                    + string.Concat(fields.Skip(1).Select((v, i) => "<td>" + (i == 0 ? name : v) + "</td>")) + "</tr></table>";
                var page = Save(zip, kind, "page-0001", Page("Example " + kind));
                var lookup = Save(zip, kind, "lookup-0001-01", Page(failure == "lookup" ? "Wrong name" : "Example " + kind));
                var html = string.Concat(new[] { ("Number", failure == "number" ? kind + "-999" : kind + "-123"),
                    ("Type", type), ("Status", "Active"), ("EffDate", "01/01/2026"),
                    ("ExpDate", "12/31/2028"), ("OrgIssueDate", "01/01/2020") }
                    .Select(v => $"<span id='{prefix}{v.Item1}'>{v.Item2}</span>"));
                var detail = Save(zip, kind, "detail-0001-01", html);
                if (failure == "hash") detail = detail with { CompactSha256 = new string('0', 64) };
                var manifest = new MississippiManifest(MississippiMrecCapture.Url(kind), new(kind, "ACTIVE", "", "", "", ""),
                    failure != "incomplete", [new(page, 1, failure == "count" ? 2 : 1, 1, 1)],
                    [new(detail, lookup, "123", 1, 1, "123", kind is "S" or "B" ? type : kind,
                        "Active", "01/01/2026", "12/31/2028", "01/01/2020")]);
                Write(zip, kind + "/manifest.json", JsonSerializer.SerializeToUtf8Bytes(manifest, MississippiMrecCapture.JsonOptions));
            }
            if (failure == "extra") Write(zip, "S/unused.json", Encoding.UTF8.GetBytes("{}"));
        }

        private static MississippiEvidence Save(ZipArchive zip, string kind, string name, string html)
        {
            var source = Encoding.UTF8.GetBytes(html);
            var compact = MississippiMrecCapture.Compact(source);
            Write(zip, kind + "/" + name + ".json", compact);
            return new(name + ".json", source.Length, Convert.ToHexString(SHA256.HashData(source)), DateTime.UtcNow,
                MississippiMrecCapture.Format, compact.Length, Convert.ToHexString(SHA256.HashData(compact)));
        }
        private static void Write(ZipArchive zip, string name, byte[] bytes)
        {
            using var stream = zip.CreateEntry(name).Open();
            stream.Write(bytes);
        }
        public void Dispose() => Directory.Delete(root, true);
    }
}
