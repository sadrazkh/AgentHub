using AgentHub.Web.Api;
using AgentHub.Web.Auth;

namespace AgentHub.Web.Proxy;

public static class ProxyExtensions
{
    public static IServiceCollection AddHubProxy(this IServiceCollection services)
    {
        services.AddHttpForwarder();
        services.AddSingleton<HubHosts>();
        services.AddSingleton<WorkTickets>();
        services.AddSingleton<WorkCookie>();
        services.AddSingleton<OpenConnections>();
        services.AddSingleton<WorkProxy>();
        services.AddHostedService<ConnectionSweeper>();
        // Running model calls get this long to finish; it must end before docker's stop_grace_period of 30 s.
        services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(20));
        return services;
    }

    /// <summary>Splits traffic by Host. Only the panel host, and /gw on the internal name, continue to the hub's own endpoints.</summary>
    public static void UseHubProxy(this WebApplication app)
    {
        var hosts = app.Services.GetRequiredService<HubHosts>();
        var work = app.Services.GetRequiredService<WorkProxy>();
        var proxies = app.Services.GetRequiredService<TrustedProxies>();
        app.Lifetime.ApplicationStopping.Register(app.Services.GetRequiredService<OpenConnections>().CloseAll);

        app.Use(async (ctx, next) =>
        {
            if (ctx.Request.Path == "/healthz")
            {
                await ctx.Response.WriteAsync("ok");
                return;
            }
            await proxies.ApplyAsync(ctx);
            switch (hosts.KindOf(ctx.Request.Host))
            {
                case HostKind.Portal:
                case HostKind.Internal when ctx.Request.Path.StartsWithSegments("/gw"):
                    await next(ctx);
                    break;
                case HostKind.Work:
                    await work.HandleAsync(ctx);
                    break;
                default:
                    await new ApiException(421, "unknown_host", "این نشانی به هاب تعلق ندارد.").WriteAsync(ctx);
                    break;
            }
        });
    }
}
