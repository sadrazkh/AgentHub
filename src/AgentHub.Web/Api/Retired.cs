using System.Text.Json;
using AgentHub.Core.Data;
using Microsoft.EntityFrameworkCore;

namespace AgentHub.Web.Api;

/// <summary>
/// Names of deleted users, devices and connections, so usage history stays readable and a deleted user's
/// name (and with it the files left on disk) is never handed to someone else. Kept as rows in Settings.
/// </summary>
public static class Retired
{
    public const string UserPrefix = "retired.user.", DevicePrefix = "retired.device.", ConnectionPrefix = "retired.connection.";

    /// <param name="HasFiles">A user whose workspace was started at least once.</param>
    public sealed record Names(string Name, string? DisplayName = null, bool HasFiles = false);

    public static void Retire(this HubDbContext db, string prefix, int id, string name, string? displayName = null, bool hasFiles = false) =>
        db.Settings.Add(new Setting { Key = prefix + id, Value = JsonSerializer.Serialize(new Names(name, displayName, hasFiles)) });

    public static async Task<Dictionary<int, Names>> RetiredAsync(this HubDbContext db, string prefix, CancellationToken ct)
    {
        var rows = await db.Settings.AsNoTracking().Where(s => s.Key.StartsWith(prefix)).ToListAsync(ct);
        return rows.ToDictionary(r => int.Parse(r.Key[prefix.Length..]), r => JsonSerializer.Deserialize<Names>(r.Value)!);
    }
}
