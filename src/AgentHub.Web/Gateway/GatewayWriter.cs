using System.Threading.Channels;
using AgentHub.Core.Data;
using Microsoft.EntityFrameworkCore;

namespace AgentHub.Web.Gateway;

/// <summary>Small database updates (last seen, cooldowns) done off the request path, one at a time.</summary>
internal sealed class GatewayWriter(IDbContextFactory<HubDbContext> dbFactory, ILogger<GatewayWriter> log) : IHostedService
{
    private readonly Channel<Func<HubDbContext, Task>> _queue = Channel.CreateBounded<Func<HubDbContext, Task>>(
        new BoundedChannelOptions(1000) { SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite });
    private Task _loop = Task.CompletedTask;

    public void Post(Func<HubDbContext, Task> work) => _queue.Writer.TryWrite(work);

    public Task StartAsync(CancellationToken ct)
    {
        _loop = Task.Run(RunAsync, CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken ct)
    {
        _queue.Writer.TryComplete();
        await _loop;
    }

    private async Task RunAsync()
    {
        await foreach (var work in _queue.Reader.ReadAllAsync())
        {
            try
            {
                await using var db = await dbFactory.CreateDbContextAsync();
                await work(db);
            }
            catch (Exception e) { log.LogWarning(e, "Background update failed"); }
        }
    }
}
