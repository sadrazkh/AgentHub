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
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.LogWarning(e, "Could not check the hub's networks.");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
