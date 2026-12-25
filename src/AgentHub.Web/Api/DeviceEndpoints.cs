using System.Linq.Expressions;
using AgentHub.Core.Data;
using AgentHub.Core.Security;
using AgentHub.Web.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace AgentHub.Web.Api;

public sealed record CreateDeviceBody(int UserId, string? Name, bool AllowApiPool, bool AllowOwnSubscription);
public sealed record UpdateDeviceBody(string? Name, bool AllowApiPool, bool AllowOwnSubscription, bool IsActive);
public sealed record DeviceDto(int Id, int UserId, string Username, string Name, DeviceKind Kind, string KeyPrefix,
    bool AllowApiPool, bool AllowOwnSubscription, bool IsActive, DateTime CreatedUtc, DateTime? LastSeenUtc);

public static class DeviceEndpoints
{
    public static readonly Expression<Func<Device, DeviceDto>> ToDto = d => new DeviceDto(d.Id, d.UserId, d.User.Username, d.Name,
        d.Kind, d.KeyPrefix, d.AllowApiPool, d.AllowOwnSubscription, d.IsActive, d.CreatedUtc, d.LastSeenUtc);
    private static readonly Func<Device, DeviceDto> Convert = ToDto.Compile();

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/devices", (int? userId, HubDbContext db, CancellationToken ct) =>
            db.Devices.Where(d => userId == null || d.UserId == userId).OrderBy(d => d.User.Username).ThenBy(d => d.Id).Select(ToDto).ToListAsync(ct));

        api.MapPost("/devices", async (CreateDeviceBody body, HttpContext ctx, HubDbContext db, HubChanges changes, CancellationToken ct) =>
        {
            var user = await db.Users.FindAsync([body.UserId], ct) ?? throw ApiException.Invalid("unknown_user", "این کاربر وجود ندارد.");
            var key = DeviceKeys.Create();
            var device = new Device
            {
                User = user, Name = Check.Text(body.Name, 60, "نام دستگاه"), Kind = DeviceKind.Machine,
                KeyHash = DeviceKeys.Hash(key), KeyPrefix = DeviceKeys.Hint(key),
                AllowApiPool = body.AllowApiPool, AllowOwnSubscription = body.AllowOwnSubscription, CreatedUtc = DateTime.UtcNow
            };
            db.Devices.Add(device);
            db.AddAudit(ctx, "device.create", $"username={user.Username} name={device.Name} api={device.AllowApiPool} subscription={device.AllowOwnSubscription}");
            await db.SaveChangesAsync(ct);
            await changes.PublishAsync();
            return new { device = Convert(device), key };
        });

        api.MapPut("/devices/{id:int}", async (int id, UpdateDeviceBody body, HttpContext ctx, HubDbContext db, HubChanges changes, CancellationToken ct) =>
        {
            var device = await FindAsync(db, id, ct);
            device.Name = Check.Text(body.Name, 60, "نام دستگاه");
            device.AllowApiPool = body.AllowApiPool;
            device.AllowOwnSubscription = body.AllowOwnSubscription;
            device.IsActive = body.IsActive;
            db.AddAudit(ctx, "device.update", $"id={id} username={device.User.Username} name={device.Name} api={device.AllowApiPool} subscription={device.AllowOwnSubscription} active={device.IsActive}");
            await db.SaveChangesAsync(ct);
            await changes.PublishAsync();
            return Convert(device);
        });

        api.MapPost("/devices/{id:int}/rotate", async (int id, HttpContext ctx, HubDbContext db, SecretBox box, HubChanges changes,
            WorkspaceService workspaces, CancellationToken ct) =>
        {
            var device = await FindAsync(db, id, ct);
            var key = DeviceKeys.Create();
            device.KeyHash = DeviceKeys.Hash(key);
            device.KeyPrefix = DeviceKeys.Hint(key);
            if (device.Kind == DeviceKind.Workspace) device.KeyEncrypted = box.Encrypt(key);
            db.AddAudit(ctx, "device.rotate", $"id={id} username={device.User.Username} name={device.Name}");
            await db.SaveChangesAsync(ct);
            await changes.PublishAsync();
            // The container still holds the old key, which no longer works, so give it the new one now.
            if (device.Kind == DeviceKind.Workspace) await workspaces.TryRefreshAsync(device.UserId);
            return new { device = Convert(device), key };
        });

        api.MapDelete("/devices/{id:int}", async (int id, HttpContext ctx, HubDbContext db, HubChanges changes, CancellationToken ct) =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var device = await FindAsync(db, id, ct);
            if (device.Kind == DeviceKind.Workspace)
                throw ApiException.Conflict("workspace_device", "این کلید مال فضای کاری است و جدا حذف نمی‌شود. می‌توانید غیرفعالش کنید.");
            await db.Limits.Where(l => l.Scope == LimitScope.Device && l.ScopeId == id).ExecuteDeleteAsync(ct);
            db.Retire(Retired.DevicePrefix, id, device.Name);
            db.Devices.Remove(device);
            db.AddAudit(ctx, "device.delete", $"id={id} username={device.User.Username} name={device.Name}");
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            await changes.PublishAsync();
            return Results.NoContent();
        });
    }

    private static async Task<Device> FindAsync(HubDbContext db, int id, CancellationToken ct) =>
        await db.Devices.Include(d => d.User).SingleOrDefaultAsync(d => d.Id == id, ct) ?? throw ApiException.NotFound("این دستگاه پیدا نشد.");
}
