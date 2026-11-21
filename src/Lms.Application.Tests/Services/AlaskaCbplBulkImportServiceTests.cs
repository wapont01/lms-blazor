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

public sealed class AlaskaCbplBulkImportServiceTests
{
    [Fact]
    public async Task ImportsAllRealEstateStatusesAndOfficesWithoutInferringRelationshipsAndReusesSnapshots()
    {
        using var archive = new Archive();
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var service = new AlaskaCbplBulkImportService(db);
        var id = await service.ImportArchiveAsync(archive.Root);
        Assert.Equal(id, await service.ImportArchiveAsync(archive.Root));
        Assert.Single(await db.RegulatoryDataSnapshots.ToListAsync());
        var licenses = await db.RegulatoryLicensees.OrderBy(row => row.LicenseNumber).ToListAsync();
        Assert.Equal(new[] { "Active", "Suspended", "Inactive", "Probation" }, licenses.Select(row => row.LicenseStatus));
        Assert.Equal(6, await db.RegulatorySourceRecords.CountAsync());
        Assert.Equal(2, await db.RegulatoryFirms.CountAsync());
        Assert.False(await db.RegulatoryFirmLicenseeAffiliations.AnyAsync());
        Assert.False(await db.RegulatoryFirmLocations.AnyAsync());
        Assert.All(licenses, row => Assert.Null(row.OriginalLicenseDate));
        Assert.All(licenses, row => Assert.Equal(new DateOnly(2028, 1, 31), row.LicenseRenewalDate));
        var office = await db.RegulatoryFirms.SingleAsync(row => row.LicenseNumber == "OFF0001");
        Assert.Equal("Office, LLC", office.LegalName);
        var evidence = await db.RegulatorySourceRecords.SingleAsync(row => row.LicenseNumber == "0001");
        using var json = JsonDocument.Parse(evidence.SourceRecordJson);
        Assert.Equal("10/3/2026", json.RootElement.GetProperty("fields").GetProperty("DateEffective").GetString());
        Assert.Equal(8, AlaskaCbplBulkImportService.CheckFile(archive.Path));
        var statistics = await new RegulatoryStatisticsService(db).GetAsync("Alaska", bulkOnly: true);
        Assert.Equal(id, statistics.Incoming!.Id);
        Assert.Null(statistics.Baseline);
    }

    [Theory]
    [InlineData("header")]
    [InlineData("columns")]
    [InlineData("date")]
    [InlineData("duplicate")]
    [InlineData("type")]
    [InlineData("name")]
    [InlineData("status")]
    [InlineData("no-offices")]
    public void RejectsMalformedOrIncompleteCsv(string change)
    {
        using var archive = new Archive();
        var text = File.ReadAllText(archive.Path);
        text = change switch
        {
            "header" => text.Replace("\"ProfType\"", "\"Changed\""),
            "columns" => text.Replace(",\"ZIP\"", ""),
            "date" => text.Replace("1/31/2028", "2/30/2028"),
            "duplicate" => text.Replace("\"0002\"", "\"0001\""),
            "type" => text.Replace("\"Salesperson\"", "\"Unknown credential\""),
            "name" => text.Replace("\"Synthetic, Person 0001\"", "\"\""),
            "status" => text.Replace("\"Suspended\"", "\"\""),
            "no-offices" => text.Replace("\"Real Estate Office\"", "\"Other Program\""),
            _ => throw new InvalidOperationException()
        };
        File.WriteAllText(archive.Path, text);
        Assert.Throws<InvalidDataException>(() => AlaskaCbplBulkImportService.CheckFile(archive.Path));
    }

    [Theory]
    [InlineData("hash")]
    [InlineData("rows")]
    [InlineData("url")]
    [InlineData("columns")]
    [InlineData("date")]
    public async Task RejectsInvalidAcquisitionEvidenceWithoutPublishing(string change)
    {
        using var archive = new Archive();
        var entry = archive.Entry;
        entry = change switch
        {
            "hash" => entry with { Sha256 = new string('0', 64) },
            "rows" => entry with { Rows = 999, Columns = new() { ["14"] = 999 } },
            "url" => entry with { SourceUrl = "https://example.invalid/" },
            "columns" => entry with { Columns = new() { ["13"] = 8 } },
            "date" => entry with { VerifiedAtUtc = default },
            _ => throw new InvalidOperationException()
        };
        await File.WriteAllTextAsync(System.IO.Path.Combine(archive.Root, "manifest.json"), JsonSerializer.Serialize(new[] { entry }));
        await Assert.ThrowsAsync<InvalidDataException>(() => AlaskaCbplBulkImportService.ValidateArchiveAsync(archive.Root));
    }

    private sealed class Archive : IDisposable
    {
        public string Root { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "alaska-tests-" + Guid.NewGuid().ToString("N"));
        public string Path => System.IO.Path.Combine(Root, AlaskaCbplBulkImportService.FileName);
        public FloridaBulkManifestEntry Entry { get; }
        public Archive()
        {
            Directory.CreateDirectory(Root);
            var rows = new List<string[]> { AlaskaCbplBulkImportService.Headers };
            string[] Row(string program, string type, string number, string status, string owners) =>
                [program, type, number, "Office, LLC", owners, status, "5/30/2001", "10/3/2026", "1/31/2028",
                    "1 MAIN ST", "", "JUNEAU", "AK", "99801"];
            foreach (var (status, index) in new[] { "Active", "Suspended", "Inactive", "Probation" }.Select((status, index) => (status, index)))
                rows.Add(Row("Real Estate", "Salesperson", $"{index + 1:D4}", status, $"Synthetic, Person {index + 1:D4}"));
            rows.Add(Row("Real Estate Office", "Real Estate Office Main", "OFF0001", "Office Open", ""));
            rows.Add(Row("Real Estate Office", "Real Estate Office Branch", "OFF0002", "Office Closed", "Branch, LLC"));
            rows.Add(Row("Other Program", "Other", "OTHER1", "Active", "Unrelated"));
            rows.Add(Row("Other Program", "Other", "OTHER2", "Active", "Unrelated"));
            var bytes = Encoding.UTF8.GetBytes(string.Join('\n', rows.Select(row => string.Join(',',
                row.Select(value => "\"" + value.Replace("\"", "\"\"") + "\"")))) + "\n");
            File.WriteAllBytes(Path, bytes);
            Entry = new(AlaskaCbplBulkImportService.FileName, 8, bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)),
                AlaskaCbplBulkImportService.DownloadUrl, DateTimeOffset.UtcNow.AddDays(-1), "Synthetic test CSV", new() { ["14"] = 8 });
            File.WriteAllText(System.IO.Path.Combine(Root, "manifest.json"), JsonSerializer.Serialize(new[] { Entry }));
        }
        public void Dispose() => Directory.Delete(Root, true);
    }
}
