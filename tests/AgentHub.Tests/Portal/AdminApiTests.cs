using System.Net;
using System.Text.Json;
using AgentHub.Core.Data;
using AgentHub.Core.Limits;
using AgentHub.Core.Security;
using AgentHub.Web.Api;
using Microsoft.EntityFrameworkCore;

namespace AgentHub.Tests.Portal;

[Collection("hub")]
public sealed class AdminApiTests(HubFixture hub)
{
    private static readonly HttpMethod Get = HttpMethod.Get, Post = HttpMethod.Post, Put = HttpMethod.Put, Delete = HttpMethod.Delete;

    [Theory]
    [InlineData("")]
    [InlineData("a")]
    [InlineData("Ali")]
    [InlineData("1ali")]
    [InlineData("ali_reza")]
    [InlineData("ali/../root")]
    [InlineData("ali\n")]
    [InlineData("علی")]
    [InlineData("a2345678901234567890123456789012")]
    public Task Bad_usernames_are_refused(string username) => hub.Admin.FailsAsync(400, "invalid_username", Post, "/api/users",
        new { username, displayName = "x", password = HubFixture.AdminPassword, role = 0, maxConcurrentRequests = 1 });

    [Fact]
    public async Task Workspace_user_gets_a_device_and_a_uid_that_is_never_reused()
    {
        var first = HubFixture.NewName();
        var firstId = await hub.CreateUserAsync(first, workspace: true);
        await hub.Admin.FailsAsync(409, "username_taken", Post, "/api/users",
            new { username = first, displayName = "x", password = HubFixture.AdminPassword, role = 0, maxConcurrentRequests = 1 });
        int uid;
        await using (var db = hub.Db())
        {
            var workspace = await db.Workspaces.SingleAsync(w => w.UserId == firstId);
            uid = workspace.LinuxUid;
            Assert.True(uid > 20_000);
            var device = await db.Devices.SingleAsync(d => d.UserId == firstId);
            Assert.Equal(DeviceKind.Workspace, device.Kind);
            Assert.Equal(device.KeyHash, DeviceKeys.Hash(hub.Get<SecretBox>().Decrypt(device.KeyEncrypted!)));
        }
        await hub.Admin.OkAsync(Post, $"/api/users/{firstId}/workspace/start");
        Assert.Equal(uid, hub.Runner.Specs[first].LinuxUid);

        await hub.Admin.FailsAsync(400, "confirm_required", Delete, $"/api/users/{firstId}");
        await hub.Admin.OkAsync(Delete, $"/api/users/{firstId}?confirm={first}");
        Assert.Contains(first, hub.Runner.Removed);
        await hub.Admin.FailsAsync(404, "not_found", Get, $"/api/users/{firstId}");
        // The old files are still on disk under this name.
        await hub.Admin.FailsAsync(409, "username_retired", Post, "/api/users",
            new { username = first, displayName = "x", password = HubFixture.AdminPassword, role = 0, maxConcurrentRequests = 1 });

        var secondId = await hub.CreateUserAsync(HubFixture.NewName(), workspace: true);
        await using (var db = hub.Db())
            Assert.True((await db.Workspaces.SingleAsync(w => w.UserId == secondId)).LinuxUid > uid);
    }

    [Fact]
    public async Task Live_use_reaches_the_admin_and_what_is_not_measured_stays_null()
    {
        var (client, id, name) = await hub.SignedInUserAsync(workspace: true);
        async Task<JsonElement> InList() => (await hub.Admin.GetAsync("/api/users")).EnumerateArray()
            .Single(u => u.GetProperty("id").GetInt32() == id).GetProperty("workspace");

        var missing = await InList();
        foreach (var field in new[] { "cpuPercent", "memoryUsedMb", "diskUsedMb" })
            Assert.Equal(JsonValueKind.Null, missing.GetProperty(field).ValueKind);

        await hub.Admin.OkAsync(Post, $"/api/users/{id}/workspace/start");
        var running = await InList();
        Assert.Equal(1.5, running.GetProperty("cpuPercent").GetDouble());
        Assert.Equal(300, running.GetProperty("memoryUsedMb").GetInt32());
        Assert.Equal(JsonValueKind.Null, running.GetProperty("diskUsedMb").ValueKind);
        Assert.Equal(JsonValueKind.Null, (await client.GetAsync("/api/workspace")).GetProperty("diskUsedMb").ValueKind);

        // A stopped workspace still takes up disk. The stop must show at once, although the list is cached.
        hub.Runner.DiskMb[name] = 2048;
        await hub.Admin.OkAsync(Post, $"/api/users/{id}/workspace/stop");
        var stopped = (await hub.Admin.GetAsync($"/api/users/{id}")).GetProperty("workspace");
        Assert.Equal("stopped", stopped.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, stopped.GetProperty("cpuPercent").ValueKind);
        Assert.Equal(2048, stopped.GetProperty("diskUsedMb").GetInt32());
        Assert.Equal(2048, (await client.GetAsync("/api/workspace")).GetProperty("diskUsedMb").GetInt32());
    }

    [Fact]
    public async Task Pages_that_poll_together_share_one_call_to_the_runner()
    {
        var before = hub.Runner.Lists;
        await Task.WhenAll(Enumerable.Range(0, 4).SelectMany(_ => new[] { "/api/users", "/api/host" }).Select(hub.Admin.GetAsync));
        Assert.InRange(hub.Runner.Lists - before, 0, 1);
    }

    [Fact]
    public async Task The_last_active_admin_stays()
    {
        await using var app = hub.Create(Path.Combine(hub.DataDir, "last-admin"));
        var admin = hub.Client(app);
        await admin.LoginAsync("admin", HubFixture.AdminPassword);
        await admin.OkAsync(Post, "/api/auth/password", new { current = HubFixture.AdminPassword, next = HubFixture.Password });
        var id = (await admin.GetAsync("/api/auth/me")).GetProperty("id").GetInt32();
        object Body(int role, bool active) => new { displayName = "a", role, isActive = active, maxConcurrentRequests = 1 };
        await admin.FailsAsync(409, "last_admin", Put, $"/api/users/{id}", Body(0, true));
        await admin.FailsAsync(409, "last_admin", Put, $"/api/users/{id}", Body(1, false));
        await admin.FailsAsync(409, "last_admin", Delete, $"/api/users/{id}?confirm=admin");

        var other = (await admin.OkAsync(Post, "/api/users", new { username = "second", displayName = "b", password = HubFixture.AdminPassword, role = 1 })).GetProperty("id").GetInt32();
        await admin.OkAsync(Put, $"/api/users/{other}", Body(1, false));
        await admin.FailsAsync(409, "last_admin", Put, $"/api/users/{id}", Body(0, true)); // an inactive admin does not count
        await admin.OkAsync(Put, $"/api/users/{other}", Body(1, true));
        await admin.OkAsync(Put, $"/api/users/{id}", Body(0, true));
    }

    [Fact]
    public async Task Keys_are_shown_once_and_never_listed()
    {
        var name = HubFixture.NewName();
        var userId = await hub.CreateUserAsync(name, workspace: true);
        var created = await hub.Admin.OkAsync(Post, "/api/devices", new { userId, name = "laptop", allowApiPool = true, allowOwnSubscription = true });
        var key = created.GetProperty("key").GetString()!;
        var id = created.GetProperty("device").GetProperty("id").GetInt32();
        Assert.StartsWith(created.GetProperty("device").GetProperty("keyPrefix").GetString()!, key);
        var rotated = (await hub.Admin.OkAsync(Post, $"/api/devices/{id}/rotate")).GetProperty("key").GetString()!;
        Assert.NotEqual(key, rotated);

        const string apiKey = "sk-ant-secret-value-1234567890";
        var connection = await hub.Admin.OkAsync(Post, "/api/connections", new
        {
            name = "main " + name, provider = 1, baseUrl = "https://api.example.com/v1/", apiKey, modelMap = new Dictionary<string, string> { ["a"] = "b" }
        });
        Assert.Equal("https://api.example.com", connection.GetProperty("baseUrl").GetString());
        Assert.Equal("b", connection.GetProperty("modelMap").GetProperty("a").GetString());
        Assert.EndsWith("7890", connection.GetProperty("keyHint").GetString());

        foreach (var url in new[] { "/api/devices", $"/api/devices?userId={userId}", "/api/connections", "/api/users", $"/api/users/{userId}", "/api/audit?take=500", "/api/settings" })
        {
            var text = (await hub.Admin.GetAsync(url)).GetRawText();
            Assert.DoesNotContain(key, text);
            Assert.DoesNotContain(rotated, text);
            Assert.DoesNotContain(apiKey, text);
            Assert.DoesNotContain("keyHash", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("encrypted", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("passwordHash", text, StringComparison.OrdinalIgnoreCase);
        }
        await using var db = hub.Db();
        Assert.Equal(apiKey, hub.Get<SecretBox>().Decrypt((await db.Connections.SingleAsync(c => c.Name == "main " + name)).KeyEncrypted));
        var workspaceDevice = await db.Devices.SingleAsync(d => d.UserId == userId && d.Kind == DeviceKind.Workspace);
        await hub.Admin.FailsAsync(409, "workspace_device", Delete, $"/api/devices/{workspaceDevice.Id}");
        await hub.Admin.OkAsync(Delete, $"/api/devices/{id}");
    }

    [Fact]
    public async Task A_stored_api_key_cannot_be_pointed_at_another_host()
    {
        object Body(string baseUrl, string? apiKey = null, bool enabled = true) => new { name = "c", provider = 2, baseUrl, apiKey, enabled };
        await hub.Admin.FailsAsync(400, "required", Post, "/api/connections", Body("https://one.example.com"));
        await hub.Admin.FailsAsync(400, "invalid_url", Post, "/api/connections", Body("ftp://one.example.com", "key-123456"));
        await hub.Admin.FailsAsync(400, "personal_login", Post, "/api/connections", Body("https://one.example.com", "sk-ant-oat01-abcdefgh"));
        await hub.Admin.FailsAsync(400, "personal_login", Post, "/api/connections", Body("https://chatgpt.com/backend-api", "key-123456"));
        var id = (await hub.Admin.OkAsync(Post, "/api/connections", Body("https://one.example.com", "key-123456"))).GetProperty("id").GetInt32();
        await hub.Admin.FailsAsync(400, "api_key_required", Put, $"/api/connections/{id}", Body("https://evil.example.com"));
        await hub.Admin.OkAsync(Put, $"/api/connections/{id}", Body("https://one.example.com/openai", enabled: false));
    }

    [Fact]
    public async Task Connection_test_reports_what_the_service_said()
    {
        // The fake runner answers 401 without its token, which is all this needs from a provider.
        var id = (await hub.Admin.OkAsync(Post, "/api/connections", new { name = "t", provider = 1, baseUrl = hub.Runner.Url, apiKey = "key-123456", enabled = false })).GetProperty("id").GetInt32();
        var result = await hub.Admin.OkAsync(Post, $"/api/connections/{id}/test");
        Assert.False(result.GetProperty("ok").GetBoolean());
        Assert.Equal(401, result.GetProperty("status").GetInt32());
    }

    [Fact]
    public async Task Groups_limits_and_prices()
    {
        var name = HubFixture.NewName();
        var group = (await hub.Admin.OkAsync(Post, "/api/groups", new { name })).GetProperty("id").GetInt32();
        await hub.Admin.FailsAsync(409, "name_taken", Post, "/api/groups", new { name });
        var userId = await hub.CreateUserAsync(name, groupId: group);
        var listed = (await hub.Admin.GetAsync("/api/groups")).EnumerateArray().Single(g => g.GetProperty("id").GetInt32() == group);
        Assert.Equal(1, listed.GetProperty("userCount").GetInt32());

        object Limit(int scope, int? scopeId, decimal? amount) => new { scope, scopeId, provider = 1, modelPattern = "claude-opus-*", metric = 1, window = 4, amount };
        await hub.Admin.FailsAsync(400, "unknown_scope", Post, "/api/limits", Limit(2, 999_999, 5));
        await hub.Admin.FailsAsync(400, "required", Post, "/api/limits", Limit(0, null, null)); // must not become "0 = blocked"
        await hub.Admin.FailsAsync(400, "invalid_value", Post, "/api/limits", new { scope = 0, metric = 9, window = 1, amount = 1 });
        var rule = await hub.Admin.OkAsync(Post, "/api/limits", Limit(1, group, 12.5m));
        Assert.Equal(12.5m, rule.GetProperty("amount").GetDecimal());
        var states = await hub.Admin.GetAsync($"/api/limits/states?userId={userId}");
        var all = await hub.Admin.GetAsync("/api/limits/states/all");
        Assert.Equal(states.GetArrayLength(), all.EnumerateArray().Single(r => r.GetProperty("userId").GetInt32() == userId).GetProperty("states").GetArrayLength());

        var connection = (await hub.Admin.OkAsync(Post, "/api/connections", new { name, provider = 1, baseUrl = "https://x.example.com", apiKey = "key-123456", groupId = group })).GetProperty("id").GetInt32();
        await hub.Admin.FailsAsync(409, "group_in_use", Delete, $"/api/groups/{group}");
        await hub.Admin.OkAsync(Delete, $"/api/connections/{connection}");
        await hub.Admin.OkAsync(Delete, $"/api/groups/{group}");
        await using (var db = hub.Db())
        {
            Assert.Null((await db.Users.SingleAsync(u => u.Id == userId)).GroupId);
            Assert.False(await db.Limits.AnyAsync(l => l.Scope == LimitScope.Group && l.ScopeId == group));
        }

        var price = await hub.Admin.OkAsync(Post, "/api/prices", new { provider = 1, modelPattern = "test-" + name, inputPerM = 3, outputPerM = 15, cacheReadPerM = 0.3, cacheWritePerM = 3.75, cacheWrite1hPerM = 6 });
        Assert.Equal(3.75m, price.GetProperty("cacheWritePerM").GetDecimal());
        await hub.Admin.FailsAsync(400, "out_of_range", Put, $"/api/prices/{price.GetProperty("id").GetInt32()}", new { provider = 1, modelPattern = "x", inputPerM = -1 });
        await hub.Admin.OkAsync(Delete, $"/api/prices/{price.GetProperty("id").GetInt32()}");
    }

    [Fact]
    public async Task Settings_are_checked_and_survive_a_reload()
    {
        var good = new { timeZone = "Asia/Tehran", monthCalendar = "jalali", weekStart = 6, idleStopMinutes = 90, maxRunningWorkspaces = 0, globalMaxConcurrentRequests = 20, queueWaitSeconds = 30 };
        await hub.Admin.FailsAsync(400, "invalid_timezone", Put, "/api/settings", new { timeZone = "Mars/Base", monthCalendar = "jalali" });
        await hub.Admin.FailsAsync(400, "invalid_calendar", Put, "/api/settings", new { timeZone = "Asia/Tehran", monthCalendar = "maya" });
        await hub.Admin.OkAsync(Put, "/api/settings", good);
        await hub.Get<SettingsStore>().LoadAsync();
        var saved = hub.Get<ISettingsStore>().Current;
        Assert.Equal(("jalali", 90, DayOfWeek.Saturday, 20), (saved.MonthCalendar, saved.IdleStopMinutes, saved.WeekStart, saved.GlobalMaxConcurrentRequests));
    }

    [Fact]
    public async Task Bad_json_and_unknown_routes_answer_in_the_common_shape()
    {
        await hub.Admin.FailsAsync(404, "not_found", Get, "/api/nothing-here");
        using var bad = await hub.Admin.SendAsync(Post, "/api/groups", edit: r => r.Content = new StringContent("{oops", null, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Contains("invalid_request", await bad.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Audit_and_host_status()
    {
        var name = HubFixture.NewName();
        await hub.Admin.OkAsync(Post, "/api/groups", new { name });
        var rows = (await hub.Admin.GetAsync("/api/audit?take=50")).EnumerateArray().ToList();
        var entry = rows.First(r => r.GetProperty("detail").GetString() == $"name={name}");
        Assert.Equal("group.create", entry.GetProperty("action").GetString());
        Assert.Equal("admin", entry.GetProperty("actorUsername").GetString());
        var id = entry.GetProperty("id").GetInt64();
        Assert.All((await hub.Admin.GetAsync($"/api/audit?before={id}")).EnumerateArray(), r => Assert.True(r.GetProperty("id").GetInt64() < id));

        var host = await hub.Admin.GetAsync("/api/host");
        Assert.Equal(8000, host.GetProperty("memoryTotalMb").GetInt32());
        Assert.Equal(JsonValueKind.Number, host.GetProperty("running").ValueKind);
        Assert.Equal(JsonValueKind.Number, host.GetProperty("inFlight").ValueKind);
        Assert.Equal(JsonValueKind.Number, host.GetProperty("queueLength").ValueKind);
    }

    [Fact]
    public async Task Panel_pages_are_served_with_caching_and_security_headers()
    {
        var client = hub.Client();
        foreach (var path in new[] { "/", "/users/5" })
        {
            using var page = await client.PageAsync(path);
            Assert.Contains("SPA", await page.Content.ReadAsStringAsync());
            Assert.Equal("text/html", page.Content.Headers.ContentType!.MediaType);
            Assert.True(page.Headers.CacheControl!.NoCache);
            var csp = Assert.Single(page.Headers.GetValues("Content-Security-Policy"));
            Assert.Contains("script-src 'self';", csp);
            Assert.Contains("frame-ancestors 'none'", csp);
            Assert.Equal("nosniff", Assert.Single(page.Headers.GetValues("X-Content-Type-Options")));
        }
        using var asset = await client.SendAsync(Get, "/assets/app-abc123.js");
        Assert.Contains("immutable", asset.Headers.CacheControl!.ToString());
        using var missing = await client.SendAsync(Get, "/assets/app-old.js");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        using var gateway = await client.SendAsync(Get, "/gw/nothing");
        Assert.DoesNotContain("SPA", await gateway.Content.ReadAsStringAsync());
    }
}
