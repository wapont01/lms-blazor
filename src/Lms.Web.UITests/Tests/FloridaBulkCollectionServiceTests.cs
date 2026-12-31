using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lms.Application.Data;
using Lms.Application.Services;
using Lms.Domain.Entities;
using Lms.Web.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lms.Web.UITests.Tests;

public sealed class FloridaBulkCollectionServiceTests
{
    [Theory]
    [InlineData("Completed")]
    [InlineData("Cancelled")]
    [InlineData("Failed")]
    public async Task SleepProtectionCoversRetriesAndReleasesOnEveryRunOutcome(string outcome)
    {
        await using var fixture = await FloridaBulkTestFixture.CreateAsync(false);
        fixture.Handler.SourceArchive = await FloridaBulkTestFixture.CreateArchiveAsync(fixture.Root);
        using var cancellation = new CancellationTokenSource();
        var lease = new RecordingSleepLease();
        await using var collection = fixture.NewPowerAwareCollection(() => lease);
        fixture.Handler.ResponseOverride = (request, call) =>
        {
            Assert.Equal(0, lease.DisposeCount);
            if (outcome == "Cancelled") cancellation.Cancel();
            if (outcome == "Failed")
                return new HttpResponseMessage(System.Net.HttpStatusCode.Forbidden) { RequestMessage = request };
            return call == 1 && outcome == "Completed"
                ? new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable) { RequestMessage = request }
                : null;
        };
        var error = await Record.ExceptionAsync(() => collection.CollectAsync(cancellation.Token));
        if (outcome == "Completed")
        {
            Assert.Null(error);
            Assert.Equal(7, fixture.Handler.Calls);
        }
        else
            Assert.NotNull(error);
        Assert.Equal(outcome, (await collection.GetStatusAsync()).State);
        Assert.Equal(1, lease.DisposeCount);
    }

    [Fact]
    public async Task SleepProtectionAcquisitionFailureStopsBeforeNetworkAccess()
    {
        await using var fixture = await FloridaBulkTestFixture.CreateAsync(false);
        await using var collection = fixture.NewPowerAwareCollection(
            () => throw new System.ComponentModel.Win32Exception(5, "Sleep protection denied"));
        await Assert.ThrowsAsync<System.ComponentModel.Win32Exception>(() => collection.CollectAsync());
        Assert.Equal(0, fixture.Handler.Calls);
        Assert.Equal("Failed", (await collection.GetStatusAsync()).State);
        Assert.Contains("Sleep protection denied", (await collection.GetStatusAsync()).Error);
    }

    [Fact]
    public async Task ManualArchiveImportDoesNotAcquireSleepProtection()
    {
        await using var fixture = await FloridaBulkTestFixture.CreateAsync(false);
        await using var collection = fixture.NewPowerAwareCollection(
            () => throw new InvalidOperationException("An import must not inhibit sleep."));
        await collection.ImportArchiveAsync(await FloridaBulkTestFixture.CreateArchiveAsync(fixture.Root));
        Assert.Equal("Completed", (await collection.GetStatusAsync()).State);
    }

    [Fact]
    public async Task ImportedTypeTotalsCountSavedLicensesAndFirmsNotSourceRows()
    {
        await using var fixture = await FloridaBulkTestFixture.CreateAsync(false);
        var idle = await fixture.Collection.GetStatusAsync();
        Assert.Null(await fixture.Collection.GetImportedTypeTotalsAsync(idle));
        await fixture.Collection.ImportArchiveAsync(await FloridaBulkTestFixture.CreateArchiveAsync(fixture.Root));

        await using var restarted = fixture.NewCollection();
        var totals = Assert.IsType<CollectorTypeTotals>(
            await restarted.GetImportedTypeTotalsAsync(await restarted.GetStatusAsync()));
        Assert.Equal(4, totals.Totals.Values.Sum());
        Assert.Equal(1, totals.Totals["Broker"]);
        Assert.Equal(1, totals.Totals["Real Estate Instructor"]);
        Assert.Equal(1, totals.Totals["Certified Residential Appraiser"]);
        Assert.Equal(1, totals.Totals["Firm / office records"]);
        Assert.Null(totals.Collected);
        Assert.Equal(4, (await restarted.GetImportedTypeTotalsAsync(idle))!.Totals.Values.Sum());
    }

    [Fact]
    public async Task ImportedTypeTotalsUseTheReviewSnapshotInsteadOfThePublishedRoster()
    {
        await using var fixture = await FloridaBulkTestFixture.CreateAsync(false);
        await fixture.Collection.ImportArchiveAsync(await FloridaBulkTestFixture.CreateArchiveAsync(fixture.Root));
        var completed = await fixture.Collection.GetStatusAsync();
        await using var scope = fixture.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var review = new RegulatoryDataSnapshot { State = "Florida", SourceName = "Held import" };
        review.Licensees.Add(new() { State = "Florida", Name = "Test licensee", LicenseNumber = "1", LicenseType = "Sales Associate" });
        review.Licensees.Add(new() { State = "Florida", Name = "Test licensee", LicenseNumber = "2" });
        db.RegulatoryDataSnapshots.Add(review);
        await db.SaveChangesAsync();

        var status = completed with { State = "NeedsReview", ReviewSnapshotId = review.Id };
        var totals = Assert.IsType<CollectorTypeTotals>(await fixture.Collection.GetImportedTypeTotalsAsync(status));
        Assert.Equal(2, totals.Totals.Count);
        Assert.Equal(1, totals.Totals["Sales Associate"]);
        Assert.Equal(1, totals.Totals["Type not reported"]);
    }

    private sealed class RecordingSleepLease : IDisposable
    {
        public int DisposeCount { get; private set; }
        public void Dispose() => DisposeCount++;
    }

    [Fact]
    public async Task PagedSourceRetryAfterStopsWholeFileRetriesAndSurvivesRestart()
    {
        await using var fixture = await FloridaBulkTestFixture.CreateAsync();
        var retryAt = DateTimeOffset.UtcNow.AddDays(2);
        var provider = new RateLimitedDownloader(retryAt);
        await using var collection = fixture.NewCollection(provider: provider);
        await Assert.ThrowsAsync<BulkRosterSourceException>(() => collection.CollectAsync());
        var status = await collection.GetStatusAsync();
        Assert.Equal(1, provider.Calls);
        Assert.Equal("Failed", status.State);
        Assert.True(status.NextRunAtUtc >= retryAt.UtcDateTime);
        await using var restarted = fixture.NewCollection(provider: provider);
        Assert.Equal(status.NextRunAtUtc, (await restarted.GetStatusAsync()).NextRunAtUtc);
    }

    private sealed class RateLimitedDownloader(DateTimeOffset retryAt) : AfterImportProvider(() => { }), IBulkRosterFileDownloader
    {
        public int Calls { get; private set; }
        public Task<BulkRosterDownloadResult> DownloadFileAsync(HttpClient client, string path,
            FloridaBulkFileDefinition file, CancellationToken ct, Action<long, long?> progress)
        {
            Calls++;
            throw new BulkRosterSourceException("Official lookup requested a later retry.", System.Net.HttpStatusCode.TooManyRequests, retryAt);
        }
    }

    [Theory]
    [InlineData(408)]
    [InlineData(429)]
    [InlineData(503)]
    public async Task TransientDownloadRetriesWithoutDiscardingPreviousTransfer(int statusCode)
    {
        await using var fixture = await FloridaBulkTestFixture.CreateAsync(false);
        fixture.Handler.SourceArchive = await FloridaBulkTestFixture.CreateArchiveAsync(fixture.Root);
        fixture.Handler.ResponseOverride = (request, call) => call == 1
            ? new HttpResponseMessage((System.Net.HttpStatusCode)statusCode) { RequestMessage = request }
            : null;
        await fixture.Collection.CollectAsync();
        var status = await fixture.Collection.GetStatusAsync();
        Assert.Equal("Completed", status.State);
        Assert.True(status.RecoveryCount > 0);
        Assert.NotNull(status.LastProgressAtUtc);
        Assert.Equal(7, fixture.Handler.Calls);
        var archive = Path.GetDirectoryName((await fixture.Collection.GetExportPathAsync("manifest.json"))!)!;
        var acquired = JsonSerializer.Deserialize<FloridaBulkManifestEntry[]>(
            await File.ReadAllTextAsync(Path.Combine(archive, "acquired-files.json")))!;
        Assert.Equal(6, acquired.Length);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InterruptedTransferIsRetriedAndOriginalBytesRemainEvidence(bool throwsIo)
    {
        await using var fixture = await FloridaBulkTestFixture.CreateAsync(false);
        fixture.Handler.SourceArchive = await FloridaBulkTestFixture.CreateArchiveAsync(fixture.Root);
        fixture.Handler.ResponseOverride = (request, call) => call == 1
            ? new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StreamContent(new InterruptedSourceStream(throwsIo))
                    { Headers = { ContentLength = 100 } }
            } : null;
        await fixture.Collection.CollectAsync();
        var status = await fixture.Collection.GetStatusAsync();
        Assert.Equal("Completed", status.State);
        Assert.Equal(7, fixture.Handler.Calls);
        var archive = Path.GetDirectoryName((await fixture.Collection.GetExportPathAsync("manifest.json"))!)!;
        Assert.Equal("partial", await File.ReadAllTextAsync(Path.Combine(archive, "failed-attempts", "1",
            FloridaBulkImportService.Definitions[0].RelativePath)));
    }

    [Fact]
    public async Task LongRetryAfterDoesNotHammerSourceAndPersistsItsEarliestRetry()
    {
        await using var fixture = await FloridaBulkTestFixture.CreateAsync();
        await fixture.Collection.ImportArchiveAsync(await FloridaBulkTestFixture.CreateArchiveAsync(fixture.Root));
        var baseline = await fixture.Collection.GetStatusAsync();
        var export = await fixture.Collection.GetExportPathAsync("manifest.json");
        var retryAt = DateTimeOffset.UtcNow.AddDays(2);
        fixture.Handler.ResponseOverride = (request, _) => new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests)
        {
            RequestMessage = request,
            Headers = { RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(retryAt) }
        };
        await Assert.ThrowsAsync<HttpRequestException>(() => fixture.Collection.CollectAsync());
        var failed = await fixture.Collection.GetStatusAsync();
        Assert.Equal(1, fixture.Handler.Calls);
        Assert.Equal("Failed", failed.State);
        Assert.Equal(baseline.SnapshotId, failed.SnapshotId);
        Assert.Equal(export, await fixture.Collection.GetExportPathAsync("manifest.json"));
        Assert.Contains("No immediate retry", failed.Error);
        Assert.True(failed.NextRunAtUtc >= retryAt.UtcDateTime.AddSeconds(-1));
        Assert.NotNull(failed.AttemptArchive);
        var evidence = Path.Combine(fixture.Root, "stored", failed.AttemptArchive!, "failure.json");
        Assert.True(File.Exists(evidence));
        await using var restarted = fixture.NewCollection();
        Assert.Equal(failed.AttemptArchive, (await restarted.GetStatusAsync()).AttemptArchive);
        Assert.Equal(failed.NextRunAtUtc, (await restarted.GetStatusAsync()).NextRunAtUtc);
    }

    [Fact]
    public async Task ShortRetryAfterIsObservedBeforeRetryingTheDownload()
    {
        await using var fixture = await FloridaBulkTestFixture.CreateAsync(false);
        fixture.Handler.SourceArchive = await FloridaBulkTestFixture.CreateArchiveAsync(fixture.Root);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        TimeSpan? retriedAt = null;
        fixture.Handler.ResponseOverride = (request, call) =>
        {
            if (call == 1)
                return new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests)
                {
                    RequestMessage = request,
                    Headers = { RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(6)) }
                };
            if (call == 2) retriedAt = clock.Elapsed;
            return null;
        };
        await fixture.Collection.CollectAsync();
        Assert.True(retriedAt >= TimeSpan.FromSeconds(6));
        Assert.Equal("Completed", (await fixture.Collection.GetStatusAsync()).State);
        Assert.Equal(7, fixture.Handler.Calls);
    }

    [Theory]
    [InlineData(403)]
    [InlineData(404)]
    public async Task PermanentHttpFailureNeverRetriesOrReplacesPublishedRoster(int statusCode)
    {
        await using var fixture = await FloridaBulkTestFixture.CreateAsync(false);
        await fixture.Collection.ImportArchiveAsync(await FloridaBulkTestFixture.CreateArchiveAsync(fixture.Root));
        var original = await fixture.Collection.GetStatusAsync();
        fixture.Handler.ResponseOverride = (request, _) =>
            new HttpResponseMessage((System.Net.HttpStatusCode)statusCode) { RequestMessage = request };
        await Assert.ThrowsAsync<HttpRequestException>(() => fixture.Collection.CollectAsync());
        Assert.Equal(1, fixture.Handler.Calls);
        Assert.Equal(original.SnapshotId, (await fixture.Collection.GetStatusAsync()).SnapshotId);
    }

    [Fact]
    public async Task ProviderBudgetOverridesShorterNamedHttpClientTimeout()
    {
        await using var fixture = await FloridaBulkTestFixture.CreateAsync(false);
        fixture.Handler.SourceArchive = await FloridaBulkTestFixture.CreateArchiveAsync(fixture.Root);
        fixture.Handler.RequestDelay = TimeSpan.FromMilliseconds(30);
        await using var collection = fixture.NewCollection(TimeSpan.FromMilliseconds(1));
        await collection.CollectAsync();
        Assert.Equal("Completed", (await collection.GetStatusAsync()).State);
        Assert.Equal(6, fixture.Handler.Calls);
    }

    [Fact]
    public async Task ManualOnlySourceCannotBecomeDueEvenWithAnEnabledStoredSchedule()
    {
        await using var fixture = await FloridaBulkTestFixture.CreateAsync();
        await using var collection = fixture.NewCollection(provider: new NewHampshireOplcBulkRosterProvider());
        Assert.False(collection.SupportsDownload);
        Assert.Null((await collection.GetStatusAsync()).NextRunAtUtc);
        await Assert.ThrowsAsync<InvalidOperationException>(() => collection.StartAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            collection.SaveScheduleAsync(true, 1, "Days", "09:00", "UTC"));
        using var scheduler = new BulkRefreshBackgroundService(collection,
            fixture.Services.GetRequiredService<ILogger<BulkRefreshBackgroundService>>());
        await scheduler.StartAsync(CancellationToken.None);
        await scheduler.StopAsync(CancellationToken.None);
        Assert.Equal("Idle", (await collection.GetStatusAsync()).State);
        Assert.Equal(0, fixture.Handler.Calls);
    }

    [Fact]
    public async Task CancellationAfterCommitFinishesBookkeepingInsteadOfReportingUnpublishedCancellation()
    {
        await using var fixture = await FloridaBulkTestFixture.CreateAsync(false);
        fixture.Handler.SourceArchive = await FloridaBulkTestFixture.CreateArchiveAsync(fixture.Root);
        using var cancellation = new CancellationTokenSource();
        await using var collection = fixture.NewCollection(provider: new AfterImportProvider(() => cancellation.Cancel()));
        await collection.CollectAsync(cancellation.Token);
        var status = await collection.GetStatusAsync();
        Assert.Equal("Completed", status.State);
        Assert.Null(status.Error);
        Assert.NotNull(status.SnapshotId);
        Assert.NotNull(await collection.GetExportPathAsync("manifest.json"));
        await using var scope = fixture.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.Equal(status.SnapshotId, (await RegulatoryRoster.Published(db.RegulatoryDataSnapshots).FirstAsync()).Id);
    }

    [Fact]
    public async Task FinalizationFailureExplicitlyDisclosesCommittedSnapshot()
    {
        await using var fixture = await FloridaBulkTestFixture.CreateAsync(false);
        fixture.Handler.SourceArchive = await FloridaBulkTestFixture.CreateArchiveAsync(fixture.Root);
        var provider = new AfterImportProvider(() =>
        {
            var archive = Directory.EnumerateDirectories(Path.Combine(fixture.Root, "custom-stored"), "*",
                SearchOption.AllDirectories).Single(path => File.Exists(Path.Combine(path, "manifest.json")));
            Directory.CreateDirectory(Path.Combine(archive, "completion.json"));
        });
        await using var collection = fixture.NewCollection(provider: provider);
        var exception = await Record.ExceptionAsync(() => collection.CollectAsync());
        Assert.True(exception is IOException or UnauthorizedAccessException);
        var status = await collection.GetStatusAsync();
        Assert.Equal("Failed", status.State);
        Assert.Contains("was committed", status.Error);
        Assert.DoesNotContain("No partial snapshot", status.Error);
        await using var scope = fixture.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var snapshot = await db.RegulatoryDataSnapshots.SingleAsync();
        Assert.Equal(RegulatorySnapshotStatuses.Approved, snapshot.Status);
        Assert.Contains(snapshot.Id.ToString(), status.Error);
        Assert.Null(await collection.GetExportPathAsync("manifest.json"));
    }

    [Fact]
    public async Task LaterFileFailurePreservesAcquiredManifestAndPreviousExport()
    {
        await using var fixture = await FloridaBulkTestFixture.CreateAsync(false);
        fixture.Handler.SourceArchive = await FloridaBulkTestFixture.CreateArchiveAsync(fixture.Root);
        await fixture.Collection.ImportArchiveAsync(fixture.Handler.SourceArchive);
        var previousExport = await fixture.Collection.GetExportPathAsync("manifest.json");
        fixture.Handler.ResponseOverride = (request, call) => call == 2
            ? new HttpResponseMessage(System.Net.HttpStatusCode.NotFound) { RequestMessage = request } : null;
        await Assert.ThrowsAsync<HttpRequestException>(() => fixture.Collection.CollectAsync());
        var status = await fixture.Collection.GetStatusAsync();
        var archive = Path.Combine(fixture.Root, "stored", status.AttemptArchive!);
        var acquired = JsonSerializer.Deserialize<FloridaBulkManifestEntry[]>(
            await File.ReadAllTextAsync(Path.Combine(archive, "acquired-files.json")))!;
        var file = Assert.Single(acquired);
        Assert.True(File.Exists(Path.Combine(archive, file.File)));
        Assert.True(File.Exists(Path.Combine(archive, "failure.json")));
        Assert.Equal(previousExport, await fixture.Collection.GetExportPathAsync("manifest.json"));
    }

    [Fact]
    public async Task ComparisonUsesActuallyPublishedRosterInsteadOfStaleCollectionStatus()
    {
        await using var fixture = await FloridaBulkTestFixture.CreateAsync(false);
        var source = await FloridaBulkTestFixture.CreateArchiveAsync(fixture.Root);
        await fixture.Collection.ImportArchiveAsync(source);
        var old = (await fixture.Collection.GetStatusAsync()).SnapshotId;
        await FloridaBulkTestFixture.CreateArchiveAsync(fixture.Root, "Inactive");
        Guid actual;
        await using (var scope = fixture.Services.CreateAsyncScope())
            actual = await scope.ServiceProvider.GetRequiredService<FloridaBulkImportService>().ImportArchiveAsync(source);
        Assert.NotEqual(old, actual);
        await fixture.Collection.ImportArchiveAsync(source);
        var status = await fixture.Collection.GetStatusAsync();
        Assert.Equal(actual, status.SnapshotId);
        Assert.Equal(actual, status.PreviousSnapshotId);
    }

    [Fact]
    public async Task ExhaustedTransfersScheduleRecoveryAfterThreeAttemptsWithAllReceivedBytesRetained()
    {
        await using var fixture = await FloridaBulkTestFixture.CreateAsync(false);
        fixture.Handler.ResponseOverride = (request, _) => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            RequestMessage = request,
            Content = new StreamContent(new InterruptedSourceStream(true))
        };
        using var cancellation = new CancellationTokenSource();
        var collecting = fixture.Collection.CollectAsync(cancellation.Token);
        var status = await fixture.Collection.GetStatusAsync();
        for (var wait = 0; wait < 300 && status.CurrentProgress?.Contains("recovery scheduled") != true; wait++)
        {
            await Task.Delay(100);
            status = await fixture.Collection.GetStatusAsync();
        }
        Assert.Contains("recovery scheduled", status.CurrentProgress);
        Assert.Equal(3, fixture.Handler.Calls);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => collecting);
        status = await fixture.Collection.GetStatusAsync();
        Assert.Equal("Cancelled", status.State);
        Assert.Equal(3, fixture.Handler.Calls);
        var archive = Path.Combine(fixture.Root, "stored", status.AttemptArchive!);
        var relative = FloridaBulkImportService.Definitions[0].RelativePath;
        Assert.Equal("partial", await File.ReadAllTextAsync(Path.Combine(archive, relative)));
        foreach (var attempt in new[] { "1", "2" })
            Assert.Equal("partial", await File.ReadAllTextAsync(Path.Combine(archive, "failed-attempts", attempt, relative)));
        await using var scope = fixture.Services.CreateAsyncScope();
        Assert.False(await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().RegulatoryDataSnapshots.AnyAsync());
    }

    [Fact]
    public async Task PagedCaptureProgressIsRetainedWhenSharedFileRetryStartsOver()
    {
        await using var fixture = await FloridaBulkTestFixture.CreateAsync(false);
        fixture.Handler.SourceArchive = await FloridaBulkTestFixture.CreateArchiveAsync(fixture.Root);
        await using var collection = fixture.NewCollection(provider: new CheckpointDownloader());
        await collection.CollectAsync();
        var archive = Path.GetDirectoryName((await collection.GetExportPathAsync("manifest.json"))!)!;
        var relative = FloridaBulkImportService.Definitions[0].RelativePath;
        var previous = Path.Combine(archive, "failed-attempts", "1", relative);
        Assert.Equal("observed page", await File.ReadAllTextAsync(previous));
        Assert.Equal("retained progress", await File.ReadAllTextAsync(previous + ".progress.json"));
        Assert.Equal("Completed", (await collection.GetStatusAsync()).State);
        var manifest = JsonSerializer.Deserialize<FloridaBulkManifestEntry[]>(
            await File.ReadAllTextAsync(Path.Combine(archive, "manifest.json")))!;
        Assert.All(manifest, file => Assert.Contains("lookup capture", file.Acquisition));
    }

    [Fact]
    public async Task FailedPostCollectionCheckKeepsCaptureThatCanBeImportedWithoutRecollecting()
    {
        await using var fixture = await FloridaBulkTestFixture.CreateAsync(false);
        fixture.Handler.SourceArchive = await FloridaBulkTestFixture.CreateArchiveAsync(fixture.Root);
        var provider = new FailingCheckProvider { FailCheck = true };
        await using var collection = fixture.NewCollection(provider: provider);
        await Assert.ThrowsAsync<InvalidDataException>(() => collection.CollectAsync());
        var failed = await collection.GetStatusAsync();
        Assert.Equal("Failed", failed.State);
        Assert.Contains("Import saved capture", failed.Error);
        var retained = Assert.Single(collection.GetRetainedCaptures());
        var attempt = Path.Combine(fixture.Root, "custom-stored", retained.Attempt);
        Assert.False(File.Exists(Path.Combine(attempt, "manifest.json")));
        var downloads = fixture.Handler.Calls;

        provider.FailCheck = false;
        await collection.StartRetainedImportAsync(retained.Attempt);
        var status = await collection.GetStatusAsync();
        for (var wait = 0; wait < 150 && status.State is not ("Completed" or "Failed" or "NeedsReview"); wait++)
        {
            await Task.Delay(100);
            status = await collection.GetStatusAsync();
        }

        Assert.True(status.State == "Completed", status.Error);
        Assert.NotNull(status.SnapshotId);
        Assert.Equal(downloads, fixture.Handler.Calls);
        Assert.True(File.Exists(Path.Combine(attempt, "manifest.json")));
        Assert.True(File.Exists(Path.Combine(attempt, "retained-import.json")));
        Assert.Empty(collection.GetRetainedCaptures());
    }

    private sealed class FailingCheckProvider : AfterImportProvider, IBulkRosterProvider
    {
        public bool FailCheck { get; set; }
        public FailingCheckProvider() : base(() => { }) { }
        Task<long> IBulkRosterProvider.CheckFileAsync(string path, FloridaBulkFileDefinition file, CancellationToken ct,
            Action<long>? progress) => FailCheck && file == Files[^1]
            ? throw new InvalidDataException("Synthetic post-collection check failure")
            : CheckFileAsync(path, file, ct, progress);
    }

    private sealed class CheckpointDownloader : AfterImportProvider, IBulkRosterFileDownloader
    {
        private int attempts;
        public CheckpointDownloader() : base(() => { }) { }
        public async Task<BulkRosterDownloadResult> DownloadFileAsync(HttpClient client, string path,
            FloridaBulkFileDefinition file, CancellationToken ct, Action<long, long?> progress)
        {
            if (++attempts == 1)
            {
                await File.WriteAllTextAsync(path, "observed page", ct);
                await File.WriteAllTextAsync(path + ".progress.json", "retained progress", ct);
                throw new HttpRequestException("Synthetic failure after a lookup page");
            }
            var bytes = await client.GetByteArrayAsync(file.Url, ct);
            await File.WriteAllBytesAsync(path, bytes, ct);
            return new(bytes.Length, null, null);
        }
    }

    private class AfterImportProvider(Action afterImport) : IBulkRosterProvider
    {
        private readonly IBulkRosterProvider inner = new FloridaBulkRosterProvider();
        public string State => inner.State;
        public string ArchiveFolder => inner.ArchiveFolder;
        public string ParserVersion => inner.ParserVersion;
        public string Layout => inner.Layout;
        public IReadOnlyList<FloridaBulkFileDefinition> Files => inner.Files;
        public string? RowCountUrl => inner.RowCountUrl;
        public Task<long?> GetPublishedRowsAsync(IHttpClientFactory clients, CancellationToken ct) =>
            inner.GetPublishedRowsAsync(clients, ct);
        public Task<long> CheckFileAsync(string path, FloridaBulkFileDefinition file, CancellationToken ct, Action<long>? progress = null) =>
            inner.CheckFileAsync(path, file, ct, progress);
        public Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateAsync(string root, CancellationToken ct,
            Action<string, long, long>? progress) => inner.ValidateAsync(root, ct, progress);
        public async Task<Guid> ImportAsync(IServiceProvider services, string root, CancellationToken ct,
            Action<string, long, long>? progress, Action<long>? staged)
        {
            var id = await inner.ImportAsync(services, root, ct, progress, staged);
            afterImport();
            return id;
        }
    }

    private sealed class InterruptedSourceStream(bool throwsIo) : MemoryStream(Encoding.UTF8.GetBytes("partial"))
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position == Length && throwsIo) throw new IOException("Synthetic connection interruption");
            return base.ReadAsync(buffer, cancellationToken);
        }
    }

    [Fact]
    public async Task ScheduledCompletionEvidencePersistsAcrossManualRunsFailuresAndRestart()
    {
        await using var fixture = await FloridaBulkTestFixture.CreateAsync();
        fixture.Handler.SourceArchive = await FloridaBulkTestFixture.CreateArchiveAsync(fixture.Root);
        await fixture.Collection.StartAsync(scheduled: true);
        var status = await fixture.Collection.GetStatusAsync();
        for (var attempt = 0; attempt < 150 && status.State != "Completed" && status.State != "Failed"; attempt++)
        {
            await Task.Delay(100);
            status = await fixture.Collection.GetStatusAsync();
        }
        Assert.Equal("Completed", status.State);
        Assert.Equal(status.CompletedAtUtc, status.LastScheduledSuccessAtUtc);
        Assert.Equal(status.SnapshotId, status.LastScheduledSuccessSnapshotId);
        await fixture.Collection.CollectAsync();
        var manual = await fixture.Collection.GetStatusAsync();
        Assert.False(manual.ScheduledRun);
        Assert.Equal(status.LastScheduledSuccessAtUtc, manual.LastScheduledSuccessAtUtc);
        await File.WriteAllTextAsync(Path.Combine(fixture.Handler.SourceArchive,
            FloridaBulkImportService.Definitions[0].RelativePath), "Invalid");
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Collection.CollectAsync());
        await using var restarted = fixture.NewCollection();
        var persisted = await restarted.GetStatusAsync();
        Assert.Equal("Failed", persisted.State);
        Assert.Equal(status.LastScheduledSuccessAtUtc, persisted.LastScheduledSuccessAtUtc);
        Assert.Equal(status.SnapshotId, persisted.LastScheduledSuccessSnapshotId);
    }

    [Fact]
    public async Task OverdueWeeklyRefreshPublishesChangedVersionAndPreservesBothRosters()
    {
        await using var fixture = await FloridaBulkTestFixture.CreateAsync(true);
        var archive = await FloridaBulkTestFixture.CreateArchiveAsync(fixture.Root);
        await fixture.Collection.ImportArchiveAsync(archive);
        var previous = (await fixture.Collection.GetStatusAsync()).SnapshotId;
        await FloridaBulkTestFixture.CreateArchiveAsync(fixture.Root, "Inactive");
        fixture.Handler.SourceArchive = archive;
        var path = Path.Combine(fixture.Root, "stored", "status.json");
        var json = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        json["LastSuccessUtc"] = DateTime.UtcNow.AddDays(-8);
        await File.WriteAllTextAsync(path, json.ToJsonString());
        await using var restarted = fixture.NewCollection();
        using var scheduler = new FloridaBulkRefreshBackgroundService(restarted,
            fixture.Services.GetRequiredService<ILogger<FloridaBulkRefreshBackgroundService>>());
        await scheduler.StartAsync(CancellationToken.None);
        FloridaBulkCollectionStatus status = await restarted.GetStatusAsync();
        for (var attempt = 0; attempt < 100 && (status.State != "Completed" || status.SnapshotId == previous); attempt++)
        {
            await Task.Delay(100);
            status = await restarted.GetStatusAsync();
        }
        Assert.Equal("Completed", status.State);
        Assert.NotEqual(previous, status.SnapshotId);
        Assert.Equal(6, fixture.Handler.Calls);
        await using var scope = fixture.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.Equal(2, await db.RegulatoryDataSnapshots.CountAsync());
        Assert.Equal(2, await db.RegulatoryDataSnapshots.CountAsync(s => s.Status == RegulatorySnapshotStatuses.Approved));
        var current = await RegulatoryRoster.Published(db.RegulatoryDataSnapshots).FirstAsync();
        Assert.Equal(status.SnapshotId, current.Id);
        Assert.Equal("Current, Inactive", await db.RegulatoryLicensees.Where(r => r.SnapshotId == current.Id && r.LicenseNumber == "BK12").Select(r => r.LicenseStatus).SingleAsync());
        var stats = await new RegulatoryStatisticsService(db).GetAsync("Florida", bulkOnly: true);
        Assert.Equal(previous, stats.Baseline!.Id);
        Assert.Equal(current.Id, stats.Incoming!.Id);
        Assert.Contains(stats.Records, record => record.Classification == "Status changed");
        await scheduler.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task AdminCancellationRetainsLastSuccessAndAllowsAnotherRunWithoutShuttingDown()
    {
        await using var fixture = await FloridaBulkTestFixture.CreateAsync(true);
        await fixture.Collection.ImportArchiveAsync(await FloridaBulkTestFixture.CreateArchiveAsync(fixture.Root));
        var before = await fixture.Collection.GetStatusAsync();
        var export = await fixture.Collection.GetExportPathAsync("manifest.json");
        await fixture.Collection.StartAsync();
        await fixture.Handler.Requested.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await fixture.Collection.CancelCollectionAsync();
        var stopped = await fixture.Collection.GetStatusAsync();
        Assert.Equal("Cancelled", stopped.State);
        Assert.Equal(before.SnapshotId, stopped.SnapshotId);
        Assert.Equal(before.CompletedAtUtc, stopped.CompletedAtUtc);
        Assert.NotNull(stopped.FinishedAtUtc);
        Assert.Equal(export, await fixture.Collection.GetExportPathAsync("manifest.json"));
        Assert.Contains("No partial snapshot", stopped.Error);
        Assert.True(stopped.NextRunAtUtc >= DateTime.UtcNow.AddDays(7).AddSeconds(-5));
        await fixture.Collection.StartAsync();
        await fixture.Collection.CancelCollectionAsync();
        Assert.Equal("Cancelled", (await fixture.Collection.GetStatusAsync()).State);
        await fixture.Collection.ImportArchiveAsync(await FloridaBulkTestFixture.CreateArchiveAsync(fixture.Root));
        Assert.Equal("Completed", (await fixture.Collection.GetStatusAsync()).State);
    }

    [Fact]
    public async Task DownloadReportsReceivedBytesAgainstSourceContentLengthBeforeCancellation()
    {
        await using var fixture = await FloridaBulkTestFixture.CreateAsync(false);
        fixture.Handler.SimulateTransfer = true;
        await fixture.Collection.StartAsync();
        await fixture.Handler.Transferred.Task.WaitAsync(TimeSpan.FromSeconds(10));
        // The next read begins only after the coordinator has recorded the preceding chunk.
        var progress = Assert.Single((await fixture.Collection.GetStatusAsync()).Files, f => f.Name == "REALESTATE2501LICENSE_1.csv");
        Assert.Equal(128, progress.Bytes);
        Assert.Equal(1024, progress.ExpectedBytes);
        await fixture.Collection.CancelCollectionAsync();
        Assert.Equal("Cancelled", (await fixture.Collection.GetStatusAsync()).State);
    }

    [Fact]
    public async Task BrowseUsesFullArchiveExactCitiesCombinedFiltersAndValidatedLicenseNumbers()
    {
        await using var fixture = await FloridaBulkTestFixture.CreateAsync(false);
        var source = await FloridaBulkTestFixture.CreateArchiveAsync(fixture.Root);
        await fixture.Collection.ImportArchiveAsync(source);
        var browser = new FloridaBulkBrowseService(fixture.Collection);
        var all = await browser.GetAsync(new(), CancellationToken.None);
        Assert.Equal(4, all!.Total);
        var person = await browser.GetAsync(new(Category: "2501", Qualification: "BK",
            County: " dade ", City: " miami ", NameOrLicense: "BK12", Status: "active"), CancellationToken.None);
        Assert.Equal(1, person!.Total);
        Assert.Equal("BK12", Assert.Single(person.Records).LicenseNumber);
        Assert.Equal(0, (await browser.GetAsync(new(City: "MAIN"), CancellationToken.None))!.Total);
        var appraisal = await browser.GetAsync(new(Category: "appraisal", County: "23", City: "MIAMI"), CancellationToken.None);
        Assert.Equal("RD360", Assert.Single(appraisal!.Records).LicenseNumber);
        Assert.Equal("C, A", appraisal.Records[0].Status);
        var secondPage = await browser.GetAsync(new(Page: 1), CancellationToken.None);
        Assert.Equal(4, secondPage!.Total);
        Assert.Empty(secondPage.Records);
        await Assert.ThrowsAsync<ArgumentException>(() => browser.GetAsync(new(Page: -1), CancellationToken.None));
    }

    [Fact]
    public async Task ArchiveImportSurvivesRestartSchedulesFromCompletionAndRetainsLastExportAfterFailure()
    {
        await using var fixture = await FloridaBulkTestFixture.CreateAsync();
        var source = await FloridaBulkTestFixture.CreateArchiveAsync(fixture.Root);
        await fixture.Collection.ImportArchiveAsync(source);
        var status = await fixture.Collection.GetStatusAsync();
        Assert.Equal("Completed", status.State);
        Assert.Equal(status.CompletedAtUtc!.Value.AddDays(7), status.NextRunAtUtc);
        Assert.Equal(6, status.Files.Count);
        Assert.Equal(0, fixture.Handler.Calls);
        var export = await fixture.Collection.GetExportPathAsync("REALESTATE2501LICENSE_1.csv");
        Assert.NotNull(export);
        Assert.True(File.Exists(export));
        Assert.All(status.Files, file => Assert.Contains("not downloaded", file.State));
        await using var restarted = fixture.NewCollection();
        var restored = await restarted.GetStatusAsync();
        Assert.Equal(status.SnapshotId, restored.SnapshotId);
        Assert.Equal(status.NextRunAtUtc, restored.NextRunAtUtc);
        Assert.Equal(export, await restarted.GetExportPathAsync("REALESTATE2501LICENSE_1.csv"));
        await Assert.ThrowsAnyAsync<Exception>(() => restarted.ImportArchiveAsync(Path.Combine(fixture.Root, "missing")));
        Assert.Equal("Failed", (await restarted.GetStatusAsync()).State);
        Assert.Equal(export, await restarted.GetExportPathAsync("REALESTATE2501LICENSE_1.csv"));
        Assert.Equal(status.NextRunAtUtc, (await restarted.GetStatusAsync()).NextRunAtUtc);
        await Assert.ThrowsAsync<ArgumentException>(() => restarted.GetExportPathAsync("../manifest.json"));
    }

    [Fact]
    public async Task StartReturnsBeforeDownloadDuplicateIsRejectedAndStoppingCancelsTheRun()
    {
        await using var fixture = await FloridaBulkTestFixture.CreateAsync(false);
        await fixture.Collection.StartAsync();
        await fixture.Handler.Requested.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("Downloading", (await fixture.Collection.GetStatusAsync()).State);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Collection.StartAsync());
        await fixture.Collection.StopAsync();
        Assert.Equal("Cancelled", (await fixture.Collection.GetStatusAsync()).State);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Collection.StartAsync());
        Assert.Equal(1, fixture.Handler.Calls);
    }

    [Fact]
    public async Task CollectionLockRejectsASecondProcessWithoutReplacingActiveStatus()
    {
        await using var fixture = await FloridaBulkTestFixture.CreateAsync(false);
        await using var first = fixture.NewCollection();
        await using var second = fixture.NewCollection();
        await first.StartAsync();
        await fixture.Handler.Requested.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<InvalidOperationException>(() => second.StartAsync());
        Assert.NotEqual("Failed", (await first.GetStatusAsync()).State);
        await first.CancelCollectionAsync();
        Assert.Equal("Cancelled", (await first.GetStatusAsync()).State);
    }

    [Fact]
    public async Task PendingStatusRecoveryFallsBackPastCorruptNewestCandidate()
    {
        await using var fixture = await FloridaBulkTestFixture.CreateAsync(false);
        await using var first = fixture.NewCollection();
        var root = Path.Combine(fixture.Root, "stored");
        var statusPath = Path.Combine(root, "status.json");
        var validPending = Path.Combine(root, "status.valid.next.json");
        var corruptPending = Path.Combine(root, "status.corrupt.next.json");
        var validStatus = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(statusPath))!;
        validStatus["Status"]!["State"] = "Completed";
        validStatus["Status"]!["CompletedAtUtc"] = DateTime.UtcNow;
        await File.WriteAllTextAsync(validPending, validStatus.ToJsonString());
        await File.WriteAllTextAsync(corruptPending, "{not-json");
        File.SetLastWriteTimeUtc(statusPath, DateTime.UtcNow.AddMinutes(-2));
        File.SetLastWriteTimeUtc(validPending, DateTime.UtcNow.AddMinutes(-1));
        File.SetLastWriteTimeUtc(corruptPending, DateTime.UtcNow);
        await using var restarted = fixture.NewCollection();
        Assert.Equal("Completed", (await restarted.GetStatusAsync()).State);
    }

    [Fact]
    public async Task AtomicCheckpointWriteLeavesOneValidReplacement()
    {
        var root = Path.Combine(Path.GetTempPath(), "collector-checkpoint-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "checkpoint.json");
            await ScrapingCollectorKit.SaveJsonAsync(path, new { version = 1 }, CancellationToken.None);
            await ScrapingCollectorKit.SaveJsonAsync(path, new { version = 2 }, CancellationToken.None);
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(path));
            Assert.Equal(2, document.RootElement.GetProperty("version").GetInt32());
            Assert.Empty(Directory.EnumerateFiles(root, "*.tmp"));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task DisabledWeeklySchedulerNeverAutopopulatesAndShowsNoNextRun()
    {
        await using var fixture = await FloridaBulkTestFixture.CreateAsync(false);
        using var scheduler = new FloridaBulkRefreshBackgroundService(fixture.Collection,
            fixture.Services.GetRequiredService<ILogger<FloridaBulkRefreshBackgroundService>>());
        await scheduler.StartAsync(CancellationToken.None);
        Assert.Equal("Idle", (await fixture.Collection.GetStatusAsync()).State);
        Assert.Null((await fixture.Collection.GetStatusAsync()).NextRunAtUtc);
        Assert.Equal(0, fixture.Handler.Calls);
        await scheduler.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task InterruptedStatusIsTransparentAndDoesNotErasePreviousSuccess()
    {
        await using var fixture = await FloridaBulkTestFixture.CreateAsync();
        var source = await FloridaBulkTestFixture.CreateArchiveAsync(fixture.Root);
        await fixture.Collection.ImportArchiveAsync(source);
        var before = await fixture.Collection.GetStatusAsync();
        var statusPath = Path.Combine(fixture.Root, "stored", "status.json");
        var json = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(statusPath))!;
        json["Status"]!["State"] = "Importing";
        await File.WriteAllTextAsync(statusPath, json.ToJsonString());
        await using var restarted = fixture.NewCollection();
        var status = await restarted.GetStatusAsync();
        Assert.Equal("Interrupted", status.State);
        Assert.Contains("stopped", status.Error);
        Assert.Equal(before.NextRunAtUtc, status.NextRunAtUtc);
        Assert.NotNull(await restarted.GetExportPathAsync("manifest.json"));
    }

    [Fact]
    public async Task EnabledWeeklySchedulerDoesNotRefetchARecentlyCompletedArchive()
    {
        await using var fixture = await FloridaBulkTestFixture.CreateAsync(true);
        await fixture.Collection.ImportArchiveAsync(await FloridaBulkTestFixture.CreateArchiveAsync(fixture.Root));
        await using var restarted = fixture.NewCollection();
        using var scheduler = new FloridaBulkRefreshBackgroundService(restarted,
            fixture.Services.GetRequiredService<ILogger<FloridaBulkRefreshBackgroundService>>());
        await scheduler.StartAsync(CancellationToken.None);
        Assert.Equal("Completed", (await restarted.GetStatusAsync()).State);
        Assert.Equal(0, fixture.Handler.Calls);
        await scheduler.StopAsync(CancellationToken.None);
    }
}

internal sealed class FloridaBulkTestFixture : IAsyncDisposable
{
    public BulkCollectionService NewPowerAwareCollection(Func<IDisposable> acquire) =>
        new PowerAwareCollection(this, acquire);

    private sealed class PowerAwareCollection(FloridaBulkTestFixture fixture, Func<IDisposable> acquire)
        : BulkCollectionService(fixture.Services.GetRequiredService<IServiceScopeFactory>(),
            new TestHttpFactory(fixture.Handler), new TestLifetime(), new TestEnvironment(fixture.Root),
            new FloridaBulkCollectionOptions { ArchiveDirectory = "power-test", WeeklyEnabled = false },
            fixture.Services.GetRequiredService<ILogger<BulkCollectionService>>(), new PowerTestProvider())
    {
        protected override IDisposable AcquireSleepPrevention() => acquire();
    }

    private sealed class PowerTestProvider : IBulkRosterProvider
    {
        private readonly IBulkRosterProvider inner = new FloridaBulkRosterProvider();
        public string State => inner.State;
        public string ArchiveFolder => inner.ArchiveFolder;
        public string ParserVersion => inner.ParserVersion;
        public string Layout => inner.Layout;
        public IReadOnlyList<FloridaBulkFileDefinition> Files => inner.Files;
        public string? RowCountUrl => inner.RowCountUrl;
        public Task<long?> GetPublishedRowsAsync(IHttpClientFactory clients, CancellationToken ct) =>
            inner.GetPublishedRowsAsync(clients, ct);
        public Task<long> CheckFileAsync(string path, FloridaBulkFileDefinition file, CancellationToken ct, Action<long>? progress = null) =>
            inner.CheckFileAsync(path, file, ct, progress);
        public Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateAsync(string root, CancellationToken ct,
            Action<string, long, long>? progress) => inner.ValidateAsync(root, ct, progress);
        public async Task<Guid> ImportAsync(IServiceProvider services, string root, CancellationToken ct,
            Action<string, long, long>? progress, Action<long>? staged)
        {
            var db = services.GetRequiredService<ApplicationDbContext>();
            var snapshot = new RegulatoryDataSnapshot
            {
                State = State, SourceName = "Power lifecycle test", ParserVersion = ParserVersion,
                Status = RegulatorySnapshotStatuses.Approved, RetrievedAtUtc = DateTime.UtcNow,
                ActivatedAtUtc = DateTime.UtcNow
            };
            db.RegulatoryDataSnapshots.Add(snapshot);
            await db.SaveChangesAsync(ct);
            return snapshot.Id;
        }
    }

    public string Root { get; }
    public ServiceProvider Services { get; }
    public FloridaBulkCollectionService Collection { get; }
    public BlockingBulkHandler Handler { get; }
    private readonly bool weeklyEnabled;

    private FloridaBulkTestFixture(string root, ServiceProvider services, BlockingBulkHandler handler, bool enabled)
    {
        Root = root;
        Services = services;
        Handler = handler;
        weeklyEnabled = enabled;
        Collection = NewCollection();
    }

    public FloridaBulkCollectionService NewCollection() => new(Services.GetRequiredService<IServiceScopeFactory>(),
        new TestHttpFactory(Handler), new TestLifetime(), new TestEnvironment(Root),
        Options.Create(new FloridaBulkCollectionOptions { ArchiveDirectory = "stored", WeeklyEnabled = weeklyEnabled }),
        Services.GetRequiredService<ILogger<FloridaBulkCollectionService>>());

    public BulkCollectionService NewCollection(TimeSpan? clientTimeout = null, IBulkRosterProvider? provider = null) =>
        new(Services.GetRequiredService<IServiceScopeFactory>(), new TestHttpFactory(Handler, timeout: clientTimeout),
            new TestLifetime(), new TestEnvironment(Root),
            new FloridaBulkCollectionOptions { ArchiveDirectory = "custom-stored", WeeklyEnabled = weeklyEnabled },
            Services.GetRequiredService<ILogger<BulkCollectionService>>(), provider ?? new FloridaBulkRosterProvider());

    public TexasBulkCollectionService NewTexasCollection() => new(Services.GetRequiredService<IServiceScopeFactory>(),
        new TestHttpFactory(Handler, "TexasBulk"), new TestLifetime(), new TestEnvironment(Root),
        Options.Create(new TexasBulkCollectionOptions { ArchiveDirectory = "texas-stored", WeeklyEnabled = weeklyEnabled }),
        Services.GetRequiredService<ILogger<TexasBulkCollectionService>>());

    public CaliforniaBulkCollectionService NewCaliforniaCollection() => new(Services.GetRequiredService<IServiceScopeFactory>(),
        new TestHttpFactory(Handler, "CaliforniaBulk"), new TestLifetime(), new TestEnvironment(Root),
        Options.Create(new CaliforniaBulkCollectionOptions { ArchiveDirectory = "california-stored", WeeklyEnabled = weeklyEnabled }),
        Services.GetRequiredService<ILogger<CaliforniaBulkCollectionService>>());

    public NevadaBulkCollectionService NewNevadaCollection() => new(Services.GetRequiredService<IServiceScopeFactory>(),
        new TestHttpFactory(Handler, "NevadaBulk"), new TestLifetime(), new TestEnvironment(Root),
        Options.Create(new NevadaBulkCollectionOptions { ArchiveDirectory = "nevada-stored", WeeklyEnabled = weeklyEnabled }),
        Services.GetRequiredService<ILogger<NevadaBulkCollectionService>>());

    public NorthDakotaBulkCollectionService NewNorthDakotaCollection(INorthDakotaNdrecSession? session = null) => new(Services.GetRequiredService<IServiceScopeFactory>(),
        new TestHttpFactory(Handler, "North DakotaBulk"), new TestLifetime(), new TestEnvironment(Root),
        Options.Create(new NorthDakotaBulkCollectionOptions { ArchiveDirectory = "ndrec-stored", WeeklyEnabled = false }),
        Services.GetRequiredService<ILogger<NorthDakotaBulkCollectionService>>(),
        sessions: session is null ? null : _ => Task.FromResult(session));

    public ArkansasBulkCollectionService NewArkansasCollection(HttpMessageHandler handler) => new(
        Services.GetRequiredService<IServiceScopeFactory>(), new TestHttpFactory(handler, "ArkansasBulk"),
        new TestLifetime(), new TestEnvironment(Root),
        Options.Create(new ArkansasBulkCollectionOptions { ArchiveDirectory = "arec-stored", WeeklyEnabled = false }),
        Services.GetRequiredService<ILogger<ArkansasBulkCollectionService>>());

    public TennesseeBulkCollectionService NewTennesseeCollection(HttpMessageHandler handler) => new(
        Services.GetRequiredService<IServiceScopeFactory>(), new TestHttpFactory(handler, "TennesseeBulk"),
        new TestLifetime(), new TestEnvironment(Root),
        Options.Create(new TennesseeBulkCollectionOptions { ArchiveDirectory = "tennessee-stored", WeeklyEnabled = false }),
        Services.GetRequiredService<ILogger<TennesseeBulkCollectionService>>());

    public MississippiBulkCollectionService NewMississippiCollection(HttpMessageHandler handler) => new(
        Services.GetRequiredService<IServiceScopeFactory>(), new TestHttpFactory(handler, "MississippiBulk"),
        new TestLifetime(), new TestEnvironment(Root),
        Options.Create(new MississippiBulkCollectionOptions { ArchiveDirectory = "mrec-stored", WeeklyEnabled = false }),
        Services.GetRequiredService<ILogger<MississippiBulkCollectionService>>());

    public GeorgiaBulkCollectionService NewGeorgiaCollection(HttpMessageHandler handler) => new(
        Services.GetRequiredService<IServiceScopeFactory>(), new TestHttpFactory(handler, "GeorgiaBulk"),
        new TestLifetime(), new TestEnvironment(Root),
        Options.Create(new GeorgiaBulkCollectionOptions { ArchiveDirectory = "grec-stored", WeeklyEnabled = false }),
        Services.GetRequiredService<ILogger<GeorgiaBulkCollectionService>>());

    public static async Task<FloridaBulkTestFixture> CreateAsync(bool weeklyEnabled = true)
    {
        BulkCollectionService.VerificationAlarmEnabled = false;
        var root = Path.Combine(Directory.GetCurrentDirectory(), ".florida-bulk-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ApplicationDbContext>(o => o.UseSqlite($"Data Source={Path.Combine(root, "test.db")};Pooling=False"));
        services.AddScoped<FloridaBulkImportService>();
        services.AddScoped<TexasBulkImportService>();
        services.AddScoped<CaliforniaBulkImportService>();
        services.AddScoped<NevadaNredBulkImportService>();
        services.AddScoped<NorthDakotaNdrecBulkImportService>();
        services.AddScoped<ArkansasArecBulkImportService>();
        services.AddScoped<TennesseeVerifyImportService>();
        services.AddScoped<MississippiMrecImportService>();
        services.AddScoped<GeorgiaGrecRosterImportService>();
        var provider = services.BuildServiceProvider();
        await using (var scope = provider.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Database.EnsureCreatedAsync();
        return new(root, provider, new BlockingBulkHandler(), weeklyEnabled);
    }

    public static async Task<string> CreateArchiveAsync(string root, string secondaryStatus = "Active")
    {
        var archive = Path.Combine(root, "input");
        Directory.CreateDirectory(archive);
        var entries = new List<FloridaBulkManifestEntry>();
        foreach (var d in FloridaBulkImportService.Definitions)
        {
            string[] fields = d.Columns switch
            {
                12 => ["BK", "Broker", "BK12", "Person", "1 MAIN ST", "", "MIAMI FL 33101", "09/30/2027", "123", "CE", "14", "06/30/2025"],
                20 => ["64", "RD", "Appraiser", "", "", "1 MAIN ST", "", "", "MIAMI", "FL", "33101", "23", "0000360", "C", "A", "01/25/1994", "09/13/2000", "11/30/2028", "", "1"],
                _ => ["2501 Real Estate Broker or Sales", "Person Example", "", "BK Broker", "1 MAIN ST", "", "", "MIAMI", "FL", "33101", "Dade", "12",
                    "Current", secondaryStatus, "09-NOV-99", "24-JAN-08", "30-SEP-27", "BK12", "", "Firm Example", "34"]
            };
            if (d.Name == "RealEstateCorpLicense.csv")
            {
                fields[0] = "2502 Real Estate Corporation"; fields[1] = "Firm Example"; fields[3] = "CQ RE Corp."; fields[11] = "34"; fields[17] = "CQ34";
            }
            if (d.Name == "RealEstateSchoolLicense.csv")
            {
                fields[0] = "2505 Real Estate Instructor"; fields[1] = "Instructor Example"; fields[3] = "ZH RE Instructor"; fields[17] = "ZH12";
            }
            var path = Path.Combine(archive, d.RelativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var bytes = Encoding.UTF8.GetBytes("\"" + string.Join("\",\"", fields) + "\"\n");
            await File.WriteAllBytesAsync(path, bytes);
            entries.Add(new(d.RelativePath, 1, bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)), d.Url,
                new DateTimeOffset(2026, 10, 31, 15, 26, 50, TimeSpan.Zero), "synthetic archive", new() { [d.Columns.ToString()] = 1 }));
        }
        await File.WriteAllTextAsync(Path.Combine(archive, "manifest.json"), JsonSerializer.Serialize(entries));
        return archive;
    }

    public async ValueTask DisposeAsync()
    {
        await Collection.DisposeAsync();
        await Services.DisposeAsync();
        Handler.Dispose();
        Directory.Delete(Root, true);
        var parent = Path.GetDirectoryName(Root)!;
        if (Directory.Exists(parent) && !Directory.EnumerateFileSystemEntries(parent).Any()) Directory.Delete(parent);
    }

    private sealed class TestHttpFactory(HttpMessageHandler handler, string expectedName = "FloridaBulk",
        TimeSpan? timeout = null) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            Assert.Equal(expectedName, name);
            return new HttpClient(handler, false) { Timeout = timeout ?? TimeSpan.FromSeconds(100) };
        }
    }
    private sealed class TestLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }
    private sealed class TestEnvironment(string root) : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "Tests";
        public string EnvironmentName { get; set; } = "Testing";
        public string ContentRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = root;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }
}

internal sealed class BlockingBulkHandler : HttpMessageHandler
{
    public int PublishedRows { get; set; } = 3;
    public string? SourceArchive { get; set; }
    public int Calls;
    public bool SimulateTransfer { get; set; }
    public TimeSpan RequestDelay { get; set; }
    public Func<HttpRequestMessage, int, HttpResponseMessage?>? ResponseOverride { get; set; }
    public TaskCompletionSource Requested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Transferred { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var call = Interlocked.Increment(ref Calls);
        Requested.TrySetResult();
        if (RequestDelay > TimeSpan.Zero) await Task.Delay(RequestDelay, cancellationToken);
        if (ResponseOverride?.Invoke(request, call) is { } overridden) return overridden;
        if (SourceArchive is not null)
        {
            if (request.RequestUri!.AbsoluteUri == TexasBulkImportService.RowCountUrl)
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    RequestMessage = request,
                    Content = new StringContent($"[{{\"count\":\"{PublishedRows}\"}}]")
                };
            var definition = FloridaBulkImportService.Definitions.Concat(TexasBulkImportService.Definitions).Concat(CaliforniaBulkImportService.Definitions)
                .Concat(NevadaNredBulkImportService.Definitions)
                .Single(d => d.Url == request.RequestUri!.AbsoluteUri);
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new ByteArrayContent(await File.ReadAllBytesAsync(Path.Combine(SourceArchive, definition.RelativePath), cancellationToken))
            };
        }
        if (SimulateTransfer)
        {
            var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StreamContent(new PartialDownloadStream(Transferred))
            };
            response.Content.Headers.ContentLength = 1024;
            return response;
        }
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        throw new InvalidOperationException("The synthetic handler must never download.");
    }

    private sealed class PartialDownloadStream(TaskCompletionSource transferred) : Stream
    {
        private bool sent;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => 1024;
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!sent)
            {
                await Task.Delay(1100, cancellationToken);
                buffer.Span[..128].Fill((byte)'x');
                sent = true;
                return 128;
            }
            transferred.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
