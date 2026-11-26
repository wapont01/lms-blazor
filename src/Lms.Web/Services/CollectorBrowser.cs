using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.Playwright;

namespace Lms.Web.Services;

/// <summary>
/// Opens an ordinary Edge/Chrome window and attaches to it over CDP. Browsers launched by Playwright carry
/// automation flags that make Cloudflare re-challenge forever; a normally started browser keeps its verification
/// in the persistent profile, runs outside the IDE, and is lowered to below-normal priority.
/// </summary>
public sealed class CollectorBrowser : IAsyncDisposable
{
    private readonly Process? process;
    private readonly IBrowser? browser;

    private CollectorBrowser(Process? process, IBrowser? browser, IBrowserContext context)
    {
        this.process = process;
        this.browser = browser;
        Context = context;
    }

    public IBrowserContext Context { get; }

    public static async Task<CollectorBrowser> OpenAsync(IPlaywright playwright, string profileRoot, CancellationToken ct)
    {
        Directory.CreateDirectory(profileRoot);
        var executable = FindInstalledBrowser();
        if (executable is null)
            return new CollectorBrowser(null, null, await playwright.Chromium.LaunchPersistentContextAsync(profileRoot,
                new BrowserTypeLaunchPersistentContextOptions
                {
                    Headless = false,
                    ViewportSize = new ViewportSize { Width = 1366, Height = 900 },
                    AcceptDownloads = false
                }));

        var port = FreePort();
        var start = new ProcessStartInfo(executable) { UseShellExecute = false };
        foreach (var argument in new[]
        {
            $"--user-data-dir={profileRoot}", $"--remote-debugging-port={port}", "--remote-debugging-address=127.0.0.1",
            "--no-first-run", "--no-default-browser-check", "--disable-background-timer-throttling",
            "--disable-renderer-backgrounding", "--window-size=1366,900", "about:blank"
        })
            start.ArgumentList.Add(argument);
        var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the collector browser.");
        try
        {
            try { process.PriorityClass = ProcessPriorityClass.BelowNormal; }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            for (var attempt = 1; ; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
                try
                {
                    var browser = await playwright.Chromium.ConnectOverCDPAsync($"http://127.0.0.1:{port}");
                    var context = browser.Contexts.FirstOrDefault()
                        ?? throw new InvalidOperationException("Collector browser has no default profile context.");
                    return new CollectorBrowser(process, browser, context);
                }
                catch (PlaywrightException) when (attempt < 30 && !process.HasExited) { }
            }
        }
        catch
        {
            Kill(process);
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (browser is null)
        {
            try { await Context.CloseAsync(); }
            catch (PlaywrightException) { }
            return;
        }
        try { await browser.CloseAsync(); }
        catch (PlaywrightException) { }
        if (process is not null) Kill(process);
    }

    private static void Kill(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        process.Dispose();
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
