namespace AgentHub.Web.Auth;

public static class HubCookies
{
    private const string HostPrefix = "__Host-", OurPrefix = "ah_";

    /// <summary>With https, browsers accept a __Host- cookie only from this exact host, so a workspace on a sibling name cannot plant one.</summary>
    public static string Name(string name, string scheme) => scheme == "https" ? HostPrefix + name : name;

    public static bool IsOurs(string name) =>
        (name.StartsWith(HostPrefix, StringComparison.Ordinal) ? name[HostPrefix.Length..] : name).StartsWith(OurPrefix, StringComparison.Ordinal);

    public static CookieOptions Options(string scheme, SameSiteMode sameSite, TimeSpan lifetime) => new()
    {
        HttpOnly = true, Secure = scheme == "https", SameSite = sameSite, Path = "/", MaxAge = lifetime, IsEssential = true
    };
}
