using AgentHub.Core;
using AgentHub.Core.Data;
using AgentHub.Core.Security;
using AgentHub.Web.Api;
using AgentHub.Web.Auth;
using AgentHub.Web.Gateway;
using AgentHub.Web.Proxy;
using AgentHub.Web.Workspaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);
builder.Services.Configure<HubOptions>(builder.Configuration.GetSection(HubOptions.Section));
builder.Services.AddSingleton(sp => new SecretBox(sp.GetRequiredService<IOptions<HubOptions>>().Value.MasterKey));
builder.Services.AddDbContextFactory<HubDbContext>((sp, o) =>
    o.UseSqlite($"Data Source={sp.GetRequiredService<IOptions<HubOptions>>().Value.DatabasePath}"));

builder.Services.AddHubAuth(builder.Configuration); // Auth/
builder.Services.AddHubApi();                       // Api/ (settings store, admin services)
builder.Services.AddHubGateway();                   // Gateway/ (limits, pricing, upstream calls)
builder.Services.AddHubWorkspaces();                // Workspaces/ (runner client, idle stopper)
builder.Services.AddHubProxy();                     // Proxy/ (work host)

var app = builder.Build();
await app.InitialiseDatabaseAsync();                // Api/: migrate, WAL, seed admin + prices

app.UseHubProxy();    // must be first: owns every request whose Host is WorkHost
app.UseHubAuth();
app.MapHubGateway();  // /gw/**
app.MapHubApi();      // /api/** and the SPA
app.Run();

public partial class Program;
