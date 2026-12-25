namespace AgentHub.Core.Workspaces;

/// <summary>JSON bodies between hub and runner (camelCase, System.Text.Json web defaults).</summary>
public sealed record WorkspaceSpec(int LinuxUid, double CpuLimit, int MemoryMb, string DeviceKey, string GatewayBaseUrl, bool AllowOwnSubscription);

/// <param name="State">running | starting | stopped | missing</param>
/// <param name="DiskUsedMb">Size of the home folder, measured now and then. Null while not measured yet.</param>
public sealed record WorkspaceStatus(string Username, string State, DateTime? StartedAtUtc, double? CpuPercent, int? MemoryUsedMb, int? DiskUsedMb = null);

public sealed record PairingRequest(string PublicBaseUrl);
public sealed record PairingResult(string PairUrl, DateTime ExpiresAtUtc);

public sealed record HostStatus(int CpuCount, double CpuPercent, int MemoryTotalMb, int MemoryAvailableMb, double DiskTotalGb, double DiskFreeGb);

/// <param name="Code">host_full | not_found | not_running | invalid | docker_error</param>
public sealed record RunnerError(string Code, string Message);

public interface IRunnerClient
{
    Task<IReadOnlyList<WorkspaceStatus>> ListAsync(CancellationToken ct);
    Task<WorkspaceStatus> GetAsync(string username, CancellationToken ct);
    /// <summary>Creates or updates the container to match the spec and starts it.</summary>
    Task<WorkspaceStatus> EnsureAsync(string username, WorkspaceSpec spec, CancellationToken ct);
    Task StopAsync(string username, CancellationToken ct);
    /// <summary>Removes the container and its network. Files stay.</summary>
    Task RemoveAsync(string username, CancellationToken ct);
    Task<PairingResult> PairAsync(string username, PairingRequest request, CancellationToken ct);
    Task<HostStatus> HostAsync(CancellationToken ct);
}

public sealed class RunnerException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
