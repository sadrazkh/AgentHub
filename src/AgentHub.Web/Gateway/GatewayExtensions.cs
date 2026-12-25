namespace AgentHub.Web.Gateway;

public static class GatewayExtensions
{
    public static IServiceCollection AddHubGateway(this IServiceCollection services) => services;
    public static void MapHubGateway(this WebApplication app) { }
}
