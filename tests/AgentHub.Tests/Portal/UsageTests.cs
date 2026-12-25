using System.Text;
using System.Text.Json;
using AgentHub.Core.Data;
using AgentHub.Core.Limits;
using AgentHub.Web.Api;

namespace AgentHub.Tests.Portal;

[Collection("hub")]
public sealed class UsageTests(HubFixture hub)
{
    private static UsageRecord Row(int user, int device, DateTime at, AccessMode mode, string model, decimal cost, int? connection = null,
        ProviderKind provider = ProviderKind.Anthropic, bool priced = true, bool estimated = false) => new()
    {
        AtUtc = at, UserId = user, DeviceId = device, Provider = provider, Mode = mode, ConnectionId = connection, Model = model,
        InputTokens = 100, OutputTokens = 20, CacheReadTokens = 1000, CacheWriteTokens = 5, CostUsd = cost, PriceKnown = priced,
        Estimated = estimated, Status = UsageStatus.Ok, HttpStatus = 200
    };

    private static DateTime Utc(int y, int m, int d, int h, int min = 0) => new(y, m, d, h, min, 0, DateTimeKind.Utc);

    [Fact]
    public async Task A_further_model_of_one_request_adds_tokens_and_cost_but_no_request()
    {
        var id = await hub.CreateUserAsync(HubFixture.NewName());
        await using (var db = hub.Db())
        {
            var side = Row(id, 9004, Utc(2025, 5, 1, 9), AccessMode.ApiPool, "claude-side", 0.5m, 77);
            side.HttpStatus = LimitService.SameRequest;
            db.Usage.AddRange(Row(id, 9004, Utc(2025, 5, 1, 9), AccessMode.ApiPool, "claude-main", 1m, 77), side);
            await db.SaveChangesAsync();
        }
        var totals = (await hub.Admin.GetAsync($"/api/usage?from=2025-05-01&to=2025-05-01&userId={id}")).GetProperty("totals");
        Assert.Equal(1, totals.GetProperty("requests").GetInt64());
        Assert.Equal(1.5m, totals.GetProperty("costUsd").GetDecimal());
        Assert.Equal(2250, totals.GetProperty("totalTokens").GetInt64());
    }

    [Fact]
    public async Task Report_adds_up_and_keeps_money_apart_from_subscription_use()
    {
        var (client, a, nameA) = await hub.SignedInUserAsync();
        var b = await hub.CreateUserAsync(HubFixture.NewName());
        await using (var db = hub.Db())
        {
            db.Usage.AddRange(
                Row(a, 9001, Utc(2025, 3, 10, 20, 29), AccessMode.ApiPool, "claude-x", 0.10m, 77),
                Row(a, 9001, Utc(2025, 3, 10, 20, 30), AccessMode.ApiPool, "claude-x", 0.20m, 77), // 00:00 next day in Tehran
                Row(a, 9002, Utc(2025, 3, 11, 8), AccessMode.OwnSubscription, "claude-x", 5m),
                Row(a, 9001, Utc(2025, 3, 12, 8), AccessMode.ApiPool, "gpt-y", 0m, 78, ProviderKind.OpenAI, priced: false, estimated: true),
                Row(b, 9003, Utc(2025, 3, 12, 9), AccessMode.ApiPool, "claude-x", 0.000000001m, 77),
                // Failed at the provider: no quota used, so not counted as a request.
                new UsageRecord { AtUtc = Utc(2025, 3, 12, 9), UserId = b, DeviceId = 9003, Provider = ProviderKind.Anthropic, Mode = AccessMode.ApiPool,
                    ConnectionId = 77, Model = "claude-x", Status = UsageStatus.UpstreamError, HttpStatus = 529 });
            await db.SaveChangesAsync();
        }

        var report = await hub.Admin.GetAsync("/api/usage?from=2025-03-10&to=2025-03-12");
        var totals = report.GetProperty("totals");
        Assert.Equal(5, totals.GetProperty("requests").GetInt64());
        Assert.Equal(500, totals.GetProperty("inputTokens").GetInt64());
        Assert.Equal(5 * 1125, totals.GetProperty("totalTokens").GetInt64());
        Assert.Equal(0.300000001m, totals.GetProperty("costUsd").GetDecimal());
        Assert.Equal(5m, totals.GetProperty("subscriptionEquivalentUsd").GetDecimal());
        Assert.Equal(1, totals.GetProperty("unpricedRequests").GetInt64());
        Assert.Equal(1, totals.GetProperty("estimatedRequests").GetInt64());

        Assert.Equal(2, report.GetProperty("byUser").GetArrayLength());
        Assert.Equal(nameA, report.GetProperty("byUser")[0].GetProperty("username").GetString());
        Assert.Equal(3, report.GetProperty("byModel").GetArrayLength()); // claude-x once per mode
        Assert.Equal(4, report.GetProperty("byUserModel").GetArrayLength());
        Assert.Equal(3, report.GetProperty("byDevice").GetArrayLength());
        Assert.Equal(3, report.GetProperty("byConnection").GetArrayLength()); // 77, 78 and the subscription row
        var days = report.GetProperty("daily").EnumerateArray().ToDictionary(d => d.GetProperty("day").GetString()!, d => d.GetProperty("requests").GetInt64());
        Assert.Equal(new() { ["2025-03-10"] = 1, ["2025-03-11"] = 2, ["2025-03-12"] = 2 }, days);

        long Count(JsonElement r) => r.GetProperty("totals").GetProperty("requests").GetInt64();
        const string range = "from=2025-03-10&to=2025-03-12";
        Assert.Equal(4, Count(await hub.Admin.GetAsync($"/api/usage?{range}&userId={a}")));
        Assert.Equal(1, Count(await hub.Admin.GetAsync($"/api/usage?{range}&userId={a}&mode=2")));
        Assert.Equal(1, Count(await hub.Admin.GetAsync($"/api/usage?{range}&provider=2&model=GPT-y")));
        Assert.Equal(1, Count(await hub.Admin.GetAsync($"/api/usage?{range}&deviceId=9003")));
        Assert.Equal(0, Count(await hub.Admin.GetAsync($"/api/usage?{range}&groupId=999")));
        Assert.Equal(1, Count(await hub.Admin.GetAsync("/api/usage?from=2025-03-10T00:00:00Z&to=2025-03-10T20:30:00Z"))); // to is exclusive

        // An employee cannot widen the report beyond themselves.
        var mine = await client.GetAsync($"/api/my/usage?{range}&userId={b}");
        Assert.Equal(4, Count(mine));
        Assert.Equal(0, mine.GetProperty("byConnection").GetArrayLength());
    }

    [Fact]
    public async Task A_repeated_report_is_shared_until_an_admin_changes_something()
    {
        var name = HubFixture.NewName();
        var id = await hub.CreateUserAsync(name);
        var url = $"/api/usage?from=2023-03-10&to=2023-03-12&userId={id}";
        async Task AddAsync()
        {
            await using var db = hub.Db();
            db.Usage.Add(Row(id, 1, Utc(2023, 3, 11, 8), AccessMode.ApiPool, "m", 1m));
            await db.SaveChangesAsync();
        }
        async Task<(long, string?)> ReadAsync()
        {
            var row = (await hub.Admin.GetAsync(url)).GetProperty("byUser")[0];
            return (row.GetProperty("requests").GetInt64(), row.GetProperty("displayName").GetString());
        }
        await AddAsync();
        Assert.Equal((1, "کارمند " + name), await ReadAsync());
        await AddAsync();
        Assert.Equal((1, "کارمند " + name), await ReadAsync());
        await hub.Admin.OkAsync(HttpMethod.Put, $"/api/users/{id}", new { displayName = "نام تازه", role = 0, isActive = true, maxConcurrentRequests = 1 });
        Assert.Equal((2, "نام تازه"), await ReadAsync());
    }

    [Fact]
    public async Task Default_range_is_this_month_and_names_survive_deletion()
    {
        var name = HubFixture.NewName();
        var id = await hub.CreateUserAsync(name);
        await using (var db = hub.Db())
        {
            db.Usage.AddRange(Row(id, 1, DateTime.UtcNow, AccessMode.ApiPool, "m", 1m), Row(id, 1, DateTime.UtcNow.AddDays(-40), AccessMode.ApiPool, "m", 1m));
            await db.SaveChangesAsync();
        }
        await hub.Admin.OkAsync(HttpMethod.Delete, $"/api/users/{id}?confirm={name}");
        var row = (await hub.Admin.GetAsync($"/api/usage?userId={id}")).GetProperty("byUser")[0];
        Assert.Equal(1, row.GetProperty("requests").GetInt64());
        Assert.Equal(name, row.GetProperty("username").GetString());
        await hub.CreateUserAsync(name); // no workspace ever ran, so the name is free again
        await hub.Admin.FailsAsync(400, "invalid_range", HttpMethod.Get, "/api/usage?from=2025-02-02&to=2025-02-01");
        await hub.Admin.FailsAsync(400, "invalid_date", HttpMethod.Get, "/api/usage?from=yesterday");
    }

    [Fact]
    public async Task Csv_has_a_bom_and_no_live_formulas()
    {
        var id = await hub.CreateUserAsync(HubFixture.NewName());
        await using (var db = hub.Db())
        {
            db.Usage.AddRange(Row(id, 1, Utc(2024, 5, 1, 8), AccessMode.ApiPool, "=cmd|'/c calc'!A1", 0.5m), Row(id, 1, Utc(2024, 5, 1, 9), AccessMode.OwnSubscription, "=cmd|'/c calc'!A1", 2m));
            await db.SaveChangesAsync();
        }
        using var response = await hub.Admin.SendAsync(HttpMethod.Get, "/api/usage/export.csv?from=2024-05-01&to=2024-05-02");
        Assert.Equal("text/csv", response.Content.Headers.ContentType!.MediaType);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        Assert.Equal(Encoding.UTF8.GetPreamble(), bytes[..3]);
        var lines = Encoding.UTF8.GetString(bytes[3..]).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length); // one line per user, device, model and day
        Assert.Contains("\"'=cmd|'/c calc'!A1\"", lines[1]);
        Assert.Contains(",2,200,40,2000,10,2250,0.5,2,0,0", lines[1]);
        Assert.StartsWith("2024-05-01,", lines[1]);
    }

    [Theory]
    [InlineData("plain", "plain")]
    [InlineData("a,b", "\"a,b\"")]
    [InlineData("say \"hi\"", "\"say \"\"hi\"\"\"")]
    [InlineData("+1", "\"'+1\"")]
    [InlineData(" =1", "\"' =1\"")]
    [InlineData("@x", "\"'@x\"")]
    [InlineData("a-b", "a-b")]
    public void Csv_cells(string text, string expected) => Assert.Equal(expected, UsageReports.Csv(text));

    [Fact]
    public void Day_expression_follows_clock_changes()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
        Assert.DoesNotContain("CASE", UsageReports.DayExpression(new UsageFilter(Utc(2025, 1, 1, 0), Utc(2025, 2, 1, 0)), zone));
        var sql = UsageReports.DayExpression(new UsageFilter(Utc(2025, 3, 1, 0), Utc(2025, 11, 1, 0)), zone);
        Assert.Contains($"WHEN AtUtc < {Utc(2025, 3, 30, 1).Ticks} THEN {TimeSpan.FromHours(1).Ticks} ", sql);
        Assert.Contains($"WHEN AtUtc < {Utc(2025, 10, 26, 1).Ticks} THEN {TimeSpan.FromHours(2).Ticks} ", sql);
    }

    [Fact]
    public void Month_start_in_both_calendars()
    {
        var tehran = TimeZoneInfo.FindSystemTimeZoneById("Asia/Tehran");
        Assert.Equal(Utc(2025, 3, 31, 20, 30), UsageReports.MonthStartUtc(Utc(2025, 4, 10, 0), tehran, "gregorian"));
        Assert.Equal(Utc(2025, 3, 20, 20, 30), UsageReports.MonthStartUtc(Utc(2025, 4, 10, 0), tehran, "jalali")); // 1 Farvardin 1404
    }
}
