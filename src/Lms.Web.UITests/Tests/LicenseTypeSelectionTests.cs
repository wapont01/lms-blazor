using Lms.Application.Services;
using Lms.Web.Services;
using Xunit;

namespace Lms.Web.UITests.Tests;

public sealed class LicenseTypeSelectionTests
{
    private static readonly LicenseTypeDefinition[] Offered =
    [
        new("Broker", LicenseTypeDefinition.RealEstate),
        new("Salesperson", LicenseTypeDefinition.RealEstate),
    ];

    [Fact]
    public void SelectionPersistsAndAllSelectedMeansNoFilter()
    {
        var path = Path.Combine(Path.GetTempPath(), $"types-{Guid.NewGuid():N}.json");
        try
        {
            var selection = new LicenseTypeSelection(path);
            Assert.Null(selection.Selected("MN", Offered));

            selection.Set("MN", ["Broker"], Offered);
            var reloaded = new LicenseTypeSelection(path).Selected("MN", Offered);
            Assert.Equal(["Broker"], reloaded);

            selection.Set("MN", ["Broker", "Salesperson"], Offered);
            Assert.Null(selection.Selected("MN", Offered));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void NewJerseyOffersSevenTypesWithFirmsMarked()
    {
        var types = NewJerseyNjdobiBulkRosterProvider.TypeCatalog;
        Assert.Equal(7, types.Count);
        Assert.Equal(3, types.Count(type => type.IsFirm));
    }

    [Fact]
    public void MarylandAndGeorgiaOfferTheirImportFilterTypes()
    {
        Assert.Equal(3, MarylandDllrBulkRosterProvider.TypeCatalog.Count);
        Assert.Equal(["SLSP", "BRKR", "CAM", "BKFM"], GeorgiaGrecBulkRosterProvider.TypeCatalog.Select(type => type.Key));
        Assert.Single(GeorgiaGrecBulkRosterProvider.TypeCatalog, type => type.IsFirm);
        Assert.Single(SouthCarolinaLlrBulkRosterProvider.TypeCatalog, type => type.IsFirm);
        Assert.All(GeorgiaGrecBulkRosterProvider.TypeCatalog, type => Assert.NotEqual(type.Key, type.Display));
        Assert.False(string.IsNullOrWhiteSpace(new GeorgiaGrecBulkRosterProvider("x").TypeNote));
        Assert.False(string.IsNullOrWhiteSpace(new SouthCarolinaLlrBulkRosterProvider().TypeNote));
        Assert.False(string.IsNullOrWhiteSpace(new MarylandDllrBulkRosterProvider().TypeNote));
        Assert.False(string.IsNullOrWhiteSpace(new NewJerseyNjdobiBulkRosterProvider().TypeNote));
        Assert.False(string.IsNullOrWhiteSpace(new MinnesotaSirconBulkRosterProvider().TypeNote));
        Assert.Contains(PennsylvaniaPalsBulkRosterProvider.TypeCatalog, type => type.Key == "Real Estate Salesperson-Standard");
        Assert.Equal(6, LouisianaLrecBulkRosterProvider.TypeCatalog.Count);
        Assert.False(string.IsNullOrWhiteSpace(new PennsylvaniaPalsBulkRosterProvider().TypeNote));
        Assert.False(string.IsNullOrWhiteSpace(new LouisianaLrecBulkRosterProvider().TypeNote));
    }

    [Fact]
    public void MinnesotaOffersEightTypesWithFirmsMarked()
    {
        var types = new MinnesotaSirconBulkRosterProvider().Types;
        Assert.Equal(8, types.Count);
        Assert.Contains(types, type => type.IsFirm);
    }
}
