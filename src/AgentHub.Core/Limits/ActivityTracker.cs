using System.Collections.Concurrent;

namespace AgentHub.Core.Limits;

public sealed class ActivityTracker(TimeProvider time) : IActivityTracker
{
    private sealed class Entry { public int Open; public long LastTicks; }

    private readonly ConcurrentDictionary<int, Entry> _users = new();

    public void Touch(int userId) =>
        Volatile.Write(ref _users.GetOrAdd(userId, _ => new Entry()).LastTicks, time.GetUtcNow().UtcTicks);

    public IDisposable Open(int userId)
    {
        Touch(userId);
        Interlocked.Increment(ref _users[userId].Open);
        return new Handle(this, userId);
    }

    /// <summary>"Now" while something is open.</summary>
    public DateTime? LastActivityUtc(int userId)
    {
        if (!_users.TryGetValue(userId, out var e)) return null;
        return Volatile.Read(ref e.Open) > 0 ? time.GetUtcNow().UtcDateTime : new DateTime(Volatile.Read(ref e.LastTicks), DateTimeKind.Utc);
    }

    private sealed class Handle(ActivityTracker owner, int userId) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) != 0) return;
            owner.Touch(userId);
            Interlocked.Decrement(ref owner._users[userId].Open);
        }
    }
}
