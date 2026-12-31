using System.Diagnostics;
using System.Net;

namespace Lms.Web.Services;

public sealed class EgressIpOptions
{
    public bool Enabled { get; set; }
    public string? Provider { get; set; }
    public string? PiaCtlPath { get; set; }
    public string? PiaRegion { get; set; }
    public Dictionary<string, string> PiaRegionByReason { get; set; } = [];
    public string[] PiaRotationRegions { get; set; } = [];
    public string? RotateCommand { get; set; }
    public string[] RotateArguments { get; set; } = [];
    public string PublicIpUrl { get; set; } = "https://api.ipify.org";
    public int TimeoutSeconds { get; set; } = 120;
    public int CooldownMinutes { get; set; } = 30;
}

public sealed class EgressIpRotator(
    EgressIpOptions options, IHttpClientFactory clients, ILogger<EgressIpRotator> logger)
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private DateTimeOffset? lastRotation;

    /// <param name="cooldown">Overrides the configured cooldown for collectors that rotate on a planned request budget.</param>
    public async Task<bool> TryRotateAsync(CancellationToken ct, string reason, TimeSpan? cooldown = null)
    {
        if (!options.Enabled || (string.IsNullOrWhiteSpace(options.Provider)
            && string.IsNullOrWhiteSpace(options.RotateCommand)))
        {
            logger.LogInformation("Egress IP rotation skipped for {Reason}: no host command is configured.", reason);
            return false;
        }
        if (options.TimeoutSeconds is < 10 or > 600 || options.CooldownMinutes is < 1 or > 1440)
            throw new InvalidOperationException("EgressIp timeout or cooldown configuration is invalid.");

        await gate.WaitAsync(ct);
        try
        {
            if (lastRotation is { } previous
                && DateTimeOffset.UtcNow - previous < (cooldown ?? TimeSpan.FromMinutes(options.CooldownMinutes)))
            {
                logger.LogWarning("Egress IP rotation skipped for {Reason}: cooldown is active.", reason);
                return false;
            }

            var client = clients.CreateClient("EgressIp");
            var before = await TryReadPublicIpAsync(client, ct);
            if (before is null)
                throw new InvalidOperationException(
                    "Could not verify the current public IP before rotation.");
            logger.LogWarning("Rotating host egress IP for {Reason}. Current public IP: {PublicIp}", reason, before);
            var stopwatch = Stopwatch.StartNew();
            if (string.Equals(options.Provider, "PrivateInternetAccess",
                    StringComparison.OrdinalIgnoreCase))
                await RotatePrivateInternetAccessAsync(reason, ct);
            else
                await RunConfiguredCommandAsync(ct);
            var switchElapsed = stopwatch.Elapsed;

            var deadline = DateTimeOffset.UtcNow.Add(TimeSpan.FromSeconds(Math.Min(options.TimeoutSeconds, 120)));
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                // The public-IP check can fail briefly while the VPN tunnel switches; keep polling.
                var after = await TryReadPublicIpAsync(client, ct, attempts: 1, timeoutSeconds: 8);
                if (after is not null && !after.Equals(before))
                {
                    lastRotation = DateTimeOffset.UtcNow;
                    logger.LogWarning(
                        "Host egress IP rotated from {Before} to {After} in {Elapsed:N0}s (VPN switch {Switch:N0}s).",
                        before, after, stopwatch.Elapsed.TotalSeconds, switchElapsed.TotalSeconds);
                    return true;
                }
                if (DateTimeOffset.UtcNow >= deadline)
                    throw new InvalidOperationException(
                        "Egress IP rotation command completed, but the public IP did not change.");
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<IPAddress?> TryReadPublicIpAsync(HttpClient client, CancellationToken ct,
        int attempts = 3, int timeoutSeconds = 15)
    {
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
                return await ReadPublicIpAsync(client, timeout.Token);
            }
            catch (Exception error) when (!ct.IsCancellationRequested
                && error is HttpRequestException or OperationCanceledException or InvalidDataException)
            {
                logger.LogInformation("Public IP check failed ({Attempt}/{Attempts}): {Message}", attempt, attempts, error.Message);
                await Task.Delay(TimeSpan.FromSeconds(2 * attempt), ct);
            }
        }
        return null;
    }

    private async Task<IPAddress> ReadPublicIpAsync(HttpClient client, CancellationToken ct)
    {
        var response = await client.GetAsync(options.PublicIpUrl, ct);
        response.EnsureSuccessStatusCode();
        var value = (await response.Content.ReadAsStringAsync(ct)).Trim();
        return IPAddress.TryParse(value, out var address)
            ? address
            : throw new InvalidDataException("The configured public IP endpoint did not return an IP address.");
    }

    private async Task RotatePrivateInternetAccessAsync(string reason, CancellationToken ct)
    {
        var piaCtl = options.PiaCtlPath;
        if (string.IsNullOrWhiteSpace(piaCtl))
        {
            var candidates = new[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                    "Private Internet Access", "piactl.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                    "Private Internet Access", "piactl.exe")
            };
            piaCtl = candidates.FirstOrDefault(File.Exists);
        }
        if (string.IsNullOrWhiteSpace(piaCtl) || !File.Exists(piaCtl))
            throw new InvalidOperationException(
                "Private Internet Access is configured, but piactl.exe was not found.");

        var currentRegion = (await RunProcessAsync(piaCtl, ["get", "region"], ct)).Trim();
        var region = ResolvePiaRegion(options, reason);
        if (string.IsNullOrWhiteSpace(region)
            || string.Equals(region, "auto", StringComparison.OrdinalIgnoreCase))
        {
            region = NextPiaRegion(options.PiaRotationRegions, currentRegion);
        }
        var state = (await RunProcessAsync(piaCtl, ["get", "connectionstate"], ct)).Trim();
        logger.LogWarning("Private Internet Access is {State}; reconnecting for a new endpoint.", state);
        // Disconnect before changing the region: a region change while connected makes PIA reconnect on its own,
        // so it never reports Disconnected and the switch would time out.
        if (!string.Equals(state, "Disconnected", StringComparison.OrdinalIgnoreCase))
        {
            await RunProcessAsync(piaCtl, ["disconnect"], ct);
            var disconnectDeadline = DateTimeOffset.UtcNow.AddSeconds(options.TimeoutSeconds);
            while (!string.Equals(
                       (await RunProcessAsync(piaCtl, ["get", "connectionstate"], ct)).Trim(),
                       "Disconnected", StringComparison.OrdinalIgnoreCase))
            {
                if (DateTimeOffset.UtcNow >= disconnectDeadline)
                    throw new InvalidOperationException(
                        $"Private Internet Access did not disconnect within {options.TimeoutSeconds} seconds.");
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
                await RunProcessAsync(piaCtl, ["disconnect"], ct);
            }
        }
        if (!string.IsNullOrWhiteSpace(region))
        {
            await RunProcessAsync(piaCtl, ["set", "region", region], ct);
            logger.LogWarning("Private Internet Access region pinned to {Region} for {Reason}.",
                region, reason);
        }
        await RunProcessAsync(piaCtl, ["connect"], ct);

        var deadline = DateTimeOffset.UtcNow.AddSeconds(options.TimeoutSeconds);
        while ((await RunProcessAsync(piaCtl, ["get", "connectionstate"], ct)).Trim()
            != "Connected")
        {
            if (DateTimeOffset.UtcNow >= deadline)
                throw new InvalidOperationException(
                    $"Private Internet Access did not reconnect within {options.TimeoutSeconds} seconds.");
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
        }
        if (!string.IsNullOrWhiteSpace(region))
        {
            var selected = (await RunProcessAsync(piaCtl, ["get", "region"], ct)).Trim();
            if (!string.Equals(selected, region, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"Private Internet Access reconnected to {selected} instead of the required {region} region.");
        }
    }

    internal static string? ResolvePiaRegion(EgressIpOptions options, string reason)
    {
        foreach (var pair in options.PiaRegionByReason)
        {
            if (reason.Contains(pair.Key, StringComparison.OrdinalIgnoreCase))
                return pair.Value;
        }
        return options.PiaRegion;
    }

    internal static string? NextPiaRegion(
        IReadOnlyList<string> regions, string? currentRegion)
    {
        var available = regions
            .Where(region => !string.IsNullOrWhiteSpace(region))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (available.Length == 0) return null;
        var currentIndex = Array.FindIndex(available,
            region => string.Equals(region, currentRegion, StringComparison.OrdinalIgnoreCase));
        return available[(currentIndex + 1) % available.Length];
    }

    private async Task RunConfiguredCommandAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(options.RotateCommand))
            throw new InvalidOperationException("No egress IP rotation command is configured.");
        await RunProcessAsync(options.RotateCommand, options.RotateArguments, ct);
    }

    private async Task<string> RunProcessAsync(string command, IEnumerable<string> arguments,
        CancellationToken ct)
    {
        var start = new ProcessStartInfo(command)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)
            ?? throw new InvalidOperationException("Could not start the egress IP rotation command.");
        var standardOutput = process.StandardOutput.ReadToEndAsync();
        var standardError = process.StandardError.ReadToEndAsync();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));
        await process.WaitForExitAsync(timeout.Token);
        var output = await standardOutput;
        var commandError = (await standardError).Trim();
        if (process.ExitCode != 0)
            throw new InvalidOperationException(
                $"Egress IP rotation command exited {process.ExitCode}: {commandError}");
        return output;
    }
}
