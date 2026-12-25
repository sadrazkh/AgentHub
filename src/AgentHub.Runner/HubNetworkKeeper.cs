namespace AgentHub.Runner;

public sealed class HubNetworkKeeper(WorkspaceManager workspaces, ILogger<HubNetworkKeeper> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        do
        {
            try
            {
                await workspaces.ReattachHubAsync(stoppingToken);
            }
            // Also a call to Docker that timed out, which looks like a cancellation: leaving this loop ends the process.
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                log.LogWarning(e, "Could not check the hub's networks.");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
