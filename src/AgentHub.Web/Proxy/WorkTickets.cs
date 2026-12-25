using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using AgentHub.Core;
using AgentHub.Web.Auth;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;

namespace AgentHub.Web.Proxy;

/// <summary>Carries a sign-in from the panel host to the work host once, within a minute.</summary>
public sealed class WorkTickets(TimeProvider time)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(60);
    private readonly ConcurrentDictionary<string, (HubSession Session, DateTimeOffset Until)> _tickets = new();

    public string Issue(HubSession session)
    {
        var now = time.GetUtcNow();
        foreach (var old in _tickets.Where(t => t.Value.Until <= now)) _tickets.TryRemove(old.Key, out _);
        var ticket = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        _tickets[ticket] = (session, now + Lifetime);
        return ticket;
    }

    public HubSession? Redeem(string ticket) =>
        _tickets.TryRemove(ticket, out var found) && found.Until > time.GetUtcNow() ? found.Session : null;
}

/// <summary>The ah_work cookie.</summary>
public sealed class WorkCookie(IDataProtectionProvider protection, IOptions<HubOptions> hub)
{
    public const string Name = "ah_work";
    private readonly ITimeLimitedDataProtector _protector = protection.CreateProtector("AgentHub.WorkCookie.v1").ToTimeLimitedDataProtector();

    public void Set(HttpContext ctx, HubSession s) => ctx.Response.Cookies.Append(Name,
        _protector.Protect($"{s.UserId}|{s.Stamp}|{s.SessionId}", LiveUsers.SessionLifetime), Options(LiveUsers.SessionLifetime));

    public HubSession? Read(HttpContext ctx)
    {
        if (ctx.Request.Cookies[Name] is not { Length: > 0 } value) return null;
        try
        {
            var parts = _protector.Unprotect(value).Split('|');
            return new HubSession(int.Parse(parts[0]), parts[1], parts[2]);
        }
        catch (CryptographicException) { return null; }
    }

    private CookieOptions Options(TimeSpan lifetime) => new()
    {
        HttpOnly = true, Secure = hub.Value.PublicScheme == "https", SameSite = SameSiteMode.Lax, Path = "/", MaxAge = lifetime, IsEssential = true
    };
}
