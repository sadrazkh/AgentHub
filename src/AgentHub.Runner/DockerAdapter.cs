using System.Net;
using Docker.DotNet;
using Docker.DotNet.Models;

namespace AgentHub.Runner;

public sealed class DockerAdapter(IDockerClient client) : IDocker
{
    public async Task<IReadOnlyList<ContainerInfo>> ListWorkspacesAsync(CancellationToken ct)
    {
        var list = await client.Containers.ListContainersAsync(new ContainersListParameters
        {
            All = true,
            Filters = new Dictionary<string, IDictionary<string, bool>>
            {
                ["label"] = new Dictionary<string, bool> { [WorkspaceContainer.WorkspaceLabel] = true },
            },
        }, ct);
        // Inspect, because the list has no start time.
        var all = await Task.WhenAll(list.Select(c => InspectAsync(c.ID, ct)));
        return all.OfType<ContainerInfo>().ToList();
    }

    public async Task<ContainerInfo?> FindWorkspaceAsync(string username, CancellationToken ct)
    {
        var found = await InspectAsync(WorkspaceContainer.ContainerName(username), ct);
        return found?.Username == username ? found : null;
    }

    private async Task<ContainerInfo?> InspectAsync(string id, CancellationToken ct)
    {
        try
        {
            var c = await client.Containers.InspectContainerAsync(id, ct);
            var labels = c.Config?.Labels ?? new Dictionary<string, string>();
            return new ContainerInfo(c.ID,
                labels.TryGetValue(WorkspaceContainer.WorkspaceLabel, out var user) ? user : "",
                labels.TryGetValue(WorkspaceContainer.HashLabel, out var hash) ? hash : null,
                c.State?.Status ?? "unknown", c.State?.Health?.Status,
                DateTimeOffset.TryParse(c.State?.StartedAt, out var at) && at.Year > 1 ? at.UtcDateTime : null,
                (c.HostConfig?.NanoCPUs ?? 0) / 1e9, (int)((c.HostConfig?.Memory ?? 0) / (1024 * 1024)));
        }
        catch (DockerApiException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<string?> ImageIdAsync(string image, CancellationToken ct)
    {
        try
        {
            return (await client.Images.InspectImageAsync(image, ct)).ID;
        }
        catch (DockerApiException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<string> CreateAsync(CreateContainerParameters parameters, CancellationToken ct) =>
        (await client.Containers.CreateContainerAsync(parameters, ct)).ID;

    public Task CopyIntoAsync(string containerId, string folder, Stream tar, CancellationToken ct) =>
        client.Containers.ExtractArchiveToContainerAsync(containerId, new CopyToContainerParameters { Path = folder }, tar, ct);

    public Task StartAsync(string containerId, CancellationToken ct) =>
        client.Containers.StartContainerAsync(containerId, new ContainerStartParameters(), ct);

    public Task StopAsync(string containerId, TimeSpan timeout, CancellationToken ct) =>
        client.Containers.StopContainerAsync(containerId, new ContainerStopParameters { WaitBeforeKillSeconds = (uint)timeout.TotalSeconds }, ct);

    public Task RemoveAsync(string containerId, CancellationToken ct) =>
        client.Containers.RemoveContainerAsync(containerId, new ContainerRemoveParameters { Force = true, RemoveVolumes = true }, ct);

    public async Task<ContainerUsage> UsageAsync(string containerId, CancellationToken ct)
    {
        // One-shot answers at once; without it Docker waits a second to compute a CPU rate we derive ourselves.
        var received = new Receiver<ContainerStatsResponse>();
        await client.Containers.GetContainerStatsAsync(containerId, new ContainerStatsParameters { Stream = false, OneShot = true }, received, ct);
        var stats = received.Value ?? throw new InvalidOperationException("Docker sent no statistics.");
        // As `docker stats` does: file cache the kernel can drop at any time is not use.
        var cache = stats.MemoryStats?.Stats is { } s && s.TryGetValue("inactive_file", out var inactive) ? inactive : 0;
        var used = stats.MemoryStats?.Usage ?? 0;
        return new ContainerUsage(stats.Read.ToUniversalTime(), stats.CPUStats?.CPUUsage?.TotalUsage ?? 0, (int)((used > cache ? used - cache : 0) / (1024 * 1024)));
    }

    public async Task<ExecResult> ExecAsync(string containerId, IReadOnlyList<string> command, CancellationToken ct)
    {
        var exec = await client.Exec.CreateContainerExecAsync(containerId, new ContainerExecCreateParameters
        {
            Cmd = [.. command],
            AttachStdout = true,
            AttachStderr = true,
        }, ct);
        using var stream = await client.Exec.StartContainerExecAsync(exec.ID, new ContainerExecStartParameters(), ct);
        var (stdout, stderr) = await stream.ReadOutputToEndAsync(ct);
        var result = await client.Exec.InspectContainerExecAsync(exec.ID, ct);
        return new ExecResult(Convert.ToInt64(result.ExitCode), stdout, stderr);
    }

    public async Task<IReadOnlyList<NetworkInfo>> ListNetworksAsync(CancellationToken ct) =>
        (await client.Networks.ListNetworksAsync(new NetworksListParameters(), ct))
            .Select(n => new NetworkInfo(n.Name, n.IPAM?.Config?.Select(c => c.Subnet).OfType<string>().ToList() ?? []))
            .ToList();

    public async Task<bool> TryCreateNetworkAsync(string name, string subnet, CancellationToken ct)
    {
        try
        {
            await client.Networks.CreateNetworkAsync(new NetworksCreateParameters
            {
                Name = name,
                Driver = "bridge",
                IPAM = new IPAM { Driver = "default", Config = [new IPAMConfig { Subnet = subnet }] },
                Labels = new Dictionary<string, string> { [WorkspaceContainer.WorkspaceLabel] = "network" },
            }, ct);
            return true;
        }
        // The range is also in use outside Docker (a VPN route, for example) or was taken since we listed the networks.
        catch (DockerApiException e) when (e.Message.Contains("overlap", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
    }

    public Task RemoveNetworkAsync(string name, CancellationToken ct) =>
        IgnoreMissing(client.Networks.DeleteNetworkAsync(name, ct));

    public async Task<IReadOnlySet<string>?> NetworksOfAsync(string container, CancellationToken ct)
    {
        try
        {
            var c = await client.Containers.InspectContainerAsync(container, ct);
            return c.NetworkSettings?.Networks?.Keys.ToHashSet() ?? [];
        }
        catch (DockerApiException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public Task ConnectAsync(string network, string container, string alias, CancellationToken ct) =>
        client.Networks.ConnectNetworkAsync(network, new NetworkConnectParameters
        {
            Container = container,
            // Low priority: the hub's route to the internet must not move to a workspace network, because calls
            // in progress to the model providers would break when that network goes away.
            EndpointConfig = new EndpointSettings { Aliases = [alias], GwPriority = -1 },
        }, ct);

    public Task DisconnectAsync(string network, string container, CancellationToken ct) =>
        IgnoreMissing(client.Networks.DisconnectNetworkAsync(network, new NetworkDisconnectParameters { Container = container, Force = true }, ct));

    private static async Task IgnoreMissing(Task call)
    {
        try
        {
            await call;
        }
        catch (DockerApiException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
        }
    }

    /// <summary>Unlike Progress&lt;T&gt;, reports on the calling thread, so the value is there when the call returns.</summary>
    private sealed class Receiver<T> : IProgress<T> where T : class
    {
        public T? Value { get; private set; }
        public void Report(T value) => Value = value;
    }
}
