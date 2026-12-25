using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace AgentHub.Runner;

public static class SubnetAllocator
{
    /// <summary>Free subnets of the pool in order, skipping everything that overlaps <paramref name="used"/>.</summary>
    public static IEnumerable<string> Free(string pool, int prefix, IEnumerable<string> used)
    {
        var range = Parse(pool) ?? throw new ArgumentException($"'{pool}' is not an IPv4 subnet.", nameof(pool));
        if (prefix < range.Prefix || prefix > 29)
            throw new ArgumentOutOfRangeException(nameof(prefix), "A workspace subnet must fit in the pool and hold at least 6 addresses.");

        var taken = used.Select(Parse).OfType<Range>().ToList();
        var size = 1L << (32 - prefix);
        for (long start = range.First; start + size - 1 <= range.Last; start += size)
        {
            var end = start + size - 1;
            if (!taken.Any(t => t.First <= end && start <= t.Last))
                yield return $"{Format((uint)start)}/{prefix}";
        }
    }

    private static Range? Parse(string? cidr)
    {
        // IPv6 subnets of other networks cannot collide with this pool.
        if (!IPNetwork.TryParse(cidr, out var network) || network.BaseAddress.AddressFamily != AddressFamily.InterNetwork) return null;
        var first = BinaryPrimitives.ReadUInt32BigEndian(network.BaseAddress.GetAddressBytes());
        return new Range(first, first + (1L << (32 - network.PrefixLength)) - 1, network.PrefixLength);
    }

    private static string Format(uint address)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, address);
        return new IPAddress(bytes).ToString();
    }

    private sealed record Range(long First, long Last, int Prefix);
}
