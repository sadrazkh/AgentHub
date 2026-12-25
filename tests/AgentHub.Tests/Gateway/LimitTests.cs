using AgentHub.Core;
using AgentHub.Core.Data;
using AgentHub.Core.Limits;
using AgentHub.Core.Pricing;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentHub.Tests.Gateway;

public class LimitWindowTests
{
    private static DateTime Utc(string s) => DateTime.Parse(s, null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal);

    [Theory]
    // Tehran is UTC+3:30, so its day starts at 20:30 UTC.
    [InlineData(LimitWindow.Day, "gregorian", "2026-12-25T20:29:59Z", "2026-12-24T20:30:00Z", "2026-12-25T20:30:00Z")]
    [InlineData(LimitWindow.Day, "gregorian", "2026-12-25T20:30:00Z", "2026-12-25T20:30:00Z", "2026-12-26T20:30:00Z")]
    // 2026-12-26 is a Saturday.
    [InlineData(LimitWindow.Week, "gregorian", "2026-12-25T20:29:59Z", "2026-12-18T20:30:00Z", "2026-12-25T20:30:00Z")]
    [InlineData(LimitWindow.Week, "gregorian", "2026-12-25T20:30:00Z", "2026-12-25T20:30:00Z", "2027-01-01T20:30:00Z")]
    [InlineData(LimitWindow.Month, "gregorian", "2026-12-31T20:29:59Z", "2026-11-30T20:30:00Z", "2026-12-31T20:30:00Z")]
    [InlineData(LimitWindow.Month, "gregorian", "2026-12-31T20:30:00Z", "2026-12-31T20:30:00Z", "2027-01-31T20:30:00Z")]
    // 1 Dey 1405 = 22 Dec 2026, 1 Bahman = 21 Jan 2027.
    [InlineData(LimitWindow.Month, "jalali", "2026-12-21T20:29:59Z", "2026-11-21T20:30:00Z", "2026-12-21T20:30:00Z")]
    [InlineData(LimitWindow.Month, "jalali", "2026-12-21T20:30:00Z", "2026-12-21T20:30:00Z", "2027-01-20T20:30:00Z")]
    // Esfand 1405 has 29 days; Nowruz 1406 = 21 Mar 2027.
    [InlineData(LimitWindow.Month, "jalali", "2027-03-20T20:29:59Z", "2027-02-19T20:30:00Z", "2027-03-20T20:30:00Z")]
    // Farvardin has 31 days.
    [InlineData(LimitWindow.Month, "jalali", "2027-03-20T20:30:00Z", "2027-03-20T20:30:00Z", "2027-04-20T20:30:00Z")]
    public void Tehran_boundaries(LimitWindow window, string calendar, string now, string start, string end)
    {
        var range = LimitWindows.Range(window, Utc(now), new HubSettings { MonthCalendar = calendar });
        Assert.Equal((Utc(start), Utc(end)), range);
    }

    [Fact]
    public void Week_start_is_configurable()
    {
        var range = LimitWindows.Range(LimitWindow.Week, Utc("2026-12-25T12:00:00Z"), new HubSettings { TimeZone = "UTC", WeekStart = DayOfWeek.Monday });
        Assert.Equal(Utc("2026-12-21T00:00:00Z"), range.StartUtc);
    }

    [Fact]
    public void A_midnight_skipped_by_summer_time_moves_forward()
    {
        // Tehran, 22 March 2021: 00:00 did not exist.
        var range = LimitWindows.Range(LimitWindow.Day, Utc("2021-03-22T10:00:00Z"), new HubSettings());
        Assert.Equal((Utc("2021-03-21T20:30:00Z"), Utc("2021-03-22T19:30:00Z")), range);
    }

    [Fact]
    public void Reset_time_is_shown_in_the_chosen_calendar()
    {
        Assert.Equal("1405/10/01 00:00", LimitWindows.Format(Utc("2026-12-21T20:30:00Z"), new HubSettings { MonthCalendar = "jalali" }));
        Assert.Equal("2026/12/22 00:00", LimitWindows.Format(Utc("2026-12-21T20:30:00Z"), new HubSettings()));
    }
}

public class LimitServiceTests : IDisposable
{
    private static readonly DateTime Noon = new(2026, 12, 25, 12, 0, 0, DateTimeKind.Utc);
    private const string Opus = "claude-opus-5-6", Haiku = "claude-haiku-4-5";

    private readonly TestDb _db = new();
    private readonly FakeSettings _settings = new();
    private readonly FakeClock _clock = new(Noon);
    private readonly LimitService _limits;

    public LimitServiceTests()
    {
        using var db = _db.CreateDbContext();
        db.Groups.Add(new Group { Id = 7, Name = "dev" });
        db.Users.AddRange(new User { Id = 1, Username = "a", GroupId = 7 }, new User { Id = 2, Username = "b" });
        db.SaveChanges();
        db.Devices.AddRange(new Device { Id = 10, UserId = 1, KeyHash = "x" }, new Device { Id = 11, UserId = 1, KeyHash = "y" }, new Device { Id = 20, UserId = 2, KeyHash = "z" });
        db.Prices.AddRange(PriceSeed.Defaults);
        db.SaveChanges();
        _limits = NewService();
    }

    public void Dispose() => _db.Dispose();

    private LimitService NewService() => new(_db, _settings, _clock, NullLogger<LimitService>.Instance);

    private async Task RulesAsync(params LimitRule[] rules)
    {
        using (var db = _db.CreateDbContext()) { db.Limits.AddRange(rules); db.SaveChanges(); }
        await _limits.ReloadRulesAsync();
    }

    private static LimitRule Rule(LimitMetric metric, LimitWindow window, decimal amount, string pattern = "*", LimitScope scope = LimitScope.Everyone, int? id = null) =>
        new() { Metric = metric, Window = window, Amount = amount, ModelPattern = pattern, Scope = scope, ScopeId = id };

    private static LimitSubject Subject(string model = Opus, int user = 1, int device = 10, AccessMode mode = AccessMode.ApiPool) =>
        new(user, user == 1 ? 7 : null, device, ProviderKind.Anthropic, mode, model);

    private static UsageRecord Use(DateTime at, long tokens = 100, decimal cost = 1, string model = Opus, int user = 1, int device = 10, AccessMode mode = AccessMode.ApiPool, UsageStatus status = UsageStatus.Ok) => new()
    {
        AtUtc = at, UserId = user, DeviceId = device, Provider = ProviderKind.Anthropic, Mode = mode, Model = model, InputTokens = tokens, CostUsd = cost, PriceKnown = true, Status = status,
    };

    [Fact]
    public async Task Tokens_add_up_all_four_kinds_until_the_amount_is_reached()
    {
        await RulesAsync(Rule(LimitMetric.Tokens, LimitWindow.Day, 100));
        _limits.Record(new UsageRecord { AtUtc = Noon, UserId = 1, DeviceId = 10, Provider = ProviderKind.Anthropic, Mode = AccessMode.ApiPool, Model = Opus, InputTokens = 10, OutputTokens = 20, CacheReadTokens = 30, CacheWriteTokens = 39, Status = UsageStatus.Ok }, 7);
        Assert.True(_limits.Check(Subject()).Allowed);
        _limits.Record(Use(Noon, 1), 7);
        var d = _limits.Check(Subject());
        Assert.Equal((false, "limit_reached", 100m), (d.Allowed, d.Reason, d.Rule!.Used));
    }

    [Fact]
    public async Task Day_window_empties_at_local_midnight()
    {
        await RulesAsync(Rule(LimitMetric.Requests, LimitWindow.Day, 1));
        _limits.Record(Use(new(2026, 12, 25, 20, 29, 59, DateTimeKind.Utc)), 7);
        _clock.Now = new(2026, 12, 25, 20, 29, 59, DateTimeKind.Utc);
        var d = _limits.Check(Subject());
        Assert.False(d.Allowed);
        Assert.Equal(new DateTime(2026, 12, 25, 20, 30, 0, DateTimeKind.Utc), d.Rule!.ResetsAtUtc);
        _clock.Now = d.Rule.ResetsAtUtc;
        Assert.True(_limits.Check(Subject()).Allowed);
    }

    [Fact]
    public async Task Jalali_month_counts_from_the_first_of_dey()
    {
        _settings.Current = new HubSettings { MonthCalendar = "jalali" };
        await RulesAsync(Rule(LimitMetric.CostUsd, LimitWindow.Month, 5));
        _limits.Record(Use(new(2026, 12, 21, 20, 25, 0, DateTimeKind.Utc), cost: 4), 7); // still Azar
        _limits.Record(Use(new(2026, 12, 21, 20, 30, 0, DateTimeKind.Utc), cost: 3), 7); // Dey
        Assert.Equal(3m, _limits.StatesFor(1).Single().Used);
        _settings.Current = new HubSettings();
        Assert.Equal(7m, _limits.StatesFor(1).Single().Used); // both are in December
    }

    [Fact]
    public async Task Five_hours_roll_and_room_returns_when_enough_old_use_expires()
    {
        await RulesAsync(Rule(LimitMetric.CostUsd, LimitWindow.FiveHours, 10));
        _limits.Record(Use(Noon.AddHours(-4), cost: 2), 7);
        _limits.Record(Use(Noon.AddHours(-3), cost: 6), 7);
        _limits.Record(Use(Noon.AddHours(-1), cost: 4), 7);
        var d = _limits.Check(Subject());
        Assert.Equal((false, 12m), (d.Allowed, d.Rule!.Used));
        // Dropping the first 2 leaves exactly 10, still full; dropping the 6 makes room.
        Assert.Equal(Noon.AddHours(2).AddMinutes(5), d.Rule.ResetsAtUtc);

        _clock.Now = d.Rule.ResetsAtUtc.AddSeconds(-1);
        Assert.False(_limits.Check(Subject()).Allowed);
        _clock.Now = d.Rule.ResetsAtUtc;
        Assert.True(_limits.Check(Subject()).Allowed);
    }

    [Fact]
    public async Task Amount_zero_blocks_the_model_and_its_dated_snapshots_only()
    {
        await RulesAsync(Rule(LimitMetric.Requests, LimitWindow.Month, 0, "claude-opus-5-6"));
        Assert.Equal("model_blocked", _limits.Check(Subject()).Reason);
        Assert.Equal("model_blocked", _limits.Check(Subject("claude-opus-5-6-20261101")).Reason);
        Assert.Equal("model_blocked", _limits.Check(Subject("Claude-Opus-5-6")).Reason);
        Assert.True(_limits.Check(Subject(Haiku)).Allowed);
    }

    [Fact]
    public async Task Usd_rule_refuses_a_model_without_price_but_a_token_rule_does_not()
    {
        await RulesAsync(Rule(LimitMetric.Tokens, LimitWindow.Day, 1000));
        Assert.True(_limits.Check(Subject("mystery-1")).Allowed);
        await RulesAsync(Rule(LimitMetric.CostUsd, LimitWindow.Day, 1000));
        Assert.Equal("price_unknown", _limits.Check(Subject("mystery-1")).Reason);
        Assert.True(_limits.Check(Subject()).Allowed);
    }

    [Fact]
    public async Task Everyone_rule_counts_each_user_alone_and_all_their_devices_together()
    {
        await RulesAsync(Rule(LimitMetric.Requests, LimitWindow.Day, 2));
        _limits.Record(Use(Noon, device: 10), 7);
        _limits.Record(Use(Noon, device: 11), 7);
        Assert.False(_limits.Check(Subject()).Allowed);
        Assert.True(_limits.Check(Subject(user: 2, device: 20)).Allowed);
    }

    [Fact]
    public async Task Scopes_pick_group_user_and_device()
    {
        await RulesAsync(
            Rule(LimitMetric.Requests, LimitWindow.Day, 50, scope: LimitScope.Group, id: 7),
            Rule(LimitMetric.Requests, LimitWindow.Day, 50, scope: LimitScope.User, id: 2),
            Rule(LimitMetric.Requests, LimitWindow.Day, 1, scope: LimitScope.Device, id: 11));
        _limits.Record(Use(Noon, device: 11), 7);
        Assert.False(_limits.Check(Subject(device: 11)).Allowed);
        Assert.True(_limits.Check(Subject(device: 10)).Allowed);
        Assert.Equal([LimitScope.Group, LimitScope.Device], _limits.StatesFor(1).Select(s => s.Scope));
        Assert.Equal([LimitScope.User], _limits.StatesFor(2).Select(s => s.Scope));
    }

    [Fact]
    public async Task Mode_and_pattern_narrow_what_is_summed()
    {
        var rule = Rule(LimitMetric.Tokens, LimitWindow.Day, 1000, "claude-opus-*");
        rule.Mode = AccessMode.OwnSubscription;
        await RulesAsync(rule);
        _limits.Record(Use(Noon, 1, mode: AccessMode.ApiPool), 7);
        _limits.Record(Use(Noon, 2, mode: AccessMode.OwnSubscription), 7);
        _limits.Record(Use(Noon, 4, model: "claude-opus-5-5", mode: AccessMode.OwnSubscription), 7);
        _limits.Record(Use(Noon, 8, model: Haiku, mode: AccessMode.OwnSubscription), 7);
        Assert.Equal(6m, _limits.StatesFor(1).Single().Used);
    }

    [Fact]
    public async Task Failed_requests_are_stored_but_use_no_quota()
    {
        await RulesAsync(Rule(LimitMetric.Requests, LimitWindow.Day, 1));
        _limits.Record(Use(Noon, tokens: 0, cost: 0, status: UsageStatus.UpstreamError), 7);
        Assert.True(_limits.Check(Subject()).Allowed);
    }

    [Fact]
    public async Task What_a_request_used_on_a_second_model_is_not_a_second_request()
    {
        await RulesAsync(Rule(LimitMetric.Requests, LimitWindow.Day, 9), Rule(LimitMetric.Tokens, LimitWindow.Day, 1000));
        await _limits.StartAsync(default);
        _limits.Record(Use(Noon, tokens: 10), 7);
        var side = Use(Noon, tokens: 5);
        side.HttpStatus = LimitService.SameRequest;
        _limits.Record(side, 7);
        Assert.Equal([1m, 15m], _limits.StatesFor(1).Select(s => s.Used));
        await _limits.StopAsync(default);

        var again = NewService();
        await again.StartAsync(default);
        Assert.Equal([1m, 15m], again.StatesFor(1).Select(s => s.Used));
        await again.StopAsync(default);
    }

    [Fact]
    public async Task Stopping_writes_every_row_and_a_restart_reads_them_back()
    {
        await RulesAsync(Rule(LimitMetric.CostUsd, LimitWindow.Month, 100));
        await _limits.StartAsync(default);
        for (var i = 0; i < 1200; i++) _limits.Record(Use(Noon.AddMinutes(-i % 60), cost: 0.01m, device: 10 + i % 2), 7);
        await _limits.StopAsync(new CancellationToken(true));
        using (var db = _db.CreateDbContext()) Assert.Equal(1200, db.Usage.Count());

        var again = NewService();
        await again.StartAsync(default);
        Assert.Equal(12m, again.StatesFor(1).Single().Used);
        await again.StopAsync(default);
    }

    [Fact]
    public void Activity_is_now_while_something_is_open()
    {
        var tracker = new ActivityTracker(_clock);
        Assert.Null(tracker.LastActivityUtc(1));
        var open = tracker.Open(1);
        _clock.Now = Noon.AddHours(1);
        Assert.Equal(_clock.Now, tracker.LastActivityUtc(1));
        open.Dispose();
        _clock.Now = Noon.AddHours(2);
        Assert.Equal(Noon.AddHours(1), tracker.LastActivityUtc(1));
    }
}
