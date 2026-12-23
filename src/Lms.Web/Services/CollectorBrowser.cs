using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Playwright;

namespace Lms.Web.Services;

/// <summary>
/// Opens an ordinary Edge/Chrome window and attaches to it over CDP. Browsers launched by Playwright carry
/// automation flags that make Cloudflare re-challenge forever; a normally started browser keeps its verification
/// in the persistent profile, runs outside the IDE, and is lowered to below-normal priority.
/// </summary>
public sealed class CollectorBrowser : IAsyncDisposable
{
    private sealed record ProcessOwnership(int ProcessId, string ProfileRoot, DateTime StartedAtUtc);
    private readonly Process? process;
    private readonly IBrowser? browser;
    private readonly string? recoveryProfileRoot;

    private CollectorBrowser(Process? process, IBrowser? browser, IBrowserContext context,
        string? recoveryProfileRoot = null)
    {
        this.process = process;
        this.browser = browser;
        this.recoveryProfileRoot = recoveryProfileRoot;
        Context = context;
    }

    public IBrowserContext Context { get; }

    public static async Task<CollectorBrowser> OpenAsync(IPlaywright playwright, string profileRoot,
        CancellationToken ct, string initialUrl = "about:blank")
    {
        Directory.CreateDirectory(profileRoot);
        var executable = FindInstalledBrowser();
        if (executable is not null)
        {
            await SweepStaleRecoveryProfilesAsync(profileRoot, ct);
            await CloseOwnedProcessAsync(profileRoot, ct);
            var existing = await AttachExistingAsync(playwright, profileRoot, ct);
            if (existing is not null)
            {
                await CloseOtherRecoveryBrowsersAsync(playwright, profileRoot, keep: null, ct);
                return new CollectorBrowser(null, existing.Value.Browser, existing.Value.Context);
            }
        }
        if (executable is null)
            return new CollectorBrowser(null, null, await playwright.Chromium.LaunchPersistentContextAsync(profileRoot,
                new BrowserTypeLaunchPersistentContextOptions
                {
                    Headless = false,
                    ViewportSize = new ViewportSize { Width = 1366, Height = 900 },
                    AcceptDownloads = false,
                    Locale = "en-US",
                    Permissions = [],
                    Args = ["--lang=en-US", "--disable-features=Translate,TranslateUI", "--deny-permission-prompts"]
                }));

        Exception? lastError = null;
        for (var launch = 1; launch <= 3; launch++)
        {
            await WaitForProfileUnlockAsync(profileRoot, ct);
            var port = FreePort();
            var start = new ProcessStartInfo(executable) { UseShellExecute = false };
            foreach (var argument in new[]
            {
                $"--user-data-dir={profileRoot}", $"--remote-debugging-port={port}", "--remote-debugging-address=127.0.0.1",
                "--no-first-run", "--no-default-browser-check", "--disable-session-crashed-bubble",
                "--hide-crash-restore-bubble", "--no-restore-session-state",
                "--disable-features=SessionRestore,Translate,TranslateUI", "--lang=en-US",
                "--deny-permission-prompts",
                "--disable-background-timer-throttling",
                "--disable-renderer-backgrounding", "--window-size=1366,900", initialUrl
            })
                start.ArgumentList.Add(argument);
            var process = Process.Start(start)
                ?? throw new InvalidOperationException("Could not start the collector browser.");
            await SaveProcessOwnershipAsync(profileRoot, process.Id, ct);
            var handedOff = false;
            try
            {
                try { process.PriorityClass = ProcessPriorityClass.BelowNormal; }
                catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                for (var attempt = 1; attempt <= 20; attempt++)
                {
                    ct.ThrowIfCancellationRequested();
                    await Task.Delay(TimeSpan.FromSeconds(1), ct);
                    try
                    {
                        var browser = await playwright.Chromium.ConnectOverCDPAsync(
                            $"http://127.0.0.1:{port}",
                            new BrowserTypeConnectOverCDPOptions { Timeout = 5_000 });
                        var context = browser.Contexts.FirstOrDefault()
                            ?? throw new InvalidOperationException("Collector browser has no default profile context.");
                        handedOff = true;
                        return new CollectorBrowser(process, browser, context);
                    }
                    catch (Exception error) when (error is PlaywrightException or HttpRequestException
                        or IOException or TimeoutException)
                    {
                        lastError = error;
                        if (process.HasExited) break;
                    }
                }
            }
            catch (Exception) when (launch < 3 && !ct.IsCancellationRequested)
            {
                lastError ??= new IOException("Collector browser did not expose its debugging endpoint.");
            }
            finally
            {
                if (!handedOff) Kill(process);
            }
            await Task.Delay(TimeSpan.FromSeconds(launch), ct);
        }
            var knownRecovery = await FindReusableRecoveryAsync(playwright, profileRoot, ct);
            if (knownRecovery is not null)
            {
                await CloseOtherRecoveryBrowsersAsync(
                    playwright, profileRoot, keep: knownRecovery.Value.Root, ct);
                return new CollectorBrowser(
                    null, knownRecovery.Value.Browser, knownRecovery.Value.Context, knownRecovery.Value.Root);
            }
        var recoveryRoot = $"{profileRoot}-recovery-{Guid.NewGuid():N}";
        Directory.CreateDirectory(recoveryRoot);
        try
        {
            var recovered = await OpenInstalledBrowserAsync(
                playwright, executable, recoveryRoot, ct, initialUrl);
            return new CollectorBrowser(
                recovered.Process, recovered.Browser, recovered.Context, recoveryRoot);
        }
        catch (Exception recoveryError)
        {
            TryDeleteDirectory(recoveryRoot);
            throw new InvalidOperationException(
                "Collector browser could not establish a stable debugging connection with the persistent or recovery profile.",
                new AggregateException(lastError ?? new IOException("Persistent profile failed."),
                    recoveryError));
        }
    }

    public static async Task<CollectorBrowser> OpenFreshAsync(IPlaywright playwright, string profileRoot,
        CancellationToken ct, string initialUrl = "about:blank")
    {
        Directory.CreateDirectory(profileRoot);
        var executable = FindInstalledBrowser();
        if (executable is null)
        {
            return new CollectorBrowser(null, null,
                await playwright.Chromium.LaunchPersistentContextAsync(profileRoot,
                    new BrowserTypeLaunchPersistentContextOptions
                    {
                        Headless = false,
                        ViewportSize = new ViewportSize { Width = 1366, Height = 900 },
                        AcceptDownloads = false,
                        Locale = "en-US",
                        Permissions = [],
                        Args = ["--lang=en-US", "--disable-features=Translate,TranslateUI",
                            "--deny-permission-prompts"]
                    }));
        }

        await SweepStaleRecoveryProfilesAsync(profileRoot, ct);
        await CloseOwnedProcessAsync(profileRoot, ct);
        var existing = await AttachExistingAsync(playwright, profileRoot, ct);
        if (existing is not null)
            return new CollectorBrowser(null, existing.Value.Browser, existing.Value.Context);

        var recovered = await OpenInstalledBrowserAsync(
            playwright, executable, profileRoot, ct, initialUrl);
        return new CollectorBrowser(recovered.Process, recovered.Browser, recovered.Context);
    }

    public async ValueTask DisposeAsync()
    {
        if (browser is null)
        {
            try { await Context.CloseAsync(); }
            catch (PlaywrightException) { }
            return;
        }
        try
        {
            await browser.CloseAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (Exception error) when (error is PlaywrightException or TimeoutException) { }
        finally
        {
            if (process is not null) Kill(process);
        }
        if (recoveryProfileRoot is not null)
            TryDeleteDirectory(recoveryProfileRoot);
    }

    private static readonly TimeSpan StaleRecoveryAge = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Removes orphaned recovery profiles left by app restarts or failed deletes. Profiles that are recent,
    /// locked by a running browser, or still exposing a debugging port are kept.
    /// </summary>
    internal static async Task<int> SweepStaleRecoveryProfilesAsync(string profileRoot, CancellationToken ct,
        Func<string, Task<bool>>? isLive = null)
    {
        var fullRoot = Path.GetFullPath(profileRoot).TrimEnd(Path.DirectorySeparatorChar);
        var parent = Path.GetDirectoryName(fullRoot);
        var prefix = Path.GetFileName(fullRoot) + "-recovery";
        if (parent is null || !Directory.Exists(parent)) return 0;
        isLive ??= HasOpenDebugPortAsync;
        var deleted = 0;
        foreach (var root in Directory.EnumerateDirectories(parent, prefix + "*"))
        {
            ct.ThrowIfCancellationRequested();
            var name = Path.GetFileName(root);
            if (!name.Equals(prefix, StringComparison.OrdinalIgnoreCase)
                && !name.StartsWith(prefix + "-", StringComparison.OrdinalIgnoreCase))
                continue;
            if (DateTime.UtcNow - Directory.GetLastWriteTimeUtc(root) < StaleRecoveryAge
                || IsProfileLocked(root) || await isLive(root))
                continue;
            if (TryDeleteDirectory(root)) deleted++;
        }
        return deleted;
    }

    internal static bool TryDeleteDirectory(string path, int attempts = 4)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Browser helper processes and antivirus scans can hold files briefly after exit.
                if (attempt >= attempts) return false;
                Thread.Sleep(250 * attempt);
            }
        }
    }

    private static bool IsProfileLocked(string root)
    {
        var lockFile = Path.Combine(root, "lockfile");
        if (!File.Exists(lockFile)) return false;
        try
        {
            using (new FileStream(lockFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
            return false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static async Task<bool> HasOpenDebugPortAsync(string root)
    {
        var activePortFile = Path.Combine(root, "DevToolsActivePort");
        if (!File.Exists(activePortFile)) return false;
        try
        {
            var lines = await File.ReadAllLinesAsync(activePortFile);
            if (lines.Length < 1 || !int.TryParse(lines[0], out var port) || port <= 0) return false;
            using var client = new TcpClient();
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(750));
            await client.ConnectAsync(IPAddress.Loopback, port, timeout.Token);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or SocketException or OperationCanceledException)
        {
            return false;
        }
    }

    private static async Task<(Process Process, IBrowser Browser, IBrowserContext Context)>
        OpenInstalledBrowserAsync(IPlaywright playwright, string executable, string profileRoot,
            CancellationToken ct, string initialUrl)
    {
        var port = FreePort();
        var start = new ProcessStartInfo(executable) { UseShellExecute = false };
        foreach (var argument in new[]
        {
            $"--user-data-dir={profileRoot}", $"--remote-debugging-port={port}",
            "--remote-debugging-address=127.0.0.1", "--no-first-run",
            "--no-default-browser-check", "--disable-session-crashed-bubble",
            "--hide-crash-restore-bubble", "--no-restore-session-state",
            "--disable-features=SessionRestore,Translate,TranslateUI", "--lang=en-US",
            "--deny-permission-prompts",
            "--disable-background-timer-throttling",
            "--disable-renderer-backgrounding", "--window-size=1366,900", initialUrl
        })
            start.ArgumentList.Add(argument);
        var process = Process.Start(start)
            ?? throw new InvalidOperationException("Could not start collector recovery browser.");
        await SaveProcessOwnershipAsync(profileRoot, process.Id, ct);
        try
        {
            try { process.PriorityClass = ProcessPriorityClass.BelowNormal; }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            for (var attempt = 1; attempt <= 20; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
                try
                {
                    var browser = await playwright.Chromium.ConnectOverCDPAsync(
                        $"http://127.0.0.1:{port}",
                        new BrowserTypeConnectOverCDPOptions { Timeout = 5_000 });
                    var context = browser.Contexts.FirstOrDefault()
                        ?? throw new InvalidOperationException("Collector recovery browser has no profile context.");
                    return (process, browser, context);
                }

                catch (Exception error) when (error is PlaywrightException or HttpRequestException
                    or IOException or TimeoutException)
                {
                    if (process.HasExited)
                        throw new InvalidOperationException(
                            "Collector recovery browser exited before its debugging endpoint opened.", error);
                }
            }
            throw new TimeoutException("Collector recovery browser did not open its debugging endpoint.");
        }
        catch
        {
            Kill(process);
            throw;
        }
    }

    private static async Task<(IBrowser Browser, IBrowserContext Context)?> AttachExistingAsync(
        IPlaywright playwright, string profileRoot, CancellationToken ct)
    {
        var activePortFile = Path.Combine(profileRoot, "DevToolsActivePort");
        if (!File.Exists(activePortFile)) return null;
        try
        {
            var lines = await File.ReadAllLinesAsync(activePortFile, ct);
            if (lines.Length < 1 || !int.TryParse(lines[0], out var port) || port <= 0)
                return null;
            var browser = await playwright.Chromium.ConnectOverCDPAsync(
                $"http://127.0.0.1:{port}",
                new BrowserTypeConnectOverCDPOptions { Timeout = 5_000 });
            var context = browser.Contexts.FirstOrDefault();
            return context is null ? null : (browser, context);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or PlaywrightException or HttpRequestException or TimeoutException)
        {
            return null;
        }
    }

    private static async Task<(IBrowser Browser, IBrowserContext Context, string Root)?>
        FindReusableRecoveryAsync(IPlaywright playwright, string profileRoot, CancellationToken ct)
    {
        var parent = Path.GetDirectoryName(Path.GetFullPath(profileRoot));
        var prefix = Path.GetFileName(profileRoot) + "-recovery-";
        if (parent is null || !Directory.Exists(parent)) return null;
        foreach (var root in Directory.EnumerateDirectories(parent, prefix + "*")
            .OrderByDescending(Directory.GetLastWriteTimeUtc))
        {
            var existing = await AttachExistingAsync(playwright, root, ct);
            if (existing is not null)
                return (existing.Value.Browser, existing.Value.Context, root);
        }
        return null;
    }

    private static async Task CloseOtherRecoveryBrowsersAsync(
        IPlaywright playwright, string profileRoot, string? keep, CancellationToken ct)
    {
        var parent = Path.GetDirectoryName(Path.GetFullPath(profileRoot));
        var prefix = Path.GetFileName(profileRoot) + "-recovery-";
        if (parent is null || !Directory.Exists(parent)) return;
        foreach (var root in Directory.EnumerateDirectories(parent, prefix + "*"))
        {
            ct.ThrowIfCancellationRequested();
            if (keep is not null
                && string.Equals(Path.GetFullPath(root), Path.GetFullPath(keep),
                    StringComparison.OrdinalIgnoreCase))
                continue;
            var existing = await AttachExistingAsync(playwright, root, ct);
            if (existing is null)
            {
                await CloseOwnedProcessAsync(root, ct);
                continue;
            }
            try
            {
                await existing.Value.Browser.CloseAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception error) when (error is PlaywrightException or TimeoutException) { }
            finally
            {
                TryDeleteDirectory(root);
            }
        }
    }

    private static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(10_000);
            }
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        process.Dispose();
    }

    private static async Task SaveProcessOwnershipAsync(
        string profileRoot, int processId, CancellationToken ct)
    {
        Directory.CreateDirectory(profileRoot);
        var temporary = Path.Combine(profileRoot, "collector-process.tmp");
        var target = Path.Combine(profileRoot, "collector-process.json");
        await File.WriteAllTextAsync(temporary,
            JsonSerializer.Serialize(new ProcessOwnership(
                processId, Path.GetFullPath(profileRoot), DateTime.UtcNow)), ct);
        File.Move(temporary, target, overwrite: true);
    }

    private static async Task CloseOwnedProcessAsync(string profileRoot, CancellationToken ct)
    {
        var marker = Path.Combine(profileRoot, "collector-process.json");
        if (!File.Exists(marker)) return;
        try
        {
            var owned = JsonSerializer.Deserialize<ProcessOwnership>(
                await File.ReadAllTextAsync(marker, ct));
            if (owned is not null
                && string.Equals(Path.GetFullPath(owned.ProfileRoot),
                    Path.GetFullPath(profileRoot), StringComparison.OrdinalIgnoreCase))
            {
                var process = Process.GetProcessById(owned.ProcessId);
                Kill(process);
            }
        }
        catch (Exception error) when (error is IOException or JsonException
            or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
        }
        finally
        {
            try { File.Delete(marker); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    // Chromium keeps the profile lockfile briefly after its process tree is killed.
    private static async Task WaitForProfileUnlockAsync(string profileRoot, CancellationToken ct)
    {
        var lockFile = Path.Combine(profileRoot, "lockfile");
        for (var attempt = 0; attempt < 30 && File.Exists(lockFile); attempt++)
        {
            try
            {
                using (new FileStream(lockFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
                return;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
            }
        }
    }

    private static string? FindInstalledBrowser()
    {
        string[] roots =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
        ];
        string[] relative = [@"Microsoft\Edge\Application\msedge.exe", @"Google\Chrome\Application\chrome.exe"];
        return relative.SelectMany(path => roots.Where(root => root.Length > 0).Select(root => Path.Combine(root, path)))
            .FirstOrDefault(File.Exists);
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
