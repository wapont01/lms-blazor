using System.Text.Json;
using Lms.Web.Components.Shared.Admin;
using Lms.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Lms.Web.UITests.Tests;

public sealed class NorthCarolinaDiscrepancyTests
{
    [Fact]
    public async Task ReadsOnlyUnresolvedEvidenceAndRendersOfficialVerificationWithoutWritingFiles()
    {
        var root = Path.Combine(Path.GetTempPath(), $"nc-discrepancies-{Guid.NewGuid():N}");
        try
        {
            var path = await WriteEvidenceAsync(root);
            await WriteEvidenceAsync(root, "456", resolved: true);
            var before = await File.ReadAllBytesAsync(path);
            var reader = new NorthCarolinaDiscrepancyReader(root);
            var review = await reader.ReadAsync();
            Assert.True(review.ArchiveAvailable);
            var row = Assert.Single(review.Unresolved);
            Assert.Equal("123", row.LicenseNumber);
            Assert.Equal(3, row.Attempts);
            Assert.Equal("D", row.Prefix);
            Assert.Equal("2026-11-17-synthetic", row.Capture);

            var services = new ServiceCollection().AddLogging().AddSingleton(reader).BuildServiceProvider();
            await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
            var html = await renderer.Dispatcher.InvokeAsync(async () =>
                (await renderer.RenderComponentAsync<AdminNorthCarolinaDiscrepancies>(ParameterView.Empty)).ToHtmlString());
            Assert.Contains("1 unresolved", html);
            Assert.Contains("SYNTHETIC, PERSON", html);
            Assert.Contains("Verify at NCREC", html);
            Assert.Contains("LIC_NO=123", html);
            Assert.Contains("Unresolved", html);
            Assert.DoesNotContain("LIC_NO=456", html);
            Assert.Equal(before, await File.ReadAllBytesAsync(path));

            await WriteEvidenceAsync(root, resolved: true);
            Assert.Empty((await reader.ReadAsync()).Unresolved);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task MissingArchivesAndCorruptEvidenceCannotLookLikeSuccessfulEmptyResults()
    {
        var root = Path.Combine(Path.GetTempPath(), $"nc-discrepancies-{Guid.NewGuid():N}");
        try
        {
            var reader = new NorthCarolinaDiscrepancyReader(root);
            Assert.False((await reader.ReadAsync()).ArchiveAvailable);
            var path = await WriteEvidenceAsync(root);
            await File.WriteAllTextAsync(path, "not json");
            await Assert.ThrowsAsync<JsonException>(() => reader.ReadAsync());
            await File.WriteAllTextAsync(path, """{"listingRecord":null,"attempts":[]}""");
            await Assert.ThrowsAsync<InvalidDataException>(() => reader.ReadAsync());
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    internal static async Task<string> WriteEvidenceAsync(string root, string number = "123", bool resolved = false)
    {
        var directory = Path.Combine(root, "2026-11-17-synthetic", "details-by-prefix", "D", "discrepancies");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, number + ".json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new
        {
            listingRecord = new { licenseNumber = number, name = "SYNTHETIC, PERSON" },
            attempts = Enumerable.Range(0, 3).Select(index => new
            {
                error = "Detail identity or type does not match listing",
                capturedAtUtc = DateTimeOffset.Parse("2026-11-17T12:00:00Z").AddSeconds(index)
            }),
            resolvedAtUtc = resolved ? DateTimeOffset.Parse("2026-11-17T13:00:00Z") : (DateTimeOffset?)null
        }));
        return path;
    }
}
