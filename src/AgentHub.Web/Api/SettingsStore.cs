using System.Reflection;
using System.Text.Json;
using AgentHub.Core;
using AgentHub.Core.Data;
using AgentHub.Core.Limits;
using Microsoft.EntityFrameworkCore;

namespace AgentHub.Web.Api;

public sealed class SettingsStore(IDbContextFactory<HubDbContext> dbs) : ISettingsStore
{
    private static readonly PropertyInfo[] Properties = typeof(HubSettings).GetProperties();
    private volatile HubSettings _current = new();

    public HubSettings Current => _current;

    /// <summary>Called once at startup, after migrations.</summary>
    public async Task LoadAsync(CancellationToken ct = default)
    {
        await using var db = await dbs.CreateDbContextAsync(ct);
        var rows = await db.Settings.AsNoTracking().ToDictionaryAsync(s => s.Key, s => s.Value, ct);
        var loaded = new HubSettings();
        foreach (var p in Properties)
            if (rows.TryGetValue(p.Name, out var json))
                p.SetValue(loaded, JsonSerializer.Deserialize(json, p.PropertyType));
        _current = loaded;
    }

    public async Task SaveAsync(HubSettings settings, CancellationToken ct)
    {
        await using var db = await dbs.CreateDbContextAsync(ct);
        var names = Properties.Select(p => p.Name).ToList();
        var rows = await db.Settings.Where(s => names.Contains(s.Key)).ToDictionaryAsync(s => s.Key, ct);
        var saved = new HubSettings();
        foreach (var p in Properties)
        {
            var value = p.GetValue(settings);
            p.SetValue(saved, value);
            var json = JsonSerializer.Serialize(value, p.PropertyType);
            if (rows.TryGetValue(p.Name, out var row)) row.Value = json;
            else db.Settings.Add(new Setting { Key = p.Name, Value = json });
        }
        await db.SaveChangesAsync(ct);
        _current = saved;
    }
}
