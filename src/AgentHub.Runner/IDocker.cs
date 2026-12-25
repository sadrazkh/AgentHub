using Docker.DotNet.Models;

namespace AgentHub.Runner;

public sealed record ContainerInfo(
    string Id, string Username, string? SpecHash, string State, string? Health, DateTime? StartedAtUtc, double CpuLimit, int MemoryLimitMb)
{
    public bool IsRunning => State == "running";
}

public sealed record NetworkInfo(string Name, IReadOnlyList<string> Subnets);

/// <param name="CpuNanoseconds">CPU time used since the container started.</param>
public sealed record ContainerUsage(DateTime ReadUtc, ulong CpuNanoseconds, int MemoryMb);

public sealed record ExecResult(long ExitCode, string Stdout, string Stderr);

/// <summary>The few Docker calls the runner makes. Nothing about workspaces is remembered outside Docker.</summary>
public interface IDocker
{
    Task<IReadOnlyList<ContainerInfo>> ListWorkspacesAsync(CancellationToken ct);
    Task<ContainerInfo?> FindWorkspaceAsync(string username, CancellationToken ct);
    /// <summary>Null when the image does not exist on this host.</summary>
    Task<string?> ImageIdAsync(string image, CancellationToken ct);
    Task<string> CreateAsync(CreateContainerParameters parameters, CancellationToken ct);
    Task CopyIntoAsync(string containerId, string folder, Stream tar, CancellationToken ct);
    Task StartAsync(string containerId, CancellationToken ct);
    Task StopAsync(string containerId, TimeSpan timeout, CancellationToken ct);
    Task RemoveAsync(string containerId, CancellationToken ct);
    Task<ContainerUsage> UsageAsync(string containerId, CancellationToken ct);
    Task<ExecResult> ExecAsync(string containerId, IReadOnlyList<string> command, CancellationToken ct);

    Task<IReadOnlyList<NetworkInfo>> ListNetworksAsync(CancellationToken ct);
    /// <summary>False when Docker says the subnet collides with something else on the host.</summary>
    Task<bool> TryCreateNetworkAsync(string name, string subnet, CancellationToken ct);
    Task RemoveNetworkAsync(string name, CancellationToken ct);
    /// <summary>Networks the container is attached to. Null when there is no such container.</summary>
    Task<IReadOnlySet<string>?> NetworksOfAsync(string container, CancellationToken ct);
    Task ConnectAsync(string network, string container, string alias, CancellationToken ct);
    Task DisconnectAsync(string network, string container, CancellationToken ct);
}
