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

public sealed class PuertoRicoPcsBulkImportServiceTests
{
    [Fact]
    public async Task ImportsIndividualsAndEmpresaFirmsForReviewWithoutInferringAffiliations()
    {
        using var archive = new Archive();
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var service = new PuertoRicoPcsBulkImportService(db);

        var id = await service.ImportArchiveAsync(archive.Root);
        Assert.Equal(id, await service.ImportArchiveAsync(archive.Root));

        var snapshot = Assert.Single(await db.RegulatoryDataSnapshots.ToListAsync());
        Assert.Equal(RegulatorySnapshotStatuses.PendingReview, snapshot.Status);
        Assert.Null(snapshot.ActivatedAtUtc);
        Assert.Equal(2, await db.RegulatoryLicensees.CountAsync());
        Assert.Equal(2, await db.RegulatoryFirms.CountAsync());
        Assert.Equal(4, await db.RegulatorySourceRecords.CountAsync());
        Assert.Empty(await db.RegulatoryFirmLicenseeAffiliations.ToListAsync());
        var broker = Assert.Single(await db.RegulatoryLicensees.Where(row => row.LicenseNumber == "C-10").ToListAsync());
        Assert.Equal("Broker", broker.LicenseType);
        Assert.Equal("Real Estate Broker (Corredor)", broker.SourceLicenseType);
        Assert.Equal(new DateOnly(2023, 1, 2), broker.LicenseIssuedDate);
        var firm = Assert.Single(await db.RegulatoryFirms.Where(row => row.LicenseNumber == "E-3").ToListAsync());
        Assert.Equal("Compañía Uno, LLC", firm.LegalName);
        Assert.Equal("San Juan, PR", firm.Address);
        Assert.Equal(RegulatoryIndustries.RealEstate, firm.Industry);
    }

    [Theory]
    [InlineData("individual-header")]
    [InlineData("individual-type")]
    [InlineData("entity-number")]
    [InlineData("date")]
    public void RejectsMalformedOrDuplicateCsvRows(string change)
    {
        using var archive = new Archive();
        var path = change.StartsWith("entity", StringComparison.Ordinal)
            ? archive.EntityPath : archive.IndividualPath;
        var text = File.ReadAllText(path);
        text = change switch
        {
            "individual-header" => text.Replace("FullName", "Changed"),
            "individual-type" => text.Replace("Real Estate Salesperson (Vendedor)", "Instructor"),
            "entity-number" => text.Replace("E-3", "BAD-3"),
            "date" => text.Replace("2023-01-02", "2023-02-30"),
            _ => throw new InvalidOperationException()
        };
        File.WriteAllText(path, text);
        Assert.Throws<InvalidDataException>(() => PuertoRicoPcsBulkImportService.CheckFile(path,
            change.StartsWith("entity", StringComparison.Ordinal)
                ? PuertoRicoPcsBulkImportService.EntitiesFile
                : PuertoRicoPcsBulkImportService.IndividualsFile));
    }

    [Fact]
    public void DeduplicatesHistoricalCaseVariantsAndPrefersActiveCredential()
    {
        using var archive = new Archive();
        File.AppendAllText(archive.IndividualPath,
            "\"PR\",\"c-10\",\"Ana María López\",\"Ana\",\"María\",\"López\",\"\",\"Real Estate Broker (Corredor)\","
            + "\"Expired\",\"VENCIEMIENTO\",\"2019-01-02\",\"2023-01-02\",\"San Juan\",\"PR\","
            + "\"Junta de Bienes Raices de Puerto Rico\",\"PR PCS HQ Licensing Lookup\"\n",
            new UTF8Encoding(false));
        var records = PuertoRicoPcsBulkImportService.ReadIndividuals(archive.IndividualPath);
        var distinct = PuertoRicoPcsBulkImportService.DistinctIndividuals(records);
        Assert.Equal(3, records.Count);
        Assert.Equal(2, distinct.Count);
        Assert.Equal("Active", Assert.Single(distinct, record => record.LicenseNumber == "C-10").LicenseStatus);
    }

    [Fact]
    public async Task RejectsArchiveWithChangedHashWithoutImporting()
    {
        using var archive = new Archive();
        var entries = JsonSerializer.Deserialize<List<FloridaBulkManifestEntry>>(
            await File.ReadAllTextAsync(System.IO.Path.Combine(archive.Root, "manifest.json")))!;
        entries[0] = entries[0] with { Sha256 = new string('0', 64) };
        await File.WriteAllTextAsync(System.IO.Path.Combine(archive.Root, "manifest.json"), JsonSerializer.Serialize(entries));
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        await Assert.ThrowsAsync<InvalidDataException>(
            () => new PuertoRicoPcsBulkImportService(db).ImportArchiveAsync(archive.Root));
        Assert.Empty(await db.RegulatoryDataSnapshots.ToListAsync());
    }

    private sealed class Archive : IDisposable
    {
        public string Root { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
            "puerto-rico-tests-" + Guid.NewGuid().ToString("N"));
        public string IndividualPath => System.IO.Path.Combine(Root, PuertoRicoPcsBulkImportService.IndividualsFile);
        public string EntityPath => System.IO.Path.Combine(Root, PuertoRicoPcsBulkImportService.EntitiesFile);

        public Archive()
        {
            Directory.CreateDirectory(Root);
            Write(IndividualPath, PuertoRicoPcsBulkImportService.IndividualHeaders,
            [
                ["PR", "C-10", "Ana María López", "Ana", "María", "López", "", "Real Estate Broker (Corredor)",
                    "Active", "ACTIVA", "2023-01-02", "2027-01-02", "San Juan", "PR",
                    "Junta de Bienes Raices de Puerto Rico", "PR PCS HQ Licensing Lookup"],
                ["PR", "V-20", "José Ruiz", "José", "", "Ruiz", "", "Real Estate Salesperson (Vendedor)",
                    "Expired", "VENCIEMIENTO", "2020-03-04", "2024-03-04", "Ponce", "PR",
                    "Junta de Bienes Raices de Puerto Rico", "PR PCS HQ Licensing Lookup"]
            ]);
            Write(EntityPath, PuertoRicoPcsBulkImportService.EntityHeaders,
            [
                ["PR", "E-3", "Compañía Uno, LLC", "Real Estate Brokerage Entity (Empresa)", "Active", "ACTIVA",
                    "2015-05-06", "2027-05-06", "San Juan", "PR", "Junta de Bienes Raices de Puerto Rico",
                    "PR PCS HQ Licensing Lookup"],
                ["PR", "44", "Legacy Realty", "Real Estate Brokerage Entity (Empresa)", "Expired", "VENCIDA",
                    "2012-07-08", "2016-07-08", "", "PR", "Junta de Bienes Raices de Puerto Rico",
                    "PR PCS HQ Licensing Lookup"]
            ]);
            var entries = PuertoRicoPcsBulkImportService.Definitions.Select(definition =>
            {
                var path = System.IO.Path.Combine(Root, definition.RelativePath);
                var bytes = File.ReadAllBytes(path);
                return new FloridaBulkManifestEntry(definition.Name, definition.Name == PuertoRicoPcsBulkImportService.IndividualsFile ? 2 : 2,
                    bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)), PuertoRicoPcsBulkImportService.SourcePage,
                    new DateTimeOffset(2026, 10, 12, 0, 0, 0, TimeSpan.Zero), "Synthetic Puerto Rico capture",
                    new() { [definition.Columns.ToString()] = 2 });
            }).ToList();
            File.WriteAllText(System.IO.Path.Combine(Root, "manifest.json"), JsonSerializer.Serialize(entries));
        }

        private static void Write(string path, string[] headers, string[][] rows)
        {
            var all = rows.Prepend(headers);
            File.WriteAllText(path, string.Join('\n', all.Select(row => string.Join(',',
                row.Select(value => "\"" + value.Replace("\"", "\"\"") + "\"")))) + "\n",
                new UTF8Encoding(false));
        }

        public void Dispose() => Directory.Delete(Root, true);
    }
}
