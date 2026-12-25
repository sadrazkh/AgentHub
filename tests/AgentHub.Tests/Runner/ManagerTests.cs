extern alias runner;

using System.Net;
using System.Net.Http.Json;
using AgentHub.Core.Workspaces;
using Docker.DotNet.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using runner::AgentHub.Runner;

namespace AgentHub.Tests.Runner;

public class ManagerTests
{
    private static readonly WorkspaceSpec Spec = new(20001, 2, 3072, "key-one", "http://hub:8080/gw", false);
    private readonly FakeDocker _docker = new();
    private readonly FakeHost _host = new();
    private readonly FakeHomes _homes = new();
    private readonly RunnerOptions _options = new() { Token = "test-token", HostWorkspacesDir = "/srv/data/workspaces" };

    private WorkspaceManager Manager(HomeSizes? sizes = null) => new(_docker, _host, _homes,
        sizes ?? new HomeSizes(_options, new FakeMeter(), TimeProvider.System, NullLogger<HomeSizes>.Instance), _options, NullLogger<WorkspaceManager>.Instance);
    private static CancellationToken None => CancellationToken.None;

    [Fact]
    public async Task First_start_builds_home_network_and_container()
    {
        var status = await Manager().EnsureAsync("sara", Spec, None);

        Assert.Equal("starting", status.State);
        Assert.Equal(["sara:20001"], _homes.Created);
        Assert.Equal("10.213.0.0/28", _docker.Networks["ah-net-sara"]);
        Assert.Contains("ah-net-sara", _docker.HubNetworks);
        Assert.Equal(["/var/lib", "/home/dev"], _docker.Copied.Select(c => c.Folder));
        Assert.All(_docker.Copied, c => Assert.False(c.WhileRunning));
    }

    [Fact]
    public async Task Same_spec_keeps_the_running_container_even_after_a_runner_restart()
    {
        await Manager().EnsureAsync("sara", Spec, None);
        var id = _docker.Containers.Single().Id;
        _docker.Containers.Single().Health = "healthy";

        var status = await Manager().EnsureAsync("sara", Spec, None); // a new manager knows nothing but Docker

        Assert.Equal("running", status.State);
        Assert.Equal(id, _docker.Containers.Single().Id);
        Assert.Equal(1, _docker.Starts);
    }

    [Fact]
    public async Task Stopped_container_with_the_same_spec_is_started_again_with_its_key_rewritten()
    {
        var manager = Manager();
        await manager.EnsureAsync("sara", Spec, None);
        await manager.StopAsync("sara", None);
        Assert.Equal("stopped", (await manager.GetAsync("sara", None)).State);
        _docker.Copied.Clear();

        await manager.EnsureAsync("sara", Spec, None);

        Assert.Equal(1, _docker.Creates);
        Assert.Contains(_docker.Copied, c => c.Folder == "/home/dev");
    }

    [Fact]
    public async Task Changed_spec_replaces_the_container_and_keeps_the_network()
    {
        var manager = Manager();
        await manager.EnsureAsync("sara", Spec, None);
        await manager.EnsureAsync("sara", Spec with { DeviceKey = "key-two" }, None);

        Assert.Equal(2, _docker.Creates);
        Assert.Single(_docker.Containers);
        Assert.Single(_docker.Networks);
    }

    [Fact]
    public async Task Full_host_is_refused_before_anything_changes()
    {
        var manager = Manager();
        await manager.EnsureAsync("sara", Spec, None);
        _host.AvailableMb = 4000;

        Assert.Equal("host_full", (await Assert.ThrowsAsync<RunnerException>(() => manager.EnsureAsync("ali", Spec, None))).Code);
        Assert.Equal("host_full", (await Assert.ThrowsAsync<RunnerException>(() => manager.EnsureAsync("sara", Spec with { MemoryMb = 8192 }, None))).Code);
        Assert.True(_docker.Containers.Single().Running); // the old one was not removed
        Assert.False(_docker.Networks.ContainsKey("ah-net-ali"));
    }

    [Fact]
    public async Task Subnet_taken_outside_docker_falls_through_to_the_next()
    {
        _docker.Colliding.Add("10.213.0.0/28");
        await Manager().EnsureAsync("sara", Spec, None);
        Assert.Equal("10.213.0.16/28", _docker.Networks["ah-net-sara"]);
    }

    [Fact]
    public async Task Missing_image_or_hub_is_reported()
    {
        _docker.ImageId = null;
        Assert.Equal("docker_error", (await Assert.ThrowsAsync<RunnerException>(() => Manager().EnsureAsync("sara", Spec, None))).Code);
        _docker.ImageId = "sha256:a";
        _docker.HubExists = false;
        Assert.Equal("docker_error", (await Assert.ThrowsAsync<RunnerException>(() => Manager().EnsureAsync("sara", Spec, None))).Code);
    }

    [Fact]
    public async Task Remove_takes_container_and_network_and_can_be_repeated()
    {
        var manager = Manager();
        await manager.EnsureAsync("sara", Spec, None);
        await manager.RemoveAsync("sara", None);
        await manager.RemoveAsync("sara", None);
        Assert.Empty(_docker.Containers);
        Assert.Empty(_docker.Networks);
        Assert.Empty(_docker.HubNetworks);
        Assert.Equal("missing", (await manager.GetAsync("sara", None)).State);
    }

    [Fact]
    public async Task Recreated_hub_is_attached_to_running_workspaces_again()
    {
        var manager = Manager();
        await manager.EnsureAsync("sara", Spec, None);
        await manager.EnsureAsync("ali", Spec, None);
        await manager.StopAsync("ali", None);
        _docker.HubNetworks.Clear();

        await manager.ReattachHubAsync(None);

        Assert.Equal(["ah-net-sara"], _docker.HubNetworks);
    }

    [Fact]
    public async Task Cpu_is_a_share_of_the_workspace_limit_between_two_reads()
    {
        var manager = Manager();
        await manager.EnsureAsync("sara", Spec, None);
        var c = _docker.Containers.Single();
        c.Usage = new ContainerUsage(DateTime.UnixEpoch, 0, 500);
        var other = Manager();
        Assert.Null((await other.GetAsync("sara", None)).CpuPercent);
        c.Usage = new ContainerUsage(DateTime.UnixEpoch.AddSeconds(10), 10_000_000_000, 600); // one core of two
        var status = await other.GetAsync("sara", None);
        Assert.Equal((50, 600), (status.CpuPercent, status.MemoryUsedMb));
    }

    [Fact]
    public async Task Status_carries_the_last_measured_size_and_a_stop_plans_a_new_one()
    {
        using var data = new TempWorkspaces("sara");
        var (meter, clock) = (new FakeMeter(), new ManualClock());
        var sizes = new HomeSizes(new RunnerOptions { WorkspacesDir = data.Path }, meter, clock, NullLogger<HomeSizes>.Instance);
        var manager = Manager(sizes);
        await manager.EnsureAsync("sara", Spec, None);
        Assert.Null((await manager.GetAsync("sara", None)).DiskUsedMb);

        clock.Now += HomeSizes.Settle;
        await sizes.MeasureDueAsync(None);
        Assert.Equal(100, (await manager.GetAsync("sara", None)).DiskUsedMb);
        Assert.Equal(100, (await manager.ListAsync(None)).Single().DiskUsedMb);
        Assert.Single(meter.Measured); // the status calls above measured nothing

        await manager.StopAsync("sara", None);
        clock.Now += HomeSizes.Settle;
        await sizes.MeasureDueAsync(None);
        Assert.Equal(2, meter.Measured.Count);
        Assert.Equal("stopped", (await manager.GetAsync("sara", None)).State);
        await manager.RemoveAsync("sara", None);
        Assert.Equal(100, (await manager.GetAsync("sara", None)).DiskUsedMb); // the files are still there
    }

    [Fact]
    public async Task Pairing_runs_t3_in_the_container()
    {
        var manager = Manager();
        var request = new PairingRequest("https://code.example.com");
        Assert.Equal("not_found", (await Assert.ThrowsAsync<RunnerException>(() => manager.PairAsync("sara", request, None))).Code);
        await manager.EnsureAsync("sara", Spec, None);
        Assert.Equal("not_running", (await Assert.ThrowsAsync<RunnerException>(() => manager.PairAsync("sara", request, None))).Code);
        _docker.Containers.Single().Health = "healthy";

        _docker.Exec = new ExecResult(0, """{"pairUrl":"https://code.example.com/pair#token=T","expiresAt":"2026-12-25T10:00:00Z"}""", "");
        Assert.Equal("https://code.example.com/pair#token=T", (await manager.PairAsync("sara", request, None)).PairUrl);
        Assert.Equal(["t3", "auth", "pairing", "create", "--json", "--ttl", "5m", "--label", "agenthub",
            "--base-url", "https://code.example.com", "--base-dir", "/home/dev/.t3"], _docker.Command);

        _docker.Exec = new ExecResult(1, "", "database is locked");
        Assert.Equal("docker_error", (await Assert.ThrowsAsync<RunnerException>(() => manager.PairAsync("sara", request, None))).Code);
        Assert.Equal("invalid", (await Assert.ThrowsAsync<RunnerException>(() => manager.PairAsync("sara", new PairingRequest("--help"), None))).Code);
    }

    [Fact]
    public async Task Http_api_checks_token_and_name_and_maps_errors()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(Manager());
        builder.Services.AddSingleton<IHostProbe>(_host);
        await using var app = builder.Build();
        app.MapRunner(_options);
        await app.StartAsync();
        var http = app.GetTestClient();

        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/health")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/workspaces")).StatusCode);
        http.DefaultRequestHeaders.Add("X-Runner-Token", "wrong");
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/host")).StatusCode);
        http.DefaultRequestHeaders.Remove("X-Runner-Token");
        http.DefaultRequestHeaders.Add("X-Runner-Token", "test-token");

        await AssertError(await http.GetAsync("/workspaces/Sara"), HttpStatusCode.BadRequest, "invalid");
        await AssertError(await http.DeleteAsync("/workspaces/a%2F..%2Fb"), HttpStatusCode.BadRequest, "invalid");
        await AssertError(await http.PutAsJsonAsync("/workspaces/sara", Spec with { LinuxUid = 0 }), HttpStatusCode.BadRequest, "invalid");
        await AssertError(await http.PostAsync("/workspaces/sara/stop", null), HttpStatusCode.NotFound, "not_found");
        Assert.Equal("missing", (await http.GetFromJsonAsync<WorkspaceStatus>("/workspaces/sara"))!.State);

        var put = await http.PutAsJsonAsync("/workspaces/sara", Spec);
        Assert.Equal("starting", (await put.Content.ReadFromJsonAsync<WorkspaceStatus>())!.State);
        await AssertError(await http.PostAsJsonAsync("/workspaces/sara/pairing", new PairingRequest("https://x.example")), HttpStatusCode.Conflict, "not_running");
        Assert.Single((await http.GetFromJsonAsync<WorkspaceStatus[]>("/workspaces"))!);
        Assert.Equal(8, (await http.GetFromJsonAsync<HostStatus>("/host"))!.CpuCount);
        Assert.Equal(HttpStatusCode.NoContent, (await http.PostAsync("/workspaces/sara/stop", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await http.DeleteAsync("/workspaces/sara")).StatusCode);

        _docker.Broken = true;
        await AssertError(await http.GetAsync("/workspaces"), HttpStatusCode.BadGateway, "docker_error");
    }

    private static async Task AssertError(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal(code, (await response.Content.ReadFromJsonAsync<RunnerError>())!.Code);
    }

    private sealed class FakeHost : IHostProbe
    {
        public int AvailableMb { get; set; } = 14000;
        public int CpuCount => 8;
        public int MemoryAvailableMb() => AvailableMb;
        public Task<HostStatus> ReadAsync(CancellationToken ct) => Task.FromResult(new HostStatus(8, 5, 16000, AvailableMb, 200, 100));
    }

    private sealed class FakeHomes : IHomeStore
    {
        public List<string> Created { get; } = [];
        public void Ensure(string username, int uid) => Created.Add($"{username}:{uid}");
    }

    private sealed class FakeContainer
    {
        public required string Id { get; init; }
        public required CreateContainerParameters Parameters { get; init; }
        public bool Running { get; set; }
        public string Health { get; set; } = "starting";
        public ContainerUsage Usage { get; set; } = new(DateTime.UnixEpoch, 0, 400);

        public ContainerInfo Info() => new(Id, Parameters.Labels![WorkspaceContainer.WorkspaceLabel], Parameters.Labels[WorkspaceContainer.HashLabel],
            Running ? "running" : "exited", Running ? Health : null, DateTime.UnixEpoch, Parameters.HostConfig!.NanoCPUs / 1e9, (int)(Parameters.HostConfig.Memory >> 20));
    }

    private sealed class FakeDocker : IDocker
    {
        public List<FakeContainer> Containers { get; } = [];
        public Dictionary<string, string> Networks { get; } = [];
        public HashSet<string> HubNetworks { get; } = [];
        public HashSet<string> Colliding { get; } = [];
        public List<(string Folder, bool WhileRunning)> Copied { get; } = [];
        public string? ImageId { get; set; } = "sha256:a";
        public bool HubExists { get; set; } = true;
        public bool Broken { get; set; }
        public int Creates { get; private set; }
        public int Starts { get; private set; }
        public ExecResult Exec { get; set; } = new(0, "", "");
        public IReadOnlyList<string> Command { get; private set; } = [];

        private FakeContainer Get(string id) => Containers.Single(c => c.Id == id);

        public Task<IReadOnlyList<ContainerInfo>> ListWorkspacesAsync(CancellationToken ct) => Broken
            ? throw new HttpRequestException("socket closed")
            : Task.FromResult<IReadOnlyList<ContainerInfo>>(Containers.Select(c => c.Info()).ToList());

        public Task<ContainerInfo?> FindWorkspaceAsync(string username, CancellationToken ct) =>
            Task.FromResult(Containers.Select(c => c.Info()).SingleOrDefault(c => c.Username == username));

        public Task<string?> ImageIdAsync(string image, CancellationToken ct) => Task.FromResult(ImageId);

        public Task<string> CreateAsync(CreateContainerParameters parameters, CancellationToken ct)
        {
            Assert.True(Networks.ContainsKey(parameters.HostConfig!.NetworkMode!));
            Assert.DoesNotContain(Containers, c => c.Parameters.Name == parameters.Name);
            var id = $"c{++Creates}";
            Containers.Add(new FakeContainer { Id = id, Parameters = parameters });
            return Task.FromResult(id);
        }

        public Task CopyIntoAsync(string containerId, string folder, Stream tar, CancellationToken ct)
        {
            Copied.Add((folder, Get(containerId).Running));
            return Task.CompletedTask;
        }

        public Task StartAsync(string containerId, CancellationToken ct)
        {
            Starts++;
            Get(containerId).Running = true;
            return Task.CompletedTask;
        }

        public Task StopAsync(string containerId, TimeSpan timeout, CancellationToken ct)
        {
            Get(containerId).Running = false;
            return Task.CompletedTask;
        }

        public Task RemoveAsync(string containerId, CancellationToken ct)
        {
            Containers.Remove(Get(containerId));
            return Task.CompletedTask;
        }

        public Task<ContainerUsage> UsageAsync(string containerId, CancellationToken ct) => Task.FromResult(Get(containerId).Usage);

        public Task<ExecResult> ExecAsync(string containerId, IReadOnlyList<string> command, CancellationToken ct)
        {
            Command = command;
            return Task.FromResult(Exec);
        }

        public Task<IReadOnlyList<NetworkInfo>> ListNetworksAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<NetworkInfo>>(Networks.Select(n => new NetworkInfo(n.Key, [n.Value])).ToList());

        public Task<bool> TryCreateNetworkAsync(string name, string subnet, CancellationToken ct) =>
            Task.FromResult(!Colliding.Contains(subnet) && Networks.TryAdd(name, subnet));

        public Task RemoveNetworkAsync(string name, CancellationToken ct)
        {
            Networks.Remove(name);
            return Task.CompletedTask;
        }

        public Task<IReadOnlySet<string>?> NetworksOfAsync(string container, CancellationToken ct) =>
            Task.FromResult<IReadOnlySet<string>?>(HubExists ? HubNetworks.ToHashSet() : null);

        public Task ConnectAsync(string network, string container, string alias, CancellationToken ct)
        {
            Assert.Equal(("agenthub-hub", "hub"), (container, alias));
            HubNetworks.Add(network);
            return Task.CompletedTask;
        }

        public Task DisconnectAsync(string network, string container, CancellationToken ct)
        {
            HubNetworks.Remove(network);
            return Task.CompletedTask;
        }
    }
}
