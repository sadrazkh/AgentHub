using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace AgentHub.Core.Security;

/// <summary>Hub keys look like ahk_ + 43 url-safe characters. 256 random bits, so a plain SHA-256 lookup hash is enough.</summary>
public static class DeviceKeys
{
    public const string HeaderName = "X-AgentHub-Key";
    public const string Prefix = "ahk_";

    public static string Create() => Prefix + Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
    public static string Hash(string key) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
    public static string Hint(string key) => key[..Math.Min(10, key.Length)];
}
