using System.Security.Cryptography;
using System.Text.Json;
using Lms.Application.Data;
using Lms.Application.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Lms.Application.Tests.Services;

public sealed class WisconsinDspsBulkImportServiceTests
{
    [Fact]
    public async Task Import_MergesRepeatedFirmRelationshipsIntoOneAffiliation()
    {
        var firm = new WisconsinCredential("700443 - 91", "Real Estate Business Entity", "Business Entity",
            "Brokers Realty LLC", null, "Madison", "Wisconsin", "53703", "2001-04-13", "Active",
            "https://license.wi.gov/s/license-lookup?id=firm", "Yes", "2026-12-14", "No", 0,
            "", "", "", [], null);
        var broker = new WisconsinCredential("10043 - 90", "Real Estate Broker", "Broker",
            "Zimmerman, Example", null, "Madison", "Wisconsin", "53703", "1995-02-01", "Active",
            "https://license.wi.gov/s/license-lookup?id=broker", "Yes", "2026-12-14", "No", 0, "", "", "",
            [
                new("Organization", "Brokers Realty LLC", "700443 - 91", "Madison, Wisconsin", "Employer/Association", "2001-04-13"),
                new("Organization", "Brokers Realty LLC", "700443 - 91", "Madison, Wisconsin", "Managing Broker", "2018-11-09")
            ], null);
        using var archive = Archive.Create(firm, broker);
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();

        await new WisconsinDspsBulkImportService(db).ImportArchiveAsync(archive.Root);

        var affiliation = await db.RegulatoryFirmLicenseeAffiliations.SingleAsync();
        Assert.Equal(new DateOnly(2001, 4, 13), affiliation.RelationshipEffectiveDate);
        Assert.True(affiliation.IsBrokerInCharge);
    }

    private sealed class Archive : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), $"wi-import-test-{Guid.NewGuid():N}");
        public static Archive Create(params WisconsinCredential[] credentials)
        {
            var archive = new Archive();
            Directory.CreateDirectory(archive.Root);
            var capture = new WisconsinDspsCapture(WisconsinDspsBulkImportService.State,
                WisconsinDspsBulkImportService.ParserVersion, WisconsinDspsBulkImportService.SourceUrl,
                DateTime.UtcNow.ToString("O"), credentials,
                WisconsinDspsBulkImportService.LicenseNames.ToDictionary(
                    name => name, name => credentials.Count(row => row.Profession == name)), []);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(capture);
            var path = Path.Combine(archive.Root, WisconsinDspsBulkImportService.CaptureFileName);
            File.WriteAllBytes(path, bytes);
            var manifest = new[] { new FloridaBulkManifestEntry(WisconsinDspsBulkImportService.CaptureFileName,
                credentials.Length, bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)),
                WisconsinDspsBulkImportService.SourceUrl, DateTimeOffset.UtcNow, "manual",
                new() { ["1"] = credentials.Length }) };
            File.WriteAllText(Path.Combine(archive.Root, "manifest.json"), JsonSerializer.Serialize(manifest));
            return archive;
        }
        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
