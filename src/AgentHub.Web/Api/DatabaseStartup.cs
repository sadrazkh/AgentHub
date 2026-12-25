using System.Data.Common;
using AgentHub.Core;
using AgentHub.Core.Data;
using AgentHub.Core.Pricing;
using AgentHub.Core.Security;
using AgentHub.Web.Auth;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;

namespace AgentHub.Web.Api;

/// <summary>These two are per connection in SQLite; WAL is stored in the file and set once.</summary>
public sealed class SqlitePragmas : DbConnectionInterceptor
{
    public static readonly SqlitePragmas Instance = new();
    private const string Sql = "PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000;";

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        using var command = connection.CreateCommand();
        command.CommandText = Sql;
        command.ExecuteNonQuery();
    }

    public override async Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken ct = default)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = Sql;
        await command.ExecuteNonQueryAsync(ct);
    }
}

public static class DatabaseStartup
{
    public static async Task RunAsync(IServiceProvider services)
    {
        var hub = services.GetRequiredService<IOptions<HubOptions>>().Value;
        _ = services.GetRequiredService<SecretBox>(); // a bad master key should stop the start, not the first key read

        Directory.CreateDirectory(Path.Combine(hub.DataDir, "hub"));
        var keys = Path.Combine(hub.DataDir, "hub", "keys");
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(keys);
        else Directory.CreateDirectory(keys, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        await using var db = await services.GetRequiredService<IDbContextFactory<HubDbContext>>().CreateDbContextAsync();
        await db.Database.MigrateAsync();
        await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;");

        if (!await db.Users.AnyAsync())
        {
            if (string.IsNullOrWhiteSpace(hub.BootstrapAdminPassword))
                throw new InvalidOperationException(
                    "The database has no users. Set AgentHub__BootstrapAdminPassword for the first start; it creates the user \"admin\".");
            db.Users.Add(new User
            {
                Username = "admin", DisplayName = "مدیر", Role = UserRole.Admin, MustChangePassword = true,
                PasswordHash = Passwords.Hash(hub.BootstrapAdminPassword), SecurityStamp = LiveUsers.NewStamp(), CreatedUtc = DateTime.UtcNow
            });
        }
        if (!await db.Prices.AnyAsync())
            // Copies: the seed list is shared, and EF writes ids into what it is given.
            db.Prices.AddRange(PriceSeed.Defaults.Select(p => new ModelPrice
            {
                Provider = p.Provider, ModelPattern = p.ModelPattern, InputPerM = p.InputPerM, OutputPerM = p.OutputPerM,
                CacheReadPerM = p.CacheReadPerM, CacheWritePerM = p.CacheWritePerM, CacheWrite1hPerM = p.CacheWrite1hPerM, Confirmed = p.Confirmed
            }));
        await db.SaveChangesAsync();
        await services.GetRequiredService<SettingsStore>().LoadAsync();
    }
}
