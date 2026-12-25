using System.Collections.Concurrent;
using System.Net.WebSockets;
using AgentHub.Core.Workspaces;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;

namespace AgentHub.Tests.Portal;

/// <summary>Speaks the runner's HTTP contract without Docker.</summary>
public sealed class FakeRunner : IAsyncDisposable
{
    public const string Token = "runner-token";
    private WebApplication _app = null!;

    public ConcurrentDictionary<string, string> States { get; } = new();
    public ConcurrentDictionary<string, WorkspaceSpec> Specs { get; } = new();
    public ConcurrentDictionary<string, int> Starts { get; } = new();
    public ConcurrentDictionary<string, string> FailStartWith { get; } = new();
    public ConcurrentDictionary<string, TimeSpan> SlowStart { get; } = new();
    public ConcurrentQueue<string> Removed { get; } = new();
    /// <summary>How many pairing calls answer not_running first, as while Docker still calls the container "starting".</summary>
    public ConcurrentDictionary<string, int> PairLater { get; } = new();
    /// <summary>Folder sizes. Absent means the runner has not measured it yet.</summary>
    public ConcurrentDictionary<string, int> DiskMb { get; } = new();
    public string PairUrl { get; set; } = "";
    private int _lists;
    public int Lists => Volatile.Read(ref _lists);
    public string Url => _app.Urls.First();

    public static async Task<FakeRunner> StartAsync()
    {
        var runner = new FakeRunner();
        var app = runner._app = TestServerApp.Create();
        app.Use(async (ctx, next) =>
        {
            if (ctx.Request.Headers["X-Runner-Token"] != Token) { ctx.Response.StatusCode = 401; return; }
            await next(ctx);
        });
        app.MapGet("/workspaces", () =>
        {
            Interlocked.Increment(ref runner._lists);
            return runner.States.Keys.Select(runner.Status).ToList();
        });
        app.MapGet("/workspaces/{u}", (string u) => runner.States.ContainsKey(u) ? Results.Ok(runner.Status(u)) : Error(404, "not_found"));
        app.MapPut("/workspaces/{u}", async (string u, WorkspaceSpec spec) =>
        {
            if (runner.FailStartWith.TryGetValue(u, out var code)) return Error(409, code);
            if (runner.SlowStart.TryGetValue(u, out var delay)) await Task.Delay(delay);
            runner.Specs[u] = spec;
            runner.Starts.AddOrUpdate(u, 1, (_, n) => n + 1);
            runner.States[u] = "running";
            return Results.Ok(runner.Status(u));
        });
        app.MapDelete("/workspaces/{u}", (string u) =>
        {
            runner.States.TryRemove(u, out _);
            runner.Removed.Enqueue(u);
            return Results.NoContent();
        });
        app.MapPost("/workspaces/{u}/stop", (string u) => { runner.States[u] = "stopped"; return Results.NoContent(); });
        app.MapPost("/workspaces/{u}/pairing", (string u, PairingRequest r) =>
            runner.PairLater.AddOrUpdate(u, 0, (_, n) => n - 1) > 0 ? Error(409, "not_running") : Results.Ok(new PairingResult(runner.PairUrl != "" ? runner.PairUrl : $"{r.PublicBaseUrl}/pair#token=pair-{u}", DateTime.UtcNow.AddMinutes(5))));
        app.MapGet("/host", () => new HostStatus(4, 12.5, 8000, 5000, 100, 60));
        await app.StartAsync();
        return runner;
    }

    private WorkspaceStatus Status(string u)
    {
        int? disk = DiskMb.TryGetValue(u, out var mb) ? mb : null;
        return States[u] == "running" ? new(u, "running", DateTime.UtcNow, 1.5, 300, disk) : new(u, States[u], null, null, null, disk);
    }
    private static IResult Error(int status, string code) => Results.Json(new RunnerError(code, "raw docker text"), statusCode: status);
    public ValueTask DisposeAsync() => _app.DisposeAsync();
}

/// <summary>Stands for every workspace container; the first path segment says which one was reached.</summary>
public sealed class FakeWorkspaces : IAsyncDisposable
{
    private WebApplication _app = null!;
    public string UrlTemplate => _app.Urls.First() + "/c/{0}";

    public static async Task<FakeWorkspaces> StartAsync()
    {
        var self = new FakeWorkspaces();
        var app = self._app = TestServerApp.Create();
        app.UseWebSockets();
        app.Map("/c/{user}/{**path}", async (string user, string? path, HttpContext ctx) =>
        {
            if (ctx.WebSockets.IsWebSocketRequest)
            {
                using var socket = await ctx.WebSockets.AcceptWebSocketAsync();
                var buffer = new byte[1024];
                while (true)
                {
                    WebSocketReceiveResult got;
                    try { got = await socket.ReceiveAsync(buffer, default); }
                    catch (WebSocketException) { return; }
                    if (got.MessageType == WebSocketMessageType.Close) { await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "", default); return; }
                    var reply = System.Text.Encoding.UTF8.GetBytes($"{user}:").Concat(buffer.Take(got.Count)).ToArray();
                    await socket.SendAsync(reply, WebSocketMessageType.Text, true, default);
                }
            }
            if (path == "stream")
            {
                await ctx.Response.WriteAsync("first");
                await ctx.Response.Body.FlushAsync();
                await Task.Delay(Timeout.Infinite, ctx.RequestAborted).ContinueWith(_ => { });
                return;
            }
            ctx.Features.Get<IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize = null;
            await ctx.Request.Body.CopyToAsync(Stream.Null);
            await ctx.Response.WriteAsJsonAsync(new Echo(user, "/" + path + ctx.Request.QueryString, ctx.Request.Method,
                ctx.Request.Headers.ToDictionary(h => h.Key.ToLowerInvariant(), h => h.Value.ToString()),
                ctx.Request.ContentLength ?? 0));
        });
        await app.StartAsync();
        return self;
    }

    public ValueTask DisposeAsync() => _app.DisposeAsync();
}

public sealed record Echo(string User, string Path, string Method, Dictionary<string, string> Headers, long Length);

internal static class TestServerApp
{
    public static WebApplication Create()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        return builder.Build();
    }
}
