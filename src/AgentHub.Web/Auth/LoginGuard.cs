using System.Collections.Concurrent;
using System.Security.Cryptography;
using AgentHub.Core;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;

namespace AgentHub.Web.Auth;

/// <summary>
/// Counts wrong passwords per source, so nobody can lock a colleague out by typing nonsense. A browser that signed in
/// before carries a signed cookie and has its own count; any other client is counted by account and address.
/// The count over all unknown clients together is in the database (<see cref="AuthEndpoints"/>).
/// </summary>
public sealed class LoginGuard(IDataProtectionProvider protection, IOptions<HubOptions> hub, TimeProvider time)
{
    public const int MaxFailures = 5;
    public static readonly TimeSpan LockTime = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan CookieLifetime = TimeSpan.FromDays(180);

    public readonly record struct Source(int UserId, string Key, bool Known);
    private sealed record Count(int Failures, DateTimeOffset Until);

    private readonly string _cookie = HubCookies.Name("ah_known", hub.Value.PublicScheme);
    private readonly ITimeLimitedDataProtector _protector = protection.CreateProtector("AgentHub.KnownBrowser.v1").ToTimeLimitedDataProtector();
    private readonly ConcurrentDictionary<Source, Count> _counts = new();

    public Source SourceOf(HttpContext ctx, int userId) => KnownId(ctx, userId) is { } id
        ? new(userId, id, true) : new(userId, LoginLimiter.Key(ctx.Connection.RemoteIpAddress), false);

    public bool IsLocked(Source source) =>
        _counts.TryGetValue(source, out var c) && c.Failures >= MaxFailures && c.Until > time.GetUtcNow();

    public void Failed(Source source)
    {
        var now = time.GetUtcNow();
        foreach (var old in _counts.Where(x => x.Value.Until <= now)) _counts.TryRemove(old);
        _counts.AddOrUpdate(source, _ => new(1, now + LockTime), (_, c) => new(c.Failures + 1, now + LockTime));
    }

    public void Succeeded(HttpContext ctx, Source source)
    {
        _counts.TryRemove(source, out _);
        if (source.Known) return;
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        ctx.Response.Cookies.Append(_cookie, _protector.Protect($"{source.UserId}|{id}", CookieLifetime),
            HubCookies.Options(hub.Value.PublicScheme, SameSiteMode.Strict, CookieLifetime));
    }

    public void Clear(int userId)
    {
        foreach (var key in _counts.Keys.Where(k => k.UserId == userId)) _counts.TryRemove(key, out _);
    }

    private string? KnownId(HttpContext ctx, int userId)
    {
        if (ctx.Request.Cookies[_cookie] is not { Length: > 0 } value) return null;
        try { return _protector.Unprotect(value).Split('|') is [var user, var id] && user == userId.ToString() ? id : null; }
        catch (CryptographicException) { return null; }
    }
}
