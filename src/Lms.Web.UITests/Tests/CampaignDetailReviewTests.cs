using System.Text.Json;
using Lms.Web.Components.Shared.Admin;
using Lms.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Lms.Web.UITests.Tests;

public sealed class CampaignDetailReviewTests
{
    [Fact]
    public void ReasonSummaryGroupsDistinctFailuresWithoutRecordIdentifiers()
    {
        var now = DateTimeOffset.UtcNow;
        var summary = CampaignDetailGaps.SummarizeReasons(
        [
            new("SA00000001", "Arkansas detail name was missing for SA00000001.", 3, now),
            new("SA00000002", "Arkansas detail name was missing for SA00000002.", 3, now),
            new("7", "Invalid North Dakota license detail at row 7: required dates were missing (issued).", 3, now),
            new("1234567", "New Jersey profile did not validate: license status was not active.", 2, now)
        ]);
        Assert.Equal(3, summary.Count);
        Assert.Equal(("Arkansas detail name was missing.", 2), summary[0]);
        Assert.Contains(summary, item => item.Reason
            == "Invalid North Dakota license detail: required dates were missing (issued).");
        Assert.DoesNotContain(summary, item => item.Reason.Contains("SA0000"));
    }

    [Fact]
    public void MinnesotaUsesSharedCampaignDetailTracking()
    {
        Assert.True(CampaignDetailGaps.Supports("Minnesota"));
        Assert.False(CampaignDetailGaps.Supports("California"));
    }

    [Fact]
    public async Task AdminReviewRendersGapAndDoesNotHideUnreadableEvidence()
    {
        var root = Path.Combine(Path.GetTempPath(), "campaign-review-" + Guid.NewGuid().ToString("N"));
        var directory = CampaignDetailGaps.DirectoryFor(root, "North Dakota");
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "fixture.json");
            var evidence = JsonSerializer.Serialize(new CampaignDetailGap(
                "123", "Unusable detail", 3, DateTimeOffset.UtcNow, "Example, Alex"));
            await File.WriteAllTextAsync(path, evidence);
            await using var services = new ServiceCollection().AddLogging()
                .AddSingleton<IWebHostEnvironment>(new TestEnvironment { ContentRootPath = root })
                .BuildServiceProvider();
            await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
            Task<string> RenderAsync() => renderer.Dispatcher.InvokeAsync(async () =>
                (await renderer.RenderComponentAsync<AdminCampaignDetailGaps>(ParameterView.FromDictionary(
                    new Dictionary<string, object?> { ["State"] = "North Dakota" }))).ToHtmlString());
            var html = await RenderAsync();
            Assert.Contains("1 unresolved", html);
            Assert.Contains("123", html);
            Assert.Contains("Example, Alex", html);
            Assert.Contains("Unusable detail", html);
            Assert.Equal(evidence, await File.ReadAllTextAsync(path));

            await File.WriteAllTextAsync(path, "{");
            Assert.Contains("Unresolved results could not be read", await RenderAsync());
            File.Delete(path);
            Assert.Contains("No unresolved details are recorded", await RenderAsync());
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task AdminReviewExplainsWhenStateCollectorDoesNotPublishGaps()
    {
        var root = Path.Combine(Path.GetTempPath(), "campaign-review-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using var services = new ServiceCollection().AddLogging()
                .AddSingleton<IWebHostEnvironment>(new TestEnvironment { ContentRootPath = root })
                .BuildServiceProvider();
            await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
            var html = await renderer.Dispatcher.InvokeAsync(async () =>
                (await renderer.RenderComponentAsync<AdminCampaignDetailGaps>(ParameterView.FromDictionary(
                    new Dictionary<string, object?> { ["State"] = "California" }))).ToHtmlString());

            Assert.Contains("tracking is not enabled for California", html);
            Assert.DoesNotContain("No unresolved details are recorded", html);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private sealed class TestEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "";
        public string EnvironmentName { get; set; } = "";
        public string ContentRootPath { get; set; } = "";
        public string WebRootPath { get; set; } = "";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }
}
