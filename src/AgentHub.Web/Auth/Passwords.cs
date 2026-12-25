using AgentHub.Core.Data;
using Microsoft.AspNetCore.Identity;

namespace AgentHub.Web.Auth;

public static class Passwords
{
    public const int MinLength = 10, MaxLength = 200;

    private static readonly PasswordHasher<User> Hasher = new();
    private static readonly User Nobody = new();
    private static readonly string DummyHash = Hasher.HashPassword(Nobody, Guid.NewGuid().ToString());

    public static string Hash(string password) => Hasher.HashPassword(Nobody, password);

    /// <summary>With no hash (unknown user) the same work is done against a dummy, so timing tells nothing.</summary>
    public static bool Verify(string? hash, string? password)
    {
        if (password is null or { Length: > MaxLength }) password = "";
        var ok = Hasher.VerifyHashedPassword(Nobody, hash ?? DummyHash, password) != PasswordVerificationResult.Failed;
        return ok && hash is not null;
    }

    public static bool IsAcceptable(string? password) => password is { Length: >= MinLength and <= MaxLength };
}
