using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text.Json;
using AgentHub.Core.Data;
using AgentHub.Core.Limits;
using AgentHub.Core.Security;
using Microsoft.EntityFrameworkCore;

namespace AgentHub.Web.Gateway;

/// <summary>What the gateway needs to know per request, held in memory.</summary>
public interface IHubCache
{
    /// <summary>Call after any change to users, groups, devices, connections, limits or prices. Also reloads the limit rules.</summary>
    Task ReloadAsync(CancellationToken ct = default);
}

internal sealed class DeviceEntry
{
    public required int Id { get; init; }
    public required int UserId { get; init; }
    public required int? GroupId { get; init; }
    public required int MaxConcurrent { get; init; }
    public required bool Active { get; init; }
    public required bool AllowApiPool { get; init; }
    public required bool AllowOwnSubscription { get; init; }
}

internal sealed class ConnectionEntry
{
    public required int Id { get; init; }
    public required ProviderKind Provider { get; init; }
    /// <summary>No trailing slash and no /v1.</summary>
    public required string BaseUrl { get; init; }
    public required string Key { get; init; }
    public required int Priority { get; init; }
    public required string[] Patterns { get; init; }
    public required Dictionary<string, string> ModelMap { get; init; }
    public required int? GroupId { get; init; }
    public required decimal PriceMultiplier { get; init; }

    public long CooldownUntilTicks;
    public int Failures;

    public bool Serves(ProviderKind provider, string model, int? groupId) =>
        Provider == provider && (GroupId is null || GroupId == groupId) && ModelPattern.MatchesAny(Patterns, model);
}

internal sealed class HubCache(
    IDbContextFactory<HubDbContext> dbFactory, SecretBox secrets, ILimitService limits, GatewayWriter writer,
    TimeProvider time, ILogger<HubCache> log) : IHubCache, IHostedService
{
    private static readonly long LastSeenEvery = TimeSpan.FromMinutes(1).Ticks;

    private readonly SemaphoreSlim _reload = new(1, 1);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, long> _lastSeen = new();
    private volatile FrozenDictionary<string, DeviceEntry> _devices = FrozenDictionary<string, DeviceEntry>.Empty;
    private volatile ConnectionEntry[] _connections = [];

    public Task StartAsync(CancellationToken ct) => ReloadAsync(ct);
    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;

    public async Task ReloadAsync(CancellationToken ct = default)
    {
        await _reload.WaitAsync(ct);
        try
        {
            await limits.ReloadRulesAsync(ct);
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var devices = await db.Devices.AsNoTracking().Include(d => d.User).ToListAsync(ct);
            _devices = devices.ToFrozenDictionary(d => d.KeyHash, d => new DeviceEntry
            {
                Id = d.Id, UserId = d.UserId, GroupId = d.User.GroupId, MaxConcurrent = d.User.MaxConcurrentRequests,
                Active = d.IsActive && d.User.IsActive, AllowApiPool = d.AllowApiPool, AllowOwnSubscription = d.AllowOwnSubscription,
            });

            var previous = _connections.ToDictionary(c => c.Id);
            var connections = new List<ConnectionEntry>();
            foreach (var c in await db.Connections.AsNoTracking().Where(c => c.Enabled).ToListAsync(ct))
                if (Load(c) is { } entry)
                {
                    // The database holds the cooldown, so an admin can clear it; only the failure streak is ours.
                    entry.CooldownUntilTicks = c.CooldownUntilUtc?.Ticks ?? 0;
                    if (entry.CooldownUntilTicks != 0 && previous.TryGetValue(c.Id, out var old)) entry.Failures = old.Failures;
                    connections.Add(entry);
                }
            _connections = [.. connections];
        }
        finally { _reload.Release(); }
    }

    /// <summary>A person's own login, as opposed to an API account. Those are never shared between people.</summary>
    public static bool IsPersonalLogin(string key) => key.StartsWith("sk-ant-oat", StringComparison.Ordinal);
    public static bool IsPersonalLogin(Uri address) =>
        address.Host.EndsWith("chatgpt.com", StringComparison.OrdinalIgnoreCase) || address.Host.EndsWith("claude.ai", StringComparison.OrdinalIgnoreCase);

    private ConnectionEntry? Load(ApiConnection c)
    {
        try
        {
            var key = secrets.Decrypt(c.KeyEncrypted);
            if (IsPersonalLogin(key)) return Reject(c, "این کلید، نشست شخصی claude.ai است و پذیرفته نمی‌شود");
            var url = c.BaseUrl.Trim().TrimEnd('/');
            foreach (var suffix in (string[])["/v1beta", "/v1"])
                if (url.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) { url = url[..^suffix.Length]; break; }
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return Reject(c, "نشانی سرویس نامعتبر است");
            if (IsPersonalLogin(uri))
                return Reject(c, "این نشانی، حساب شخصی است نه API؛ برای اتصال مشترک پذیرفته نمی‌شود");
            return new ConnectionEntry
            {
                Id = c.Id, Provider = c.Provider, BaseUrl = url, Key = key, Priority = c.Priority, GroupId = c.GroupId, PriceMultiplier = c.PriceMultiplier,
                Patterns = c.ModelPatterns.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                ModelMap = new(JsonSerializer.Deserialize<Dictionary<string, string>>(c.ModelMapJson) ?? [], StringComparer.OrdinalIgnoreCase),
            };
        }
        catch (Exception e) when (e is CryptographicException or FormatException or ArgumentException or OverflowException)
        {
            return Reject(c, "کلید ذخیره‌شده باز نشد؛ کلید را دوباره وارد کنید");
        }
        catch (JsonException) { return Reject(c, "نگاشت مدل‌ها JSON معتبر نیست"); }
    }

    private ConnectionEntry? Reject(ApiConnection c, string reason)
    {
        log.LogWarning("Connection {Id} is not usable", c.Id);
        SaveError(c.Id, null, reason);
        return null;
    }

    public DeviceEntry? FindDevice(string key) => _devices.GetValueOrDefault(DeviceKeys.Hash(key));

    public void Seen(DeviceEntry device)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var last = _lastSeen.GetOrAdd(device.Id, 0);
        if (now.Ticks - last < LastSeenEvery || !_lastSeen.TryUpdate(device.Id, now.Ticks, last)) return;
        writer.Post(db => db.Devices.Where(d => d.Id == device.Id).ExecuteUpdateAsync(s => s.SetProperty(d => d.LastSeenUtc, now)));
    }

    // ---- choosing a connection ----

    public bool CanServe(ProviderKind provider, string model, int? groupId) =>
        _connections.Any(c => c.Serves(provider, model, groupId));

    /// <summary>
    /// Best priority that is not cooling down. Equal priorities are shared by affinity, not per request:
    /// moving a conversation between accounts would lose its prompt cache.
    /// </summary>
    public ConnectionEntry? Pick(ProviderKind provider, string model, int? groupId, string affinity, IReadOnlyCollection<int> tried)
    {
        var now = time.GetUtcNow().UtcTicks;
        ConnectionEntry? best = null;
        var bestRank = 0;
        foreach (var c in _connections)
        {
            if (tried.Contains(c.Id) || Volatile.Read(ref c.CooldownUntilTicks) > now || !c.Serves(provider, model, groupId)) continue;
            if (best is not null && c.Priority > best.Priority) continue;
            var rank = HashCode.Combine(affinity, c.Id);
            if (best is null || c.Priority < best.Priority || rank > bestRank) (best, bestRank) = (c, rank);
        }
        return best;
    }

    /// <summary>Time until the first suitable connection is usable again; null when none exists at all.</summary>
    public TimeSpan? NextAvailable(ProviderKind provider, string model, int? groupId)
    {
        var fits = _connections.Where(c => c.Serves(provider, model, groupId)).ToList();
        if (fits.Count == 0) return null;
        var wait = fits.Min(c => Volatile.Read(ref c.CooldownUntilTicks)) - time.GetUtcNow().UtcTicks;
        return TimeSpan.FromTicks(Math.Max(0, wait));
    }

    public void Succeeded(ConnectionEntry c)
    {
        if (Interlocked.Exchange(ref c.Failures, 0) == 0) return;
        Volatile.Write(ref c.CooldownUntilTicks, 0);
        writer.Post(db => db.Connections.Where(x => x.Id == c.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.CooldownUntilUtc, (DateTime?)null)));
    }

    /// <param name="status">Null when no answer came at all.</param>
    /// <param name="reason">Shown to admins. Must not contain anything the provider or client sent.</param>
    public void Failed(ConnectionEntry c, int? status, TimeSpan? retryAfter, string reason)
    {
        var now = time.GetUtcNow().UtcDateTime;
        if (Volatile.Read(ref c.CooldownUntilTicks) > now.Ticks) return; // a parallel request already reported it
        var streak = Interlocked.Increment(ref c.Failures);
        var pause = status switch
        {
            429 => retryAfter ?? TimeSpan.FromSeconds(30),
            401 => TimeSpan.FromMinutes(5),
            402 => TimeSpan.FromMinutes(10),
            403 => TimeSpan.FromSeconds(60),
            _ => TimeSpan.FromSeconds(Math.Min(60, 5 << Math.Min(streak - 1, 4))), // passing trouble: 5s, 10s, 20s ...
        };
        pause = TimeSpan.FromSeconds(Math.Clamp(pause.TotalSeconds, 1, 24 * 3600));
        var until = now + pause;
        Volatile.Write(ref c.CooldownUntilTicks, until.Ticks);
        log.LogWarning("Connection {Id} pauses for {Seconds}s after status {Status}", c.Id, (int)pause.TotalSeconds, status);
        SaveError(c.Id, until, reason);
    }

    private void SaveError(int id, DateTime? cooldownUntil, string reason)
    {
        var now = time.GetUtcNow().UtcDateTime;
        writer.Post(db => db.Connections.Where(x => x.Id == id).ExecuteUpdateAsync(s => s
            .SetProperty(x => x.CooldownUntilUtc, cooldownUntil)
            .SetProperty(x => x.LastError, reason)
            .SetProperty(x => x.LastErrorUtc, now)));
    }
}
