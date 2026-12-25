namespace AgentHub.Web.Gateway;

/// <summary>
/// What requests may hold in memory, claimed before it is used: a number of requests per user, and a share of
/// one hub-wide amount for bodies.
/// </summary>
internal sealed class Admission
{
    /// <summary>A quarter of the hub container's 1536 MB (deploy/docker-compose.yml).</summary>
    public const long MaxBytes = 384L * 1024 * 1024;
    /// <summary>Requests one user may have waiting on top of those that can run.</summary>
    public const int MaxWaiting = 32;

    private sealed class Load
    {
        public int Requests;
        public long Bytes;
    }

    private readonly Lock _lock = new();
    private readonly Dictionary<int, Load> _users = [];
    private long _bytes;

    public long BytesInUse { get { lock (_lock) return _bytes; } }

    /// <summary>Null when this user already has too many requests open.</summary>
    public Ticket? Enter(int userId, int maxConcurrent)
    {
        lock (_lock)
        {
            var load = _users.GetValueOrDefault(userId);
            if (load?.Requests >= Math.Max(1, maxConcurrent) + MaxWaiting) return null;
            if (load is null) _users[userId] = load = new Load();
            load.Requests++;
            return new Ticket(this, userId, load);
        }
    }

    public sealed class Ticket : IDisposable
    {
        private readonly Admission _owner;
        private readonly int _userId;
        private readonly Load _load;
        private bool _left;

        internal Ticket(Admission owner, int userId, object load) => (_owner, _userId, _load) = (owner, userId, (Load)load);

        /// <summary>
        /// A user may hold as much as stays free for everyone else: half when alone, a third next to one other
        /// heavy user, and so on. However many are greedy, a newcomer finds room.
        /// </summary>
        public bool TryTake(int bytes)
        {
            lock (_owner._lock)
            {
                if (_load.Bytes + bytes > MaxBytes - _owner._bytes - bytes) return false;
                _load.Bytes += bytes;
                _owner._bytes += bytes;
                return true;
            }
        }

        /// <summary>May come after <see cref="Dispose"/>, when the HTTP stack was still sending.</summary>
        public void Give(long bytes)
        {
            lock (_owner._lock)
            {
                _load.Bytes -= bytes;
                _owner._bytes -= bytes;
                Forget();
            }
        }

        public void Dispose()
        {
            lock (_owner._lock)
            {
                if (_left) return;
                _left = true;
                _load.Requests--;
                Forget();
            }
        }

        private void Forget()
        {
            if (_load is { Requests: 0, Bytes: 0 }) _owner._users.Remove(_userId);
        }
    }
}
