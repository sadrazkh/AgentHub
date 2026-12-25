using System.Net;
using AgentHub.Core.Data;
using AgentHub.Web.Auth;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AgentHub.Tests.Portal;

[Collection("hub")]
public sealed class AuthTests(HubFixture hub)
{
    private static readonly HttpMethod Get = HttpMethod.Get, Post = HttpMethod.Post;

    [Fact]
    public async Task First_login_must_change_the_password_before_anything_else()
    {
        var name = HubFixture.NewName();
        await hub.CreateUserAsync(name, workspace: true);
        var client = hub.Client();
        var me = await client.LoginAsync(name.ToUpperInvariant(), HubFixture.AdminPassword);
        Assert.True(me.GetProperty("mustChangePassword").GetBoolean());
        Assert.True(me.GetProperty("hasWorkspace").GetBoolean());
        Assert.Equal("http://hub.test", me.GetProperty("portalUrl").GetString());
        Assert.Equal("code.test", me.GetProperty("workHost").GetString());

        await client.FailsAsync(403, "password_change_required", Get, "/api/my/devices");
        await client.FailsAsync(403, "password_change_required", Post, "/api/workspace/open");
        await client.FailsAsync(400, "weak_password", Post, "/api/auth/password", new { current = HubFixture.AdminPassword, next = "short" });
        await client.FailsAsync(400, "wrong_password", Post, "/api/auth/password", new { current = "nope", next = "long-enough-password" });
        me = await client.OkAsync(Post, "/api/auth/password", new { current = HubFixture.AdminPassword, next = "long-enough-password" });
        Assert.False(me.GetProperty("mustChangePassword").GetBoolean());
        await client.GetAsync("/api/my/devices");
    }

    [Fact]
    public async Task Wrong_password_unknown_user_and_locked_account_look_the_same()
    {
        var (client, id, name) = await hub.SignedInUserAsync();
        var known = hub.Client();
        await known.LoginAsync(name, HubFixture.Password);
        var attacker = hub.Client();
        async Task<string> Fail(string user, string password, HubClient? from = null)
        {
            using var r = await (from ?? attacker).SendAsync(Post, "/api/auth/login", new { username = user, password });
            Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
            return await r.Content.ReadAsStringAsync();
        }
        var unknown = await Fail("nobody-here", "whatever-password");
        for (var i = 0; i < LoginGuard.MaxFailures; i++) Assert.Equal(unknown, await Fail(name, "wrong-password"));
        Assert.Equal(unknown, await Fail(name, HubFixture.Password)); // locked: even the right password

        // Nobody else is shut out by that: neither another address nor a browser that signed in before.
        await hub.Client().LoginAsync(name, HubFixture.Password);
        known.Address = attacker.Address;
        await known.LoginAsync(name, HubFixture.Password);
        for (var i = 0; i < LoginGuard.MaxFailures; i++) await Fail(name, "wrong-password", known);
        Assert.Equal(unknown, await Fail(name, HubFixture.Password, known));

        // Guessing from many addresses closes the account to every unknown browser.
        for (var i = 0; i < AuthEndpoints.MaxFailuresEverywhere; i++) await Fail(name, "wrong-password", hub.Client());
        Assert.Equal(unknown, await Fail(name, HubFixture.Password, hub.Client()));
        await client.OkAsync(Post, "/api/auth/logout");
        await client.LoginAsync(name, HubFixture.Password);
        // Signing in counts as the end of the attack, so put the lock back to look at it.
        for (var i = 0; i < AuthEndpoints.MaxFailuresEverywhere; i++) await Fail(name, "wrong-password", hub.Client());

        await using (var db = hub.Db())
        {
            Assert.True((await db.Users.SingleAsync(u => u.Id == id)).LockedUntilUtc > DateTime.UtcNow.AddMinutes(8));
            await db.Users.Where(u => u.Id == id).ExecuteUpdateAsync(s => s.SetProperty(u => u.LockedUntilUtc, DateTime.UtcNow.AddSeconds(-1)));
            var audit = await db.Audit.Where(a => a.Action == "login.failed").Select(a => a.Detail).ToListAsync();
            Assert.Contains($"username={name} locked", audit);
            Assert.DoesNotContain(audit, d => d.Contains("nobody-here") || d.Contains("wrong-password"));
        }
        await hub.Client().LoginAsync(name, HubFixture.Password);
    }

    [Fact]
    public async Task Login_is_limited_per_client_address()
    {
        var client = hub.Client();
        for (var i = 0; i < LoginLimiter.PerMinute; i++)
            await client.FailsAsync(401, "invalid_credentials", Post, "/api/auth/login", new { username = "ghost", password = "x" });
        await client.FailsAsync(429, "too_many_requests", Post, "/api/auth/login", new { username = "ghost", password = "x" });
        // A client that puts its own value in front does not get a fresh budget: only the proxy's entry counts.
        client.Address = "1.2.3.4, " + client.Address;
        await client.FailsAsync(429, "too_many_requests", Post, "/api/auth/login", new { username = "ghost", password = "x" });
        await hub.Client().FailsAsync(401, "invalid_credentials", Post, "/api/auth/login", new { username = "ghost", password = "x" });
    }

    [Fact]
    public async Task Large_bodies_are_refused_before_they_are_read()
    {
        await hub.Client().FailsAsync(413, "invalid_request", Post, "/api/auth/login", new { username = new string('a', 20_000), password = "x" });
        await hub.Admin.FailsAsync(413, "invalid_request", Post, "/api/groups", new { name = new string('a', 1_100_000) });
    }

    [Fact]
    public async Task Changing_calls_need_the_panel_header()
    {
        await hub.Admin.FailsAsync(403, "missing_header", Post, "/api/groups", new { name = "x" }, csrf: false);
        await hub.Client().FailsAsync(403, "missing_header", Post, "/api/auth/login", new { username = "admin", password = "x" }, csrf: false);
    }

    [Fact]
    public async Task Deactivation_role_change_and_logout_end_sessions()
    {
        var (client, id, name) = await hub.SignedInUserAsync(role: UserRole.Admin);
        await client.GetAsync("/api/users");
        object Body(UserRole role, bool active) => new { displayName = name, role, isActive = active, groupId = (int?)null, maxConcurrentRequests = 2 };
        await hub.Admin.OkAsync(HttpMethod.Put, $"/api/users/{id}", Body(UserRole.Employee, true));
        await client.FailsAsync(401, "unauthenticated", Get, "/api/auth/me");

        await client.LoginAsync(name, HubFixture.Password);
        await client.FailsAsync(403, "forbidden", Get, "/api/users");
        await hub.Admin.OkAsync(HttpMethod.Put, $"/api/users/{id}", Body(UserRole.Employee, false));
        await client.FailsAsync(401, "unauthenticated", Get, "/api/auth/me");
        await client.FailsAsync(401, "invalid_credentials", Post, "/api/auth/login", new { username = name, password = HubFixture.Password });

        await hub.Admin.OkAsync(HttpMethod.Put, $"/api/users/{id}", Body(UserRole.Employee, true));
        await client.LoginAsync(name, HubFixture.Password);
        var copied = client.Cookies.GetCookieHeader(new Uri("http://hub.test/"));
        await client.OkAsync(Post, "/api/auth/logout");
        using var replay = await hub.Client().SendAsync(Get, "/api/auth/me", edit: r => r.Headers.Add("Cookie", copied));
        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);
    }

    /// <summary>Everything under /api is for admins unless it is listed here. Extend the lists only on purpose.</summary>
    [Fact]
    public async Task Every_admin_route_refuses_strangers_and_employees()
    {
        string[] open = ["POST /api/auth/login", "POST /api/auth/logout"];
        string[] self =
        [
            "GET /api/auth/me", "POST /api/auth/password", "GET /api/my/limits", "GET /api/my/usage", "GET /api/my/devices",
            "GET /api/workspace", "POST /api/workspace/start", "POST /api/workspace/stop", "POST /api/workspace/open"
        ];
        var routes = hub.Get<IEnumerable<EndpointDataSource>>().SelectMany(s => s.Endpoints).OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText!.TrimStart('/').StartsWith("api", StringComparison.OrdinalIgnoreCase))
            .SelectMany(e => e.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Select(m => $"{m} {e.RoutePattern.RawText}")).Distinct().ToList();
        Assert.Empty(open.Concat(self).Except(routes));

        var stranger = hub.Client();
        var (employee, _, _) = await hub.SignedInUserAsync();
        var admin = routes.Except(open).Except(self).ToList();
        Assert.True(admin.Count >= 38, $"only {admin.Count} admin routes found");
        foreach (var route in routes.Except(open))
        {
            var (method, path) = (new HttpMethod(route.Split(' ')[0]), route.Split(' ')[1].Replace("{id:int}", "1"));
            await stranger.FailsAsync(401, "unauthenticated", method, path);
            if (admin.Contains(route)) await employee.FailsAsync(403, "forbidden", method, path);
        }
    }

    [Fact]
    public async Task Session_cookie_flags_follow_the_scheme()
    {
        using var plain = await hub.Client().SendAsync(Post, "/api/auth/login", new { username = "admin", password = HubFixture.Password });
        var cookie = Assert.Single(plain.Headers.GetValues("Set-Cookie"), c => c.StartsWith("ah_session=")).ToLowerInvariant();
        Assert.Contains("httponly", cookie);
        Assert.Contains("samesite=strict", cookie);

        await using var https = hub.Create(Path.Combine(hub.DataDir, "https"), new() { ["PublicScheme"] = "https" });
        using var secure = await hub.Client(https).SendAsync(Post, "/api/auth/login", new { username = "admin", password = HubFixture.AdminPassword });
        Assert.All(secure.Headers.GetValues("Set-Cookie"), c =>
        {
            Assert.StartsWith("__Host-ah_", c);
            Assert.Contains("; secure", c);
            Assert.Contains("path=/", c);
            Assert.DoesNotContain("domain=", c);
        });
    }

    [Fact]
    public async Task Start_without_users_and_password_is_refused()
    {
        await using var app = hub.Create(Path.Combine(hub.DataDir, "empty"), new() { ["BootstrapAdminPassword"] = "" });
        var error = Assert.ThrowsAny<Exception>(() => app.Port);
        Assert.Contains("BootstrapAdminPassword", error.ToString());
    }

    [Fact]
    public async Task Database_uses_wal_and_keys_live_in_the_data_folder()
    {
        await using var db = hub.Db();
        await db.Database.OpenConnectionAsync();
        async Task<string> Pragma(string name)
        {
            await using var c = db.Database.GetDbConnection().CreateCommand();
            c.CommandText = "PRAGMA " + name;
            return (await c.ExecuteScalarAsync())!.ToString()!;
        }
        Assert.Equal("wal", await Pragma("journal_mode"));
        Assert.Equal("1", await Pragma("synchronous"));
        Assert.Equal("5000", await Pragma("busy_timeout"));
        Assert.NotEmpty(Directory.GetFiles(Path.Combine(hub.DataDir, "hub", "keys"), "*.xml"));
    }
}
