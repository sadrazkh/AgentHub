namespace AgentHub.Web.Auth;

public static class AuthExtensions
{
    public static IServiceCollection AddHubAuth(this IServiceCollection services, IConfiguration config) => services;
    public static void UseHubAuth(this WebApplication app) { }
}
