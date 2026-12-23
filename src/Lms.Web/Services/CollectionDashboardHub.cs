using Microsoft.AspNetCore.SignalR;

namespace Lms.Web.Services;

public sealed class CollectionDashboardHub : Hub
{
    public Task Refresh() => Task.CompletedTask;
}

public sealed class CollectionDashboardPublisher(
    CollectionControlCenterService dashboard,
    IHubContext<CollectionDashboardHub> hub,
    ILogger<CollectionDashboardPublisher> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                var snapshot = await dashboard.RefreshAsync(stoppingToken);
                await hub.Clients.All.SendAsync(
                    "collectionDashboardUpdated", snapshot, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception error)
            {
                logger.LogError(error, "Could not publish collection dashboard update.");
            }
        }
    }
}
