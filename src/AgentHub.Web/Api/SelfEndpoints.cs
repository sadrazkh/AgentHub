using AgentHub.Core.Data;
using AgentHub.Core.Limits;
using AgentHub.Web.Auth;
using AgentHub.Web.Proxy;
using AgentHub.Web.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace AgentHub.Web.Api;

/// <summary>What a signed-in person can do for themselves. The user id always comes from the session.</summary>
public static class SelfEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        var self = api.MapGroup("").WithMetadata(ApiAccess.Self);

        self.MapGet("/my/limits", (HttpContext ctx, ILimitService limits) => limits.StatesFor(ctx.Me().Id));

        self.MapGet("/my/usage", async (string? from, string? to, HttpContext ctx, UsageReports reports, CancellationToken ct) =>
        {
            var report = await reports.BuildAsync(reports.Filter(from, to) with { UserId = ctx.Me().Id }, ct);
            return report with { ByConnection = [] }; // the organisation's connections are not the employee's business
        });

        self.MapGet("/my/devices", async (HttpContext ctx, HubDbContext db, CancellationToken ct) =>
        {
            var id = ctx.Me().Id;
            return await db.Devices.Where(d => d.UserId == id).OrderBy(d => d.Id).Select(DeviceEndpoints.ToDto).ToListAsync(ct);
        });

        self.MapGet("/workspace", (HttpContext ctx, WorkspaceService workspaces, CancellationToken ct) =>
            workspaces.InfoAsync(ctx.Me().Id, ct));

        self.MapPost("/workspace/start", async (HttpContext ctx, WorkspaceService workspaces, CancellationToken ct) =>
        {
            await workspaces.StartAsync(ctx.Me().Id);
            return await workspaces.InfoAsync(ctx.Me().Id, ct);
        });

        self.MapPost("/workspace/stop", async (HttpContext ctx, WorkspaceService workspaces, CancellationToken ct) =>
        {
            await workspaces.StopAsync(ctx.Me().Id);
            return await workspaces.InfoAsync(ctx.Me().Id, ct);
        });

        // state: the value the work host put in this browser; without it the answer is where to get one.
        self.MapPost("/workspace/open", (string? state, HttpContext ctx, WorkTickets tickets, HubHosts hosts) =>
        {
            if (!ctx.Me().HasWorkspace) throw WorkspaceService.NoWorkspace();
            if (state is null) return new { url = hosts.WorkOrigin + "/__hub/start" };
            if (!WorkTickets.IsState(state)) throw ApiException.Invalid("invalid_state", "این پیوند درست نیست. فضای کاری را از پنل باز کنید.");
            return new { url = $"{hosts.WorkOrigin}/__hub/enter?ticket={tickets.Issue(ctx.Session(), state)}" };
        });
    }
}
