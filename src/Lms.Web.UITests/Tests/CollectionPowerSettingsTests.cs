using Lms.Web.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Lms.Web.UITests.Tests;

public sealed class CollectionPowerSettingsTests
{
    [Fact]
    public void SavedAcAndBatteryPoliciesSurviveRestartAndRejectCorruptFiles()
    {
        var file = Path.Combine(Path.GetTempPath(), $"collection-power-{Guid.NewGuid():N}.json");
        try
        {
            var store = new CollectionPowerSettings(file);
            store.Save(new(false, true));
            var restarted = new CollectionPowerSettings(file);
            Assert.False(CollectionPowerSettings.ShouldPrevent(restarted.Get(), 1));
            Assert.True(CollectionPowerSettings.ShouldPrevent(restarted.Get(), 0));
            File.WriteAllText(file, "not-json");
            Assert.Throws<System.Text.Json.JsonException>(() => new CollectionPowerSettings(file).Get());
            File.WriteAllText(file, "null");
            Assert.Throws<InvalidDataException>(() => new CollectionPowerSettings(file).Get());
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void SoundMuteSurvivesRestartAndCorruptFileFallsBackToSoundOn()
    {
        var file = Path.Combine(Path.GetTempPath(), $"collection-alarm-{Guid.NewGuid():N}.json");
        try
        {
            Assert.False(new CollectionAlarmSettings(file).Muted);
            new CollectionAlarmSettings(file).SetMuted(true);
            Assert.True(new CollectionAlarmSettings(file).Muted);
            File.WriteAllText(file, "not-json");
            Assert.False(new CollectionAlarmSettings(file).Muted);
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public async Task RunningCollectionRespondsToAdminChangesAndPowerSourceSwitches()
    {
        var file = Path.Combine(Path.GetTempPath(), $"collection-power-{Guid.NewGuid():N}.json");
        try
        {
            var store = new CollectionPowerSettings(file);
            byte source = 1;
            var released = 0;
            using var collection = store.AcquireForTest(() => source,
                () => new CallbackLease(() => Interlocked.Increment(ref released)), NullLogger.Instance);
            Assert.Equal((1, 1, null), store.Status);
            store.Save(new(false, true));
            await WaitForAsync(() => store.Status.Protected == 0);
            Assert.Equal(1, released);
            source = 0;
            await WaitForAsync(() => store.Status.Protected == 1);
            store.Save(new(false, false));
            await WaitForAsync(() => store.Status.Protected == 0);
            collection.Dispose();
            Assert.Equal((0, 0, null), store.Status);
            Assert.Equal(2, released);
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public async Task ConcurrentCollectionDoesNotHideAnotherCollectionsPowerFailure()
    {
        var file = Path.Combine(Path.GetTempPath(), $"collection-power-{Guid.NewGuid():N}.json");
        try
        {
            var store = new CollectionPowerSettings(file);
            var fail = 0;
            using var failing = store.AcquireForTest(
                () => Volatile.Read(ref fail) == 1
                    ? throw new System.ComponentModel.Win32Exception("Power source unavailable") : (byte)1,
                () => new CallbackLease(() => { }), NullLogger.Instance);
            using var healthy = store.AcquireForTest(() => 1,
                () => new CallbackLease(() => { }), NullLogger.Instance);
            Volatile.Write(ref fail, 1);
            await WaitForAsync(() => store.Status.Error is not null);
            healthy.Dispose();
            Assert.Contains("Power source unavailable", store.Status.Error);
            Volatile.Write(ref fail, 0);
            await WaitForAsync(() => store.Status.Error is null);
            Assert.Equal((1, 1, null), store.Status);
            failing.Dispose();
            Assert.Equal((0, 0, null), store.Status);
        }
        finally { File.Delete(file); }
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        while (!condition()) await Task.Delay(25, timeout.Token);
    }

    private sealed class CallbackLease(Action release) : IDisposable
    {
        public void Dispose() => release();
    }
}
