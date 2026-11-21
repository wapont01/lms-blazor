using System.ComponentModel;
using System.Runtime.InteropServices;
using Lms.Web.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace Lms.Web.UITests.Tests;

public sealed class CollectionSleepPreventionTests
{
    [Fact]
    public async Task IndependentRequestsSurviveOtherCollectionsAndAsyncDisposal()
    {
        var active = new Dictionary<SafeFileHandle, HashSet<int>>();
        bool Set(SafeFileHandle handle, int type)
        {
            if (!active.TryGetValue(handle, out var requests))
                active[handle] = requests = [];
            return requests.Add(type);
        }
        bool Clear(SafeFileHandle handle, int type) => active[handle].Remove(type);
        using var firstHandle = new SafeFileHandle(new IntPtr(1), false);
        using var secondHandle = new SafeFileHandle(new IntPtr(2), false);
        var first = CollectionSleepPrevention.Acquire(firstHandle, "Florida", NullLogger.Instance, Set, Clear);
        var second = CollectionSleepPrevention.Acquire(secondHandle, "Texas", NullLogger.Instance, Set, Clear);
        await Task.Run(first.Dispose);
        first.Dispose();
        Assert.True(firstHandle.IsClosed);
        Assert.Empty(active[firstHandle]);
        Assert.False(secondHandle.IsClosed);
        Assert.Equal(2, active[secondHandle].Count);
        await Task.Run(second.Dispose);
        Assert.Empty(active[secondHandle]);
        Assert.True(secondHandle.IsClosed);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void FailedAcquisitionClosesHandleAndRollsBackEarlierRequests(int failedCall)
    {
        using var handle = new SafeFileHandle(new IntPtr(1), false);
        var active = new HashSet<int>();
        var calls = 0;
        bool Set(SafeFileHandle _, int type)
        {
            if (++calls != failedCall) return active.Add(type);
            Marshal.SetLastPInvokeError(5);
            return false;
        }
        var error = Assert.Throws<Win32Exception>(() =>
            CollectionSleepPrevention.Acquire(handle, "Florida", NullLogger.Instance, Set,
                (_, type) => active.Remove(type)));
        Assert.Equal(5, error.NativeErrorCode);
        Assert.Empty(active);
        Assert.True(handle.IsClosed);
    }

    [Fact]
    public void ClearFailureIsLoggedAndStillClosesHandle()
    {
        using var handle = new SafeFileHandle(new IntPtr(1), false);
        var logger = new RecordingLogger();
        var clears = 0;
        var lease = CollectionSleepPrevention.Acquire(handle, "Florida", logger, (_, _) => true,
            (_, _) => { clears++; Marshal.SetLastPInvokeError(5); return false; });
        lease.Dispose();
        lease.Dispose();
        Assert.Equal(2, clears);
        Assert.Equal(2, logger.Errors.Count);
        Assert.All(logger.Errors, error => Assert.IsType<Win32Exception>(error));
        Assert.True(handle.IsClosed);
    }

    [Fact]
    public async Task WindowsNativeRequestsCanBeAcquiredAndReleasedAcrossAwait()
    {
        if (!OperatingSystem.IsWindows()) return;
        var logger = new RecordingLogger();
        var lease = CollectionSleepPrevention.Acquire("test", logger);
        Assert.NotNull(lease);
        await Task.Run(lease.Dispose);
        Assert.Empty(logger.Errors);
    }

    private sealed class RecordingLogger : ILogger
    {
        public List<Exception?> Errors { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (level == LogLevel.Error) Errors.Add(exception);
        }
    }
}
