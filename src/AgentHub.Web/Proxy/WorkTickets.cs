using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using AgentHub.Core;
using AgentHub.Web.Auth;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;

namespace AgentHub.Web.Proxy;

/// <summary>
/// Carries a sign-in from the panel host to the work host once, within a minute, and only into the browser that asked:
/// otherwise anyone could send a colleague their own ticket and receive what the colleague then types.
/// </summary>
public sealed class WorkTickets(TimeProvider time)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(60);
    private readonly ConcurrentDictionary<string, (HubSession Session, string State, DateTimeOffset Until)> _tickets = new();

    public static string NewState() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
    public static bool IsState(string? value) => value is { Length: 43 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    public string Issue(HubSession session, string state)
    {
        var now = time.GetUtcNow();
        foreach (var old in _tickets.Where(t => t.Value.Until <= now)) _tickets.TryRemove(old.Key, out _);
        var ticket = NewState();
        _tickets[ticket] = (session, state, now + Lifetime);
        return ticket;
    }

    public HubSession? Redeem(string ticket, string? state) =>
        _tickets.TryRemove(ticket, out var found) && found.Until > time.GetUtcNow() && found.State == state ? found.Session : null;
}

/// <summary>The cookies of the work host: ah_work, the sign-in, and ah_state, which ties a ticket to this browser.</summary>
public sealed class WorkCookie(IDataProtectionProvider protection, IOptions<HubOptions> hub)
{
    private static readonly TimeSpan StateLifetime = TimeSpan.FromMinutes(10);
    private readonly string _scheme = hub.Value.PublicScheme;
    private readonly string _name = HubCookies.Name("ah_work", hub.Value.PublicScheme), _state = HubCookies.Name("ah_state", hub.Value.PublicScheme);
    private readonly ITimeLimitedDataProtector _protector = protection.CreateProtector("AgentHub.WorkCookie.v1").ToTimeLimitedDataProtector();

    public void Set(HttpContext ctx, HubSession s) => ctx.Response.Cookies.Append(_name,
        _protector.Protect($"{s.UserId}|{s.Stamp}|{s.SessionId}", LiveUsers.SessionLifetime),
        HubCookies.Options(_scheme, SameSiteMode.Lax, LiveUsers.SessionLifetime));

    public HubSession? Read(HttpContext ctx)
    {
        if (ctx.Request.Cookies[_name] is not { Length: > 0 } value) return null;
        try
        {
            var parts = _protector.Unprotect(value).Split('|');
            return new HubSession(int.Parse(parts[0]), parts[1], parts[2]);
        }
        catch (CryptographicException) { return null; }
    }

    /// <summary>Keeps a value that is still there, so two tabs opened together both work.</summary>
    public string EnsureState(HttpContext ctx)
    {
        var state = ReadState(ctx) ?? WorkTickets.NewState();
        ctx.Response.Cookies.Append(_state, state, HubCookies.Options(_scheme, SameSiteMode.Lax, StateLifetime));
        return state;
    }

    public string? ReadState(HttpContext ctx) => ctx.Request.Cookies[_state] is { } value && WorkTickets.IsState(value) ? value : null;
}
