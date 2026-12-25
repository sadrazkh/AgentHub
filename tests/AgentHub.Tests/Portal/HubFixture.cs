using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using AgentHub.Core.Data;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AgentHub.Tests.Portal;

[CollectionDefinition("hub")]
public sealed class HubCollection : ICollectionFixture<HubFixture>;

/// <summary>A real hub on a real port (WebSocket proxying does not work on TestServer) with fake backends.</summary>
public sealed class HubFixture : IAsyncLifetime
{
    public const string Portal = "hub.test", Work = "code.test", AdminPassword = "bootstrap-password", Password = "first-password-1";
    private static int _counter;

    public string DataDir { get; } = Path.Combine(Path.GetTempPath(), "agenthub-tests", Guid.NewGuid().ToString("N"));
    public FakeRunner Runner { get; private set; } = null!;
    public FakeWorkspaces Workspaces { get; private set; } = null!;
    public HubApp App { get; private set; } = null!;
    /// <summary>Signed in as admin, password already changed.</summary>
    public HubClient Admin { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        Runner = await FakeRunner.StartAsync();
        Workspaces = await FakeWorkspaces.StartAsync();
        var web = Path.Combine(DataDir, "wwwroot", "app");
        Directory.CreateDirectory(Path.Combine(web, "assets"));
        await File.WriteAllTextAsync(Path.Combine(web, "index.html"), "<!doctype html><title>SPA</title>");
        await File.WriteAllTextAsync(Path.Combine(web, "assets", "app-abc123.js"), "1");

        App = Create();
        Admin = Client();
        await Admin.LoginAsync("admin", AdminPassword);
        await Admin.OkAsync(HttpMethod.Post, "/api/auth/password", new { current = AdminPassword, next = Password });
    }

    public HubApp Create(string? dataDir = null, Dictionary<string, string>? settings = null)
    {
        var all = new Dictionary<string, string>
        {
            ["DataDir"] = dataDir ?? DataDir, ["MasterKey"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            ["PortalHost"] = Portal, ["WorkHost"] = Work, ["PublicScheme"] = "http", ["RunnerUrl"] = Runner.Url, ["RunnerToken"] = FakeRunner.Token,
            ["WorkspaceUrlTemplate"] = Workspaces.UrlTemplate, ["BootstrapAdminPassword"] = AdminPassword
        };
        foreach (var (k, v) in settings ?? []) all[k] = v;
        return new HubApp(all, Path.Combine(DataDir, "wwwroot"));
    }

    public HubClient Client(HubApp? app = null) => new(app ?? App);

    public HubDbContext Db() => App.Services.GetRequiredService<IDbContextFactory<HubDbContext>>().CreateDbContext();
    public T Get<T>() where T : notnull => App.Services.GetRequiredService<T>();

    public static string NewName() => $"user{Interlocked.Increment(ref _counter)}";

    public async Task<int> CreateUserAsync(string username, bool workspace = false, UserRole role = UserRole.Employee, int? groupId = null)
    {
        var user = await Admin.OkAsync(HttpMethod.Post, "/api/users", new
        {
            username, displayName = "کارمند " + username, password = AdminPassword, role, groupId, maxConcurrentRequests = 3,
            workspace = workspace ? new { enabled = true, cpuLimit = 1.0, memoryMb = 1024 } : null
        });
        return user.GetProperty("id").GetInt32();
    }

    /// <summary>A new user, signed in, with the forced password change done.</summary>
    public async Task<(HubClient Client, int Id, string Username)> SignedInUserAsync(bool workspace = false, UserRole role = UserRole.Employee)
    {
        var name = NewName();
        var id = await CreateUserAsync(name, workspace, role);
        var client = Client();
        await client.LoginAsync(name, AdminPassword);
        await client.OkAsync(HttpMethod.Post, "/api/auth/password", new { current = AdminPassword, next = Password });
        return (client, id, name);
    }

    public async Task DisposeAsync()
    {
        await App.DisposeAsync();
        await Runner.DisposeAsync();
        await Workspaces.DisposeAsync();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(DataDir, true); } catch (IOException) { }
    }
}

public sealed class HubApp : WebApplicationFactory<Program>
{
    private readonly Dictionary<string, string> _settings;
    private readonly string _webRoot;
    private int _port;

    public HubApp(Dictionary<string, string> settings, string webRoot)
    {
        (_settings, _webRoot) = (settings, webRoot);
        UseKestrel(0);
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Production");
        builder.UseSetting(WebHostDefaults.WebRootKey, _webRoot);
        foreach (var (k, v) in _settings) builder.UseSetting("AgentHub:" + k, v);
        builder.ConfigureLogging(l => l.SetMinimumLevel(LogLevel.Error));
    }

    public int Port
    {
        get
        {
            if (_port == 0)
            {
                StartServer();
                _port = new Uri(Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First()).Port;
            }
            return _port;
        }
    }

    /// <summary>Resolves every host name to the hub, so Host headers and cookies behave as in a browser.</summary>
    public SocketsHttpHandler Handler(CookieContainer cookies) => new()
    {
        AllowAutoRedirect = false, CookieContainer = cookies, UseProxy = false,
        ConnectCallback = async (_, ct) =>
        {
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            await socket.ConnectAsync(IPAddress.Loopback, Port, ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
    };
}

/// <summary>A browser-like client: cookies per host, no automatic redirects, its own client address.</summary>
public sealed class HubClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public CookieContainer Cookies { get; } = new();
    public HttpMessageInvoker Invoker { get; }
    public string Address { get; set; } = $"10.{Random.Shared.Next(256)}.{Random.Shared.Next(256)}.{Random.Shared.Next(1, 255)}";

    public HubClient(HubApp app) => Invoker = new HttpMessageInvoker(app.Handler(Cookies));

    public Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, object? body = null, bool csrf = true, Action<HttpRequestMessage>? edit = null)
    {
        var request = new HttpRequestMessage(method, url.StartsWith('/') ? $"http://{HubFixture.Portal}{url}" : url);
        if (body is not null) request.Content = JsonContent.Create(body);
        if (csrf && method != HttpMethod.Get) request.Headers.Add("X-Requested-With", "agenthub");
        request.Headers.Add("X-Forwarded-For", Address);
        edit?.Invoke(request);
        return Invoker.SendAsync(request, default);
    }

    public Task<HttpResponseMessage> PageAsync(string url) =>
        SendAsync(HttpMethod.Get, url, edit: r => r.Headers.Add("Accept", "text/html"));

    public async Task<JsonElement> OkAsync(HttpMethod method, string url, object? body = null)
    {
        using var response = await SendAsync(method, url, body);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{method} {url}: {(int)response.StatusCode} {text}");
        return text == "" ? default : JsonDocument.Parse(text).RootElement;
    }

    public Task<JsonElement> GetAsync(string url) => OkAsync(HttpMethod.Get, url);

    public async Task FailsAsync(int status, string code, HttpMethod method, string url, object? body = null, bool csrf = true)
    {
        using var response = await SendAsync(method, url, body, csrf);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True((int)response.StatusCode == status, $"{method} {url}: expected {status}, got {(int)response.StatusCode} {text}");
        var error = JsonSerializer.Deserialize<JsonElement>(text, Json);
        Assert.Equal(code, error.GetProperty("error").GetString());
        Assert.Matches("[\u0600-\u06FF]", error.GetProperty("message").GetString());
    }

    public Task<JsonElement> LoginAsync(string username, string password) =>
        OkAsync(HttpMethod.Post, "/api/auth/login", new { username, password });

    /// <summary>The panel's button up to the ticket: work host state, back to the panel, ticket bound to that state.</summary>
    public async Task<string> TicketUrlAsync()
    {
        var start = (await OkAsync(HttpMethod.Post, "/api/workspace/open")).GetProperty("url").GetString()!;
        using var page = await PageAsync(start);
        var back = page.Headers.Location!.OriginalString;
        Assert.StartsWith($"http://{HubFixture.Portal}/open?state=", back);
        return (await OkAsync(HttpMethod.Post, "/api/workspace/open?state=" + back.Split('=')[1])).GetProperty("url").GetString()!;
    }

    /// <summary>Panel -> ticket -> work host cookie. Returns the final redirect target.</summary>
    public async Task<string> OpenWorkspaceAsync()
    {
        using var first = await PageAsync(await TicketUrlAsync());
        Assert.Equal(HttpStatusCode.Redirect, first.StatusCode);
        Assert.Equal("/__hub/enter", first.Headers.Location!.OriginalString);
        using var second = await PageAsync($"http://{HubFixture.Work}/__hub/enter");
        Assert.True(second.StatusCode == HttpStatusCode.Redirect, await second.Content.ReadAsStringAsync());
        return second.Headers.Location!.OriginalString;
    }
}
