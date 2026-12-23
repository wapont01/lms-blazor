using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lms.Web.Services;

/// <summary>
/// Resumes a state's collection from durable checkpoints after it fails or is interrupted
/// (for example after a reboot), with bounded recoveries. A stalled run is also restarted
/// when <paramref name="stallProgressMarker"/> is set and the run stops making progress.
/// </summary>
public sealed class CollectionWatchdog(
    string state,
    BulkCollectionService collection,
    ILogger logger,
    string? stallProgressMarker = null) : BackgroundService
{
    private const int MaxRecoveries = 3;
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan StallThreshold = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan RecoveryCooldown = TimeSpan.FromMinutes(2);

    private DateTimeOffset lastRecoveryUtc = DateTimeOffset.MinValue;
    private int recoveryCount;
    private bool campaignArmed;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);

        using var timer = new PeriodicTimer(PollInterval);
        do
        {
            await WatchAsync(stoppingToken);
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task WatchAsync(CancellationToken ct)
    {
        try
        {
            var status = await collection.GetStatusAsync(ct);
            var now = DateTimeOffset.UtcNow;

            if (status.State is "Downloading" or "Running" or "Collecting")
            {
                campaignArmed = true;
                var progressAge = status.LastProgressAtUtc is { } persistedProgressUtc
                    ? now - new DateTimeOffset(persistedProgressUtc, TimeSpan.Zero)
                    : TimeSpan.Zero;

                if (stallProgressMarker is not null
                    && status.CurrentProgress?.Contains(stallProgressMarker, StringComparison.OrdinalIgnoreCase) == true
                    && progressAge >= StallThreshold)
                {
                    logger.LogWarning(
                        "{State} collection has made no persisted progress update for {Minutes} minutes; cancelling and checkpoint-resuming it.",
                        state, (int)progressAge.TotalMinutes);
                    await RestartAsync(ct);
                }

                return;
            }

            if (status.State is "NeedsReview" or "Cancelled")
            {
                campaignArmed = false;
                return;
            }

            if (status.State is "Interrupted" or "Failed")
            {
                if (!campaignArmed && status.State is "Failed" && status.StartedAtUtc is null)
                    return;

                campaignArmed = true;
                if (now - lastRecoveryUtc < RecoveryCooldown)
                    return;

                if (recoveryCount >= MaxRecoveries)
                {
                    logger.LogWarning(
                        "{State} watchdog reached {Max} bounded recoveries; waiting for an administrator or a successful row advance.",
                        state, MaxRecoveries);
                    return;
                }

                logger.LogWarning("{State} collection stopped in state {Status}; restarting checkpoint recovery.",
                    state, status.State);
                await RestartAsync(ct);
                return;
            }

            if (status.State is "Completed")
                campaignArmed = false;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error)
        {
            logger.LogError(error, "{State} watchdog check failed; it will retry in 15 seconds.", state);
        }
    }

    private async Task RestartAsync(CancellationToken ct)
    {
        if (DateTimeOffset.UtcNow - lastRecoveryUtc < RecoveryCooldown)
            return;

        recoveryCount++;
        lastRecoveryUtc = DateTimeOffset.UtcNow;

        try
        {
            await collection.CancelCollectionAsync(ct);
        }
        catch (InvalidOperationException) { }

        await Task.Delay(TimeSpan.FromSeconds(5), ct);

        try
        {
            await collection.StartAsync(ct);
            logger.LogWarning("{State} collection restarted with durable checkpoints (recovery {Count}/{Max}).",
                state, recoveryCount, MaxRecoveries);
        }
        catch (InvalidOperationException error)
        {
            logger.LogWarning(error, "{State} collection restart was rejected; it will be retried later.", state);
            recoveryCount--;
        }
    }
}
