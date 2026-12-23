using System.Text.Json;
using Lms.Application.Data;
using Lms.Application.Services;
using Lms.Domain.Entities;
using Lms.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lms.Web.UITests.Tests;

public sealed class NebraskaCollectorTests
{
    [Fact]
    public void Numeric_source_ids_deserialize_as_credential_identity_strings()
    {
        const string json = """
            {"License_ID":20180262,"Person_ID":1234,"County":1605,
             "LicenseType_ID":100,"App_ID":20180262,"sstate":1544,
             "License_Type_ID":100}
            """;
        var row = JsonSerializer.Deserialize<NebraskaNrecRow>(json,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        Assert.Equal("20180262", row.LicenseId);
        Assert.Equal("1234", row.PersonId);
        Assert.Equal("1605", row.County);
        Assert.Equal("100", row.LicenseTypeId);
        Assert.Equal("20180262", row.AppId);
        Assert.Equal("1544", row.Sstate);
        Assert.Equal("100", row.AlternateLicenseTypeId);
    }

    [Fact]
    public void Detail_parser_accepts_string_or_array_optional_sections()
    {
        var row = new NebraskaNrecRow
        {
            LicenseId = "24861", LicenseNumber = "20170008", DetailKey = "22569-24861"
        };
        var json = JsonSerializer.Deserialize<JsonElement>("""
            {
              "address":"Burwell Nebraska",
              "email":"",
              "phone":"(308) 346-5034",
              "fax":"",
              "disciplinary":"No",
              "companies": "No company records",
              "associateBrokers":"No affiliate records",
              "salespersons":[],
              "branches":[],
              "otherJurisdictions":["Nebraska"],
              "disciplinaryActions":"No Records",
              "complaintsSummary":"No Complaints Summary"
            }
            """);

        var detail = NebraskaNrecBulkRosterProvider.ParseDetail(row, json, "hash");

        Assert.Equal("Burwell Nebraska", detail.Address);
        Assert.Empty(detail.Companies);
        Assert.Empty(detail.Affiliations);
        Assert.Equal(["Nebraska"], detail.OtherJurisdictions);
        Assert.Equal(["No Records"], detail.DisciplinaryActions);
        Assert.Equal("No Complaints Summary", detail.ComplaintsSummary);
    }

    [Fact]
    public async Task Capture_preserves_affiliation_rows_and_imports_unique_credentials()
    {
        var root = Path.Combine(Path.GetTempPath(), "nebraska-import-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var capture = Capture();
            var path = Path.Combine(root, NebraskaNrecBulkImportService.CaptureFileName);
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(capture));
            Assert.Equal(6, NebraskaNrecBulkImportService.CheckFile(path));

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContext<ApplicationDbContext>(options =>
                options.UseSqlite($"Data Source={Path.Combine(root, "test.db")};Pooling=False"));
            await using var provider = services.BuildServiceProvider();
            await using (var scope = provider.CreateAsyncScope())
                await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Database.EnsureCreatedAsync();
            await using (var scope = provider.CreateAsyncScope())
            {
                var service = new NebraskaNrecBulkImportService(
                    scope.ServiceProvider.GetRequiredService<ApplicationDbContext>());
                var input = Path.Combine(root, "archive");
                Directory.CreateDirectory(input);
                File.Copy(path, Path.Combine(input, NebraskaNrecBulkImportService.CaptureFileName));
                var bytes = new FileInfo(path).Length;
                await File.WriteAllTextAsync(Path.Combine(input, "manifest.json"), JsonSerializer.Serialize(
                    new[]
                    {
                        new FloridaBulkManifestEntry(NebraskaNrecBulkImportService.CaptureFileName, 6,
                            bytes, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                                await File.ReadAllBytesAsync(path))), NebraskaNrecBulkImportService.SourcePage,
                            DateTimeOffset.UtcNow, "synthetic Nebraska fixture",
                            new() { ["1"] = 6 })
                    }));
                await service.ImportArchiveAsync(input);
            }
            await using (var scope = provider.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                Assert.Equal(4, await db.RegulatoryLicensees.CountAsync(row => row.State == "Nebraska"));
                Assert.Equal(6, await db.RegulatorySourceRecords.CountAsync());
                var firm = await db.RegulatoryFirms.SingleAsync();
                Assert.Equal("NREC-1001", firm.LicenseNumber);
                Assert.Equal("Nebraska Property Group LLC", firm.LegalName);
                Assert.Equal(225, firm.TradeName!.Length);
                Assert.Equal(2, await db.RegulatoryFirmLicenseeAffiliations.CountAsync());
                var snapshot = await db.RegulatoryDataSnapshots.SingleAsync();
                Assert.Equal(RegulatorySnapshotStatuses.PendingReview, snapshot.Status);
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Capture_rejects_incomplete_source_pages()
    {
        var path = Path.GetTempFileName();
        try
        {
            var capture = Capture();
            var first = capture.Scopes[0];
            capture = capture with
            {
                Scopes = capture.Scopes.Select((scope, index) => index == 0
                    ? scope with
                    {
                        Pages = scope.Pages.Select(page => page with { ExpectedRows = 3 }).ToArray()
                    }
                    : scope).ToArray(),
                ReportedTotals = capture.ReportedTotals.ToDictionary(
                    pair => pair.Key,
                    pair => pair.Key == first.Name ? 3 : pair.Value)
            };
            File.WriteAllText(path, JsonSerializer.Serialize(capture));
            Assert.Throws<InvalidDataException>(() => NebraskaNrecBulkImportService.ReadCapture(path));
        }
        finally { File.Delete(path); }
    }

    private static NebraskaNrecCapture Capture()
    {
        var scopes = new[]
        {
            Scope("Active Broker", "100", "Active",
                [
                    Row("1", "00001", "Broker", "Active", "Source Person"),
                    Row("1", "00001", "Broker", "Active", "Source Person")
                ]),
            Scope("Active Salesperson", "300", "Active",
                [Row("2", "00002", "Salesperson", "Active", "Active Salesperson")]),
            Scope("Inactive Broker", "100", "Inactive",
                [
                    Row("3", "00003", "Broker", "Inactive", "Inactive Broker"),
                    Row("test-placeholder", "000000", "Broker", "Inactive", "Source placeholder")
                ]),
            Scope("Inactive Salesperson", "300", "Inactive",
                [Row("4", "00004", "Salesperson", "Inactive", "Inactive Salesperson")])
        };
        return new NebraskaNrecCapture(NebraskaNrecBulkImportService.State,
            NebraskaNrecBulkImportService.ParserVersion, NebraskaNrecBulkImportService.SourcePage,
            DateTime.UtcNow, scopes, scopes.ToDictionary(scope => scope.Name, scope => scope.ReportedTotal),
            [
                Detail("1", "00001", "broker@example.test"),
                Detail("2", "00002", "salesperson@example.test")
            ]);
    }

    private static NebraskaNrecDetail Detail(string licenseId, string licenseNumber, string email) =>
        new(licenseId, licenseNumber, "1 Main St", email, "(402) 555-0100", null, "No",
            [new("Nebraska Property Group LLC",
                "Keller Williams Greater Omaha, Keller Williams Heartland, Keller Williams Lincoln, Keller Williams Premier, Keller Williams Premier One, Kracke Real Estate Powered by Keller Williams, Luxury Homes By Keller Williams, NFN Land",
                "NREC-1001", "Active",
                "1 Main St", "Lincoln", "Nebraska", "68508")],
            [], [], [], "No Complaints Summary", "hash", DateTime.UtcNow, null);

    private static NebraskaNrecScope Scope(string name, string type, string status, NebraskaNrecRow[] rows) =>
        new(name, type, status, rows.Length,
            [new(name, 1, rows.Length, rows.Length, rows, DateTime.UtcNow)], []);

    private static NebraskaNrecRow Row(string id, string number, string type, string status, string name) => new()
    {
        LicenseId = id, PersonId = "P" + id, LicenseNumber = number, LicenseType = type,
        LicenseTypeId = type == "Broker" ? "100" : "300", LicenseStatus = status,
        Name = name, FirstName = name, LastName = "Nrec",
        IssueDate = "01/01/2020", ExpireDate = "12/31/2027", State = "Nebraska",
        DisplayFirstName = name, DisplayLastName = "Nrec", PublishedStatus = status,
        AlternateLicenseTypeId = type == "Broker" ? "100" : "300"
    };
}
