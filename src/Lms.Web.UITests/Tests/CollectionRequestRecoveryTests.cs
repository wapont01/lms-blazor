using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Authentication;
using Lms.Web.Services;
using Xunit;

namespace Lms.Web.UITests.Tests;

public sealed class CollectionRequestRecoveryTests
{
    [Theory]
    [InlineData("Arkansas")]
    [InlineData("Georgia")]
    [InlineData("Mississippi")]
    [InlineData("Tennessee")]
    [InlineData("North Dakota")]
    [InlineData("South Dakota")]
    [InlineData("New Mexico")]
    public async Task NativeScrapersUseSharedSocketRecoveryAndCancelWithoutPublishing(string state)
    {
        var root = Path.Combine(Path.GetTempPath(), "collection-recovery-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var provider = Provider(state, root);
            using var handler = new BlockedSocketHandler();
            using var client = new HttpClient(handler);
            using var stop = new CancellationTokenSource();
            var output = Path.Combine(root, provider.Files[0].Name);
            var recoveryReports = new List<string>();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                ((IBulkRosterFileDownloader)provider).DownloadFileAsync(client, output, provider.Files[0], stop.Token,
                    (_, _) => { }, (message, _, _) =>
                    {
                        if (!message.Contains("bounded socket recovery", StringComparison.Ordinal)) return;
                        recoveryReports.Add(message);
                        stop.Cancel();
                    }));
            Assert.Equal(1, handler.Calls);
            Assert.Single(recoveryReports);
            Assert.False(File.Exists(output));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("Arkansas")]
    [InlineData("Georgia")]
    [InlineData("Mississippi")]
    [InlineData("Tennessee")]
    [InlineData("North Dakota")]
    [InlineData("South Dakota")]
    [InlineData("New Mexico")]
    public async Task NativeTimeoutsAreReportedAndRemainCancellable(string state)
    {
        var root = Path.Combine(Path.GetTempPath(), "collection-timeout-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var provider = Provider(state, root);
            using var client = new HttpClient(new TimeoutHandler());
            using var stop = new CancellationTokenSource();
            var output = Path.Combine(root, provider.Files[0].Name);
            var reported = false;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                ((IBulkRosterFileDownloader)provider).DownloadFileAsync(client, output, provider.Files[0], stop.Token,
                    (_, _) => { }, (message, _, _) =>
                    {
                        if (!message.Contains("retrying", StringComparison.OrdinalIgnoreCase)) return;
                        reported = true;
                        stop.Cancel();
                    }));
            Assert.True(reported);
            Assert.False(File.Exists(output));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(10013)]
    [InlineData(10065)]
    public async Task WindowsSocketRecoveryRetainsADeadlineAndCannotRestartAtTheFileBoundary(int code)
    {
        var clock = new TestClock();
        var waits = new List<TimeSpan>();
        var reports = new List<string>();
        var recovery = new CollectionRequestRecovery(reports.Add, clock, (wait, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            waits.Add(wait);
            clock.Advance(wait);
            return Task.CompletedTask;
        });
        HttpRequestException error;
        do
        {
            error = new HttpRequestException("Blocked socket", new SocketException(code));
            Assert.True(CollectionRequestRecovery.IsRecoverable(error, default));
        } while (await recovery.WaitToRetryAsync(error, default));

        Assert.Equal(9, waits.Count);
        Assert.All(waits, wait => Assert.Equal(TimeSpan.FromSeconds(30), wait));
        Assert.True(clock.Elapsed < TimeSpan.FromMinutes(5));
        Assert.False(CollectionRequestRecovery.IsRecoverable(error, default));
        Assert.Contains(reports, report => report.Contains("five-minute", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task OrdinaryTransientFailuresScheduleCappedRecoveryAfterEachRequestBurst()
    {
        var waits = new List<TimeSpan>();
        var recovery = new CollectionRequestRecovery(_ => { }, TimeProvider.System, (wait, _) =>
        {
            waits.Add(wait);
            return Task.CompletedTask;
        });
        var error = new HttpRequestException("Connection reset");
        Assert.True(await recovery.WaitToRetryAsync(error, default));
        Assert.True(await recovery.WaitToRetryAsync(error, default));
        Assert.True(await recovery.WaitToRetryAsync(error, default));
        for (var burst = 0; burst < 4; burst++)
            for (var attempt = 0; attempt < 3; attempt++)
                Assert.True(await recovery.WaitToRetryAsync(error, default));
        Assert.Equal(new[] { 5, 10, 120, 5, 10, 240, 5, 10, 480, 5, 10, 900, 5, 10, 900 },
            waits.Select(wait => (int)wait.TotalSeconds));
        Assert.True(CollectionRequestRecovery.IsRecoverable(error, default));
    }

    [Fact]
    public async Task ScheduledRecoveryHonorsAStateSpecificMaximumWait()
    {
        var waits = new List<TimeSpan>();
        var recovery = new CollectionRequestRecovery(_ => { }, TimeProvider.System, (wait, _) =>
        {
            waits.Add(wait);
            return Task.CompletedTask;
        }, TimeSpan.FromMinutes(3));
        var error = new HttpRequestException("Connection reset");
        for (var attempt = 0; attempt < 15; attempt++)
            Assert.True(await recovery.WaitToRetryAsync(error, default));

        Assert.All(waits.Where(wait => wait >= TimeSpan.FromMinutes(2)),
            wait => Assert.InRange(wait, TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(3)));
        Assert.Equal(TimeSpan.FromMinutes(3), waits.Last());
    }

    [Fact]
    public async Task SourceRetryAfterOverridesBackoffButLongPausesStopImmediateRetries()
    {
        var waits = new List<TimeSpan>();
        var clock = new TestClock();
        var recovery = new CollectionRequestRecovery(_ => { }, clock, (wait, _) =>
        {
            waits.Add(wait);
            clock.Advance(wait);
            return Task.CompletedTask;
        });
        using var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(45));
        var shortPause = Assert.Throws<BulkRosterSourceException>(() =>
            CollectionRequestRecovery.EnsureSuccess(response, "Test source"));
        Assert.True(await recovery.WaitToRetryAsync(shortPause, default));
        Assert.InRange(Assert.Single(waits).TotalSeconds, 44, 46);

        var supportedPause = new BulkRosterSourceException("Wait", HttpStatusCode.ServiceUnavailable,
            clock.GetUtcNow().AddMinutes(2));
        Assert.True(await recovery.WaitToRetryAsync(supportedPause, default));
        Assert.InRange(waits.Last().TotalSeconds, 119, 121);
        var longPause = new BulkRosterSourceException("Wait", HttpStatusCode.ServiceUnavailable,
            clock.GetUtcNow().AddHours(2));
        Assert.False(await recovery.WaitToRetryAsync(longPause, default));
        Assert.Equal(2, waits.Count);
        Assert.False(CollectionRequestRecovery.IsRecoverable(longPause, default));
    }

    [Fact]
    public async Task CancellationDuringRecoveryPropagatesImmediately()
    {
        using var stop = new CancellationTokenSource();
        var recovery = new CollectionRequestRecovery(_ => { }, TimeProvider.System, (_, ct) =>
        {
            stop.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            recovery.WaitToRetryAsync(new SocketException(10065), stop.Token));
        Assert.False(CollectionRequestRecovery.IsRecoverable(new HttpRequestException(), stop.Token));
    }

    [Fact]
    public void AuthorizationValidationAndLocalDiskErrorsAreNotRetried()
    {
        foreach (var error in new Exception[]
        {
            new HttpRequestException("Forbidden", null, HttpStatusCode.Forbidden),
            new HttpRequestException("Unauthorized", null, HttpStatusCode.Unauthorized),
            new HttpRequestException("Not found", null, HttpStatusCode.NotFound),
            new InvalidDataException("Invalid source schema"),
            new IOException("Disk full"),
            new UnauthorizedAccessException("Cannot save checkpoint"),
            new HttpRequestException("TLS certificate rejected", new AuthenticationException("Certificate invalid")),
            new HttpRequestException(HttpRequestError.SecureConnectionError, "TLS rejected")
        })
            Assert.False(CollectionRequestRecovery.IsRecoverable(error, default));
    }

    [Fact]
    public async Task ScheduledRecoveryCanBeCancelledAndDoesNotRetryPermanentErrors()
    {
        using var stop = new CancellationTokenSource();
        var recovery = new CollectionRequestRecovery(_ => { }, TimeProvider.System, (wait, ct) =>
        {
            if (wait >= TimeSpan.FromSeconds(120)) stop.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        });
        var timeout = new TimeoutException("Read timed out");
        Assert.True(await recovery.WaitToRetryAsync(timeout, stop.Token));
        Assert.True(await recovery.WaitToRetryAsync(timeout, stop.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => recovery.WaitToRetryAsync(timeout, stop.Token));
        var noRetry = new CollectionRequestRecovery(_ => throw new InvalidOperationException("Must not report retry"));
        Assert.False(await noRetry.WaitToRetryAsync(
            new HttpRequestException("Forbidden", null, HttpStatusCode.Forbidden), default));
        Assert.False(await noRetry.WaitToRetryAsync(new IOException("Disk full"), default));
    }

    [Fact]
    public async Task ScheduledRecoveryHonorsProviderSpecificMaximumWait()
    {
        var waits = new List<TimeSpan>();
        var recovery = new CollectionRequestRecovery(_ => { }, TimeProvider.System,
            (wait, _) =>
            {
                waits.Add(wait);
                return Task.CompletedTask;
            },
            TimeSpan.FromMinutes(2));
        var timeout = new TimeoutException("Read timed out");

        await recovery.WaitToRetryAsync(timeout, default);
        await recovery.WaitToRetryAsync(timeout, default);
        await recovery.WaitToRetryAsync(timeout, default);
        await recovery.WaitToRetryAsync(timeout, default);
        await recovery.WaitToRetryAsync(timeout, default);
        await recovery.WaitToRetryAsync(timeout, default);
        await recovery.WaitToRetryAsync(timeout, default);
        await recovery.WaitToRetryAsync(timeout, default);

        Assert.Contains(TimeSpan.FromMinutes(2), waits);
        Assert.DoesNotContain(waits, wait => wait > TimeSpan.FromMinutes(2));
    }

    [Fact]
    public async Task SuspensionCannotResetOrExtendSocketRecovery()
    {
        var clock = new TestClock();
        var recovery = new CollectionRequestRecovery(_ => { }, clock, (_, _) =>
        {
            clock.Advance(TimeSpan.FromHours(1));
            return Task.CompletedTask;
        });
        var error = new HttpRequestException("Socket", new SocketException(10013));
        Assert.False(await recovery.WaitToRetryAsync(error, default));
        Assert.False(CollectionRequestRecovery.IsRecoverable(error, default));
    }

    private static IBulkRosterProvider Provider(string state, string root) => state switch
    {
        "Arkansas" => new ArkansasArecBulkRosterProvider(Path.Combine(root, "checkpoints")),
        "Georgia" => new GeorgiaGrecBulkRosterProvider(Path.Combine(root, "checkpoints")),
        "Mississippi" => new MississippiMrecBulkRosterProvider(),
        "Tennessee" => new TennesseeVerifyBulkRosterProvider(),
        "North Dakota" => new NorthDakotaNdrecBulkRosterProvider(Path.Combine(root, "checkpoint.json")),
        "South Dakota" => new SouthDakotaSdrecBulkRosterProvider(null),
        "New Mexico" => new NewMexicoRldBulkRosterProvider(Path.Combine(root, "checkpoints")),
        _ => throw new ArgumentOutOfRangeException(nameof(state))
    };

    private sealed class TestClock : TimeProvider
    {
        public TimeSpan Elapsed { get; private set; }
        public void Advance(TimeSpan time) => Elapsed += time;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Elapsed.Ticks;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow.Add(Elapsed);
    }

    private sealed class BlockedSocketHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            throw new HttpRequestException("Socket blocked", new SocketException(10065));
        }

    }

    private sealed class TimeoutHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            throw new TimeoutException("Socket read timed out");
    }
}
