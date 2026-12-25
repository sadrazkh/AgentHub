using System.Text.RegularExpressions;
using AgentHub.Core.Data;
using AgentHub.Core.Security;
using AgentHub.Core.Workspaces;
using AgentHub.Web.Auth;
using AgentHub.Web.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace AgentHub.Web.Api;

public sealed record WorkspaceBody(bool Enabled, double CpuLimit, int MemoryMb);
public sealed record CreateUserBody(string? Username, string? DisplayName, string? Password, UserRole Role, int? GroupId,
    int? MaxConcurrentRequests, WorkspaceBody? Workspace);
public sealed record UpdateUserBody(string? DisplayName, UserRole Role, bool IsActive, int? GroupId, int MaxConcurrentRequests);
public sealed record SetPasswordBody(string? Password);

/// <summary>The last three are null while the runner has not measured them.</summary>
public sealed record UserWorkspaceDto(bool Enabled, double CpuLimit, int MemoryMb, string State, double? CpuPercent, int? MemoryUsedMb, int? DiskUsedMb);
public sealed record UserDto(int Id, string Username, string DisplayName, UserRole Role, bool IsActive, int? GroupId,
    int MaxConcurrentRequests, DateTime CreatedUtc, DateTime? LastLoginUtc, UserWorkspaceDto? Workspace);

public static partial class UserEndpoints
{
    [GeneratedRegex(@"\A[a-z][a-z0-9-]{1,30}\z")]
    private static partial Regex UsernamePattern();

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/users", async (HubDbContext db, WorkspaceService workspaces, CancellationToken ct) =>
        {
            var users = await db.Users.AsNoTracking().Include(u => u.Workspace).OrderBy(u => u.Username).ToListAsync(ct);
            var running = await workspaces.ListAsync(ct);
            return users.Select(u => ToDto(u, running)).ToList();
        });

        api.MapGet("/users/{id:int}", async (int id, HubDbContext db, WorkspaceService workspaces, CancellationToken ct) =>
            ToDto(await FindAsync(db, id, ct), await workspaces.ListAsync(ct)));

        api.MapPost("/users", CreateAsync);
        api.MapPut("/users/{id:int}", UpdateAsync);
        api.MapDelete("/users/{id:int}", DeleteAsync);

        api.MapPost("/users/{id:int}/password", async (int id, SetPasswordBody body, HttpContext ctx, HubDbContext db, HubChanges changes, LoginGuard guard, CancellationToken ct) =>
        {
            AuthEndpoints.RequireAcceptable(body.Password);
            var user = await FindAsync(db, id, ct);
            user.PasswordHash = Passwords.Hash(body.Password!);
            user.MustChangePassword = true;
            user.SecurityStamp = LiveUsers.NewStamp();
            user.FailedLogins = 0;
            user.LockedUntilUtc = null;
            guard.Clear(id);
            db.AddAudit(ctx, "user.password", $"username={user.Username}");
            await db.SaveChangesAsync(ct);
            await changes.PublishAsync(id);
            return Results.NoContent();
        });

        api.MapPut("/users/{id:int}/workspace", SetWorkspaceAsync);

        api.MapPost("/users/{id:int}/workspace/start", async (int id, HttpContext ctx, HubDbContext db, WorkspaceService workspaces, CancellationToken ct) =>
        {
            var user = await FindAsync(db, id, ct);
            await workspaces.StartAsync(id);
            db.AddAudit(ctx, "workspace.start", $"username={user.Username}");
            await db.SaveChangesAsync(CancellationToken.None);
            return await workspaces.InfoAsync(id, ct);
        });

        api.MapPost("/users/{id:int}/workspace/stop", async (int id, HttpContext ctx, HubDbContext db, WorkspaceService workspaces, CancellationToken ct) =>
        {
            var user = await FindAsync(db, id, ct);
            await workspaces.StopAsync(id);
            db.AddAudit(ctx, "workspace.stop", $"username={user.Username}");
            await db.SaveChangesAsync(CancellationToken.None);
            return await workspaces.InfoAsync(id, ct);
        });
    }

    private static async Task<UserDto> CreateAsync(CreateUserBody body, HttpContext ctx, HubDbContext db, SecretBox box,
        HubChanges changes, WorkspaceService workspaces, CancellationToken ct)
    {
        var username = body.Username ?? "";
        if (!UsernamePattern().IsMatch(username))
            throw ApiException.Invalid("invalid_username",
                "نام کاربری باید ۲ تا ۳۱ نویسه باشد، با حرف کوچک انگلیسی شروع شود و فقط حرف کوچک، عدد و خط تیره داشته باشد.");
        AuthEndpoints.RequireAcceptable(body.Password);
        var user = new User
        {
            Username = username,
            DisplayName = Check.Text(body.DisplayName ?? username, 80, "نام"),
            PasswordHash = Passwords.Hash(body.Password!),
            Role = Check.Defined(body.Role, "نقش"),
            GroupId = body.GroupId,
            MaxConcurrentRequests = Check.Range(body.MaxConcurrentRequests ?? 4, 1, 100, "تعداد درخواست هم‌زمان"),
            SecurityStamp = LiveUsers.NewStamp(),
            CreatedUtc = DateTime.UtcNow
        };

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await Check.GroupAsync(db, body.GroupId, ct);
        if (await db.Users.AnyAsync(u => u.Username == username, ct))
            throw ApiException.Conflict("username_taken", "این نام کاربری قبلاً گرفته شده است.");
        if ((await db.RetiredAsync(Retired.UserPrefix, ct)).Values.Any(r => r.HasFiles && r.Name == username))
            throw ApiException.Conflict("username_retired",
                "این نام مال کاربری بوده که حذف شده و فایل‌هایش هنوز روی سرور است. نام دیگری انتخاب کنید.");
        db.Users.Add(user);
        await db.SaveChangesAsync(ct); // the workspace needs the user's id
        if (body.Workspace is { } w) AddWorkspace(db, box, user, w);
        db.AddAudit(ctx, "user.create", $"username={username} role={user.Role} workspace={body.Workspace is { Enabled: true }}");
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        await changes.PublishAsync();
        return ToDto(user, await workspaces.ListAsync(ct));
    }

    private static async Task<UserDto> UpdateAsync(int id, UpdateUserBody body, HttpContext ctx, HubDbContext db,
        HubChanges changes, WorkspaceService workspaces, CancellationToken ct)
    {
        // SQLite transactions take the write lock at once, so two admins cannot demote each other in parallel.
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var user = await FindAsync(db, id, ct);
        Check.Defined(body.Role, "نقش");
        await Check.GroupAsync(db, body.GroupId, ct);
        if (body.Role != UserRole.Admin || !body.IsActive) await KeepOneAdminAsync(db, user, ct);

        var deactivated = user.IsActive && !body.IsActive;
        if (deactivated || user.Role != body.Role) user.SecurityStamp = LiveUsers.NewStamp();
        user.DisplayName = Check.Text(body.DisplayName, 80, "نام");
        user.Role = body.Role;
        user.IsActive = body.IsActive;
        user.GroupId = body.GroupId;
        user.MaxConcurrentRequests = Check.Range(body.MaxConcurrentRequests, 1, 100, "تعداد درخواست هم‌زمان");
        db.AddAudit(ctx, "user.update", $"username={user.Username} role={user.Role} active={user.IsActive} group={user.GroupId} maxConcurrent={user.MaxConcurrentRequests}");
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        await changes.PublishAsync(id);
        if (deactivated && user.Workspace is not null) await workspaces.TryStopAsync(id);
        return ToDto(user, await workspaces.ListAsync(ct));
    }

    private static async Task<IResult> DeleteAsync(int id, string? confirm, HttpContext ctx, HubDbContext db,
        HubChanges changes, WorkspaceService workspaces, CancellationToken ct)
    {
        var user = await FindAsync(db, id, ct);
        if (confirm != user.Username)
            throw ApiException.Invalid("confirm_required", "برای حذف، نام کاربری را دقیق وارد کنید.");
        await KeepOneAdminAsync(db, user, ct);
        // Container first: if the runner is down, the user stays and can be deleted later without leaving one behind.
        if (user.Workspace is not null) await workspaces.RemoveAsync(id, user.Username);

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await KeepOneAdminAsync(db, user, ct);
        var devices = await db.Devices.Where(d => d.UserId == id).ToListAsync(ct);
        var deviceIds = devices.Select(d => (int?)d.Id).ToList();
        await db.Limits.Where(l => (l.Scope == LimitScope.User && l.ScopeId == id)
            || (l.Scope == LimitScope.Device && deviceIds.Contains(l.ScopeId))).ExecuteDeleteAsync(ct);
        foreach (var d in devices) db.Retire(Retired.DevicePrefix, d.Id, d.Name);
        db.Retire(Retired.UserPrefix, id, user.Username, user.DisplayName, hasFiles: user.Workspace?.LastActivityUtc is not null);
        db.Users.Remove(user);
        db.AddAudit(ctx, "user.delete", $"id={id} username={user.Username}");
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        await changes.PublishAsync(id);
        return Results.NoContent();
    }

    private static async Task<UserDto> SetWorkspaceAsync(int id, WorkspaceBody body, HttpContext ctx, HubDbContext db, SecretBox box,
        HubChanges changes, WorkspaceService workspaces, CancellationToken ct)
    {
        var user = await FindAsync(db, id, ct);
        if (user.Workspace is { } workspace)
        {
            Validate(body);
            workspace.Enabled = body.Enabled;
            workspace.CpuLimit = body.CpuLimit;
            workspace.MemoryMb = body.MemoryMb;
        }
        else AddWorkspace(db, box, user, body);
        db.AddAudit(ctx, "workspace.update", $"username={user.Username} enabled={body.Enabled} cpu={body.CpuLimit} memoryMb={body.MemoryMb}");
        await db.SaveChangesAsync(ct);
        await changes.PublishAsync(id);
        // New sizes apply at the next start; changing a running container could end someone's work.
        if (!body.Enabled) await workspaces.TryStopAsync(id);
        return ToDto(user, await workspaces.ListAsync(ct));
    }

    private static void Validate(WorkspaceBody w)
    {
        Check.Range(w.CpuLimit, 0.1, 64, "سهم پردازنده");
        Check.Range(w.MemoryMb, 512, 262_144, "حافظه (مگابایت)");
    }

    private static void AddWorkspace(HubDbContext db, SecretBox box, User user, WorkspaceBody body)
    {
        Validate(body);
        var workspace = new Workspace
        {
            User = user, Enabled = body.Enabled, CpuLimit = body.CpuLimit, MemoryMb = body.MemoryMb,
            // User ids are AUTOINCREMENT, so neither they nor these are ever given out twice.
            LinuxUid = 20_000 + user.Id
        };
        db.Workspaces.Add(workspace);
        var key = DeviceKeys.Create();
        db.Devices.Add(new Device
        {
            User = user, Name = "فضای کاری", Kind = DeviceKind.Workspace, KeyHash = DeviceKeys.Hash(key), KeyPrefix = DeviceKeys.Hint(key),
            KeyEncrypted = box.Encrypt(key), CreatedUtc = DateTime.UtcNow
        });
    }

    private static async Task KeepOneAdminAsync(HubDbContext db, User user, CancellationToken ct)
    {
        if (user is { Role: UserRole.Admin, IsActive: true }
            && !await db.Users.AnyAsync(u => u.Id != user.Id && u.Role == UserRole.Admin && u.IsActive, ct))
            throw ApiException.Conflict("last_admin", "این تنها مدیر فعال است. اول مدیر دیگری تعیین کنید.");
    }

    private static async Task<User> FindAsync(HubDbContext db, int id, CancellationToken ct) =>
        await db.Users.Include(u => u.Workspace).SingleOrDefaultAsync(u => u.Id == id, ct)
        ?? throw ApiException.NotFound("این کاربر پیدا نشد.");

    private static UserDto ToDto(User u, IReadOnlyDictionary<string, WorkspaceStatus>? list)
    {
        var status = list?.GetValueOrDefault(u.Username);
        return new UserDto(
            u.Id, u.Username, u.DisplayName, u.Role, u.IsActive, u.GroupId, u.MaxConcurrentRequests, u.CreatedUtc, u.LastLoginUtc,
            u.Workspace is { } w ? new(w.Enabled, w.CpuLimit, w.MemoryMb, WorkspaceService.StateOf(list, u.Username),
                status?.CpuPercent, status?.MemoryUsedMb, status?.DiskUsedMb) : null);
    }
}
