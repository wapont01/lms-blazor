using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Lms.Web.Services;

public sealed record CollectionPowerPolicy(bool PreventSleepOnAc = true, bool PreventSleepOnBattery = true);

public sealed class CollectionPowerSettings
{
    private readonly string filePath;
    private readonly object sync = new();
    private CollectionPowerPolicy? policy;
    private int activeCollections;
    private int protectedCollections;
    private readonly Dictionary<Lease, string> errors = new();

    public CollectionPowerSettings(IWebHostEnvironment environment)
        : this(Path.Combine(environment.ContentRootPath, "App_Data", "collection-power-settings.json")) { }

    public CollectionPowerSettings(string filePath) => this.filePath = Path.GetFullPath(filePath);

    public CollectionPowerPolicy Get()
    {
        lock (sync)
        {
            return policy ??= File.Exists(filePath)
                ? JsonSerializer.Deserialize<CollectionPowerPolicy>(File.ReadAllText(filePath))
                    ?? throw new InvalidDataException("Collection power settings are empty.")
                : new();
        }
    }

    public void Save(CollectionPowerPolicy value)
    {
        lock (sync)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
            var next = filePath + ".next";
            File.WriteAllText(next, JsonSerializer.Serialize(value));
            File.Move(next, filePath, true);
            policy = value;
        }
    }

    public (int Active, int Protected, string? Error) Status
    {
        get
        {
            lock (sync)
                return (activeCollections, protectedCollections,
                    errors.Count == 0 ? null : string.Join("; ", errors.Values.Distinct()));
        }
    }

    public string PowerSource => !OperatingSystem.IsWindows() ? "Unsupported host operating system"
        : ReadPowerSource() switch { 1 => "Plugged in", 0 => "Battery", _ => "Unknown power source" };

    internal static bool ShouldPrevent(CollectionPowerPolicy settings, byte powerSource) => powerSource switch
    {
        1 => settings.PreventSleepOnAc,
        0 => settings.PreventSleepOnBattery,
        _ => settings.PreventSleepOnAc || settings.PreventSleepOnBattery
    };

    public IDisposable? Acquire(string state, ILogger logger)
    {
        if (!OperatingSystem.IsWindows()) return CollectionSleepPrevention.Acquire(state, logger);
        return new Lease(this, state, logger, ReadPowerSource,
            () => CollectionSleepPrevention.Acquire(state, logger)!);
    }

    internal IDisposable AcquireForTest(Func<byte> source, Func<IDisposable> acquire, ILogger logger) =>
        new Lease(this, "test", logger, source, acquire);

    private sealed class Lease : IDisposable
    {
        private readonly CollectionPowerSettings settings;
        private readonly Func<byte> source;
        private readonly Func<IDisposable> acquire;
        private readonly ILogger logger;
        private readonly string state;
        private readonly object gate = new();
        private readonly Timer timer;
        private IDisposable? protection;
        private bool disposed;

        public Lease(CollectionPowerSettings settings, string state, ILogger logger,
            Func<byte> source, Func<IDisposable> acquire)
        {
            this.settings = settings;
            this.source = source;
            this.acquire = acquire;
            this.logger = logger;
            this.state = state;
            Refresh();
            lock (settings.sync) settings.activeCollections++;
            timer = new Timer(_ => RefreshFromTimer(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
        }

        private void Refresh()
        {
            lock (gate)
            {
                if (disposed) return;
                var wanted = ShouldPrevent(settings.Get(), source());
                if (wanted && protection is null)
                {
                    protection = acquire();
                    lock (settings.sync) settings.protectedCollections++;
                }
                else if (!wanted && protection is not null)
                {
                    protection.Dispose();
                    protection = null;
                    lock (settings.sync) settings.protectedCollections--;
                    logger.LogInformation("Collection sleep protection disabled by power policy for {State}", state);
                }
                lock (settings.sync) settings.errors.Remove(this);
            }
        }

        private void RefreshFromTimer()
        {
            lock (gate)
            {
                if (disposed) return;
                try { Refresh(); }
                catch (Exception exception) when (exception is Win32Exception or IOException or InvalidDataException
                    or JsonException or UnauthorizedAccessException)
                {
                    logger.LogError(exception, "Cannot update collection sleep protection for {State}", state);
                    lock (settings.sync) settings.errors[this] = $"{state}: {exception.Message}";
                }
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (disposed) return;
                disposed = true;
                timer.Dispose();
                try { protection?.Dispose(); }
                finally
                {
                    lock (settings.sync)
                    {
                        settings.activeCollections--;
                        if (protection is not null) settings.protectedCollections--;
                        settings.errors.Remove(this);
                    }
                    protection = null;
                }
            }
        }
    }

    private static byte ReadPowerSource()
    {
        if (!GetSystemPowerStatus(out var status))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot read the collector host power source.");
        return status.AcLineStatus;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte AcLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);
}
