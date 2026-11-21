using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Lms.Web.Services;

internal sealed class CollectionSleepPrevention : IDisposable
{
    private const int SystemRequired = 1;
    private const int ExecutionRequired = 3;
    private readonly SafeFileHandle handle;
    private readonly ILogger logger;
    private readonly Func<SafeFileHandle, int, bool> clearRequest;
    private bool disposed;

    private CollectionSleepPrevention(SafeFileHandle handle, ILogger logger,
        Func<SafeFileHandle, int, bool> clearRequest)
    {
        this.handle = handle;
        this.logger = logger;
        this.clearRequest = clearRequest;
    }

    public static IDisposable? Acquire(string state, ILogger logger)
    {
        if (!OperatingSystem.IsWindows())
        {
            logger.LogWarning("Automatic collection sleep prevention is supported only on Windows; " +
                "the {State} collector host must be kept awake by its operating environment", state);
            return null;
        }
        var context = new ReasonContext
        {
            Version = 0,
            Flags = 1,
            Reason = $"LMS {state} roster collection is in progress"
        };
        var handle = PowerCreateRequest(ref context);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new Win32Exception(error, "Could not create Windows collection sleep-prevention request.");
        }
        return Acquire(handle, state, logger, PowerSetRequest, PowerClearRequest);
    }

    internal static IDisposable Acquire(SafeFileHandle handle, string state, ILogger logger,
        Func<SafeFileHandle, int, bool> setRequest, Func<SafeFileHandle, int, bool> clearRequest)
    {
        if (!setRequest(handle, SystemRequired))
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new Win32Exception(error, "Could not prevent Windows idle sleep during collection.");
        }
        if (!setRequest(handle, ExecutionRequired))
        {
            var error = Marshal.GetLastWin32Error();
            try
            {
                if (!clearRequest(handle, SystemRequired))
                    logger.LogError(new Win32Exception(Marshal.GetLastWin32Error()),
                        "Could not clear Windows sleep-prevention request after acquisition failed; closing its handle");
            }
            finally { handle.Dispose(); }
            throw new Win32Exception(error, "Could not prevent Windows process suspension during collection.");
        }
        logger.LogInformation("Temporary Windows idle-sleep and process-suspension prevention enabled for {State} collection", state);
        return new CollectionSleepPrevention(handle, logger, clearRequest);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try
        {
            foreach (var requestType in new[] { ExecutionRequired, SystemRequired })
            {
                if (!clearRequest(handle, requestType))
                    logger.LogError(new Win32Exception(Marshal.GetLastWin32Error()),
                        "Could not clear Windows collection power request {RequestType}; closing its handle", requestType);
            }
            logger.LogInformation("Temporary Windows collection sleep prevention released");
        }
        finally { handle.Dispose(); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ReasonContext
    {
        public uint Version;
        public uint Flags;
        [MarshalAs(UnmanagedType.LPWStr)] public string Reason;
        // Reserve the remainder of the native union's detailed-reason layout.
        public uint LocalizedReasonId;
        public uint ReasonStringCount;
        public IntPtr ReasonStrings;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle PowerCreateRequest(ref ReasonContext context);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PowerSetRequest(SafeFileHandle handle, int requestType);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PowerClearRequest(SafeFileHandle handle, int requestType);
}
