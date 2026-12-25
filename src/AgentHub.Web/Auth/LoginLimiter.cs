using System.Net;
using System.Net.Sockets;
using System.Threading.RateLimiting;

namespace AgentHub.Web.Auth;

/// <summary>Password checks per client address. High enough for an office behind one address.</summary>
public sealed class LoginLimiter : IDisposable
{
    public const int PerMinute = 20;

    private readonly PartitionedRateLimiter<string> _limiter = PartitionedRateLimiter.Create<string, string>(key =>
        RateLimitPartition.GetSlidingWindowLimiter(key, _ => new SlidingWindowRateLimiterOptions
        {
            PermitLimit = PerMinute, Window = TimeSpan.FromMinutes(1), SegmentsPerWindow = 4, QueueLimit = 0
        }));

    public bool TryEnter(IPAddress? address)
    {
        using var lease = _limiter.AttemptAcquire(Key(address));
        return lease.IsAcquired;
    }

    private static string Key(IPAddress? address)
    {
        if (address is null) return "";
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        // One IPv6 customer owns a whole /64.
        return address.AddressFamily == AddressFamily.InterNetworkV6
            ? Convert.ToHexString(address.GetAddressBytes(), 0, 8)
            : address.ToString();
    }

    public void Dispose() => _limiter.Dispose();
}
