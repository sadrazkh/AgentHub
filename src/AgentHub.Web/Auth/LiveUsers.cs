using System.Collections.Concurrent;
using AgentHub.Core.Data;
using Microsoft.EntityFrameworkCore;

namespace AgentHub.Web.Auth;

/// <summary>The user as the database sees them now, not as they were at sign-in.</summary>
public sealed record LiveUser(int Id, string Username, string DisplayName, UserRole Role, bool IsActive,
    bool MustChangePassword, string SecurityStamp, bool HasWorkspace);

/// <summary>What a cookie (panel or work host) proves. SessionId ties both cookies to one sign-in.</summary>
public sealed record HubSession(int UserId, string Stamp, string SessionId);

/// <summary>Short-lived cache, so every request can check the live user without a query each time.</summary>
public sealed class LiveUsers(IDbContextFactory<HubDbContext> dbs)
{
    public static readonly TimeSpan SessionLifetime = TimeSpan.FromDays(7);
    private static readonly long CacheMs = 5_000;

    private readonly ConcurrentDictionary<int, (LiveUser? User, long Until)> _users = new();
    private readonly ConcurrentDictionary<string, DateTime> _signedOut = new();

    public async ValueTask<LiveUser?> GetAsync(int id, CancellationToken ct = default)
    {
        if (_users.TryGetValue(id, out var hit) && hit.Until > Environment.TickCount64) return hit.User;
        await using var db = await dbs.CreateDbContextAsync(ct);
        var user = await db.Users.Where(u => u.Id == id).Select(u => new LiveUser(u.Id, u.Username, u.DisplayName, u.Role,
            u.IsActive, u.MustChangePassword, u.SecurityStamp, u.Workspace != null && u.Workspace.Enabled)).SingleOrDefaultAsync(ct);
        _users[id] = (user, Environment.TickCount64 + CacheMs);
        return user;
    }

    /// <summary>The user behind a session, or null when it is no longer valid.</summary>
    public async ValueTask<LiveUser?> ValidateAsync(HubSession session, CancellationToken ct = default)
    {
        if (_signedOut.ContainsKey(session.SessionId)) return null;
        var user = await GetAsync(session.UserId, ct);
        return user is { IsActive: true } && user.SecurityStamp == session.Stamp ? user : null;
    }

    public void Forget(int id) => _users.TryRemove(id, out _);

    /// <summary>Ends one sign-in on both hosts. Kept in memory only: a hub restart forgets it.</summary>
    public void SignOut(string sessionId)
    {
        var now = DateTime.UtcNow;
        foreach (var old in _signedOut.Where(x => x.Value < now)) _signedOut.TryRemove(old.Key, out _);
        _signedOut[sessionId] = now + SessionLifetime;
    }

    public static string NewStamp() => Guid.NewGuid().ToString("N");
}
