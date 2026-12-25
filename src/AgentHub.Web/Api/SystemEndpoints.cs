using AgentHub.Core;
using AgentHub.Core.Data;
using AgentHub.Core.Limits;
using AgentHub.Web.Gateway;
using AgentHub.Web.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace AgentHub.Web.Api;

/// <summary>Settings, host status and the audit log.</summary>
public static class SystemEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/settings", (ISettingsStore settings) => settings.Current);

        api.MapPut("/settings", async (HubSettings body, HttpContext ctx, HubDbContext db, ISettingsStore settings, HubChanges changes, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(body.TimeZone) || !TimeZoneInfo.TryFindSystemTimeZoneById(body.TimeZone, out _))
                throw ApiException.Invalid("invalid_timezone", "این منطقهٔ زمانی شناخته نشد. نمونهٔ درست: Asia/Tehran");
            if (body.MonthCalendar is not ("gregorian" or "jalali"))
                throw ApiException.Invalid("invalid_calendar", "تقویم ماه باید میلادی یا شمسی باشد.");
            Check.Defined(body.WeekStart, "شروع هفته");
            Check.Range(body.IdleStopMinutes, 0, 10_080, "زمان بیکاری (دقیقه)");
            Check.Range(body.MaxRunningWorkspaces, 0, 1000, "تعداد فضای کاری روشن");
            Check.Range(body.GlobalMaxConcurrentRequests, 0, 10_000, "تعداد درخواست هم‌زمان");
            Check.Range(body.QueueWaitSeconds, 0, 600, "زمان انتظار در صف (ثانیه)");
            await settings.SaveAsync(body, ct);
            db.AddAudit(ctx, "settings.update", $"timeZone={body.TimeZone} month={body.MonthCalendar} weekStart={body.WeekStart} idleStop={body.IdleStopMinutes} " +
                $"maxRunning={body.MaxRunningWorkspaces} globalConcurrent={body.GlobalMaxConcurrentRequests} queueWait={body.QueueWaitSeconds}");
            await db.SaveChangesAsync(CancellationToken.None);
            await changes.PublishAsync();
            return settings.Current;
        });

        api.MapGet("/host", async (WorkspaceService workspaces, GatewayMetrics metrics, CancellationToken ct) =>
        {
            var host = await workspaces.HostAsync(ct);
            var list = await workspaces.ListAsync(ct);
            return new
            {
                host.CpuCount, host.CpuPercent, host.MemoryTotalMb, host.MemoryAvailableMb, host.DiskTotalGb, host.DiskFreeGb,
                Running = list?.Values.Count(WorkspaceService.IsUp) ?? 0, metrics.QueueLength, metrics.InFlight
            };
        });

        api.MapGet("/audit", async (int? take, long? before, HubDbContext db, CancellationToken ct) =>
        {
            var rows = await db.Audit.AsNoTracking().Where(a => before == null || a.Id < before)
                .OrderByDescending(a => a.Id).Take(Math.Clamp(take ?? 100, 1, 500)).ToListAsync(ct);
            var names = await db.Users.Select(u => new { u.Id, u.Username }).ToDictionaryAsync(u => u.Id, u => u.Username, ct);
            var retired = await db.RetiredAsync(Retired.UserPrefix, ct);
            return rows.Select(a => new
            {
                a.Id, a.AtUtc, a.ActorUserId, a.Action, a.Detail, a.Ip,
                ActorUsername = a.ActorUserId is { } id ? names.GetValueOrDefault(id) ?? retired.GetValueOrDefault(id)?.Name : null
            }).ToList();
        });
    }
}
