using System.Collections.Concurrent;
using System.Net;
using System.Text;
using AgentHub.Core;
using AgentHub.Core.Data;
using AgentHub.Core.Limits;
using AgentHub.Core.Pricing;
using AgentHub.Core.Security;
using AgentHub.Web.Gateway;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AgentHub.Tests.Gateway;

internal sealed class FakeSettings : ISettingsStore
{
    public HubSettings Current { get; set; } = new();
    public Task SaveAsync(HubSettings settings, CancellationToken ct) { Current = settings; return Task.CompletedTask; }
}

internal sealed class FakeClock(DateTime utcNow) : TimeProvider
{
    public DateTime Now { get; set; } = DateTime.SpecifyKind(utcNow, DateTimeKind.Utc);
    public override DateTimeOffset GetUtcNow() => new(Now);
}

/// <summary>A database file that lives as long as the test.</summary>
internal sealed class TestDb : IDbContextFactory<HubDbContext>, IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"agenthub-{Guid.NewGuid():N}.db");
    private readonly DbContextOptions<HubDbContext> _options;

    public TestDb()
    {
        _options = new DbContextOptionsBuilder<HubDbContext>().UseSqlite($"Data Source={_path};Pooling=False").Options;
        using var db = CreateDbContext();
        db.Database.EnsureCreated();
    }

    public HubDbContext CreateDbContext() => new(_options);

    public void Dispose()
    {
        foreach (var file in new[] { _path, _path + "-wal", _path + "-shm" })
            try { File.Delete(file); } catch (IOException) { }
    }
}

internal sealed record SeenRequest(string Method, string PathAndQuery, Dictionary<string, string> Headers, byte[] Body)
{
    public string Text => Encoding.UTF8.GetString(Body);
    public string? Header(string name) => Headers.GetValueOrDefault(name);
}

/// <summary>Stands in for a provider: a real server on a free port with a programmable answer.</summary>
internal sealed class FakeUpstream : IAsyncDisposable
{
    private readonly WebApplication _app;
    public ConcurrentQueue<SeenRequest> Requests { get; } = new();
    public Func<HttpContext, SeenRequest, Task> Answer { get; set; }
    public string Url => _app.Urls.First();

    private FakeUpstream(WebApplication app, Func<HttpContext, SeenRequest, Task> answer) { _app = app; Answer = answer; }

    public static async Task<FakeUpstream> StartAsync(Func<HttpContext, SeenRequest, Task> answer)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(k => { k.Listen(IPAddress.Loopback, 0); k.Limits.MaxRequestBodySize = null; });
        var app = builder.Build();
        var self = new FakeUpstream(app, answer);
        app.Run(async ctx =>
        {
            using var body = new MemoryStream();
            await ctx.Request.Body.CopyToAsync(body);
            var seen = new SeenRequest(ctx.Request.Method, ctx.Request.Path + ctx.Request.QueryString,
                ctx.Request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase), body.ToArray());
            self.Requests.Enqueue(seen);
            await self.Answer(ctx, seen);
        });
        await app.StartAsync();
        return self;
    }

    public static Func<HttpContext, SeenRequest, Task> Json(string json, int status = 200, string? retryAfter = null) => (ctx, _) =>
    {
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json";
        if (retryAfter is not null) ctx.Response.Headers.RetryAfter = retryAfter;
        return ctx.Response.WriteAsync(json);
    };

    /// <summary>Sends an event stream in pieces of the given size, each flushed on its own.</summary>
    public static Func<HttpContext, SeenRequest, Task> Sse(string stream, int pieceBytes = int.MaxValue) => async (ctx, _) =>
    {
        ctx.Response.ContentType = "text/event-stream";
        var bytes = Encoding.UTF8.GetBytes(stream);
        for (var i = 0; i < bytes.Length; i += pieceBytes)
        {
            await ctx.Response.Body.WriteAsync(bytes.AsMemory(i, Math.Min(pieceBytes, bytes.Length - i)));
            await ctx.Response.Body.FlushAsync();
            if (pieceBytes >= bytes.Length) break;
        }
    };

    public async ValueTask DisposeAsync() { await _app.StopAsync(new CancellationToken(true)); await _app.DisposeAsync(); }
}

/// <summary>The gateway on a real port, with one user, one device and whatever the test adds.</summary>
internal sealed class Hub : IAsyncDisposable
{
    public static readonly SecretBox Secrets = new(Convert.ToBase64String(new byte[32]));
    public const string AnthropicKey = "org-secret-anthropic", OpenAiKey = "org-secret-openai", GeminiKey = "org-secret-gemini";

    private readonly WebApplication _app;
    public TestDb Db { get; }
    public FakeSettings Settings { get; }
    public HttpClient Client { get; }
    public string Key { get; }
    public LogSink Log { get; }
    public IServiceProvider Services => _app.Services;
    public GatewayMetrics Metrics => Services.GetRequiredService<GatewayMetrics>();

    private Hub(WebApplication app, TestDb db, FakeSettings settings, string key, LogSink log)
    {
        (_app, Db, Settings, Key, Log) = (app, db, settings, key, log);
        Client = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new Uri(app.Urls.First()), Timeout = TimeSpan.FromSeconds(30) };
    }

    public static async Task<Hub> StartAsync(string upstreamUrl, Action<HubDbContext>? seed = null)
    {
        var db = new TestDb();
        var key = DeviceKeys.Create();
        using (var ctx = db.CreateDbContext())
        {
            ctx.Users.Add(new User
            {
                Id = 1, Username = "sara", MaxConcurrentRequests = 4,
                Devices = [new Device { Id = 1, Name = "laptop", KeyHash = DeviceKeys.Hash(key), AllowApiPool = true, AllowOwnSubscription = true }],
            });
            ctx.Prices.AddRange(PriceSeed.Defaults);
            ctx.Connections.AddRange(
                Connection(1, ProviderKind.Anthropic, upstreamUrl, AnthropicKey),
                Connection(2, ProviderKind.OpenAI, upstreamUrl, OpenAiKey),
                Connection(3, ProviderKind.Gemini, upstreamUrl, GeminiKey));
            seed?.Invoke(ctx);
            ctx.SaveChanges();
        }

        var settings = new FakeSettings();
        var log = new LogSink();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders().AddProvider(log).SetMinimumLevel(LogLevel.Trace);
        builder.WebHost.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        builder.Services.AddSingleton<IDbContextFactory<HubDbContext>>(db);
        builder.Services.AddSingleton(Secrets);
        builder.Services.AddSingleton<ISettingsStore>(settings);
        builder.Services.AddSingleton(new SubscriptionUpstreams(upstreamUrl, upstreamUrl + "/backend-api/codex"));
        builder.Services.AddHubGateway();
        var app = builder.Build();
        app.MapHubGateway();
        await app.StartAsync();
        return new Hub(app, db, settings, key, log);
    }

    public static ApiConnection Connection(int id, ProviderKind provider, string url, string key, int priority = 100, string models = "*", string map = "{}") => new()
    {
        Id = id, Name = $"c{id}", Provider = provider, BaseUrl = url, KeyEncrypted = Secrets.Encrypt(key), Priority = priority, ModelPatterns = models, ModelMapJson = map,
    };

    public Task ReloadAsync() => Services.GetRequiredService<IHubCache>().ReloadAsync();

    public async Task ChangeAsync(Action<HubDbContext> change)
    {
        using (var db = Db.CreateDbContext()) { change(db); db.SaveChanges(); }
        await ReloadAsync();
    }

    public HttpRequestMessage Post(string path, string json, params (string Name, string Value)[] headers)
    {
        var m = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        if (headers.Length == 0) headers = [("Authorization", "Bearer " + Key)];
        foreach (var (name, value) in headers) m.Headers.TryAddWithoutValidation(name, value);
        return m;
    }

    public Task<HttpResponseMessage> SendAsync(string path, string json, params (string Name, string Value)[] headers) =>
        Client.SendAsync(Post(path, json, headers), HttpCompletionOption.ResponseHeadersRead);

    /// <summary>Usage rows once the background writer has stored this many.</summary>
    public async Task<List<UsageRecord>> UsageAsync(int count = 1)
    {
        for (var i = 0; ; i++)
        {
            using var db = Db.CreateDbContext();
            var rows = db.Usage.AsNoTracking().OrderBy(u => u.Id).ToList();
            if (rows.Count >= count || i > 200) return rows;
            await Task.Delay(50);
        }
    }

    public static async Task WaitAsync(Func<bool> done)
    {
        for (var i = 0; i < 400 && !done(); i++) await Task.Delay(25);
        Assert.True(done(), "Condition was not reached in time.");
    }

    public Task StopAsync() => _app.StopAsync();

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
        Db.Dispose();
    }
}

internal sealed class LogSink : ILoggerProvider, ILogger
{
    private readonly ConcurrentQueue<string> _lines = new();
    public string All => string.Join('\n', _lines);
    public ILogger CreateLogger(string category) => this;
    public IDisposable? BeginScope<T>(T state) where T : notnull => null;
    public bool IsEnabled(LogLevel level) => true;
    public void Log<T>(LogLevel level, EventId id, T state, Exception? e, Func<T, Exception?, string> format) => _lines.Enqueue(format(state, e) + e);
    public void Dispose() { }
}
