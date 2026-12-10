using System.Security.Cryptography;
using System.Text;

namespace Gateway.Infrastructure.Authentication;

/// <summary>
/// HMAC-SHA256 keyed with a server-side pepper (ADR-0011).
/// Why not a password hash (bcrypt, Argon2)? Those are slow on purpose, to protect LOW-entropy
/// human passwords against guessing. API keys carry 256 random bits; guessing is hopeless anyway,
/// and a slow hash would only add latency to every request.
/// Why not plain SHA-256? With the pepper, a leaked table of hashes cannot even be used to check
/// a guessed key, because the pepper is stored separately (secret store, not the key table).
/// </summary>
public static class ApiKeyHasher
{
    public static byte[] Hash(ReadOnlySpan<byte> pepper, string secret) =>
        HMACSHA256.HashData(pepper, Encoding.UTF8.GetBytes(secret));
}
