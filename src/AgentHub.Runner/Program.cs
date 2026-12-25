using AgentHub.Runner;
using Docker.DotNet;

var builder = WebApplication.CreateBuilder(args);
var options = builder.Configuration.GetSection(RunnerOptions.Section).Get<RunnerOptions>() ?? new RunnerOptions();
if (options.Token.Length < 32) throw new InvalidOperationException("Runner__Token must be set and at least 32 characters long.");
if (!options.HostWorkspacesDir.StartsWith('/')) throw new InvalidOperationException("Runner__HostWorkspacesDir must be the absolute host path of DATA/workspaces.");
_ = SubnetAllocator.Free(options.SubnetPool, options.SubnetPrefix, []).First();

builder.Services.AddSingleton(options);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<IDockerClient>(_ => new DockerClientBuilder().WithEndpoint(new Uri(options.DockerEndpoint)).Build());
builder.Services.AddSingleton<IDocker, DockerAdapter>();
builder.Services.AddSingleton<IHostProbe, HostProbe>();
builder.Services.AddSingleton<IHomeStore, HomeStore>();
builder.Services.AddSingleton<IHomeMeter, DiskUsage>();
builder.Services.AddSingleton<HomeSizes>();
builder.Services.AddSingleton<WorkspaceManager>();
builder.Services.AddHostedService<HubNetworkKeeper>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<HomeSizes>());

var app = builder.Build();
app.MapRunner(options);
app.Run();
