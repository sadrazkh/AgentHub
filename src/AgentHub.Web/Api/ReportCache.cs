using AgentHub.Core.Data;
using AgentHub.Core.Limits;
using Microsoft.EntityFrameworkCore;

namespace AgentHub.Web.Api;

/// <summary>
/// Several panel pages and admins ask for the same report within moments, and a month of a busy hub takes a
/// second of CPU. They share one run. A report is kept for twenty times as long as it took, so a cheap one stays
/// live. An admin's change empties the cache (<see cref="HubChanges"/>).
/// </summary>
public sealed class ReportCache(IDbContextFactory<HubDbContext> dbs, ISettingsStore settings)
{
    public const long MinKeepMs = 3_000, MaxKeepMs = 60_000;
    private const int MaxEntries = 64;

    private sealed class Entry
    {
        public Task<UsageReport> Report = null!;
        /// <summary>Set when the run ends; until then everyone waits for it.</summary>
        public long Until = long.MaxValue;
    }

    private readonly Lock _lock = new();
    private readonly Dictionary<UsageFilter, Entry> _entries = [];

    public Task<UsageReport> GetAsync(UsageFilter filter, CancellationToken ct)
    {
        Entry? entry;
        lock (_lock)
        {
            var now = Environment.TickCount64;
            if (!_entries.TryGetValue(filter, out entry) || Volatile.Read(ref entry.Until) <= now)
            {
                foreach (var (key, old) in _entries)
                    if (Volatile.Read(ref old.Until) <= now) _entries.Remove(key);
                if (_entries.Count >= MaxEntries) _entries.Clear();
                entry = _entries[filter] = new Entry();
                var mine = entry;
                entry.Report = Task.Run(() => RunAsync(filter, mine), CancellationToken.None);
            }
        }
        return entry.Report.WaitAsync(ct);
    }

    /// <summary>A run that is under way finishes for those already waiting, but nobody new gets it.</summary>
    public void Clear()
    {
        lock (_lock) _entries.Clear();
    }

    // Not tied to the first caller's request: others may be waiting for the same answer.
    private async Task<UsageReport> RunAsync(UsageFilter filter, Entry entry)
    {
        var start = Environment.TickCount64;
        long keep = 0;
        try
        {
            await using var db = await dbs.CreateDbContextAsync();
            var report = await new UsageReports(db, settings).BuildAsync(filter, CancellationToken.None);
            keep = Math.Clamp(20 * (Environment.TickCount64 - start), MinKeepMs, MaxKeepMs);
            return report;
        }
        finally { Volatile.Write(ref entry.Until, Environment.TickCount64 + keep); }
    }
}
