using System.Collections.Concurrent;
using AgentHub.Core.Workspaces;

namespace AgentHub.Runner;

public sealed class WorkspaceManager(IDocker docker, IHostProbe host, IHomeStore homes, HomeSizes sizes, RunnerOptions options, ILogger<WorkspaceManager> log)
{
    private static readonly TimeSpan PairingTimeout = TimeSpan.FromSeconds(30);

    // Only to pace work and to turn CPU counters into a rate. Losing these in a restart loses nothing.
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _perUser = new();
    private readonly SemaphoreSlim _admission = new(1, 1);
    private readonly ConcurrentDictionary<string, (ContainerUsage Usage, double? CpuCores)> _usage = new();

    public async Task<IReadOnlyList<WorkspaceStatus>> ListAsync(CancellationToken ct)
    {
        var containers = await docker.ListWorkspacesAsync(ct);
        foreach (var gone in _usage.Keys.Except(containers.Where(c => c.IsRunning).Select(c => c.Id)))
            _usage.TryRemove(gone, out _);
        var all = await Task.WhenAll(containers.Select(c => StatusAsync(c, ct)));
        return all.OrderBy(s => s.Username, StringComparer.Ordinal).ToList();
    }

    public async Task<WorkspaceStatus> GetAsync(string username, CancellationToken ct) =>
        await docker.FindWorkspaceAsync(username, ct) is { } container
            ? await StatusAsync(container, ct)
            : new WorkspaceStatus(username, "missing", null, null, null, sizes.Of(username));

    public Task<WorkspaceStatus> EnsureAsync(string username, WorkspaceSpec spec, CancellationToken ct) => LockedAsync(username, async () =>
    {
        var imageId = await docker.ImageIdAsync(options.WorkspaceImage, ct)
            ?? throw new RunnerException("docker_error", $"ایمیج فضای کار ({options.WorkspaceImage}) ساخته نشده است. دستور «agenthub.sh update» را روی سرور اجرا کنید.");
        var wanted = WorkspaceContainer.Build(username, spec, options, imageId, host.CpuCount);

        var existing = await docker.FindWorkspaceAsync(username, ct);
        var same = existing is not null && existing.SpecHash == wanted.Labels![WorkspaceContainer.HashLabel];
        if (same && existing!.IsRunning)
        {
            await AttachHubAsync(username, ct);
            return await StatusAsync(existing, ct);
        }

        // One at a time: a workspace that is just starting does not show in the host's memory yet.
        await _admission.WaitAsync(ct);
        try
        {
            await AdmitAsync(username, spec.MemoryMb, existing, ct);
            if (existing is not null && !same)
            {
                if (existing.IsRunning) await docker.StopAsync(existing.Id, StopTimeout, ct);
                await docker.RemoveAsync(existing.Id, ct);
                existing = null;
            }
            homes.Ensure(username, spec.LinuxUid);
            await EnsureNetworkAsync(username, ct);
            await AttachHubAsync(username, ct);

            var id = existing?.Id ?? await docker.CreateAsync(wanted, ct);
            using (var account = HomeFiles.Account(spec.LinuxUid)) await docker.CopyIntoAsync(id, "/var/lib", account, ct);
            using (var key = HomeFiles.Key(spec.LinuxUid, spec.DeviceKey)) await docker.CopyIntoAsync(id, WorkspaceContainer.Home, key, ct);
            await docker.StartAsync(id, ct);
            sizes.MeasureSoon(username);
            log.LogInformation("Workspace {Username} started ({Action}).", username, same ? "same container" : "new container");
        }
        finally
        {
            _admission.Release();
        }
        return await GetAsync(username, ct);
    }, ct);

    public Task StopAsync(string username, CancellationToken ct) => LockedAsync(username, async () =>
    {
        var container = await docker.FindWorkspaceAsync(username, ct) ?? throw NotFound();
        if (container.IsRunning) await docker.StopAsync(container.Id, StopTimeout, ct);
        sizes.MeasureSoon(username);
        return true;
    }, ct);

    public Task RemoveAsync(string username, CancellationToken ct) => LockedAsync(username, async () =>
    {
        if (await docker.FindWorkspaceAsync(username, ct) is { } container)
        {
            if (container.IsRunning) await docker.StopAsync(container.Id, StopTimeout, ct);
            await docker.RemoveAsync(container.Id, ct);
        }
        var network = WorkspaceContainer.NetworkName(username);
        if (await docker.NetworksOfAsync(options.HubContainer, ct) is { } attached && attached.Contains(network))
            await docker.DisconnectAsync(network, options.HubContainer, ct);
        await docker.RemoveNetworkAsync(network, ct);
        return true;
    }, ct);

    public async Task<PairingResult> PairAsync(string username, PairingRequest? request, CancellationToken ct)
    {
        if (!RunnerRules.IsHttpUrl(request?.PublicBaseUrl)) throw RunnerRules.Invalid("نشانی عمومی معتبر نیست.");
        var container = await docker.FindWorkspaceAsync(username, ct) ?? throw NotFound();
        if (State(container) != "running")
            throw new RunnerException("not_running", "فضای کار هنوز آماده نیست. چند لحظه دیگر دوباره تلاش کنید.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(PairingTimeout);
        ExecResult result;
        try
        {
            result = await docker.ExecAsync(container.Id, PairingOutput.Command(request!.PublicBaseUrl), timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new RunnerException("docker_error", "ساخت پیوند ورود به فضای کار بیش از حد طول کشید.");
        }
        if (result.ExitCode == 0 && PairingOutput.Parse(result.Stdout) is { } pairing) return pairing;

        // Standard output may hold the one-time token, so only the error stream is logged.
        log.LogError("Pairing for {Username} failed with exit code {ExitCode}: {Error}", username, result.ExitCode,
            result.Stderr.Length > 2000 ? result.Stderr[..2000] : result.Stderr);
        throw new RunnerException("docker_error", "ساخت پیوند ورود به فضای کار ناموفق بود.");
    }

    /// <summary>
    /// Attaches the hub to every workspace network it is missing from. A recreated hub container (an update) comes
    /// back without them while workspaces keep running.
    /// </summary>
    public async Task ReattachHubAsync(CancellationToken ct)
    {
        if (await docker.NetworksOfAsync(options.HubContainer, ct) is not { } attached) return;
        foreach (var container in await docker.ListWorkspacesAsync(ct))
            if (container.IsRunning && !attached.Contains(WorkspaceContainer.NetworkName(container.Username)))
                await LockedAsync(container.Username, async () =>
                {
                    await AttachHubAsync(container.Username, ct);
                    return true;
                }, ct);
    }

    private TimeSpan StopTimeout => TimeSpan.FromSeconds(options.StopTimeoutSeconds);

    private async Task AdmitAsync(string username, int memoryMb, ContainerInfo? replaced, CancellationToken ct)
    {
        var available = host.MemoryAvailableMb();
        // The container being replaced gives its memory back first.
        if (replaced is { IsRunning: true } && await TryUsageAsync(replaced.Id, ct) is { } own) available += own.Usage.MemoryMb;

        var others = (await docker.ListWorkspacesAsync(ct)).Where(c => c.IsRunning && c.Username != username).ToList();
        var running = await Task.WhenAll(others.Select(async c =>
        {
            var used = (await TryUsageAsync(c.Id, ct))?.Usage.MemoryMb ?? 0;
            return new RunningMemory(c.MemoryLimitMb, used);
        }));
        if (!MemoryAdmission.Fits(available, memoryMb, running, options.MemoryReserveMb, options.GrowthFactor))
            throw new RunnerException("host_full", "حافظهٔ سرور برای روشن‌کردن این فضای کار کافی نیست. یک فضای کار بیکار را خاموش کنید یا سقف حافظه را کم کنید.");
    }

    private async Task EnsureNetworkAsync(string username, CancellationToken ct)
    {
        var name = WorkspaceContainer.NetworkName(username);
        var networks = await docker.ListNetworksAsync(ct);
        if (networks.Any(n => n.Name == name)) return;
        foreach (var subnet in SubnetAllocator.Free(options.SubnetPool, options.SubnetPrefix, networks.SelectMany(n => n.Subnets)))
            if (await docker.TryCreateNetworkAsync(name, subnet, ct)) return;
        throw new RunnerException("docker_error", "بازهٔ آدرس شبکهٔ فضاهای کار پر شده است (Runner__SubnetPool).");
    }

    private async Task AttachHubAsync(string username, CancellationToken ct)
    {
        var network = WorkspaceContainer.NetworkName(username);
        var attached = await docker.NetworksOfAsync(options.HubContainer, ct)
            ?? throw new RunnerException("docker_error", $"کانتینر هاب ({options.HubContainer}) پیدا نشد.");
        if (!attached.Contains(network)) await docker.ConnectAsync(network, options.HubContainer, "hub", ct);
    }

    private async Task<WorkspaceStatus> StatusAsync(ContainerInfo container, CancellationToken ct)
    {
        var usage = container.IsRunning ? await TryUsageAsync(container.Id, ct) : null;
        double? percent = usage?.CpuCores is { } cores && container.CpuLimit > 0
            ? Math.Round(Math.Clamp(cores / container.CpuLimit * 100, 0, 100), 1)
            : null;
        return new WorkspaceStatus(container.Username, State(container), container.IsRunning ? container.StartedAtUtc : null, percent, usage?.Usage.MemoryMb,
            sizes.Of(container.Username));
    }

    // "unhealthy" stays "running": the container is up, and only a person or the hub decides to stop it.
    private static string State(ContainerInfo c) => c.IsRunning ? c.Health == "starting" ? "starting" : "running" : "stopped";

    /// <summary>Null when the container stopped in between.</summary>
    private async Task<(ContainerUsage Usage, double? CpuCores)?> TryUsageAsync(string id, CancellationToken ct)
    {
        ContainerUsage now;
        try
        {
            now = await docker.UsageAsync(id, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.LogDebug(e, "No statistics for {Container}.", id);
            return null;
        }
        return _usage.AddOrUpdate(id, _ => (now, null), (_, last) =>
        {
            var seconds = (now.ReadUtc - last.Usage.ReadUtc).TotalSeconds;
            // Two callers at nearly the same moment: too short a window for a meaningful rate.
            if (seconds < 0.5) return last with { Usage = last.Usage with { MemoryMb = now.MemoryMb } };
            var used = now.CpuNanoseconds >= last.Usage.CpuNanoseconds ? now.CpuNanoseconds - last.Usage.CpuNanoseconds : 0;
            return (now, used / 1e9 / seconds);
        });
    }

    private static RunnerException NotFound() => new("not_found", "فضای کار پیدا نشد.");

    private async Task<T> LockedAsync<T>(string username, Func<Task<T>> action, CancellationToken ct)
    {
        var gate = _perUser.GetOrAdd(username, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            return await action();
        }
        finally
        {
            gate.Release();
        }
    }
}
