using System.Collections.Concurrent;
using AgentHub.Core;
using AgentHub.Core.Data;
using AgentHub.Core.Limits;
using AgentHub.Core.Security;
using AgentHub.Core.Workspaces;
using AgentHub.Web.Api;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AgentHub.Web.Workspaces;

public sealed record WorkspaceInfo(bool Enabled, string State, DateTime? StartedAtUtc, double? CpuPercent, int? MemoryUsedMb, int? DiskUsedMb, double CpuLimit, int MemoryMb);

/// <summary>Starts and stops workspaces: one action at a time per user, within the hub's cap.</summary>
public sealed class WorkspaceService(IRunnerClient runner, IDbContextFactory<HubDbContext> dbs, SecretBox box, ISettingsStore settings,
    IOptions<HubOptions> hub, ILogger<WorkspaceService> log)
{
    private static readonly long CacheMs = 3_000, FailureCacheMs = 10_000;

    private readonly ConcurrentDictionary<int, SemaphoreSlim> _userLocks = new();
    private readonly ConcurrentDictionary<int, Lazy<Task<WorkspaceStatus>>> _backgroundStarts = new();
    private readonly ConcurrentDictionary<string, bool> _starting = new();
    private readonly SemaphoreSlim _capLock = new(1, 1), _listLock = new(1, 1), _hostLock = new(1, 1);
    private volatile Listing? _listing;
    private int _changes;
    private (HostStatus? Status, RunnerException? Error, long Until) _host;

    /// <param name="Changes">Value of _changes before the runner was asked: a workspace that started or stopped since then may be listed with its old state.</param>
    private sealed record Listing(IReadOnlyDictionary<string, WorkspaceStatus>? ByName, long Until, int Changes);

    public static bool IsUp(WorkspaceStatus s) => s.State is "running" or "starting";

    /// <summary>"unknown" when the runner does not answer.</summary>
    public static string StateOf(IReadOnlyDictionary<string, WorkspaceStatus>? list, string username) =>
        list is null ? "unknown" : list.TryGetValue(username, out var s) ? s.State : "missing";

    public static ApiException NoWorkspace() => new(403, "workspace_disabled", "برای شما فضای کاری فعال نشده است. از مدیر بخواهید فعالش کند.");

    /// <summary>All workspaces, at most 3 seconds old. Null when the runner does not answer, so panel pages still open.</summary>
    public async Task<IReadOnlyDictionary<string, WorkspaceStatus>?> ListAsync(CancellationToken ct)
    {
        if (_listing is { } hit && IsFresh(hit)) return hit.ByName;
        await _listLock.WaitAsync(ct);
        try
        {
            if (_listing is { } fresh && IsFresh(fresh)) return fresh.ByName;
            var changes = Volatile.Read(ref _changes);
            try
            {
                var list = (await runner.ListAsync(ct)).ToDictionary(s => s.Username);
                _listing = new Listing(list, Environment.TickCount64 + CacheMs, changes);
            }
            catch (RunnerException e)
            {
                log.LogWarning("The runner did not list workspaces: {Code}", e.Code);
                _listing = new Listing(null, Environment.TickCount64 + FailureCacheMs, changes);
            }
            return _listing.ByName;
        }
        finally { _listLock.Release(); }
    }

    private bool IsFresh(Listing l) => l.Until > Environment.TickCount64 && l.Changes == Volatile.Read(ref _changes);

    public async Task<HostStatus> HostAsync(CancellationToken ct)
    {
        await _hostLock.WaitAsync(ct);
        try
        {
            if (_host.Until <= Environment.TickCount64)
                try { _host = (await runner.HostAsync(ct), null, Environment.TickCount64 + CacheMs); }
                catch (RunnerException e) { _host = (null, e, Environment.TickCount64 + FailureCacheMs); }
            return _host.Status ?? throw new RunnerException(_host.Error!.Code, _host.Error.Message);
        }
        finally { _hostLock.Release(); }
    }

    public async Task<WorkspaceInfo> InfoAsync(int userId, CancellationToken ct)
    {
        await using var db = await dbs.CreateDbContextAsync(ct);
        var row = await db.Workspaces.Where(w => w.UserId == userId)
            .Select(w => new { w.User.Username, w.Enabled, w.CpuLimit, w.MemoryMb }).SingleOrDefaultAsync(ct);
        if (row is null) return new WorkspaceInfo(false, "missing", null, null, null, null, 0, 0);
        var list = await ListAsync(ct);
        var status = list?.GetValueOrDefault(row.Username);
        return new WorkspaceInfo(row.Enabled, StateOf(list, row.Username), status?.StartedAtUtc, status?.CpuPercent, status?.MemoryUsedMb,
            status?.DiskUsedMb, row.CpuLimit, row.MemoryMb);
    }

    /// <summary>Starts the workspace, or returns at once if it is up. Runs to the end even if the caller leaves.</summary>
    public Task<WorkspaceStatus> StartAsync(int userId) => ExclusiveAsync(userId, async () =>
    {
        var (username, spec) = await SpecAsync(userId);
        var current = await runner.GetAsync(username, CancellationToken.None);
        if (IsUp(current)) return current;

        await ReserveAsync(username);
        try
        {
            var status = await runner.EnsureAsync(username, spec, CancellationToken.None);
            await using var db = await dbs.CreateDbContextAsync();
            var now = DateTime.UtcNow;
            await db.Workspaces.Where(w => w.UserId == userId).ExecuteUpdateAsync(s => s.SetProperty(w => w.LastActivityUtc, now));
            return status;
        }
        finally { _starting.TryRemove(username, out _); }
    });

    /// <summary>
    /// For the waiting page: the first call begins the start, later ones get the same task. A finished task is
    /// kept briefly so that a page refresh still sees why it failed.
    /// </summary>
    public Task<WorkspaceStatus> StartInBackground(int userId)
    {
        return _backgroundStarts.GetOrAdd(userId, id => new Lazy<Task<WorkspaceStatus>>(() =>
        {
            var task = Task.Run(() => StartAsync(id));
            _ = task.ContinueWith(async t =>
            {
                _ = t.Exception; // observed
                if (t.IsFaulted) await Task.Delay(TimeSpan.FromSeconds(10));
                _backgroundStarts.TryRemove(id, out _);
            }, TaskScheduler.Default);
            return task;
        })).Value;
    }

    /// <summary>Lets the person try again right after a failure was shown.</summary>
    public void ForgetFailedStart(int userId)
    {
        if (_backgroundStarts.TryGetValue(userId, out var start) && start.Value.IsFaulted) _backgroundStarts.TryRemove(new(userId, start));
    }

    /// <param name="onlyIf">Checked again under the lock, just before stopping.</param>
    public Task<bool> StopAsync(int userId, Func<bool>? onlyIf = null) => ExclusiveAsync(userId, async () =>
    {
        if (onlyIf is not null && !onlyIf()) return false;
        await using var db = await dbs.CreateDbContextAsync();
        var username = await db.Workspaces.Where(w => w.UserId == userId).Select(w => w.User.Username).SingleOrDefaultAsync();
        if (username is null) return false;
        await runner.StopAsync(username, CancellationToken.None);
        return true;
    });

    /// <summary>After a change that is already saved: a runner problem is logged, not reported as a failed change.</summary>
    public async Task TryStopAsync(int userId)
    {
        try { await StopAsync(userId); }
        catch (RunnerException e) { log.LogWarning("Could not stop the workspace of user {UserId}: {Code}", userId, e.Code); }
    }

    /// <summary>Applies the current spec (a new key) to a workspace that is running.</summary>
    public async Task TryRefreshAsync(int userId)
    {
        try
        {
            await ExclusiveAsync(userId, async () =>
            {
                var (username, spec) = await SpecAsync(userId);
                if (IsUp(await runner.GetAsync(username, CancellationToken.None))) await runner.EnsureAsync(username, spec, CancellationToken.None);
                return true;
            });
        }
        catch (ApiException) { } // disabled workspace: gets the new key at its next start
        catch (RunnerException e) { log.LogWarning("Could not refresh the workspace of user {UserId}: {Code}", userId, e.Code); }
    }

    public Task RemoveAsync(int userId, string username) => ExclusiveAsync(userId, async () =>
    {
        await runner.RemoveAsync(username, CancellationToken.None);
        return true;
    });

    private async Task<T> ExclusiveAsync<T>(int userId, Func<Task<T>> action)
    {
        var gate = _userLocks.GetOrAdd(userId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();
        try { return await action(); }
        finally
        {
            Interlocked.Increment(ref _changes);
            gate.Release();
        }
    }

    private async Task<(string Username, WorkspaceSpec Spec)> SpecAsync(int userId)
    {
        await using var db = await dbs.CreateDbContextAsync();
        var user = await db.Users.AsNoTracking().Include(u => u.Workspace)
            .Include(u => u.Devices.Where(d => d.Kind == DeviceKind.Workspace)).SingleOrDefaultAsync(u => u.Id == userId);
        if (user is not { IsActive: true, Workspace: { Enabled: true } w } || user.Devices is not [{ KeyEncrypted: { } key } device, ..])
            throw NoWorkspace();
        return (user.Username, new WorkspaceSpec(w.LinuxUid, w.CpuLimit, w.MemoryMb, box.Decrypt(key), hub.Value.InternalGatewayUrl, device.AllowOwnSubscription));
    }

    /// <summary>Counts running workspaces plus the ones being started right now, so parallel starts cannot pass the cap.</summary>
    private async Task ReserveAsync(string username)
    {
        await _capLock.WaitAsync();
        try
        {
            var max = settings.Current.MaxRunningWorkspaces;
            if (max > 0)
            {
                var up = _starting.Keys.ToHashSet(); // before the list: a start that ends in between is then in one of the two
                up.UnionWith((await runner.ListAsync(CancellationToken.None)).Where(IsUp).Select(s => s.Username));
                up.Remove(username);
                if (up.Count >= max)
                    throw ApiException.Conflict("too_many_running", $"الان {max} فضای کاری روشن است و به سقف رسیده‌ایم. وقتی یکی خاموش شود دوباره تلاش کنید.");
            }
            _starting[username] = true;
        }
        finally { _capLock.Release(); }
    }
}
