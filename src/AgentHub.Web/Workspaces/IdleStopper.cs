using AgentHub.Core.Data;
using AgentHub.Core.Limits;
using AgentHub.Core.Workspaces;
using AgentHub.Web.Api;
using AgentHub.Web.Proxy;
using Microsoft.EntityFrameworkCore;

namespace AgentHub.Web.Workspaces;

/// <summary>Decides when a workspace is idle. Unknown CPU counts as busy: stopping someone's work is worse than waiting.</summary>
public sealed class IdleRules
{
    public const double QuietCpuPercent = 5;
    /// <summary>Consecutive quiet checks (one a minute), so a pause inside a build is not taken for its end.</summary>
    public const int QuietChecks = 10;

    /// <summary>A tab that is still open keeps the workspace, but not for ever: after this long without a model call or CPU use it is forgotten.</summary>
    public static readonly TimeSpan ForgottenTab = TimeSpan.FromHours(4);

    private readonly Dictionary<string, (DateTime BusyAt, DateTime OpenAt, int Quiet)> _seen = [];

    public bool ShouldStop(WorkspaceStatus status, DateTime now, int idleMinutes, int openConnections, DateTime? lastActivityUtc)
    {
        if (idleMinutes <= 0 || status.State != "running")
        {
            _seen.Remove(status.Username);
            return false;
        }
        // First sight counts as activity: after a hub restart nothing is known about the past.
        var (busyAt, openAt, quiet) = _seen.TryGetValue(status.Username, out var known) ? known : (now, now, 0);
        if (openConnections > 0) openAt = now;
        if (status.StartedAtUtc > busyAt) busyAt = status.StartedAtUtc.Value;
        if (lastActivityUtc > busyAt) busyAt = lastActivityUtc.Value;
        quiet = status.CpuPercent < QuietCpuPercent ? quiet + 1 : 0;
        _seen[status.Username] = (busyAt, openAt, quiet);
        var idle = TimeSpan.FromMinutes(idleMinutes);
        if (openConnections == 0) return quiet >= QuietChecks && now - (openAt > busyAt ? openAt : busyAt) >= idle;
        return quiet >= ForgottenTab.TotalMinutes && now - busyAt >= (idle > ForgottenTab ? idle : ForgottenTab);
    }

    public void KeepOnly(IEnumerable<string> usernames)
    {
        foreach (var gone in _seen.Keys.Except(usernames).ToList()) _seen.Remove(gone);
    }
}

public sealed class IdleStopper(IRunnerClient runner, WorkspaceService workspaces, OpenConnections connections, IActivityTracker activity,
    ISettingsStore settings, IDbContextFactory<HubDbContext> dbs, TimeProvider time, ILogger<IdleStopper> log) : BackgroundService
{
    private readonly IdleRules _rules = new();

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        while (await timer.WaitForNextTickAsync(ct))
        {
            try { await CheckAsync(ct); }
            catch (RunnerException e) { log.LogWarning("Idle check skipped: {Code}", e.Code); }
            catch (Exception e) when (!ct.IsCancellationRequested) { log.LogError(e, "Idle check failed"); }
        }
    }

    public async Task CheckAsync(CancellationToken ct)
    {
        var minutes = settings.Current.IdleStopMinutes;
        if (minutes <= 0) return;
        var list = await runner.ListAsync(ct);
        _rules.KeepOnly(list.Select(s => s.Username));
        var names = list.Where(WorkspaceService.IsUp).Select(s => s.Username).ToList();
        if (names.Count == 0) return;

        await using var db = await dbs.CreateDbContextAsync(ct);
        var ids = await db.Users.Where(u => names.Contains(u.Username)).ToDictionaryAsync(u => u.Username, u => u.Id, ct);
        foreach (var status in list)
        {
            if (!ids.TryGetValue(status.Username, out var id)) continue;
            var (last, open) = (activity.LastActivityUtc(id), connections.Count(id));
            if (!_rules.ShouldStop(status, time.GetUtcNow().UtcDateTime, minutes, open, last)) continue;
            if (!await workspaces.StopAsync(id, () => connections.Count(id) <= open && activity.LastActivityUtc(id) == last)) continue;
            log.LogInformation("Stopped idle workspace {Username}", status.Username);
            db.AddAudit(null, "workspace.idle_stop", $"username={status.Username}", actorId: null);
            await db.SaveChangesAsync(ct);
        }
    }
}
