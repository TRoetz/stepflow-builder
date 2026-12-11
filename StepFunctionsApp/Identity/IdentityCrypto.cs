using System.Security.Cryptography;
using System.Text;

namespace StepFunctionsApp.Identity;

/// <summary>
/// Password and token hashing for the ported identity model. Windshift stores bcrypt password hashes;
/// the standalone store uses PBKDF2 (built into the BCL, no new dependency) because the standalone user
/// store is separate from Windshift's — no hash compatibility is required across the two. Integration
/// mode delegates authentication to Windshift, which keeps its own bcrypt. PATs are stored as SHA-256
/// hashes; the plaintext is shown exactly once at creation (mirroring Windshift's APITokenResponse).
/// </summary>
public static class IdentityCrypto
{
    private const int Pbkdf2Iterations = 100_000;
    private const int SaltSize = 16;
    private const int HashSize = 32;

    /// <summary>PBKDF2-SHA256 hash formatted as pbkdf2$iterations$saltB64$hashB64.</summary>
    public static string HashPassword(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, Pbkdf2Iterations, HashAlgorithmName.SHA256, HashSize);
        return $"pbkdf2${Pbkdf2Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    /// <summary>Constant-time password verification against a stored <see cref="HashPassword"/> value.</summary>
    public static bool VerifyPassword(string password, string? stored)
    {
        if (string.IsNullOrEmpty(password) || string.IsNullOrEmpty(stored)) return false;
        var parts = stored.Split('$');
        if (parts.Length != 4 || parts[0] != "pbkdf2") return false;
        if (!int.TryParse(parts[1], out var iterations) || iterations <= 0) return false;
        byte[] salt, hash;
        try
        {
            salt = Convert.FromBase64String(parts[2]);
            hash = Convert.FromBase64String(parts[3]);
        }
        catch (FormatException)
        {
            return false;
        }

        var candidate = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, hash.Length);
        return CryptographicOperations.FixedTimeEquals(candidate, hash);
    }

    /// <summary>Generates a PAT plaintext with the given prefix. Store <see cref="HashToken"/> of the result.</summary>
    public static string GenerateToken(string prefix) => prefix + UrlSafe(RandomNumberGenerator.GetBytes(32));

    /// <summary>SHA-256 hex of a token, used for storage and lookup.</summary>
    public static string HashToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

    /// <summary>Leading characters of a token kept for display (mirrors Windshift's token_prefix).</summary>
    public static string TokenPrefixOf(string token, int length = 12) =>
        string.IsNullOrEmpty(token) ? "" : token.Length <= length ? token : token[..length];

    /// <summary>Random opaque session token for the login cookie.</summary>
    public static string GenerateSessionToken() => UrlSafe(RandomNumberGenerator.GetBytes(32));

    private static string UrlSafe(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}