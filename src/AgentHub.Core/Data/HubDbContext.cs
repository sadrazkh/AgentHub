using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace AgentHub.Core.Data;

public sealed class HubDbContext(DbContextOptions<HubDbContext> options) : DbContext(options)
{
    public DbSet<User> Users => Set<User>();
    public DbSet<Group> Groups => Set<Group>();
    public DbSet<Workspace> Workspaces => Set<Workspace>();
    public DbSet<Device> Devices => Set<Device>();
    public DbSet<ApiConnection> Connections => Set<ApiConnection>();
    public DbSet<LimitRule> Limits => Set<LimitRule>();
    public DbSet<ModelPrice> Prices => Set<ModelPrice>();
    public DbSet<UsageRecord> Usage => Set<UsageRecord>();
    public DbSet<AuditEntry> Audit => Set<AuditEntry>();
    public DbSet<Setting> Settings => Set<Setting>();

    protected override void ConfigureConventions(ModelConfigurationBuilder b)
    {
        // SQLite has no decimal type: EF would store TEXT and SUM() would not translate.
        // Money is kept as integer nano-dollars, so SQL can add it up exactly.
        b.Properties<decimal>().HaveConversion<DecimalToNano>();
        b.Properties<DateTime>().HaveConversion<UtcTicks>();
    }

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<User>().HasIndex(x => x.Username).IsUnique();
        b.Entity<User>().HasOne(x => x.Group).WithMany(x => x.Users).HasForeignKey(x => x.GroupId).OnDelete(DeleteBehavior.SetNull);
        b.Entity<Group>().HasIndex(x => x.Name).IsUnique();
        b.Entity<Workspace>().HasIndex(x => x.UserId).IsUnique();
        b.Entity<Workspace>().HasIndex(x => x.LinuxUid).IsUnique();
        b.Entity<Workspace>().HasOne(x => x.User).WithOne(x => x.Workspace).HasForeignKey<Workspace>(x => x.UserId);
        b.Entity<Device>().HasIndex(x => x.KeyHash).IsUnique();
        b.Entity<LimitRule>().HasIndex(x => new { x.Scope, x.ScopeId });
        b.Entity<UsageRecord>().HasIndex(x => new { x.UserId, x.AtUtc });
        b.Entity<UsageRecord>().HasIndex(x => x.AtUtc);
        b.Entity<AuditEntry>().HasIndex(x => x.AtUtc);
        b.Entity<Setting>().HasKey(x => x.Key);
    }

    private sealed class DecimalToNano() : ValueConverter<decimal, long>(
        v => (long)decimal.Round(v * 1_000_000_000m), v => v / 1_000_000_000m);

    private sealed class UtcTicks() : ValueConverter<DateTime, long>(
        v => v.ToUniversalTime().Ticks, v => new DateTime(v, DateTimeKind.Utc));
}
