using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using AgentHub.Core.Limits;
using AgentHub.Web.Auth;
using AgentHub.Web.Proxy;
using AgentHub.Web.Workspaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AgentHub.Tests.Portal;

[Collection("hub")]
public sealed class WorkHostTests(HubFixture hub)
{
    private static readonly HttpMethod Get = HttpMethod.Get, Post = HttpMethod.Post;
    private const string Work = "http://code.test";

    private static async Task<Echo> EchoAsync(HubClient client, string path, HttpMethod? method = null, Action<HttpRequestMessage>? edit = null)
    {
        using var response = await client.SendAsync(method ?? Get, Work + path, edit: edit);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<Echo>())!;
    }

    [Fact]
    public async Task Open_starts_the_workspace_pairs_and_forwards_with_clean_headers()
    {
        var (client, _, name) = await hub.SignedInUserAsync(workspace: true);
        Assert.Equal("missing", (await client.GetAsync("/api/workspace")).GetProperty("state").GetString());
        Assert.Equal($"{Work}/pair#token=pair-{name}", await client.OpenWorkspaceAsync());
        Assert.Equal("running", (await client.GetAsync("/api/workspace")).GetProperty("state").GetString());
        Assert.Equal("http://hub:8080/gw", hub.Runner.Specs[name].GatewayBaseUrl);
        Assert.StartsWith("ahk_", hub.Runner.Specs[name].DeviceKey);

        var echo = await EchoAsync(client, "/api/users?x=1", Post, r =>
        {
            r.Headers.Remove("X-Forwarded-For");
            r.Headers.Add("X-Forwarded-For", "6.6.6.6, 9.9.9.9");
            r.Headers.Add("X-Forwarded-Host", "evil.test");
            r.Headers.Add("X-Forwarded-Proto", "gopher");
            r.Headers.Add("Forwarded", "host=evil.test");
            r.Headers.Add("Origin", Work);
            r.Headers.Add("Cookie", "t3=keep; ah_session=panel; other=1");
            r.Content = new ByteArrayContent(new byte[31_000_000]); // over Kestrel's default body limit
        });
        Assert.Equal((name, "/api/users?x=1", "POST", 31_000_000), (echo.User, echo.Path, echo.Method, echo.Length));
        Assert.Equal("code.test", echo.Headers["host"]);
        Assert.Equal("code.test", echo.Headers["x-forwarded-host"]);
        Assert.Equal("http", echo.Headers["x-forwarded-proto"]);
        Assert.Equal("9.9.9.9", echo.Headers["x-forwarded-for"]);
        Assert.Equal(Work, echo.Headers["origin"]);
        Assert.False(echo.Headers.ContainsKey("forwarded"));
        Assert.Contains("t3=keep", echo.Headers["cookie"]);
        Assert.Contains("other=1", echo.Headers["cookie"]);
        Assert.DoesNotContain("ah_", echo.Headers["cookie"]);
    }

    [Fact]
    public async Task Without_a_session_pages_go_to_the_panel_and_calls_get_401()
    {
        var client = hub.Client();
        foreach (var path in new[] { "/", "/__hub/enter", "/__hub/enter?ticket=made-up" })
        {
            using var page = await client.PageAsync(Work + path);
            Assert.Equal(HttpStatusCode.Redirect, page.StatusCode);
            Assert.True(page.Headers.Location!.OriginalString is "http://hub.test/" or "/__hub/enter");
            Assert.False(page.Headers.Contains("Set-Cookie"));
        }
        using var call = await client.SendAsync(Get, Work + "/api/x");
        Assert.Equal(HttpStatusCode.Unauthorized, call.StatusCode);
        using var forged = await client.SendAsync(Get, Work + "/api/x", edit: r => r.Headers.Add("Cookie", "ah_work=1|abc|def"));
        Assert.Equal(HttpStatusCode.Unauthorized, forged.StatusCode);
        // The panel's own cookie is no key to the work host.
        using var panel = await client.SendAsync(Get, Work + "/api/x",
            edit: r => r.Headers.Add("Cookie", hub.Admin.Cookies.GetCookieHeader(new Uri("http://hub.test/"))));
        Assert.Equal(HttpStatusCode.Unauthorized, panel.StatusCode);
    }

    [Fact]
    public async Task A_ticket_works_once_and_for_a_minute()
    {
        var (client, _, _) = await hub.SignedInUserAsync(workspace: true);
        var url = await client.TicketUrlAsync();
        using var first = await client.PageAsync(url);
        Assert.Contains("ah_work=", Assert.Single(first.Headers.GetValues("Set-Cookie")));
        using var second = await client.PageAsync(url);
        Assert.False(second.Headers.Contains("Set-Cookie"));

        var clock = new Clock();
        var tickets = new WorkTickets(clock);
        var session = new HubSession(1, "s", "x");
        var (early, late) = (tickets.Issue(session, "state"), tickets.Issue(session, "state"));
        clock.Now += TimeSpan.FromSeconds(59);
        Assert.Equal(session, tickets.Redeem(early, "state"));
        Assert.Null(tickets.Redeem(early, "state"));
        clock.Now += TimeSpan.FromSeconds(1);
        Assert.Null(tickets.Redeem(late, "state"));
    }

    /// <summary>Otherwise the colleague would type into, and upload to, the sender's workspace.</summary>
    [Fact]
    public async Task A_ticket_sent_to_a_colleague_changes_nothing_there()
    {
        var (sender, _, senderName) = await hub.SignedInUserAsync(workspace: true);
        var (colleague, _, name) = await hub.SignedInUserAsync(workspace: true);
        await sender.OpenWorkspaceAsync();
        await colleague.OpenWorkspaceAsync(); // has a state cookie of their own
        using (var page = await colleague.PageAsync(await sender.TicketUrlAsync())) Assert.False(page.Headers.Contains("Set-Cookie"));
        Assert.Equal(name, (await EchoAsync(colleague, "/")).User);
        using (var page = await hub.Client().PageAsync(await sender.TicketUrlAsync())) Assert.False(page.Headers.Contains("Set-Cookie"));
        Assert.Equal(senderName, (await EchoAsync(sender, "/")).User);

        await sender.FailsAsync(400, "invalid_state", Post, "/api/workspace/open?state=short");
        await sender.FailsAsync(400, "invalid_state", Post, "/api/workspace/open?state=" + new string('a', 42) + "%26");
    }

    [Fact]
    public async Task Two_tabs_opened_together_both_work()
    {
        var (client, _, _) = await hub.SignedInUserAsync(workspace: true);
        var (a, b) = (await client.TicketUrlAsync(), await client.TicketUrlAsync());
        foreach (var url in new[] { a, b })
        {
            using var page = await client.PageAsync(url);
            Assert.Contains("ah_work=", Assert.Single(page.Headers.GetValues("Set-Cookie")));
        }
    }

    [Fact]
    public async Task A_workspace_cannot_leave_a_service_worker_on_the_shared_origin()
    {
        var (client, _, _) = await hub.SignedInUserAsync(workspace: true);
        await client.OpenWorkspaceAsync();
        using var script = await client.SendAsync(Get, Work + "/sw.js", edit: r => r.Headers.Add("Service-Worker", "script"));
        Assert.Equal(HttpStatusCode.Forbidden, script.StatusCode);
    }

    [Fact]
    public async Task Open_sockets_do_not_hold_up_a_restart()
    {
        var app = hub.Create(Path.Combine(hub.DataDir, "stop"));
        var client = hub.Client(app);
        await client.LoginAsync("admin", HubFixture.AdminPassword);
        await client.OkAsync(Post, "/api/auth/password", new { current = HubFixture.AdminPassword, next = HubFixture.Password });
        var id = (await client.GetAsync("/api/auth/me")).GetProperty("id").GetInt32();
        await client.OkAsync(HttpMethod.Put, $"/api/users/{id}/workspace", new { enabled = true, cpuLimit = 1, memoryMb = 1024 });
        await client.OpenWorkspaceAsync();
        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(new Uri("ws://code.test/ws"), client.Invoker, default);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await app.DisposeAsync();
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(8), $"took {watch.Elapsed}");
        hub.Runner.States.TryRemove("admin", out _);
        hub.Runner.Starts.TryRemove("admin", out _);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task Users_only_ever_reach_their_own_workspace()
    {
        var (a, _, nameA) = await hub.SignedInUserAsync(workspace: true);
        var (b, _, nameB) = await hub.SignedInUserAsync(workspace: true);
        await a.OpenWorkspaceAsync();
        await b.OpenWorkspaceAsync();
        foreach (var path in new[] { "/", $"/c/{nameB}/", $"/../{nameB}/x", $"/%2e%2e/{nameB}/x", $"//{nameB}/x", $"/..%2f{nameB}/x", $"/x?user={nameB}" })
        {
            using var response = await a.SendAsync(Get, "http://code.test/", edit: r =>
            {
                r.RequestUri = new Uri("http://code.test" + path, new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true });
                r.Headers.Add("X-User", nameB);
            });
            if (response.IsSuccessStatusCode) Assert.Equal(nameA, (await response.Content.ReadFromJsonAsync<Echo>())!.User);
        }
        Assert.Equal(nameB, (await EchoAsync(b, "/")).User);
    }

    [Fact]
    public async Task Admins_have_no_way_into_an_employees_workspace()
    {
        await hub.Admin.FailsAsync(403, "workspace_disabled", Post, "/api/workspace/open");
    }

    [Fact]
    public async Task Sockets_pass_count_as_open_and_end_when_the_user_is_deactivated()
    {
        var (client, id, name) = await hub.SignedInUserAsync(workspace: true);
        await client.OpenWorkspaceAsync();
        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(new Uri("ws://code.test/ws"), client.Invoker, default);
        var buffer = new byte[200];
        await socket.SendAsync(Encoding.UTF8.GetBytes("salam"), WebSocketMessageType.Text, true, default);
        var got = await socket.ReceiveAsync(buffer, default);
        Assert.Equal($"{name}:salam", Encoding.UTF8.GetString(buffer, 0, got.Count));

        var connections = hub.Get<OpenConnections>();
        Assert.Equal(1, connections.Count(id));
        Assert.NotNull(hub.Get<IActivityTracker>().LastActivityUtc(id));
        var touched = hub.Get<IActivityTracker>().LastActivityUtc(id);
        await Task.Delay(30);
        Assert.Equal(touched, hub.Get<IActivityTracker>().LastActivityUtc(id)); // an open tab alone is not activity
        await connections.CloseInvalidAsync(default);
        Assert.Equal(1, connections.Count(id)); // valid ones stay

        await hub.Admin.OkAsync(HttpMethod.Put, $"/api/users/{id}", new { displayName = name, role = 0, isActive = false, maxConcurrentRequests = 1 });
        Assert.Equal("stopped", hub.Runner.States[name]);
        await connections.CloseInvalidAsync(default);
        await Assert.ThrowsAnyAsync<WebSocketException>(() => socket.ReceiveAsync(buffer, new CancellationTokenSource(5000).Token));
        for (var i = 0; i < 50 && connections.Count(id) > 0; i++) await Task.Delay(50);
        Assert.Equal(0, connections.Count(id));
        using var after = await client.SendAsync(Get, Work + "/");
        Assert.Equal(HttpStatusCode.Unauthorized, after.StatusCode);
    }

    [Fact]
    public async Task Responses_are_streamed_not_buffered()
    {
        var (client, _, _) = await hub.SignedInUserAsync(workspace: true);
        await client.OpenWorkspaceAsync();
        using var response = await client.SendAsync(Get, Work + "/stream").WaitAsync(TimeSpan.FromSeconds(10));
        var buffer = new byte[5];
        await (await response.Content.ReadAsStreamAsync()).ReadExactlyAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("first", Encoding.UTF8.GetString(buffer));
    }

    [Fact]
    public async Task Panel_logout_also_ends_the_work_host_session()
    {
        var (client, _, _) = await hub.SignedInUserAsync(workspace: true);
        await client.OpenWorkspaceAsync();
        await client.OkAsync(Post, "/api/auth/logout");
        using var after = await client.SendAsync(Get, Work + "/");
        Assert.Equal(HttpStatusCode.Unauthorized, after.StatusCode);
    }

    [Fact]
    public async Task Slow_start_shows_a_waiting_page_and_starts_once()
    {
        var (client, _, name) = await hub.SignedInUserAsync(workspace: true);
        hub.Runner.SlowStart[name] = TimeSpan.FromSeconds(5);
        var url = await client.TicketUrlAsync();
        (await client.PageAsync(url)).Dispose();
        HttpResponseMessage page;
        var waits = 0;
        while ((page = await client.PageAsync(Work + "/__hub/enter")).StatusCode == HttpStatusCode.OK && waits++ < 10)
        {
            var html = await page.Content.ReadAsStringAsync();
            Assert.Contains("dir=\"rtl\"", html);
            Assert.Contains("http-equiv=\"refresh\"", html);
            Assert.DoesNotContain("<script", html);
        }
        Assert.True(waits >= 1);
        Assert.Equal(HttpStatusCode.Redirect, page.StatusCode);
        Assert.Equal(1, hub.Runner.Starts[name]);
    }

    [Fact]
    public async Task Waiting_page_stays_until_the_runner_can_pair()
    {
        var (client, _, name) = await hub.SignedInUserAsync(workspace: true);
        hub.Runner.PairLater[name] = 2;
        (await client.PageAsync(await client.TicketUrlAsync())).Dispose();
        using var first = await client.PageAsync(Work + "/__hub/enter");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        using var second = await client.PageAsync(Work + "/__hub/enter");
        Assert.Equal(HttpStatusCode.Redirect, second.StatusCode);
    }

    [Fact]
    public async Task Idle_check_stops_only_the_workspace_nobody_uses()
    {
        var (idle, _, idleName) = await hub.SignedInUserAsync(workspace: true);
        var (busy, _, busyName) = await hub.SignedInUserAsync(workspace: true);
        await idle.OpenWorkspaceAsync();
        await busy.OpenWorkspaceAsync();
        using var open = await busy.SendAsync(Get, Work + "/stream"); // stays open

        var clock = new Clock { Now = DateTimeOffset.UtcNow };
        var stopper = ActivatorUtilities.CreateInstance<IdleStopper>(hub.App.Services, clock);
        for (var i = 0; i < 30; i++)
        {
            clock.Now += TimeSpan.FromMinutes(10);
            await stopper.CheckAsync(default);
        }
        Assert.Equal("stopped", hub.Runner.States[idleName]);
        Assert.Equal("running", hub.Runner.States[busyName]);
        await using var db = hub.Db();
        Assert.Contains(db.Audit.Where(a => a.Action == "workspace.idle_stop").Select(a => a.Detail).ToList(), d => d == $"username={idleName}");
    }

    [Fact]
    public async Task Full_server_is_explained_in_persian_and_can_be_retried()
    {
        var (client, _, name) = await hub.SignedInUserAsync(workspace: true);
        hub.Runner.FailStartWith[name] = "host_full";
        await client.FailsAsync(409, "host_full", Post, "/api/workspace/start");
        var url = await client.TicketUrlAsync();
        (await client.PageAsync(url)).Dispose();
        using (var error = await client.PageAsync(Work + "/__hub/enter"))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, error.StatusCode);
            var html = await error.Content.ReadAsStringAsync();
            Assert.Contains("سرور", WebUtility.HtmlDecode(html));
            Assert.DoesNotContain("raw docker text", html);
        }
        hub.Runner.FailStartWith.TryRemove(name, out _);
        using var retry = await client.PageAsync(Work + "/__hub/enter");
        Assert.Equal(HttpStatusCode.Redirect, retry.StatusCode);
    }

    [Fact]
    public async Task Pairing_link_cannot_send_the_browser_elsewhere()
    {
        var (client, _, _) = await hub.SignedInUserAsync(workspace: true);
        try
        {
            hub.Runner.PairUrl = "https://evil.test//evil.test/pair#token=1";
            Assert.StartsWith(Work + "/", await client.OpenWorkspaceAsync());
        }
        finally { hub.Runner.PairUrl = ""; }
    }

    [Fact]
    public async Task Running_cap_holds_under_parallel_starts()
    {
        await using var app = hub.Create(Path.Combine(hub.DataDir, "cap"), new() { ["RunnerUrl"] = hub.Runner.Url });
        var admin = hub.Client(app);
        await admin.LoginAsync("admin", HubFixture.AdminPassword);
        await admin.OkAsync(Post, "/api/auth/password", new { current = HubFixture.AdminPassword, next = HubFixture.Password });
        var up = hub.Runner.States.Count(s => s.Value == "running");
        await admin.OkAsync(HttpMethod.Put, "/api/settings", new { timeZone = "UTC", monthCalendar = "gregorian", maxRunningWorkspaces = up + 2 });
        var ids = new List<int>();
        for (var i = 0; i < 5; i++)
        {
            var username = HubFixture.NewName() + "-cap";
            hub.Runner.SlowStart[username] = TimeSpan.FromMilliseconds(300);
            ids.Add((await admin.OkAsync(Post, "/api/users", new { username, displayName = "x", password = HubFixture.AdminPassword, role = 0, workspace = new { enabled = true, cpuLimit = 1, memoryMb = 1024 } })).GetProperty("id").GetInt32());
        }
        var results = await Task.WhenAll(ids.Select(async id =>
        {
            using var r = await admin.SendAsync(Post, $"/api/users/{id}/workspace/start");
            return (int)r.StatusCode;
        }));
        Assert.Equal(2, results.Count(s => s == 200));
        Assert.Equal(3, results.Count(s => s == 409));
        foreach (var name in hub.Runner.States.Keys.Where(k => k.EndsWith("-cap"))) hub.Runner.States.TryRemove(name, out _);
    }

    [Theory]
    [InlineData("hub.test", "/api/auth/me", 401)]
    [InlineData("HUB.TEST:80", "/api/auth/me", 401)]
    [InlineData("hub:8080", "/api/auth/me", 421)]
    [InlineData("hub:8080", "/", 421)]
    [InlineData("other.test", "/", 421)]
    [InlineData("code.test.evil", "/", 421)]
    [InlineData("other.test", "/healthz", 200)]
    [InlineData("code.test", "/healthz", 200)]
    public async Task Hosts_are_told_apart(string host, string path, int expected)
    {
        using var response = await hub.Client().SendAsync(Get, path, edit: r => r.Headers.Host = host);
        Assert.Equal(expected, (int)response.StatusCode);
    }

    [Fact]
    public async Task Internal_name_reaches_the_gateway_only()
    {
        using var response = await hub.Client().SendAsync(Get, "/gw/nothing", edit: r => r.Headers.Host = "hub:8080");
        Assert.NotEqual(421, (int)response.StatusCode);
    }

    /// <summary>The runner says "running" but nothing listens, as right after a stop or during boot.</summary>
    [Fact]
    public async Task An_unreachable_workspace_starts_only_when_a_person_opens_a_page()
    {
        await using var app = hub.Create(Path.Combine(hub.DataDir, "dead"), new() { ["WorkspaceUrlTemplate"] = "http://127.0.0.1:1/{0}" });
        var client = hub.Client(app);
        await client.LoginAsync("admin", HubFixture.AdminPassword);
        await client.OkAsync(Post, "/api/auth/password", new { current = HubFixture.AdminPassword, next = HubFixture.Password });
        var id = (await client.GetAsync("/api/auth/me")).GetProperty("id").GetInt32();
        await client.OkAsync(HttpMethod.Put, $"/api/users/{id}/workspace", new { enabled = true, cpuLimit = 1, memoryMb = 1024 });
        (await client.PageAsync(await client.TicketUrlAsync())).Dispose();

        using (var poll = await client.SendAsync(Get, Work + "/poll"))
            Assert.Equal(HttpStatusCode.ServiceUnavailable, poll.StatusCode);
        Assert.False(hub.Runner.Starts.ContainsKey("admin"));

        using (var page = await client.PageAsync(Work + "/"))
            Assert.Equal("/__hub/enter", page.Headers.Location!.OriginalString);
        using var waiting = await client.PageAsync(Work + "/__hub/enter");
        Assert.Equal(HttpStatusCode.OK, waiting.StatusCode);
        Assert.Contains("http-equiv=\"refresh\"", await waiting.Content.ReadAsStringAsync());
        Assert.Equal(1, hub.Runner.Starts["admin"]);
        hub.Runner.States.TryRemove("admin", out _);
    }
}
