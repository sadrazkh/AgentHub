using System.Security.Cryptography;
using System.Text;

namespace AgentHub.Core.Security;

/// <summary>AES-256-GCM for secrets at rest. Format: v1:base64(nonce|tag|cipher).</summary>
public sealed class SecretBox
{
    private readonly byte[] _key;

    public SecretBox(string masterKeyBase64)
    {
        byte[] key;
        try { key = Convert.FromBase64String(masterKeyBase64); }
        catch (FormatException e) { throw new InvalidOperationException("AgentHub:MasterKey must be base64.", e); }
        if (key.Length != 32) throw new InvalidOperationException("AgentHub:MasterKey must be 32 bytes, base64 encoded.");
        _key = key;
    }

    public string Encrypt(string plain)
    {
        var data = Encoding.UTF8.GetBytes(plain);
        var buf = new byte[12 + 16 + data.Length];
        RandomNumberGenerator.Fill(buf.AsSpan(0, 12));
        using var gcm = new AesGcm(_key, 16);
        gcm.Encrypt(buf.AsSpan(0, 12), data, buf.AsSpan(28), buf.AsSpan(12, 16));
        return "v1:" + Convert.ToBase64String(buf);
    }

    public string Decrypt(string boxed)
    {
        if (!boxed.StartsWith("v1:", StringComparison.Ordinal)) throw new CryptographicException("Unknown secret format.");
        var buf = Convert.FromBase64String(boxed[3..]);
        var plain = new byte[buf.Length - 28];
        using var gcm = new AesGcm(_key, 16);
        gcm.Decrypt(buf.AsSpan(0, 12), buf.AsSpan(28), buf.AsSpan(12, 16), plain);
        return Encoding.UTF8.GetString(plain);
    }
}
