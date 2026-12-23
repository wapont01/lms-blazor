using Lms.Application.Services;
using Lms.Web.Services;
using Xunit;

namespace Lms.Web.UITests.Tests;

public sealed class IndianaPlaCollectorTests
{
    [Fact]
    public async Task BuildsReviewedCsvsFromRetainedEvidenceAndResumesCheckpoints()
    {
        var archive = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..",
            "docs", "INDIANA", "roster-archive"));
        using var work = new WorkDirectory();
        var provider = new IndianaPlaBulkRosterProvider(archive, work.Path,
            Path.Combine(work.Path, "gaps"));
        var progress = new List<string>();

        var candidatesPath = Path.Combine(work.Path, IndianaPlaBulkImportService.CandidatesFile);
        var candidates = await provider.DownloadFileAsync(new HttpClient(), candidatesPath,
            provider.Files[0], CancellationToken.None, (_, _) => { },
            (message, _, _) => progress.Add(message));
        var holdsPath = Path.Combine(work.Path, IndianaPlaBulkImportService.HoldsFile);
        var holds = await provider.DownloadFileAsync(new HttpClient(), holdsPath,
            provider.Files[1], CancellationToken.None, (_, _) => { },
            (message, _, _) => progress.Add(message));

        Assert.True(provider.SupportsDownload);
        Assert.NotEqual(Timeout.InfiniteTimeSpan, provider.DownloadTimeout);
        Assert.True(provider is IBulkRosterCheckpointProvider);
        Assert.Equal(24_752, IndianaPlaBulkImportService.CheckFile(
            candidatesPath, IndianaPlaBulkImportService.CandidatesFile));
        Assert.Equal(3, IndianaPlaBulkImportService.CheckFile(
            holdsPath, IndianaPlaBulkImportService.HoldsFile));
        Assert.True(candidates.Bytes > 0);
        Assert.True(holds.Bytes > 0);
        Assert.Contains(progress, message => message.Contains(
            "retained review restored from checkpoint", StringComparison.Ordinal));
        Assert.Contains(progress, message => message.Contains(
            "Indiana broker: saved checkpoint", StringComparison.Ordinal));
        Assert.True(File.Exists(Path.Combine(work.Path, "broker.json")));
        Assert.True(File.Exists(Path.Combine(work.Path, "instructor.json")));
    }

    [Fact]
    public async Task RetainedUnavailableDetailIsDeferredOnceWithBoundedAttempts()
    {
        var archive = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..",
            "docs", "INDIANA", "roster-archive"));
        using var work = new WorkDirectory();
        var gaps = Path.Combine(work.Path, "gaps");
        var provider = new IndianaPlaBulkRosterProvider(archive, work.Path, gaps);

        await provider.DownloadFileAsync(new HttpClient(),
            Path.Combine(work.Path, IndianaPlaBulkImportService.HoldsFile),
            provider.Files[1], CancellationToken.None, (_, _) => { });

        var entries = await new CampaignDetailGaps(gaps).ReadAsync(CancellationToken.None);
        var unavailable = Assert.Single(entries.Where(entry => entry.License == "RB14043350"));
        Assert.Equal(3, unavailable.Attempts);
        Assert.Contains("unavailable", unavailable.Reason, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class WorkDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            Directory.GetCurrentDirectory(), "indiana-provider-test-" + Guid.NewGuid().ToString("N"));

        public WorkDirectory() => Directory.CreateDirectory(Path);
        public void Dispose() => Directory.Delete(Path, true);
    }
}
