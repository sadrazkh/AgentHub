using AgentHub.Core.Workspaces;

namespace AgentHub.Web.Workspaces;

public static class WorkspaceExtensions
{
    public static IServiceCollection AddHubWorkspaces(this IServiceCollection services)
    {
        services.AddSingleton<IRunnerClient, RunnerClient>();
        services.AddSingleton<WorkspaceService>();
        services.AddHostedService<IdleStopper>();
        return services;
    }
}
