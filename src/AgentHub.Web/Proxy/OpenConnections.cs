using System.Collections.Concurrent;
using AgentHub.Web.Auth;

namespace AgentHub.Web.Proxy;

/// <summary>Requests and sockets now open between people and their workspaces.</summary>
public sealed class OpenConnections(LiveUsers users)
{
    private readonly ConcurrentDictionary<HttpContext, HubSession> _open = new(ReferenceEqualityComparer.Instance);

    public void Add(HttpContext ctx, HubSession session) => _open[ctx] = session;
    public void Remove(HttpContext ctx) => _open.TryRemove(ctx, out _);
    public int Count(int userId) => _open.Values.Count(s => s.UserId == userId);

    /// <summary>Editor sockets never end by themselves and would hold up every restart of the hub.</summary>
    public void CloseAll()
    {
        foreach (var ctx in _open.Keys) ctx.Abort();
    }

    /// <summary>A socket is checked when it opens; this ends those whose user was deactivated or signed out since.</summary>
    public async Task CloseInvalidAsync(CancellationToken ct)
    {
        foreach (var group in _open.GroupBy(x => x.Value).ToList())
            if (await users.ValidateAsync(group.Key, ct) is not { HasWorkspace: true })
                foreach (var (ctx, _) in group)
                    // Still listed means the request has not ended, so the context is not reused by another one.
                    if (_open.ContainsKey(ctx)) ctx.Abort();
    }
}

public sealed class ConnectionSweeper(OpenConnections connections, ILogger<ConnectionSweeper> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        while (await timer.WaitForNextTickAsync(ct))
        {
            try { await connections.CloseInvalidAsync(ct); }
            catch (Exception e) when (!ct.IsCancellationRequested) { log.LogError(e, "Connection check failed"); }
        }
    }
}
