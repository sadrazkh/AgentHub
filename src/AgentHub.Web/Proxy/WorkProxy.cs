using System.Net;
using AgentHub.Core;
using AgentHub.Core.Limits;
using AgentHub.Core.Workspaces;
using AgentHub.Web.Api;
using AgentHub.Web.Auth;
using AgentHub.Web.Workspaces;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Yarp.ReverseProxy.Forwarder;

namespace AgentHub.Web.Proxy;

/// <summary>Everything on the work host: entry with a ticket, and forwarding to the signed-in user's own container.</summary>
public sealed class WorkProxy(HubHosts hosts, WorkTickets tickets, WorkCookie cookie, LiveUsers users, OpenConnections connections,
    IActivityTracker activity, WorkspaceService workspaces, IRunnerClient runner, IHttpForwarder forwarder, IOptions<HubOptions> hub,
    ILogger<WorkProxy> log) : IDisposable
{
    private static readonly TimeSpan ReadyLimit = TimeSpan.FromMinutes(3);
    private static readonly ForwarderRequestConfig Config = new()
    {
        // Without any byte in either direction. Agents can be silent for long, and an idle editor socket is normal.
        ActivityTimeout = TimeSpan.FromHours(6), AllowResponseBuffering = false,
        Version = HttpVersion.Version11, VersionPolicy = HttpVersionPolicy.RequestVersionExact
    };

    private readonly HttpMessageInvoker _http = new(new SocketsHttpHandler
    {
        UseProxy = false, AllowAutoRedirect = false, UseCookies = false, AutomaticDecompression = DecompressionMethods.None,
        ActivityHeadersPropagator = null, ConnectTimeout = TimeSpan.FromSeconds(5), PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    });
    private readonly HeaderTransformer _transformer = new(hosts);

    public async Task HandleAsync(HttpContext ctx)
    {
        if (ctx.Request.Path.StartsWithSegments("/__hub", out var rest))
        {
            ctx.Response.Headers.CacheControl = "no-store";
            ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
            var get = HttpMethods.IsGet(ctx.Request.Method);
            if (get && rest == "/start") ctx.Response.Redirect($"{hosts.PortalOrigin}/open?state={cookie.EnsureState(ctx)}");
            else if (get && rest == "/enter") await EnterAsync(ctx);
            else ctx.Response.StatusCode = 404;
            return;
        }

        // Everyone shares this origin, so a script one person's workspace installs would stay for the next person at the
        // same browser. T3 Code has no service worker.
        if (ctx.Request.Headers.ContainsKey("Service-Worker")) { ctx.Response.StatusCode = 403; return; }

        var (session, user) = await SignedInAsync(ctx);
        if (session is null || user is null) { await RefuseAsync(ctx); return; }

        // Uploads go to the person's own container; its limits apply, not the hub's 30 MB default.
        if (ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size) size.MaxRequestBodySize = null;

        ForwarderError error;
        connections.Add(ctx, session);
        try
        {
            // A socket stays open in a forgotten tab, so on its own it is not activity; IdleRules sees it as a connection.
            activity.Touch(user.Id);
            using var _ = ctx.WebSockets.IsWebSocketRequest || ctx.Request.Headers.ContainsKey("Upgrade") ? null : activity.Open(user.Id);
            error = await forwarder.SendAsync(ctx, Destination(user.Username), _http, Config, _transformer);
        }
        finally { connections.Remove(ctx); }

        // Other errors happened after the container answered; the forwarder has already set a status for them.
        if (error != ForwarderError.Request || ctx.Response.HasStarted || ctx.RequestAborted.IsCancellationRequested) return;
        // The container is off or still starting. Only a person opening a page may start it: a forgotten tab that
        // keeps reconnecting must not bring back a workspace that was stopped for being idle.
        if (IsNavigation(ctx)) ctx.Response.Redirect("/__hub/enter");
        else await new ApiException(503, "workspace_not_running", "فضای کاری روشن نیست. آن را از پنل باز کنید.").WriteAsync(ctx);
    }

    private async Task EnterAsync(HttpContext ctx)
    {
        if (ctx.Request.Query["ticket"].ToString() is { Length: > 0 } ticket)
        {
            if (tickets.Redeem(ticket, cookie.ReadState(ctx)) is { } redeemed && await users.ValidateAsync(redeemed) is not null) cookie.Set(ctx, redeemed);
            // A used ticket (page reload, back button) falls through to the cookie, if there is one.
            ctx.Response.Redirect("/__hub/enter");
            return;
        }

        var (_, user) = await SignedInAsync(ctx);
        if (user is null) { ctx.Response.Redirect(hosts.PortalOrigin + "/"); return; }

        try
        {
            var start = workspaces.StartInBackground(user.Id);
            await Task.WhenAny(start, Task.Delay(TimeSpan.FromSeconds(2), ctx.RequestAborted));
            if (!start.IsCompleted) { await WorkPages.StartingAsync(ctx); return; }
            var status = await start;
            var pairing = await IsReadyAsync(user.Username, ctx.RequestAborted) ? await PairAsync(user.Username, ctx.RequestAborted) : null;
            if (pairing is null)
            {
                if (DateTime.UtcNow - status.StartedAtUtc > ReadyLimit)
                    await WorkPages.ErrorAsync(ctx, 503, "فضای کاری روشن است ولی هنوز پاسخ نمی‌دهد. اگر سرور تازه به‌روز شده، چند دقیقه دیگر دوباره تلاش کنید؛ اگر باز نشد، از پنل خاموش و روشنش کنید.", hosts.PortalOrigin);
                else await WorkPages.StartingAsync(ctx);
                return;
            }
            // Only the path and token are taken from the container's answer, so it cannot send the browser elsewhere.
            var link = new Uri(new Uri(hosts.WorkOrigin), pairing.PairUrl);
            ctx.Response.Redirect(hosts.WorkOrigin + link.PathAndQuery + link.Fragment);
        }
        catch (Exception e) when (e is RunnerException or ApiException)
        {
            workspaces.ForgetFailedStart(user.Id);
            log.LogWarning("Workspace of {Username} did not open: {Code}", user.Username, e is RunnerException r ? r.Code : ((ApiException)e).Code);
            await WorkPages.ErrorAsync(ctx, 503, e.Message, hosts.PortalOrigin);
        }
    }

    /// <summary>Null while the runner still calls the container "starting": its health check can trail the first answer.</summary>
    private async Task<PairingResult?> PairAsync(string username, CancellationToken ct)
    {
        try { return await runner.PairAsync(username, new PairingRequest(hosts.WorkOrigin), ct); }
        catch (RunnerException e) when (e.Code == "not_running") { return null; }
    }

    private async Task<(HubSession?, LiveUser?)> SignedInAsync(HttpContext ctx)
    {
        var session = cookie.Read(ctx);
        var user = session is null ? null : await users.ValidateAsync(session, ctx.RequestAborted);
        return user is { HasWorkspace: true, MustChangePassword: false } ? (session, user) : (null, null);
    }

    private async Task RefuseAsync(HttpContext ctx)
    {
        if (IsNavigation(ctx)) ctx.Response.Redirect(hosts.PortalOrigin + "/");
        else await new ApiException(401, "unauthenticated", "لطفاً دوباره از پنل وارد شوید.").WriteAsync(ctx);
    }

    private static bool IsNavigation(HttpContext ctx) => HttpMethods.IsGet(ctx.Request.Method)
        && !ctx.Request.Headers.ContainsKey("Upgrade")
        && (ctx.Request.Headers.TryGetValue("Sec-Fetch-Mode", out var mode) ? mode == "navigate"
            : ctx.Request.Headers.Accept.ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase));

    private string Destination(string username) => string.Format(hub.Value.WorkspaceUrlTemplate, username);

    private async Task<bool> IsReadyAsync(string username, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, Destination(username) + "/");
            request.Headers.Host = hosts.WorkHost;
            using var response = await _http.SendAsync(request, timeout.Token);
            return (int)response.StatusCode < 500;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException && !ct.IsCancellationRequested) { return false; }
    }

    public void Dispose() => _http.Dispose();

    /// <summary>T3 Code compares Origin with Host and X-Forwarded-Host, so these must be ours, never the client's.</summary>
    private sealed class HeaderTransformer(HubHosts hosts) : HttpTransformer
    {
        public override async ValueTask TransformRequestAsync(HttpContext ctx, HttpRequestMessage request, string destination, CancellationToken ct)
        {
            await base.TransformRequestAsync(ctx, request, destination, ct);
            foreach (var name in request.Headers.Select(h => h.Key).Where(IsProxyHeader).ToList()) request.Headers.Remove(name);

            request.Headers.Host = hosts.WorkHost;
            request.Headers.TryAddWithoutValidation("X-Forwarded-Host", hosts.WorkHost);
            request.Headers.TryAddWithoutValidation("X-Forwarded-Proto", hosts.Scheme);
            if (ctx.Connection.RemoteIpAddress is { } ip) request.Headers.TryAddWithoutValidation("X-Forwarded-For", ip.ToString());

            request.Headers.Remove("Cookie");
            var kept = WithoutHubCookies(ctx.Request.Headers.Cookie);
            if (kept != "") request.Headers.TryAddWithoutValidation("Cookie", kept);
        }

        private static bool IsProxyHeader(string name) => name.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Forwarded", StringComparison.OrdinalIgnoreCase) || name.Equals("X-Real-IP", StringComparison.OrdinalIgnoreCase);

        private static string WithoutHubCookies(StringValues header) => string.Join("; ", header
            .SelectMany(line => (line ?? "").Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            .Where(c => !HubCookies.IsOurs(c.Split('=', 2)[0].Trim())));
    }
}
