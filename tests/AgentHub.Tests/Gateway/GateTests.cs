using AgentHub.Core;
using AgentHub.Web.Gateway;

namespace AgentHub.Tests.Gateway;

public class AdmissionTests
{
    private const int Block = 1024 * 1024;

    private static int Fill(Admission.Ticket t)
    {
        var n = 0;
        while (t.TryTake(Block)) n++;
        return n;
    }

    [Fact]
    public void However_many_are_greedy_a_newcomer_finds_room()
    {
        var admission = new Admission();
        Assert.Equal(192, Fill(admission.Enter(1, 1)!));
        Assert.Equal(96, Fill(admission.Enter(2, 1)!));
        Assert.Equal(48, Fill(admission.Enter(3, 1)!));
        for (var user = 4; user < 100; user++) admission.Enter(user, 1)!.TryTake(64 * 1024);
        Assert.True(admission.Enter(100, 1)!.TryTake(64 * 1024));
        Assert.InRange(admission.BytesInUse, 0, Admission.MaxBytes);
    }

    [Fact]
    public void Everything_is_given_back()
    {
        var admission = new Admission();
        var open = Enumerable.Range(0, 2 + Admission.MaxWaiting).Select(_ => admission.Enter(1, 2)!).ToList();
        Assert.Null(admission.Enter(1, 2));
        Assert.NotNull(admission.Enter(2, 2));
        Assert.True(open[0].TryTake(Block));
        open[0].Dispose();
        open[0].Dispose(); // twice does not free two
        Assert.NotNull(admission.Enter(1, 2));
        Assert.Null(admission.Enter(1, 2));
        open[0].Give(Block); // a sender that finished late
        Assert.Equal(0, admission.BytesInUse);
    }
}

public class GateTests
{
    private readonly FakeSettings _settings = new();
    private readonly GatewayMetrics _metrics = new();
    private readonly ConcurrencyGate _gate;

    public GateTests() => _gate = new(_settings, _metrics);

    [Fact]
    public async Task A_user_stays_within_their_own_slots()
    {
        var a = await _gate.AcquireAsync(1, 2, default);
        var b = await _gate.AcquireAsync(1, 2, default);
        var third = _gate.AcquireAsync(1, 2, default);
        Assert.False(third.IsCompleted);
        Assert.NotNull(await _gate.AcquireAsync(2, 2, default)); // someone else is not held up
        Assert.Equal((3, 1), (_metrics.InFlight, _metrics.QueueLength));
        a!.Dispose();
        a.Dispose(); // twice does not free two
        Assert.NotNull(await third);
        Assert.Equal((3, 0), (_metrics.InFlight, _metrics.QueueLength));
        b!.Dispose();
    }

    [Fact]
    public async Task Free_hub_slots_go_round_the_waiting_users()
    {
        _settings.Current = new HubSettings { GlobalMaxConcurrentRequests = 1 };
        var held = await _gate.AcquireAsync(9, 9, default);
        var order = new List<string>();
        var waiting = new List<Task>();
        foreach (var (user, name) in new[] { (1, "a1"), (1, "a2"), (1, "a3"), (2, "b1"), (3, "c1") })
            waiting.Add(Serve(user, name));
        Assert.Equal(5, _metrics.QueueLength);
        held!.Dispose();
        await Task.WhenAll(waiting);
        Assert.Equal(["a1", "b1", "c1", "a2", "a3"], order);
        Assert.Equal((0, 0), (_metrics.InFlight, _metrics.QueueLength));

        async Task Serve(int user, string name)
        {
            using var slot = await _gate.AcquireAsync(user, 9, default);
            order.Add(name); // only one runs at a time
        }
    }

    [Fact]
    public async Task Waiting_ends_with_null_after_the_configured_time_and_cancel_leaves_the_queue()
    {
        _settings.Current = new HubSettings { GlobalMaxConcurrentRequests = 1, QueueWaitSeconds = 0 };
        var held = await _gate.AcquireAsync(1, 5, default);
        Assert.Null(await _gate.AcquireAsync(2, 5, default));

        _settings.Current.QueueWaitSeconds = 60;
        using var cts = new CancellationTokenSource();
        var waiting = _gate.AcquireAsync(2, 5, cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Equal((1, 0), (_metrics.InFlight, _metrics.QueueLength));
        held!.Dispose();
        Assert.NotNull(await _gate.AcquireAsync(2, 5, default));
    }
}
