using System.Collections.Concurrent;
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

/// <param name="Streak">Failures in a row.</param>
internal sealed record ModelPause(long UntilTicks, int Streak);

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
    public long LastNoteTicks;
    /// <summary>Pauses of single models, by the name used upstream. Kept in memory only.</summary>
    public ConcurrentDictionary<string, ModelPause> ModelPauses { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public string Upstream(string model) => ModelMap.GetValueOrDefault(model, model);
    public long ReadyAt(string model) =>
        Math.Max(Volatile.Read(ref CooldownUntilTicks), ModelPauses.TryGetValue(Upstream(model), out var pause) ? pause.UntilTicks : 0);

    public bool Serves(ProviderKind provider, string model, int? groupId) =>
        Provider == provider && (GroupId is null || GroupId == groupId) && ModelPattern.MatchesAny(Patterns, model);
}

internal sealed class HubCache(
    IDbContextFactory<HubDbContext> dbFactory, SecretBox secrets, ILimitService limits, GatewayWriter writer,
    TimeProvider time, ILogger<HubCache> log) : IHubCache, IHostedService
{
    private static readonly long LastSeenEvery = TimeSpan.FromMinutes(1).Ticks, NoteEvery = TimeSpan.FromSeconds(10).Ticks;
    private const int MaxModelPauses = 200;

    private readonly SemaphoreSlim _reload = new(1, 1);
    private readonly ConcurrentDictionary<int, long> _lastSeen = new();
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
                    if (previous.TryGetValue(c.Id, out var old))
                    {
                        if (entry.CooldownUntilTicks != 0) entry.Failures = old.Failures;
                        if (c.LastErrorUtc is not null) entry.ModelPauses = old.ModelPauses; // saving a connection clears this
                    }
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
            if (tried.Contains(c.Id) || !c.Serves(provider, model, groupId) || c.ReadyAt(model) > now) continue;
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
        var wait = fits.Min(c => c.ReadyAt(model)) - time.GetUtcNow().UtcTicks;
        return TimeSpan.FromTicks(Math.Max(0, wait));
    }

    /// <param name="answered">False when the provider answered but refused this request, which says nothing about the model.</param>
    public void Succeeded(ConnectionEntry c, string model, bool answered)
    {
        if (answered && !c.ModelPauses.IsEmpty) c.ModelPauses.TryRemove(c.Upstream(model), out _);
        if (Interlocked.Exchange(ref c.Failures, 0) == 0) return;
        Volatile.Write(ref c.CooldownUntilTicks, 0);
        writer.Post(db => db.Connections.Where(x => x.Id == c.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.CooldownUntilUtc, (DateTime?)null)));
    }

    /// <summary>The key, the account or the way there is at fault: no model works on this connection.</summary>
    /// <param name="status">401, 402, or null when no connection was made.</param>
    /// <param name="reason">Shown to admins. Must not contain anything the provider or client sent.</param>
    public void Pause(ConnectionEntry c, int? status, string reason)
    {
        var now = time.GetUtcNow().UtcDateTime;
        if (Volatile.Read(ref c.CooldownUntilTicks) > now.Ticks) return; // a parallel request already reported it
        var streak = Interlocked.Increment(ref c.Failures);
        var pause = status switch
        {
            401 => TimeSpan.FromMinutes(5),
            402 => TimeSpan.FromMinutes(10),
            _ => Backoff(streak),
        };
        var until = now + pause;
        Volatile.Write(ref c.CooldownUntilTicks, until.Ticks);
        log.LogWarning("Connection {Id} pauses for {Seconds}s after status {Status}", c.Id, (int)pause.TotalSeconds, status);
        SaveError(c.Id, until, reason);
    }

    /// <summary>Only this model is left out on this connection.</summary>
    /// <param name="status">Null when the connection broke before an answer.</param>
    public void PauseModel(ConnectionEntry c, string model, int? status, TimeSpan? retryAfter, string reason)
    {
        var now = time.GetUtcNow().UtcTicks;
        var name = c.Upstream(model);
        var last = c.ModelPauses.GetValueOrDefault(name);
        if (last?.UntilTicks > now) return;
        if (last is null && c.ModelPauses.Count >= MaxModelPauses)
        {
            foreach (var (key, old) in c.ModelPauses) if (old.UntilTicks <= now) c.ModelPauses.TryRemove(key, out _);
            if (c.ModelPauses.Count >= MaxModelPauses) return;
        }
        var streak = (last?.Streak ?? 0) + 1;
        var pause = status switch
        {
            429 => retryAfter ?? TimeSpan.FromSeconds(30),
            403 => TimeSpan.FromSeconds(60),
            _ => Backoff(streak),
        };
        pause = TimeSpan.FromSeconds(Math.Clamp(pause.TotalSeconds, 1, 24 * 3600));
        c.ModelPauses[name] = new(now + pause.Ticks, streak);
        log.LogWarning("Connection {Id} leaves out one model for {Seconds}s after status {Status}", c.Id, (int)pause.TotalSeconds, status);
        SaveNote(c.Id, $"{reason}. {About(name)} تا {GatewayErrors.Seconds(pause)} ثانیه از این اتصال استفاده نمی‌کند؛ بقیهٔ مدل‌ها کار می‌کنند.");
    }

    /// <summary>For the admin only: a failure that may as well be the request's own fault.</summary>
    public void Note(ConnectionEntry c, string model, string reason)
    {
        var now = time.GetUtcNow().UtcTicks;
        var last = Volatile.Read(ref c.LastNoteTicks);
        if (now - last < NoteEvery || Interlocked.CompareExchange(ref c.LastNoteTicks, now, last) != last) return;
        SaveNote(c.Id, $"{reason}. {About(c.Upstream(model))}؛ اتصال کنار گذاشته نشد.");
    }

    private static TimeSpan Backoff(int streak) => TimeSpan.FromSeconds(Math.Min(60, 5 << Math.Min(streak - 1, 4))); // 5s, 10s, 20s ...

    /// <summary>The name comes from the caller, so it is shown only when it looks like one.</summary>
    private static string About(string model) => model.Length <= 100 && GatewayHandler.IsPlainPath(model) ? "مدل " + model : "یک مدل";

    private void SaveNote(int id, string text)
    {
        var now = time.GetUtcNow().UtcDateTime;
        writer.Post(db => db.Connections.Where(x => x.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.LastError, text).SetProperty(x => x.LastErrorUtc, now)));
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
