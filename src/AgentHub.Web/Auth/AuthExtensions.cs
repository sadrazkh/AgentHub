using System.Security.Claims;
using AgentHub.Core;
using AgentHub.Web.Api;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.Extensions.Options;

namespace AgentHub.Web.Auth;

public static class AuthExtensions
{
    public const string PanelCookie = "ah_session";
    private const string StampClaim = "stamp", SessionClaim = "sid";
    private static readonly object MeKey = new();

    public static IServiceCollection AddHubAuth(this IServiceCollection services, IConfiguration config)
    {
        services.AddSingleton<LiveUsers>();
        services.AddSingleton<LoginLimiter>();
        services.AddSingleton<LoginGuard>();
        services.AddSingleton<TrustedProxies>();
        services.TryAddTime();

        services.AddDataProtection().SetApplicationName("AgentHub");
        // Resolved late, so the data folder comes from the final configuration.
        services.AddOptions<KeyManagementOptions>().Configure<IOptions<HubOptions>, ILoggerFactory>((o, hub, logs) =>
            o.XmlRepository = new FileSystemXmlRepository(new DirectoryInfo(Path.Combine(hub.Value.DataDir, "hub", "keys")), logs));

        services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie();
        services.AddOptions<CookieAuthenticationOptions>(CookieAuthenticationDefaults.AuthenticationScheme)
            .Configure<IOptions<HubOptions>>((o, hub) =>
            {
                o.Cookie.Name = HubCookies.Name(PanelCookie, hub.Value.PublicScheme);
                o.Cookie.HttpOnly = true;
                o.Cookie.SameSite = SameSiteMode.Strict;
                o.Cookie.SecurePolicy = hub.Value.PublicScheme == "https" ? CookieSecurePolicy.Always : CookieSecurePolicy.None;
                o.ExpireTimeSpan = LiveUsers.SessionLifetime;
                o.SlidingExpiration = true;
                o.Events.OnValidatePrincipal = async c =>
                {
                    var session = c.Principal is null ? null : ReadSession(c.Principal);
                    var user = session is null ? null
                        : await c.HttpContext.RequestServices.GetRequiredService<LiveUsers>().ValidateAsync(session, c.HttpContext.RequestAborted);
                    if (user is null) c.RejectPrincipal();
                    else c.HttpContext.Items[MeKey] = user;
                };
            });
        return services;
    }

    private static void TryAddTime(this IServiceCollection services)
    {
        if (services.All(s => s.ServiceType != typeof(TimeProvider))) services.AddSingleton(TimeProvider.System);
    }

    public static void UseHubAuth(this WebApplication app)
    {
        app.Use((ctx, next) =>
        {
            if (!ctx.Request.Path.StartsWithSegments("/gw"))
            {
                var h = ctx.Response.Headers;
                // Inline styles are allowed because chart libraries set them; scripts only from our own files.
                h.ContentSecurityPolicy = "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; " +
                    "font-src 'self' data:; object-src 'none'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'";
                h.XContentTypeOptions = "nosniff";
                h.XFrameOptions = "DENY";
                h["Referrer-Policy"] = "no-referrer";
                h["Cross-Origin-Opener-Policy"] = "same-origin-allow-popups";
            }
            return next(ctx);
        });
        app.UseSpaFiles();
        // Explicit, so routing starts here and proxied work-host traffic never goes through it.
        app.UseRouting();
        app.UseAuthentication();
        app.UseMiddleware<ApiGuard>();
    }

    public static LiveUser? FindMe(this HttpContext ctx) => ctx.Items.TryGetValue(MeKey, out var me) ? me as LiveUser : null;
    public static LiveUser Me(this HttpContext ctx) => ctx.FindMe() ?? throw new InvalidOperationException("No signed-in user.");

    public static HubSession Session(this HttpContext ctx) =>
        ReadSession(ctx.User) ?? throw new InvalidOperationException("No signed-in user.");

    public static Task SignInUserAsync(this HttpContext ctx, int userId, string stamp)
    {
        var identity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, userId.ToString()), new Claim(StampClaim, stamp),
            new Claim(SessionClaim, Guid.NewGuid().ToString("N"))
        ], CookieAuthenticationDefaults.AuthenticationScheme);
        return ctx.SignInAsync(new ClaimsPrincipal(identity), new AuthenticationProperties { IsPersistent = true });
    }

    private static HubSession? ReadSession(ClaimsPrincipal p) =>
        int.TryParse(p.FindFirstValue(ClaimTypes.NameIdentifier), out var id)
        && p.FindFirstValue(StampClaim) is { } stamp && p.FindFirstValue(SessionClaim) is { } sid
            ? new HubSession(id, stamp, sid) : null;
}
