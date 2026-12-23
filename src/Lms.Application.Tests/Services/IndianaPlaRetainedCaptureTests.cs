using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lms.Application.Services;
using Xunit;

namespace Lms.Application.Tests.Services;

public sealed class IndianaPlaRetainedCaptureTests
{
    [Fact]
    public async Task ValidatesAndRetainsDetailsAndUnavailableEvidence()
    {
        using var archive = new Archive();
        var capture = await IndianaPlaRetainedCapture.ReadAsync(archive.Root);
        Assert.Equal(2, capture.Records.Count);
        Assert.Equal("Examination", capture.Records[0].Record
            .GetProperty("Detail").GetProperty("ObtainedBy").GetString());
        Assert.Equal("source unavailable", capture.Records[1].Record
            .GetProperty("DetailUnavailable").GetProperty("error").GetString());
    }

    [Fact]
    public async Task RejectsCorruptedOrMismatchedEvidence()
    {
        using var archive = new Archive();
        await File.AppendAllTextAsync(archive.Page, " ");
        await Assert.ThrowsAsync<InvalidDataException>(() => IndianaPlaRetainedCapture.ReadAsync(archive.Root));
        archive.WritePage("RB-WRONG");
        await Assert.ThrowsAsync<InvalidDataException>(() => IndianaPlaRetainedCapture.ReadAsync(archive.Root));
    }

    [Fact]
    public async Task RejectsTraversalInManifest()
    {
        using var archive = new Archive();
        archive.WriteManifest("..\\outside.json");
        await Assert.ThrowsAsync<InvalidDataException>(() => IndianaPlaRetainedCapture.ReadAsync(archive.Root));
    }

    private sealed class Archive : IDisposable
    {
        public string Root { get; } = Path.Combine(Directory.GetCurrentDirectory(),
            "indiana-capture-test-" + Guid.NewGuid().ToString("N"));
        public string Page => Path.Combine(Root, "page.json");

        public Archive()
        {
            Directory.CreateDirectory(Root);
            WritePage("RB1");
        }

        public void WritePage(string detailNumber)
        {
            var grid1 = new { LicenseNumber = "RB1", LicenseeName = "One", Profession = "Real Estate Commission",
                LicenseType = "Real Estate Broker", Status = "Active", Address = "Indianapolis IN" };
            var grid2 = new { LicenseNumber = "RB2", LicenseeName = "Two", Profession = "Real Estate Commission",
                LicenseType = "Real Estate Broker", Status = "Active", Address = "Gary IN" };
            File.WriteAllText(Page, JsonSerializer.Serialize(new
            {
                page = 1, gridRows = new[] { grid1, grid2 },
                records = new object[]
                {
                    new { Grid = grid1, Detail = new { LicenseNumber = detailNumber, ObtainedBy = "Examination" } },
                    new { Grid = grid2, DetailUnavailable = new { error = "source unavailable" } }
                }
            }), new UTF8Encoding(false));
            WriteManifest("page.json");
        }

        public void WriteManifest(string file)
        {
            File.WriteAllText(Path.Combine(Root, "capture-manifest.json"), JsonSerializer.Serialize(new
            {
                jurisdiction = "Indiana", sourceUrl = IndianaPlaBulkImportService.SourcePage,
                query = new { profession = "Real Estate Commission", licenseType = "Real Estate Broker", status = "Active" },
                pages = new[] { new { page = 1, file, rows = 2,
                    sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Page))) } }
            }));
        }

        public void Dispose() => Directory.Delete(Root, true);
    }
}
