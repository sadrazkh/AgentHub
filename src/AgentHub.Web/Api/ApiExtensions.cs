namespace AgentHub.Web.Api;

public static class ApiExtensions
{
    public static IServiceCollection AddHubApi(this IServiceCollection services) => services;
    public static void MapHubApi(this WebApplication app) { }
    public static Task InitialiseDatabaseAsync(this WebApplication app) => Task.CompletedTask;
}
