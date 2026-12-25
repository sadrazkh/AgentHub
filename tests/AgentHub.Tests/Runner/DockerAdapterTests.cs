extern alias runner;

using System.Text.Json;
using AgentHub.Core.Workspaces;
using Docker.DotNet;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using runner::AgentHub.Runner;

namespace AgentHub.Tests.Runner;

/// <summary>The real client against a small stand-in for the Docker HTTP API: checks what goes over the wire.</summary>
public sealed class DockerAdapterTests : IAsyncLifetime
{
    private WebApplication _app = null!;
    private DockerAdapter _docker = null!;
    private readonly Dictionary<string, JsonElement> _bodies = [];
    private readonly List<string> _queries = [];

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _app = builder.Build();
        _app.Run(Answer);
        await _app.StartAsync();
        var address = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        _docker = new DockerAdapter(new DockerClientBuilder().WithEndpoint(new Uri(address)).Build());
    }

    public Task DisposeAsync() => _app.StopAsync();

    private async Task Answer(HttpContext http)
    {
        // The client may put an API version in front.
        var path = System.Text.RegularExpressions.Regex.Replace(http.Request.Path, @"^/v[\d.]+", "");
        _queries.Add(path + http.Request.QueryString);
        if (http.Request.ContentType?.StartsWith("application/json") == true && http.Request.ContentLength != 0)
            _bodies[path] = await JsonSerializer.DeserializeAsync<JsonElement>(http.Request.Body);

        var (status, json) = path switch
        {
            "/containers/json" => (200, """[{"Id":"c1","Names":["/ah-ws-sara"],"Labels":{"agenthub.workspace":"sara"},"State":"running"}]"""),
            "/containers/c1/json" or "/containers/ah-ws-sara/json" => (200, """
                {"Id":"c1","State":{"Status":"running","StartedAt":"2026-12-25T09:00:00.123456789Z","Health":{"Status":"healthy"}},
                 "Config":{"Labels":{"agenthub.workspace":"sara","agenthub.spec-hash":"abc"}},
                 "HostConfig":{"NanoCpus":1500000000,"Memory":3221225472},"NetworkSettings":{"Networks":{"ah-net-sara":{}}}}
                """),
            "/containers/c1/stats" => (200, """
                {"read":"2026-12-25T10:00:00.5Z","cpu_stats":{"cpu_usage":{"total_usage":5000000000},"online_cpus":4},
                 "memory_stats":{"usage":524288000,"limit":3221225472,"stats":{"inactive_file":104857600}}}
                """),
            "/containers/create" => (201, """{"Id":"c2","Warnings":[]}"""),
            "/networks/create" when _bodies[path].GetProperty("IPAM").GetProperty("Config")[0].GetProperty("Subnet").GetString() == "10.213.0.0/28"
                => (403, """{"message":"invalid pool request: Pool overlaps with other one on this address space"}"""),
            "/networks/create" => (201, """{"Id":"n1"}"""),
            "/networks" => (200, """[{"Name":"bridge","IPAM":{"Config":[{"Subnet":"172.17.0.0/16"}]}},{"Name":"host","IPAM":{"Config":null}}]"""),
            _ when path.EndsWith("/connect") => (200, ""),
            _ => (404, """{"message":"not found"}"""),
        };
        http.Response.StatusCode = status;
        http.Response.ContentType = "application/json";
        await http.Response.WriteAsync(json);
    }

    [Fact]
    public async Task Reads_state_usage_and_networks()
    {
        var c = Assert.Single(await _docker.ListWorkspacesAsync(default));
        Assert.Equal(("c1", "sara", "abc", "running", "healthy", 1.5, 3072), (c.Id, c.Username, c.SpecHash, c.State, c.Health, c.CpuLimit, c.MemoryLimitMb));
        Assert.Equal(new DateTime(2026, 12, 25, 9, 0, 0, DateTimeKind.Utc), c.StartedAtUtc!.Value, TimeSpan.FromSeconds(1));
        Assert.Contains(_queries, q => q.StartsWith("/containers/json") && Uri.UnescapeDataString(q).Contains("agenthub.workspace"));

        Assert.Equal(new ContainerUsage(new DateTime(2026, 12, 25, 10, 0, 0, 500, DateTimeKind.Utc), 5_000_000_000, 400), await _docker.UsageAsync("c1", default));
        Assert.Contains(_queries, q => q.Contains("/stats") && q.Contains("one-shot=") && q.Contains("stream="));

        Assert.Null(await _docker.FindWorkspaceAsync("ali", default));
        Assert.Null(await _docker.ImageIdAsync("missing", default));
        Assert.Null(await _docker.NetworksOfAsync("missing", default));
        Assert.Equal(["ah-net-sara"], (await _docker.NetworksOfAsync("c1", default))!);
        Assert.Equal(["172.17.0.0/16"], (await _docker.ListNetworksAsync(default)).SelectMany(n => n.Subnets));
        await _docker.RemoveNetworkAsync("missing", default);
    }

    [Fact]
    public async Task Sends_the_limits_docker_expects()
    {
        var spec = new WorkspaceSpec(20001, 1.5, 3072, "key", "http://hub:8080/gw", false);
        var options = new RunnerOptions { HostWorkspacesDir = "/srv/data/workspaces" };
        Assert.Equal("c2", await _docker.CreateAsync(WorkspaceContainer.Build("sara", spec, options, "sha256:a", 8), default));

        Assert.Contains("/containers/create?name=ah-ws-sara", _queries);
        var body = _bodies["/containers/create"];
        var host = body.GetProperty("HostConfig");
        Assert.Equal("20001:20001", body.GetProperty("User").GetString());
        Assert.Equal(15, body.GetProperty("StopTimeout").GetInt32());
        Assert.Equal(3221225472, host.GetProperty("Memory").GetInt64());
        Assert.Equal(1500000000, host.GetProperty("NanoCpus").GetInt64());
        Assert.Equal(1024, host.GetProperty("PidsLimit").GetInt64());
        Assert.Equal("no", host.GetProperty("RestartPolicy").GetProperty("Name").GetString());
        Assert.Equal("ALL", host.GetProperty("CapDrop")[0].GetString());
        Assert.True(host.GetProperty("Init").GetBoolean());
        Assert.Equal(500, host.GetProperty("OomScoreAdj").GetInt32());
        Assert.False(body.TryGetProperty("Healthcheck", out var health) && health.ValueKind != JsonValueKind.Null); // the image's own is used
    }

    [Fact]
    public async Task Overlapping_subnet_is_an_answer_not_an_error()
    {
        Assert.False(await _docker.TryCreateNetworkAsync("ah-net-sara", "10.213.0.0/28", default));
        Assert.True(await _docker.TryCreateNetworkAsync("ah-net-sara", "10.213.0.16/28", default));
        await _docker.ConnectAsync("ah-net-sara", "agenthub-hub", "hub", default);
        Assert.Equal("hub", _bodies["/networks/ah-net-sara/connect"].GetProperty("EndpointConfig").GetProperty("Aliases")[0].GetString());
    }
}
