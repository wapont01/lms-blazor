using Lms.Web.Services;
using Xunit;

namespace Lms.Web.UITests.Tests;

public sealed class NorthCarolinaNativeCollectorTests
{
    [Fact]
    public void ParsesOfficialNcListingFragmentAndEscapedCharacters()
    {
        var response = """
            $("#MainPage").html($('<div id="MainPage">Showing 2 Matches<table id="MAIN"><tbody><tr><td><a href="O4W_WRAPPER?ID=O4W_LIC_SHOW_DETAIL_CMP&LIC_NO=14892">14892</a></td><td>ABDEL-MALAK, SHENOUDA S</td></tr><tr><td><a href="O4W_WRAPPER?ID=O4W_LIC_SHOW_DETAIL_CMP&LIC_NO=999">O\'NEAL, JAMIE</a></td><td>O\'NEAL, JAMIE</td></tr></tbody></table></div>').html());
            """;

        var rows = NorthCarolinaNcrecBulkRosterProvider.ParseListings(response);

        Assert.Collection(rows,
            row =>
            {
                Assert.Equal("14892", row.LicenseNumber);
                Assert.Equal("ABDEL-MALAK, SHENOUDA S", row.Name);
            },
            row =>
            {
                Assert.Equal("999", row.LicenseNumber);
                Assert.Equal("O'NEAL, JAMIE", row.Name);
            });
    }

    [Fact]
    public void RejectsUnexpectedNcListingWithoutTheOfficialFragment()
    {
        Assert.Throws<InvalidDataException>(() =>
            NorthCarolinaNcrecBulkRosterProvider.ParseListings("<html>challenge</html>"));
    }

    [Fact]
    public void ParsesOfficialNcDetailAndRequiresExactIdentity()
    {
        var listing = new NorthCarolinaNcrecBulkRosterProvider.ListingRecord(
            "14892", "ABDEL-MALAK, SHENOUDA S");
        var html = """
            <div id="o4wOverallParent">
              <span class="BLD">ABDEL-MALAK, SHENOUDA S</span>
              <span class="BLD">License: </span>14892<br>
              <span class="BLD">Issue Date: </span>07/25/1969<br>
              <span class="BLD">Name: </span>ABDEL-MALAK, SHENOUDA S<br>
              <span class="BLD">Type: </span>BROKER<br>
              <span class="BLD">Level: </span>B<br>
              <span class="BLD">Status: </span>ACTIVE<br>
              <span class="BLD">Primary Firm: </span><br>
              <span class="BLD">Broker-In-Charge: </span><br>
              <span class="BLD">BIC Eligible: </span>No<br><br>
            </div>
            """;

        var fields = NorthCarolinaNcrecBulkRosterProvider.ParseDetail(html, listing);

        Assert.Equal("ACTIVE", fields["Status"]);
        Assert.Equal("07/25/1969", fields["Issue Date"]);
        Assert.Equal("No", fields["BIC Eligible"]);
        Assert.Throws<InvalidDataException>(() =>
            NorthCarolinaNcrecBulkRosterProvider.ParseDetail(
                html.Replace("ABDEL-MALAK, SHENOUDA S", "ANOTHER NAME"),
                listing));
    }

    [Fact]
    public void ParsesRealRetainedNcListingEvidence()
    {
        var source = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..",
            "docs", "NORTH CAROLINA", "LICENSING", "roster-archive",
            "20261119-current-broker-reconciliation", "A.response"));
        var text = File.ReadAllText(source);

        var rows = NorthCarolinaNcrecBulkRosterProvider.ParseListings(text);

        Assert.Equal(3836, rows.Count);
        Assert.Contains(rows, row => row.LicenseNumber == "8218");
        Assert.Equal(3836, rows.Select(row => row.LicenseNumber).Distinct().Count());
    }

    [Fact]
    public void LoadsLatestValidatedNcBaseline()
    {
        var archive = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..",
            "docs", "NORTH CAROLINA", "LICENSING", "roster-archive"));
        var provider = new NorthCarolinaNcrecBulkRosterProvider(archive);

        var baseline = provider.LoadValidatedBaseline();

        Assert.Equal(111_382, baseline.Count);
        Assert.True(baseline.ContainsKey("8218"));
    }
}
