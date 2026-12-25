using AgentHub.Core.Data;
using AgentHub.Core.Limits;
using AgentHub.Web.Auth;
using Microsoft.EntityFrameworkCore;

namespace AgentHub.Web.Api;

public static class ApiExtensions
{
    public static IServiceCollection AddHubApi(this IServiceCollection services)
    {
        services.ConfigureDbContext<HubDbContext>(o => o.AddInterceptors(SqlitePragmas.Instance), ServiceLifetime.Singleton);
        services.AddSingleton<SettingsStore>();
        services.AddSingleton<ISettingsStore>(sp => sp.GetRequiredService<SettingsStore>());
        services.AddSingleton<HubChanges>();
        services.AddSingleton<ConnectionTester>();
        services.AddScoped<UsageReports>();
        services.AddSingleton<ReportCache>();
        // Bad JSON should reach the error writer in ApiGuard, not end as an empty 400.
        services.Configure<RouteHandlerOptions>(o => o.ThrowOnBadRequest = true);
        return services;
    }

    public static void MapHubApi(this WebApplication app)
    {
        var api = app.MapGroup("/api");
        AuthEndpoints.Map(api);
        SelfEndpoints.Map(api);
        UserEndpoints.Map(api);
        GroupEndpoints.Map(api);
        DeviceEndpoints.Map(api);
        ConnectionEndpoints.Map(api);
        RuleEndpoints.Map(api);
        UsageEndpoints.Map(api);
        SystemEndpoints.Map(api);
        app.MapSpaFallback();
    }

    public static Task InitialiseDatabaseAsync(this WebApplication app) => DatabaseStartup.RunAsync(app.Services);
}
