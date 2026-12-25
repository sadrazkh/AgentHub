using AgentHub.Core.Limits;

namespace AgentHub.Web.Gateway;

/// <summary>Live numbers for the panel.</summary>
public sealed class GatewayMetrics
{
    private int _inFlight, _queueLength;

    /// <summary>Model requests being served now.</summary>
    public int InFlight => Volatile.Read(ref _inFlight);
    /// <summary>Requests waiting for a slot.</summary>
    public int QueueLength => Volatile.Read(ref _queueLength);

    internal void Set(int inFlight, int queueLength)
    {
        Volatile.Write(ref _inFlight, inFlight);
        Volatile.Write(ref _queueLength, queueLength);
    }
}

/// <summary>
/// Per-user and hub-wide slots. A free hub slot goes to the next waiting user in turn, not to the oldest
/// request, so one person with a long queue cannot hold up the others.
/// </summary>
internal sealed class ConcurrencyGate(ISettingsStore settings, GatewayMetrics metrics)
{
    private sealed class UserSlots
    {
        public int Id, Max, InFlight;
        public readonly LinkedList<TaskCompletionSource<IDisposable>> Waiting = new();
    }

    private readonly Lock _lock = new();
    private readonly Dictionary<int, UserSlots> _users = [];
    private readonly LinkedList<UserSlots> _turns = new(); // users with someone waiting, next in turn first
    private int _inFlight, _waiting;

    /// <summary>Null when no slot came free within the configured wait.</summary>
    public async Task<IDisposable?> AcquireAsync(int userId, int userMax, CancellationToken ct)
    {
        UserSlots user;
        LinkedListNode<TaskCompletionSource<IDisposable>> node;
        lock (_lock)
        {
            if (!_users.TryGetValue(userId, out user!)) _users[userId] = user = new UserSlots { Id = userId };
            user.Max = Math.Max(1, userMax);
            node = user.Waiting.AddLast(new TaskCompletionSource<IDisposable>(TaskCreationOptions.RunContinuationsAsynchronously));
            _waiting++;
            if (user.Waiting.Count == 1) _turns.AddLast(user);
            Dispatch();
        }

        var granted = node.Value.Task;
        if (granted.IsCompletedSuccessfully) return granted.Result;
        try
        {
            return await granted.WaitAsync(TimeSpan.FromSeconds(Math.Max(0, settings.Current.QueueWaitSeconds)), ct);
        }
        catch (Exception e) when (e is TimeoutException or OperationCanceledException)
        {
            lock (_lock)
            {
                if (!granted.IsCompleted) // still queued: leave
                {
                    user.Waiting.Remove(node);
                    _waiting--;
                    if (user.Waiting.Count == 0) _turns.Remove(user);
                    Forget(user);
                    Publish();
                    if (e is TimeoutException) return null;
                    throw;
                }
            }
            // The slot arrived in the same instant.
            if (e is TimeoutException) return granted.Result;
            granted.Result.Dispose();
            throw;
        }
    }

    private void Dispatch()
    {
        var cap = settings.Current.GlobalMaxConcurrentRequests;
        while (cap <= 0 || _inFlight < cap)
        {
            var turn = _turns.First;
            while (turn is not null && turn.Value.InFlight >= turn.Value.Max) turn = turn.Next;
            if (turn is null) break;

            var user = turn.Value;
            var next = user.Waiting.First!.Value;
            user.Waiting.RemoveFirst();
            _waiting--;
            _turns.Remove(turn);
            if (user.Waiting.Count > 0) _turns.AddLast(user);
            user.InFlight++;
            _inFlight++;
            next.SetResult(new Slot(this, user));
        }
        Publish();
    }

    private void Release(UserSlots user)
    {
        lock (_lock)
        {
            user.InFlight--;
            _inFlight--;
            Dispatch();
            Forget(user);
        }
    }

    private void Forget(UserSlots user)
    {
        if (user.InFlight == 0 && user.Waiting.Count == 0) _users.Remove(user.Id);
    }

    private void Publish() => metrics.Set(_inFlight, _waiting);

    private sealed class Slot(ConcurrencyGate gate, UserSlots user) : IDisposable
    {
        private int _done;
        public void Dispose() { if (Interlocked.Exchange(ref _done, 1) == 0) gate.Release(user); }
    }
}
