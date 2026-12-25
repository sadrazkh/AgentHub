using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentHub.Core.Workspaces;
using Docker.DotNet.Models;

namespace AgentHub.Runner;

/// <summary>What a workspace container looks like. Pure: same input, same container.</summary>
public static class WorkspaceContainer
{
    public const string Home = "/home/dev";
    public const string T3BaseDir = Home + "/.t3";
    public const string WorkspaceLabel = "agenthub.workspace";
    public const string HashLabel = "agenthub.spec-hash";

    private const long Mb = 1024 * 1024;

    public static string ContainerName(string username) => $"ah-ws-{username}";
    public static string NetworkName(string username) => $"ah-net-{username}";

    /// <param name="imageId">Id behind the image tag, so a rebuilt image also replaces the container.</param>
    public static CreateContainerParameters Build(string username, WorkspaceSpec spec, RunnerOptions options, string imageId, int hostCpus)
    {
        var parameters = new CreateContainerParameters
        {
            Name = ContainerName(username),
            Image = options.WorkspaceImage,
            Hostname = $"ws-{username}",
            User = $"{spec.LinuxUid}:{spec.LinuxUid}",
            // Not ~/projects: Docker would create a missing working folder inside the home as root.
            WorkingDir = Home,
            // The key is not here: `docker inspect` shows the environment. HomeFiles delivers it.
            Env =
            [
                $"HOME={Home}",
                "USER=dev",
                $"AGENTHUB_GATEWAY_URL={spec.GatewayBaseUrl.TrimEnd('/')}",
                $"AGENTHUB_ALLOW_OWN={(spec.AllowOwnSubscription ? "1" : "0")}",
            ],
            Labels = new Dictionary<string, string> { [WorkspaceLabel] = username },
            StopTimeout = TimeSpan.FromSeconds(options.StopTimeoutSeconds),
            HostConfig = new HostConfig
            {
                Binds = [$"{options.HostWorkspacesDir.TrimEnd('/')}/{username}/home:{Home}"],
                NetworkMode = NetworkName(username),
                CapDrop = ["ALL"],
                SecurityOpt = ["no-new-privileges:true"],
                PidsLimit = options.PidsLimit,
                Memory = spec.MemoryMb * Mb,
                MemorySwap = (spec.MemoryMb + Math.Max(0, options.SwapAllowanceMb)) * Mb,
                // Docker refuses a container that asks for more CPUs than the host has.
                NanoCPUs = (long)(Math.Min(spec.CpuLimit, hostCpus) * 1_000_000_000),
                CPUShares = options.CpuShares,
                OomScoreAdj = options.OomScoreAdj,
                ShmSize = options.ShmSizeMb * Mb,
                Tmpfs = new Dictionary<string, string>
                {
                    // Docker adds noexec unless told otherwise; `go run` and many installers start programs from here.
                    ["/tmp"] = string.Create(CultureInfo.InvariantCulture, $"rw,exec,nosuid,nodev,mode=1777,size={options.TmpSizeMb}m"),
                },
                LogConfig = new LogConfig
                {
                    Type = "json-file",
                    Config = new Dictionary<string, string> { ["max-size"] = "10m", ["max-file"] = "3" },
                },
                RestartPolicy = new RestartPolicy { Name = RestartPolicyKind.No },
                Init = true,
            },
        };
        parameters.Labels[HashLabel] = Hash(parameters, spec.DeviceKey, imageId);
        return parameters;
    }

    /// <summary>
    /// Covers every setting, the image and the key, so a rotated key replaces the container and its CLIs start with
    /// the new one. The key is random and long; its presence in a SHA-256 does not reveal it.
    /// </summary>
    private static string Hash(CreateContainerParameters parameters, string key, string imageId)
    {
        var text = string.Join('\n', JsonSerializer.Serialize(parameters), key, imageId);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }
}
