using AgentHub.Core;
using AgentHub.Core.Data;
using AgentHub.Core.Limits;
using AgentHub.Web.Api;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AgentHub.Web.Auth;

public sealed record LoginBody(string? Username, string? Password);
public sealed record ChangePasswordBody(string? Current, string? Next);
public sealed record MeDto(int Id, string Username, string DisplayName, UserRole Role, bool MustChangePassword,
    bool HasWorkspace, string PortalUrl, string WorkHost, string TimeZone, string MonthCalendar, DayOfWeek WeekStart);

public static class AuthEndpoints
{
    /// <summary>Wrong passwords from all unknown browsers together, against guessing from many addresses.</summary>
    public const int MaxFailuresEverywhere = 50;

    public static void Map(RouteGroupBuilder api)
    {
        api.MapPost("/auth/login", Login).WithMetadata(ApiAccess.Public);
        api.MapPost("/auth/logout", Logout).WithMetadata(ApiAccess.Public);
        api.MapGet("/auth/me", (HttpContext ctx, IOptions<HubOptions> hub, ISettingsStore settings) => ToDto(ctx.Me(), hub.Value, settings.Current)).WithMetadata(ApiAccess.SelfAlways);
        api.MapPost("/auth/password", ChangePassword).WithMetadata(ApiAccess.SelfAlways);
    }

    private static async Task<MeDto> Login(LoginBody body, HttpContext ctx, HubDbContext db, LiveUsers users,
        LoginLimiter limiter, LoginGuard guard, IOptions<HubOptions> hub, ISettingsStore settings, CancellationToken ct)
    {
        CheckRate(ctx, limiter);
        var name = (body.Username ?? "").Trim().ToLowerInvariant();
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Username == name, ct);
        var passwordOk = Passwords.Verify(user?.PasswordHash, body.Password);
        var now = DateTime.UtcNow;
        var source = guard.SourceOf(ctx, user?.Id ?? 0);
        var locked = guard.IsLocked(source) || !source.Known && user?.LockedUntilUtc > now;

        if (user is null || !passwordOk || locked || !user.IsActive)
        {
            // Counted in SQL, so parallel guesses cannot overwrite each other's count. Id 0 matches nobody and
            // keeps the work the same when there is nothing to count.
            var counts = user is not null && !passwordOk && !locked;
            if (counts) guard.Failed(source);
            var countFor = counts && !source.Known ? user!.Id : 0;
            await db.Users.Where(u => u.Id == countFor).ExecuteUpdateAsync(s => s.SetProperty(u => u.FailedLogins, u => u.FailedLogins + 1), ct);
            await db.Users.Where(u => u.Id == countFor && u.FailedLogins >= MaxFailuresEverywhere).ExecuteUpdateAsync(s => s
                .SetProperty(u => u.FailedLogins, 0).SetProperty(u => u.LockedUntilUtc, now + LoginGuard.LockTime), ct);
            // An unknown name is not written down: people sometimes type their password there.
            db.AddAudit(ctx, "login.failed", user is null ? "unknown user" : $"username={user.Username}{(locked ? " locked" : "")}", actorId: null);
            await db.SaveChangesAsync(ct);
            // One answer for every case, so it does not reveal which names exist or are locked.
            throw new ApiException(401, "invalid_credentials",
                "نام کاربری یا رمز عبور درست نیست. پس از ۵ تلاش ناموفق، ورود تا ۱۰ دقیقه بسته می‌شود.");
        }

        await db.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(s => s
            .SetProperty(u => u.FailedLogins, 0).SetProperty(u => u.LockedUntilUtc, (DateTime?)null).SetProperty(u => u.LastLoginUtc, now), ct);
        guard.Succeeded(ctx, source);
        db.AddAudit(ctx, "login.ok", $"username={user.Username}", user.Id);
        await db.SaveChangesAsync(ct);
        await ctx.SignInUserAsync(user.Id, user.SecurityStamp);
        users.Forget(user.Id);
        return ToDto((await users.GetAsync(user.Id, ct))!, hub.Value, settings.Current);
    }

    private static async Task<IResult> Logout(HttpContext ctx, LiveUsers users)
    {
        if (ctx.FindMe() is not null) users.SignOut(ctx.Session().SessionId);
        await ctx.SignOutAsync();
        return Results.NoContent();
    }

    private static async Task<MeDto> ChangePassword(ChangePasswordBody body, HttpContext ctx, HubDbContext db, LiveUsers users,
        LoginLimiter limiter, IOptions<HubOptions> hub, ISettingsStore settings, CancellationToken ct)
    {
        CheckRate(ctx, limiter);
        var user = await db.Users.SingleAsync(u => u.Id == ctx.Me().Id, ct);
        if (!Passwords.Verify(user.PasswordHash, body.Current))
            throw ApiException.Invalid("wrong_password", "رمز عبور فعلی درست نیست.");
        RequireAcceptable(body.Next);
        if (body.Next == body.Current) throw ApiException.Invalid("same_password", "رمز تازه باید با رمز فعلی فرق داشته باشد.");

        user.PasswordHash = Passwords.Hash(body.Next!);
        user.MustChangePassword = false;
        user.SecurityStamp = LiveUsers.NewStamp();
        db.AddAudit(ctx, "password.change", $"username={user.Username}");
        await db.SaveChangesAsync(ct);
        users.Forget(user.Id);
        await ctx.SignInUserAsync(user.Id, user.SecurityStamp);
        return ToDto((await users.GetAsync(user.Id, ct))!, hub.Value, settings.Current);
    }

    public static void RequireAcceptable(string? password)
    {
        if (!Passwords.IsAcceptable(password))
            throw ApiException.Invalid("weak_password", "رمز عبور باید بین ۱۰ تا ۲۰۰ نویسه باشد.");
    }

    private static void CheckRate(HttpContext ctx, LoginLimiter limiter)
    {
        if (!limiter.TryEnter(ctx.Connection.RemoteIpAddress))
            throw new ApiException(429, "too_many_requests", "تلاش‌های پشت سر هم زیاد شد. یک دقیقه دیگر دوباره امتحان کنید.");
    }

    private static MeDto ToDto(LiveUser u, HubOptions hub, HubSettings settings) => new(u.Id, u.Username, u.DisplayName, u.Role, u.MustChangePassword,
        u.HasWorkspace, $"{hub.PublicScheme}://{hub.PortalHost}", hub.WorkHost,
        settings.TimeZone, settings.MonthCalendar, settings.WeekStart);
}
