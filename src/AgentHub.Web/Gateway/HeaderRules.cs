using System.Net.Http.Headers;
using AgentHub.Core.Data;
using AgentHub.Core.Security;
using Microsoft.Extensions.Primitives;

namespace AgentHub.Web.Gateway;

/// <summary>
/// Headers are passed on as an open list: only what must not cross is taken out, because clients gain new
/// headers with every release.
/// </summary>
internal static class HeaderRules
{
    private static readonly HashSet<string> HopByHop = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection", "Keep-Alive", "Proxy-Connection", "Proxy-Authenticate", "Proxy-Authorization", "TE", "Trailer", "Transfer-Encoding", "Upgrade",
    };

    private static readonly HashSet<string> NotUpstream = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Content-Length", "Content-Encoding", "Accept-Encoding", "Expect", "Cookie", "Forwarded", "Via", "X-Real-IP",
        "x-api-key", "x-goog-api-key", DeviceKeys.HeaderName,
    };

    /// <summary>They belong to the caller's own account and would clash with the organisation's key.</summary>
    private static readonly HashSet<string> CallerAccount = new(StringComparer.OrdinalIgnoreCase)
    {
        "Authorization", "OpenAI-Organization", "OpenAI-Project", "ChatGPT-Account-ID", "x-goog-user-project",
    };

    private static readonly HashSet<string> NotDownstream = new(StringComparer.OrdinalIgnoreCase)
    {
        "Set-Cookie", "Alt-Svc", "Strict-Transport-Security", "Server", "Date",
    };

    public static void CopyRequest(HttpRequest from, HttpRequestMessage to, AccessMode mode, string hubKey)
    {
        var nominated = from.Headers.Connection.ToString().Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        foreach (var (name, values) in from.Headers)
        {
            if (HopByHop.Contains(name) || NotUpstream.Contains(name) || name.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase)) continue;
            if (mode == AccessMode.ApiPool && CallerAccount.Contains(name)) continue;
            if (nominated.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
            if (Holds(values, hubKey)) continue; // wherever a client repeats it, the hub key stays here
            if (!to.Headers.TryAddWithoutValidation(name, (IEnumerable<string?>)values))
                to.Content?.Headers.TryAddWithoutValidation(name, (IEnumerable<string?>)values);
        }
        to.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
    }

    private static bool Holds(StringValues values, string hubKey)
    {
        foreach (var v in values)
            if (v is not null && v.Contains(hubKey, StringComparison.Ordinal)) return true;
        return false;
    }

    public static void SetCredential(HttpRequestMessage request, ConnectionEntry c)
    {
        switch (c.Provider)
        {
            case ProviderKind.Anthropic:
                request.Headers.TryAddWithoutValidation("x-api-key", c.Key);
                // Anthropic-format services of other vendors often read only the bearer form.
                if (!request.RequestUri!.Host.EndsWith("anthropic.com", StringComparison.OrdinalIgnoreCase))
                    request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + c.Key);
                break;
            case ProviderKind.OpenAI:
                request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + c.Key);
                break;
            default:
                request.Headers.TryAddWithoutValidation("x-goog-api-key", c.Key);
                break;
        }
    }

    public static void CopyResponse(HttpResponseMessage from, HttpResponse to, TimeSpan? retryAfter, bool bodyWasDecoded)
    {
        to.StatusCode = (int)from.StatusCode;
        Copy(from.Headers.NonValidated);
        Copy(from.Content.Headers.NonValidated);
        if (bodyWasDecoded) { to.Headers.Remove("Content-Encoding"); to.Headers.ContentLength = null; }
        if (retryAfter is { } wait) to.Headers.RetryAfter = GatewayErrors.Seconds(wait);

        void Copy(HttpHeadersNonValidated headers)
        {
            foreach (var (name, values) in headers)
                if (!HopByHop.Contains(name) && !NotDownstream.Contains(name)) to.Headers[name] = new StringValues([.. values]);
        }
    }

    /// <summary>Reads both forms of retry-after, seconds and HTTP date.</summary>
    public static TimeSpan? RetryAfter(HttpResponseMessage response, DateTimeOffset now)
    {
        if (response.Headers.RetryAfter is not { } r) return null;
        var wait = r.Delta ?? r.Date - now;
        return wait is { } w && w < TimeSpan.Zero ? TimeSpan.Zero : wait;
    }

    /// <summary>The query string without credentials.</summary>
    public static string Query(HttpRequest request, string hubKey)
    {
        var query = request.QueryString.Value;
        if (string.IsNullOrEmpty(query)) return "";
        var kept = query[1..].Split('&').Where(p =>
            !p.StartsWith("key=", StringComparison.OrdinalIgnoreCase) && !Uri.UnescapeDataString(p).Contains(hubKey, StringComparison.Ordinal));
        var result = string.Join('&', kept);
        return result == "" ? "" : "?" + result;
    }
}
