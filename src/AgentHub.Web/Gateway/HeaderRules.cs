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
        // They could turn off the usage report or make the call another one than was checked here.
        "X-Goog-FieldMask", "X-HTTP-Method-Override", "X-HTTP-Method", "X-Method-Override",
    };

    /// <summary>
    /// Codex names fields it can do without in x-codex-exclude and x-codex-exclude-stream-fields. Only what the real
    /// client sends (0.180.0) is passed on: "usage" there would hide the use.
    /// </summary>
    private const string Exclusions = "x-codex-exclude";
    private static readonly HashSet<string> HarmlessExclusions = ["tools", "usage.attribution", "delta.sequence_number", "reasoning.added.encrypted_content"];

    /// <summary>They belong to the caller's own account and would clash with the organisation's key.</summary>
    private static readonly HashSet<string> CallerAccount = new(StringComparer.OrdinalIgnoreCase)
    {
        "Authorization", "OpenAI-Organization", "OpenAI-Project", "ChatGPT-Account-ID", "x-goog-user-project",
    };

    private static readonly HashSet<string> NotDownstream = new(StringComparer.OrdinalIgnoreCase)
    {
        "Set-Cookie", "Alt-Svc", "Strict-Transport-Security", "Server", "Date",
    };

    public static void CopyRequest(HttpRequest from, HttpRequestMessage to, ProviderKind provider, AccessMode mode, string hubKey)
    {
        var nominated = from.Headers.Connection.ToString().Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        foreach (var (name, values) in from.Headers)
        {
            if (HopByHop.Contains(name) || NotUpstream.Contains(name) || name.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase)) continue;
            if (mode == AccessMode.ApiPool && CallerAccount.Contains(name)) continue;
            if (nominated.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
            if (Holds(values, hubKey)) continue; // wherever a client repeats it, the hub key stays here
            if (!IsSendable(values)) continue;
            if (provider == ProviderKind.Gemini && name.Equals("Accept", StringComparison.OrdinalIgnoreCase)) continue; // Google can also answer in protobuf
            if (name.StartsWith(Exclusions, StringComparison.OrdinalIgnoreCase))
            {
                var kept = values.ToString().Split(',', StringSplitOptions.TrimEntries).Where(HarmlessExclusions.Contains);
                if (string.Join(',', kept) is { Length: > 0 } text) to.Headers.TryAddWithoutValidation(name, text);
                continue;
            }
            if (!to.Headers.TryAddWithoutValidation(name, (IEnumerable<string?>)values))
                to.Content?.Headers.TryAddWithoutValidation(name, (IEnumerable<string?>)values);
        }
        to.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
        // It was read as this, so it must not be announced as something else, such as another character set.
        if (to.Content is { } content) content.Headers.ContentType = new("application/json");
    }

    /// <summary>HttpClient throws on anything but ASCII, which would look like a broken connection.</summary>
    private static bool IsSendable(StringValues values)
    {
        foreach (var v in values)
            if (v is not null && v.AsSpan().ContainsAnyExcept(Printable)) return false;
        return true;
    }

    private static readonly System.Buffers.SearchValues<char> Printable =
        System.Buffers.SearchValues.Create("\t" + string.Concat(Enumerable.Range(' ', '~' - ' ' + 1).Select(c => (char)c)));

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

    /// <summary>
    /// The query string without credentials. For Gemini only "alt", the one parameter its clients need: Google's
    /// "fields" and other formats would hide the use.
    /// </summary>
    public static string Query(HttpRequest request, ProviderKind provider, string hubKey)
    {
        if (provider == ProviderKind.Gemini)
            return Array.Find(request.Query["alt"].ToArray(), v => v is "sse" or "json") is { } alt ? "?alt=" + alt : "";
        var query = request.QueryString.Value;
        if (string.IsNullOrEmpty(query)) return "";
        var kept = query[1..].Split('&').Where(p =>
            !p.StartsWith("key=", StringComparison.OrdinalIgnoreCase) && !Uri.UnescapeDataString(p).Contains(hubKey, StringComparison.Ordinal));
        var result = string.Join('&', kept);
        return result == "" ? "" : "?" + result;
    }
}
