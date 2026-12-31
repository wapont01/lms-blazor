using System.IO.Compression;
using System.Security.Cryptography;
using System.Security;
using System.Text;
using System.Text.Json;
using Lms.Application.Data;
using Lms.Application.Services;
using Lms.Domain.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Lms.Application.Tests.Services;

public sealed class NevadaNredBulkImportServiceTests
{
    [Fact]
    public async Task ImportArchive_BuildsBrokerAndAmcFirmsAndLinksLicenseesByCompanyIdempotently()
    {
        string[] Row(string number, string name, string company, string address = "", string city = "") =>
            [number, name, company, address, city, "NV", "89101", "2027-12-31", "2020-01-01"];
        using var archive = Archive.Create(new()
        {
            ["Broker"] =
            [
                Row("B.0000001", "ALICE BROKER", "Solo Realty, LLC", "1 Main St", "Las Vegas"),
                Row("B.0000002", "BOB BROKER", "Big Realty", "10 A St", "Reno"),
                Row("B.0000003", "CAROL BROKER", "BIG REALTY", "20 B St", "Henderson")
            ],
            ["Salesperson"] =
            [
                Row("S.0000001", "SAM ONE", "solo realty llc", "5 Other St", "Las Vegas"),
                Row("S.0000002", "SAM TWO", "Big Realty", "20 B St.", "HENDERSON"),
                Row("S.0000003", "SAM THREE", "Big Realty", "99 Z St", "Reno"),
                Row("S.0000004", "DAVE SELF", "Dave Self")
            ],
            ["Property Manager"] = [Row("PM.0000001", "PAT MANAGER", "Unknown Co")],
            ["Appraisal Management Company"] =
                [Row("AMC.0000001", "APPRAISE CO", "Appraise Co", "7 Value Rd", "Carson City")],
            ["Appraiser"] = [Row("A.0000001", "ANN APPRAISER", "Solo Realty LLC")]
        });
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var importer = new NevadaNredBulkImportService(db);

        var id = await importer.ImportArchiveAsync(archive.Root);

        Assert.Equal(id, await importer.ImportArchiveAsync(archive.Root));
        Assert.Equal(1, await db.RegulatoryDataSnapshots.CountAsync());
        var firms = await db.RegulatoryFirms.Where(firm => firm.SnapshotId == id).ToDictionaryAsync(firm => firm.LicenseNumber);
        Assert.Equal(["AMC.0000001", "B.0000001", "B.0000002", "B.0000003"], firms.Keys.Order(StringComparer.Ordinal));
        var solo = firms["B.0000001"];
        Assert.Equal("Solo Realty, LLC", solo.LegalName);
        Assert.Equal("1 Main St, Las Vegas, NV 89101", solo.Address);
        Assert.Equal("ALICE BROKER", solo.QualifyingBrokerName);
        Assert.Equal("Active", solo.LicenseStatus);
        Assert.Null(solo.LicenseIssuedDate);
        Assert.Equal(RegulatoryIndustries.RealEstate, solo.Industry);
        Assert.Equal(RegulatoryIndustries.Appraisal, firms["AMC.0000001"].Industry);
        Assert.Null(firms["AMC.0000001"].QualifyingBrokerName);

        var links = await db.RegulatoryFirmLicenseeAffiliations.Where(link => link.SnapshotId == id)
            .Select(link => new { link.Firm!.LicenseNumber, Licensee = link.Licensee!.LicenseNumber, link.IsBrokerInCharge })
            .ToListAsync();
        Assert.Equal(
            [
                ("B.0000001", "B.0000001", true), ("B.0000001", "S.0000001", false),
                ("B.0000002", "B.0000002", true), ("B.0000003", "B.0000003", true), ("B.0000003", "S.0000002", false)
            ],
            links.Select(link => (link.LicenseNumber, link.Licensee, link.IsBrokerInCharge)).Order().ToArray());
        Assert.Contains("4 firm(s), 5 link(s), 2 unlinked", (await db.RegulatoryDataSnapshots.SingleAsync()).SourceName);
    }

    private sealed class Archive : IDisposable
    {
        private static readonly string[] Headers =
            ["License No", "Name", "Company", "Address", "City", "State", "Zip Code", "Expiration Date", "First Issuance Date"];

        private Archive(string root) => Root = root;
        public string Root { get; }

        public static Archive Create(Dictionary<string, string[][]> rowsByType)
        {
            var archive = new Archive(Path.Combine(Path.GetTempPath(), $"nevada-nred-test-{Guid.NewGuid():N}"));
            Directory.CreateDirectory(archive.Root);
            var manifest = new List<FloridaBulkManifestEntry>();
            var index = 0;
            foreach (var definition in NevadaNredBulkImportService.Definitions)
            {
                var type = NevadaNredBulkImportService.AllLicenseTypes.Single(candidate =>
                    definition.Name == "NRED-ACTIVE-" + Abbreviation(candidate) + ".xlsx");
                var isHoa = type == "Homeowners Association";
                string[] headers = isHoa ? ["SOS#", "Name"] : Headers;
                string[][] rows = rowsByType.TryGetValue(type, out var known) ? known
                    : isHoa ? [["NV" + ++index, "EXAMPLE HOA"]]
                    : [["X." + ++index, "FILLER PERSON " + index, "", "", "", "NV", "89101", "2027-12-31", "2020-01-01"]];
                var path = Path.Combine(archive.Root, definition.RelativePath);
                WriteWorkbook(path, headers, rows);
                var bytes = File.ReadAllBytes(path);
                manifest.Add(new(definition.RelativePath, rows.Length, bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)),
                    definition.Url, DateTimeOffset.UtcNow, "manual", new()));
            }
            File.WriteAllText(Path.Combine(archive.Root, "manifest.json"), JsonSerializer.Serialize(manifest));
            return archive;
        }

        private static string Abbreviation(string type) => type switch
        {
            "Appraisal Management Company" => "AMC",
            "Community Association Manager" => "CAM",
            "Homeowners Association" => "HOA",
            "Inspector of Structures" => "IOS",
            _ => type.ToUpperInvariant().Replace(' ', '-') + "S"
        };

        private static void WriteWorkbook(string path, string[] headers, string[][] rows)
        {
            var xml = new StringBuilder("<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData>");
            foreach (var (values, rowIndex) in rows.Prepend(headers).Select((values, rowIndex) => (values, rowIndex + 1)))
            {
                xml.Append($"<row r=\"{rowIndex}\">");
                for (var column = 0; column < values.Length; column++)
                    xml.Append($"<c r=\"{(char)('A' + column)}{rowIndex}\" t=\"inlineStr\"><is><t>{SecurityElement.Escape(values[column])}</t></is></c>");
                xml.Append("</row>");
            }
            xml.Append("</sheetData></worksheet>");
            using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
            using var writer = new StreamWriter(zip.CreateEntry("xl/worksheets/sheet1.xml").Open(), new UTF8Encoding(false));
            writer.Write(xml.ToString());
        }

        public void Dispose()
        {
            if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
        }
    }
}
