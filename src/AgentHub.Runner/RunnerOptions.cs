namespace AgentHub.Runner;

/// <summary>Section "Runner" (env: Runner__Token ...).</summary>
public sealed class RunnerOptions
{
    public const string Section = "Runner";

    public string Token { get; set; } = "";
    public string DockerEndpoint { get; set; } = "unix:///var/run/docker.sock";
    public string WorkspaceImage { get; set; } = "agenthub-workspace:latest";
    /// <summary>Container that is attached to every workspace network under the alias "hub".</summary>
    public string HubContainer { get; set; } = "agenthub-hub";

    /// <summary>DATA/workspaces as this process sees it.</summary>
    public string WorkspacesDir { get; set; } = "/data/workspaces";
    /// <summary>The same folder as the Docker daemon sees it: bind mounts are resolved on the host, not in this container.</summary>
    public string HostWorkspacesDir { get; set; } = "";

    /// <summary>Workspace networks are cut from this range. Docker's own pools allow only about 30 networks.</summary>
    public string SubnetPool { get; set; } = "10.213.0.0/16";
    public int SubnetPrefix { get; set; } = 28;

    public int PidsLimit { get; set; } = 1024;
    /// <summary>Swap a workspace may use on top of its memory limit.</summary>
    public int SwapAllowanceMb { get; set; } = 512;
    public int TmpSizeMb { get; set; } = 1024;
    public int ShmSizeMb { get; set; } = 256;
    /// <summary>Docker's default is 1024; the hub runs with 2048.</summary>
    public int CpuShares { get; set; } = 256;
    /// <summary>Positive: when the host runs out of memory the kernel kills a workspace before the hub.</summary>
    public int OomScoreAdj { get; set; } = 500;
    public int StopTimeoutSeconds { get; set; } = 15;

    /// <summary>Memory that must stay free on the host for the hub, Docker and the system.</summary>
    public int MemoryReserveMb { get; set; } = 1024;
    /// <summary>Share (0 to 1) of the memory running workspaces may still claim that is held back for them.</summary>
    public double GrowthFactor { get; set; } = 0.25;
}
