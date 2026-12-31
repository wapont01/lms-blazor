using System.Text;
using Lms.Application.Services;
using Xunit;

namespace Lms.Application.Tests.Services;

public sealed class ColoradoDoraBulkImportServiceTests
{
    [Fact]
    public void ReadRecords_ParsesPublishedDoraCsvSchemaAndDates()
    {
        var values = new string[ColoradoDoraBulkImportService.Headers.Count];
        Set("firstName", "Alex");
        Set("lastName", "Example");
        Set("licensePrefix", "FA");
        Set("licenseNumber", "1322849");
        Set("licenseType", "Associate Level Real Estate Broker");
        Set("licenseFirstIssueDate", "09/12/1996");
        Set("licenseExpirationDate", "12/31/2027");
        Set("licenseStatus", "Active");
        var path = Path.Combine(Path.GetTempPath(), $"dora-test-{Guid.NewGuid():N}.csv");
        try
        {
            File.WriteAllText(path,
                string.Join(",", ColoradoDoraBulkImportService.Headers) + Environment.NewLine
                + string.Join(",", values) + Environment.NewLine,
                new UTF8Encoding(false));

            var record = Assert.Single(ColoradoDoraBulkImportService.ReadRecords(path));

            Assert.Equal(2, record.SourceRowNumber);
            Assert.Equal("Alex Example", record.Name);
            Assert.Equal("FA", record.LicensePrefix);
            Assert.Equal("1322849", record.LicenseNumber);
            Assert.Equal("Associate Level Real Estate Broker", record.LicenseType);
            Assert.Equal(new DateOnly(1996, 9, 12), record.IssueDate);
            Assert.Equal(new DateOnly(2027, 12, 31), record.RenewalDate);
            Assert.Equal(20, record.SourceFields.Count);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }

        void Set(string header, string value) =>
            values[Array.IndexOf(ColoradoDoraBulkImportService.Headers.ToArray(), header)] = value;
    }

    [Fact]
    public void SelectFirms_TakesOnlyCompanyEntityLicensesAndDedupesByLicenseNumber()
    {
        var records = new[]
        {
            Record(2, "EC", "100001", "Real Estate Company - Employing", entity: "Peak Realty LLC", expires: "12/31/2025"),
            Record(3, "EC", "100001", "Real Estate Company - Employing", entity: "Peak Realty LLC", expires: "12/31/2027"),
            Record(4, "AMC", "200002", "Appraisal Management Company", entity: "Value AMC Inc"),
            Record(5, "FA", "300003", "Associate Level Real Estate Broker", first: "Alex", last: "Example"),
            Record(6, "HOA", "400004", "Home Owner's Association", entity: "Pines HOA")
        };

        var firms = ColoradoDoraBulkImportService.SelectFirms(records);

        Assert.Equal(2, firms.Count);
        var realty = firms.Single(firm => firm.LicenseNumber == "100001");
        Assert.Equal("Peak Realty LLC", realty.LegalName);
        Assert.Equal("Denver, CO 80202", realty.Address);
        Assert.Equal(new DateOnly(2027, 12, 31), realty.RenewalDate);
        Assert.Equal(Lms.Domain.Entities.RegulatoryIndustries.RealEstate, realty.Industry);
        Assert.Equal(Lms.Domain.Entities.RegulatoryIndustries.Appraisal,
            firms.Single(firm => firm.LicenseNumber == "200002").Industry);

        static ColoradoDoraRecord Record(long row, string prefix, string number, string type,
            string entity = "", string first = "", string last = "", string expires = "12/31/2026")
        {
            var fields = ColoradoDoraBulkImportService.Headers.ToDictionary(header => header, _ => string.Empty);
            fields["entityName"] = entity;
            fields["firstName"] = first;
            fields["lastName"] = last;
            fields["city"] = "Denver";
            fields["state"] = "CO";
            fields["zipCode"] = "80202";
            var expiration = DateOnly.ParseExact(expires, "MM/dd/yyyy");
            return new(row, prefix, number, type, "Active", entity.Length > 0 ? entity : $"{first} {last}",
                new DateOnly(2010, 1, 1), expiration, fields);
        }
    }

    [Fact]
    public void LicenseTypeOptionsIncludeAllPublishedCategoriesAndDefaultToRealEstate()
    {
        Assert.Equal(23, ColoradoDoraLicenseTypes.All.Count);
        Assert.Equal(10, ColoradoDoraLicenseTypes.DefaultEnabled.Count);
        Assert.All(ColoradoDoraLicenseTypes.DefaultEnabled, type =>
            Assert.True(ColoradoDoraLicenseTypes.All.Single(option => option.Name == type).IsRealEstate));
    }
}
