namespace AgentHub.Web.Proxy;

public static class ProxyExtensions
{
    public static IServiceCollection AddHubProxy(this IServiceCollection services) => services;
    public static void UseHubProxy(this WebApplication app) { }
}
