using System.Net;

namespace AgentHub.Web.Auth;

/// <summary>
/// Takes the client address from X-Forwarded-For only when the request really came from our reverse proxy.
/// Workspace containers can reach the hub directly, so trusting every private address would let them forge it.
/// The proxies are listed in AgentHub:TrustedProxies as addresses, CIDR ranges or DNS names (the compose service).
/// </summary>
public sealed class TrustedProxies(IConfiguration config)
{
    private readonly string[] _entries = (config["AgentHub:TrustedProxies"] ?? "caddy,127.0.0.1,::1")
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    private volatile Resolved? _resolved;

    private sealed record Resolved(IPNetwork[] Networks, long Until);

    public async ValueTask ApplyAsync(HttpContext ctx)
    {
        if (ctx.Connection.RemoteIpAddress is not { } remote) return;
        if (remote.IsIPv4MappedToIPv6) ctx.Connection.RemoteIpAddress = remote = remote.MapToIPv4();
        if (!ctx.Request.Headers.TryGetValue("X-Forwarded-For", out var forwarded)) return;
        // Only the last entry was written by our proxy; earlier ones are the client's claim.
        if (await IsTrustedAsync(remote) && IPAddress.TryParse(forwarded.ToString().Split(',')[^1].Trim(), out var client))
            ctx.Connection.RemoteIpAddress = client.IsIPv4MappedToIPv6 ? client.MapToIPv4() : client;
    }

    private async ValueTask<bool> IsTrustedAsync(IPAddress address)
    {
        var known = _resolved;
        if (known is null || known.Until < Environment.TickCount64)
            _resolved = known = new Resolved(await ResolveAsync(), Environment.TickCount64 + 60_000);
        return known.Networks.Any(n => n.Contains(address));
    }

    private async Task<IPNetwork[]> ResolveAsync()
    {
        var found = new List<IPNetwork>();
        foreach (var entry in _entries)
        {
            if (IPNetwork.TryParse(entry, out var network)) found.Add(network);
            else if (IPAddress.TryParse(entry, out var ip)) found.Add(Single(ip));
            else
            {
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    found.AddRange((await Dns.GetHostAddressesAsync(entry, timeout.Token)).Select(Single));
                }
                catch (Exception e) when (e is System.Net.Sockets.SocketException or OperationCanceledException) { }
            }
        }
        return [.. found];
    }

    private static IPNetwork Single(IPAddress ip) => new(ip, ip.GetAddressBytes().Length * 8);
}
