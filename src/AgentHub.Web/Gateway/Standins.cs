// Temporary: replaced by the gateway branch. Delete this file at merge; nothing else refers to it.
using System.Collections.Concurrent;
using AgentHub.Core.Data;
using AgentHub.Core.Limits;

[assembly: HostingStartup(typeof(AgentHub.Web.Gateway.StandinStartup))]

namespace AgentHub.Web.Gateway;

public interface IHubCache { Task ReloadAsync(); }

public sealed class GatewayMetrics
{
    public int InFlight { get; set; }
    public int QueueLength { get; set; }
}

public sealed class StandinStartup : IHostingStartup
{
    public void Configure(IWebHostBuilder builder) => builder.ConfigureServices(s =>
    {
        s.AddSingleton<IHubCache, NoCache>();
        s.AddSingleton<GatewayMetrics>();
        s.AddSingleton<ILimitService, NoLimits>();
        s.AddSingleton<IActivityTracker, SimpleTracker>();
    });

    private sealed class NoCache : IHubCache { public Task ReloadAsync() => Task.CompletedTask; }

    private sealed class NoLimits : ILimitService
    {
        public LimitDecision Check(LimitSubject subject) => new(true, null, null);
        public IReadOnlyList<LimitState> StatesFor(int userId) => [];
        public void Record(UsageRecord record, int? groupId) { }
        public Task ReloadRulesAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class SimpleTracker : IActivityTracker
    {
        private readonly ConcurrentDictionary<int, DateTime> _last = new();
        private readonly ConcurrentDictionary<int, int> _open = new();

        public void Touch(int userId) => _last[userId] = DateTime.UtcNow;

        public IDisposable Open(int userId)
        {
            Touch(userId);
            _open.AddOrUpdate(userId, 1, (_, n) => n + 1);
            return new Handle(this, userId);
        }

        public DateTime? LastActivityUtc(int userId) =>
            _open.GetValueOrDefault(userId) > 0 ? DateTime.UtcNow : _last.TryGetValue(userId, out var t) ? t : null;

        private sealed class Handle(SimpleTracker owner, int userId) : IDisposable
        {
            private int _done;
            public void Dispose()
            {
                if (Interlocked.Exchange(ref _done, 1) == 1) return;
                owner._open.AddOrUpdate(userId, 0, (_, n) => n - 1);
                owner.Touch(userId);
            }
        }
    }
}
