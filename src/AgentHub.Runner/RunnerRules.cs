using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AgentHub.Core.Workspaces;

namespace AgentHub.Runner;

public static partial class RunnerRules
{
    [GeneratedRegex(@"\A[a-z][a-z0-9-]{1,30}\z", RegexOptions.CultureInvariant)]
    private static partial Regex UsernamePattern();

    public static bool IsUsername(string? value) => value is not null && UsernamePattern().IsMatch(value);

    public static bool TokenMatches(string expected, string? presented)
    {
        if (string.IsNullOrEmpty(expected) || string.IsNullOrEmpty(presented)) return false;
        // Hashing first gives both sides the same length, so the comparison time says nothing about it.
        return CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(expected)),
            SHA256.HashData(Encoding.UTF8.GetBytes(presented)));
    }

    public static void Check(WorkspaceSpec? spec)
    {
        if (spec is null) throw Invalid("بدنهٔ درخواست خالی است.");
        // Below 1000 are system accounts; the range above 60000 is reserved by Debian.
        if (spec.LinuxUid is < 1000 or > 59999) throw Invalid("شناسهٔ لینوکسی فضای کار باید بین 1000 و 59999 باشد.");
        if (!double.IsFinite(spec.CpuLimit) || spec.CpuLimit is < 0.1 or > 256) throw Invalid("سقف پردازنده معتبر نیست.");
        if (spec.MemoryMb is < 512 or > 1024 * 1024) throw Invalid("سقف حافظه باید دست‌کم 512 مگابایت باشد.");
        // The key ends up in JSON, TOML and HTTP headers inside the workspace.
        if (string.IsNullOrEmpty(spec.DeviceKey) || spec.DeviceKey.Any(c => c is <= ' ' or > '~' or '"' or '\\'))
            throw Invalid("کلید دستگاه معتبر نیست.");
        if (!IsHttpUrl(spec.GatewayBaseUrl)) throw Invalid("نشانی درگاه معتبر نیست.");
    }

    public static bool IsHttpUrl(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.Scheme is "http" or "https"
        && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0;

    public static RunnerException Invalid(string message) => new("invalid", message);
}
