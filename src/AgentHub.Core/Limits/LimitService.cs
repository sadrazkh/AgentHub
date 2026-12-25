using System.Threading.Channels;
using AgentHub.Core.Data;
using AgentHub.Core.Pricing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AgentHub.Core.Limits;

/// <summary>
/// Usage ledger in memory (five-minute buckets per user, device and model), so a check never touches the
/// database. Rows go to SQLite in batches; the ledger is rebuilt from them at startup.
/// </summary>
public sealed class LimitService(
    IDbContextFactory<HubDbContext> dbFactory, ISettingsStore settings, TimeProvider time, ILogger<LimitService> log)
    : ILimitService, IHostedService
{
    // Every zone offset in use is a multiple of 15 minutes, so local midnights fall on bucket edges.
    private static readonly long SlotTicks = TimeSpan.FromMinutes(5).Ticks;
    private static readonly TimeSpan Keep = TimeSpan.FromDays(33); // longest window is a 31 day month
    private static readonly TimeSpan GatherDelay = TimeSpan.FromMilliseconds(300);
    private const int MaxBatch = 500;

    /// <summary>
    /// <see cref="UsageRecord.HttpStatus"/> of a row that holds what one request used on a further model. It has
    /// tokens and cost, but the request itself is counted by the row of the model that was asked for.
    /// </summary>
    public const int SameRequest = -1;

    private readonly record struct SeriesKey(int DeviceId, ProviderKind Provider, AccessMode Mode, string Model);

    private struct Bucket { public long Slot, NanoUsd, Tokens, Requests; }

    private sealed class Snapshot
    {
        public LimitRule[] Rules = [];
        public PriceBook Prices = new([]);
        public Dictionary<int, int?> GroupOfUser = [];
        public ILookup<int, int> DevicesOfUser = Array.Empty<(int, int)>().ToLookup(x => x.Item1, x => x.Item2);
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, Dictionary<SeriesKey, List<Bucket>>> _ledger = new();
    private readonly Channel<UsageRecord> _queue = Channel.CreateUnbounded<UsageRecord>(new() { SingleReader = true });
    private readonly TaskCompletionSource _stopping = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile Snapshot _snapshot = new();
    private Task _writer = Task.CompletedTask;
    private DateTime _lastPrune;

    /// <summary>Current price list; replaced by <see cref="ReloadRulesAsync"/>.</summary>
    public PriceBook Prices => _snapshot.Prices;

    // ---- checks ----

    public LimitDecision Check(LimitSubject s)
    {
        var snap = _snapshot;
        var rules = snap.Rules.Where(r => AppliesTo(r, s.UserId, s.GroupId, s.DeviceId) && Covers(r, s.Provider, s.Mode, s.Model)).ToList();
        if (rules.Count == 0) return new(true, null, null);
        var now = time.GetUtcNow().UtcDateTime;

        if (rules.Find(r => r.Amount <= 0) is { } block) return new(false, "model_blocked", StateOf(block, s.UserId, now));
        if (rules.Find(r => r.Metric == LimitMetric.CostUsd) is { } usd && snap.Prices.Find(s.Provider, s.Model) is null)
            return new(false, "price_unknown", StateOf(usd, s.UserId, now));

        // With several full rules, name the one that stays full longest: that is when work can go on.
        LimitState? full = null;
        foreach (var r in rules)
        {
            var state = StateOf(r, s.UserId, now);
            if (state.Used >= state.Amount && (full is null || state.ResetsAtUtc > full.ResetsAtUtc)) full = state;
        }
        return full is null ? new(true, null, null) : new(false, "limit_reached", full);
    }

    /// <summary>True when a rule with Amount 0 forbids this model.</summary>
    public bool IsBlocked(LimitSubject s) =>
        _snapshot.Rules.Any(r => r.Amount <= 0 && AppliesTo(r, s.UserId, s.GroupId, s.DeviceId) && Covers(r, s.Provider, s.Mode, s.Model));

    public IReadOnlyList<LimitState> StatesFor(int userId)
    {
        var snap = _snapshot;
        var group = snap.GroupOfUser.GetValueOrDefault(userId);
        var devices = snap.DevicesOfUser[userId].ToHashSet();
        var now = time.GetUtcNow().UtcDateTime;
        return snap.Rules
            .Where(r => r.Scope == LimitScope.Device ? r.ScopeId is { } d && devices.Contains(d) : AppliesTo(r, userId, group, 0))
            .Select(r => StateOf(r, userId, now)).ToList();
    }

    private static bool AppliesTo(LimitRule r, int userId, int? groupId, int deviceId) => r.Scope switch
    {
        LimitScope.Everyone => true,
        LimitScope.Group => groupId is not null && r.ScopeId == groupId,
        LimitScope.User => r.ScopeId == userId,
        LimitScope.Device => r.ScopeId == deviceId,
        _ => false,
    };

    private static bool Covers(LimitRule r, ProviderKind provider, AccessMode mode, string model) =>
        (r.Provider is null || r.Provider == provider) && (r.Mode is null || r.Mode == mode) && ModelPattern.Matches(r.ModelPattern, model);

    private LimitState StateOf(LimitRule r, int userId, DateTime now)
    {
        var (start, end) = LimitWindows.Range(r.Window, now, settings.Current);
        var rolling = r.Window == LimitWindow.FiveHours;
        var fromSlot = start.Ticks / SlotTicks;
        decimal used = 0;
        SortedDictionary<long, decimal>? bySlot = rolling ? [] : null;

        if (_ledger.TryGetValue(userId, out var series))
            lock (series)
                foreach (var (key, buckets) in series)
                {
                    if (r.Scope == LimitScope.Device && key.DeviceId != r.ScopeId) continue;
                    if (!Covers(r, key.Provider, key.Mode, key.Model)) continue;
                    for (var i = buckets.Count - 1; i >= 0 && buckets[i].Slot >= fromSlot; i--)
                    {
                        var b = buckets[i];
                        var amount = r.Metric switch
                        {
                            LimitMetric.CostUsd => b.NanoUsd / 1_000_000_000m,
                            LimitMetric.Tokens => b.Tokens,
                            _ => b.Requests,
                        };
                        used += amount;
                        if (bySlot is not null) bySlot[b.Slot] = bySlot.GetValueOrDefault(b.Slot) + amount;
                    }
                }

        // Rolling window: room returns when enough of the oldest use is more than five hours old.
        if (bySlot is { Count: > 0 })
        {
            var left = used;
            foreach (var (slot, amount) in bySlot)
            {
                left -= amount;
                end = new DateTime((slot + 1) * SlotTicks, DateTimeKind.Utc).AddHours(5);
                if (left < r.Amount) break;
            }
        }
        return new(r.Id, r.Scope, r.Provider, r.ModelPattern, r.Mode, r.Metric, r.Window, r.Amount, used, start, end);
    }

    // ---- recording ----

    public void Record(UsageRecord record, int? groupId)
    {
        AddToLedger(record.UserId, record.DeviceId, record.Provider, record.Mode, record.Model, record.AtUtc, record.CostUsd,
            record.InputTokens + record.OutputTokens + record.CacheReadTokens + record.CacheWriteTokens, record.Status, record.HttpStatus);
        // Closed only when a request outlives shutdown; its row must not be lost.
        if (!_queue.Writer.TryWrite(record)) SaveAsync([record]).GetAwaiter().GetResult();
    }

    private void AddToLedger(int userId, int deviceId, ProviderKind provider, AccessMode mode, string model, DateTime atUtc,
        decimal costUsd, long tokens, UsageStatus status, int httpStatus)
    {
        if (status == UsageStatus.UpstreamError && tokens == 0) return; // a failed call costs nobody anything
        var slot = atUtc.Ticks / SlotTicks;
        var series = _ledger.GetOrAdd(userId, _ => []);
        lock (series)
        {
            var key = new SeriesKey(deviceId, provider, mode, model.ToLowerInvariant());
            if (!series.TryGetValue(key, out var buckets)) series[key] = buckets = [];
            var i = buckets.Count;
            while (i > 0 && buckets[i - 1].Slot > slot) i--;
            if (i == 0 || buckets[i - 1].Slot != slot) buckets.Insert(i++, new Bucket { Slot = slot });
            var b = buckets[i - 1];
            b.NanoUsd += (long)decimal.Round(costUsd * 1_000_000_000m);
            b.Tokens += tokens;
            if (httpStatus != SameRequest) b.Requests++;
            buckets[i - 1] = b;
        }
    }

    private void Prune(DateTime now)
    {
        if (now - _lastPrune < TimeSpan.FromHours(1)) return;
        _lastPrune = now;
        var oldest = (now - Keep).Ticks / SlotTicks;
        foreach (var series in _ledger.Values)
            lock (series)
                foreach (var (key, buckets) in series.ToList())
                {
                    buckets.RemoveAll(b => b.Slot < oldest);
                    if (buckets.Count == 0) series.Remove(key);
                }
    }

    // ---- loading and saving ----

    public async Task ReloadRulesAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        _snapshot = new Snapshot
        {
            Rules = await db.Limits.AsNoTracking().Where(r => r.Enabled).OrderBy(r => r.Id).ToArrayAsync(ct),
            Prices = new PriceBook(await db.Prices.AsNoTracking().OrderBy(p => p.Id).ToListAsync(ct)),
            GroupOfUser = await db.Users.AsNoTracking().ToDictionaryAsync(u => u.Id, u => u.GroupId, ct),
            DevicesOfUser = (await db.Devices.AsNoTracking().Select(d => new { d.UserId, d.Id }).ToListAsync(ct)).ToLookup(d => d.UserId, d => d.Id),
        };
    }

    public async Task StartAsync(CancellationToken ct)
    {
        await ReloadRulesAsync(ct);
        if (!LimitWindows.IsKnownZone(settings.Current.TimeZone))
            log.LogError("Time zone {Zone} is not known on this machine (tzdata missing?); limits follow UTC", settings.Current.TimeZone);
        _lastPrune = time.GetUtcNow().UtcDateTime;
        var since = _lastPrune - Keep;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            var rows = db.Usage.AsNoTracking().Where(u => u.AtUtc >= since).OrderBy(u => u.AtUtc).Select(u => new
            {
                u.UserId, u.DeviceId, u.Provider, u.Mode, u.Model, u.AtUtc, u.CostUsd, u.Status, u.HttpStatus,
                Tokens = u.InputTokens + u.OutputTokens + u.CacheReadTokens + u.CacheWriteTokens,
            });
            await foreach (var r in rows.AsAsyncEnumerable().WithCancellation(ct))
                AddToLedger(r.UserId, r.DeviceId, r.Provider, r.Mode, r.Model, r.AtUtc, r.CostUsd, r.Tokens, r.Status, r.HttpStatus);
        }
        _writer = Task.Run(WriteLoopAsync, CancellationToken.None);
    }

    /// <summary>Waits for the last rows whatever the token says: losing usage is worse than a slow stop.</summary>
    public async Task StopAsync(CancellationToken ct)
    {
        _stopping.TrySetResult();
        _queue.Writer.TryComplete();
        await _writer;
    }

    private async Task WriteLoopAsync()
    {
        var batch = new List<UsageRecord>();
        while (await _queue.Reader.WaitToReadAsync())
        {
            await Task.WhenAny(_stopping.Task, Task.Delay(GatherDelay));
            while (batch.Count < MaxBatch && _queue.Reader.TryRead(out var r)) batch.Add(r);
            await SaveAsync(batch);
            batch.Clear();
            Prune(time.GetUtcNow().UtcDateTime);
        }
    }

    private async Task SaveAsync(List<UsageRecord> batch)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var db = await dbFactory.CreateDbContextAsync();
                foreach (var r in batch) r.Id = 0;
                db.Usage.AddRange(batch);
                await db.SaveChangesAsync();
                return;
            }
            catch (Exception e)
            {
                log.LogError(e, "Could not store {Count} usage rows (attempt {Attempt})", batch.Count, attempt);
                if (_stopping.Task.IsCompleted && attempt >= 3) return;
                await Task.WhenAny(_stopping.Task, Task.Delay(TimeSpan.FromSeconds(2)));
            }
        }
    }
}
