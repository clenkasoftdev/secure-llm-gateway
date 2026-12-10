using System.Collections.Frozen;
using System.Security.Cryptography;
using Microsoft.Extensions.Options;

namespace Gateway.Infrastructure.Authentication;

/// <summary>Verifies presented API keys against the configured key hashes.</summary>
public sealed class ApiKeyValidator
{
    private readonly byte[] _pepper;
    private readonly FrozenDictionary<string, (string ClientId, byte[] Hash)> _keys;

    // Compared against when the key ID is unknown, so that case costs the same work
    // as a known ID with a wrong secret (see Validate).
    private readonly byte[] _decoyHash = new byte[32];

    public ApiKeyValidator(IOptions<ApiKeyOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var settings = options.Value;

        _pepper = Convert.FromBase64String(settings.Pepper!);

        // Frozen: built once at startup, read-only and optimised for lookups afterwards.
        _keys = settings.Keys.ToFrozenDictionary(
            key => key.KeyId!,
            key => (key.ClientId!, Convert.FromHexString(key.SecretHash!)),
            StringComparer.Ordinal);
    }

    /// <summary>Returns the client ID for a valid key, or null. Never says WHY a key was rejected.</summary>
    public string? Validate(string? presented)
    {
        // A malformed key is rejected immediately: its format is not a secret.
        if (!ApiKeyFormat.TryParse(presented, out var keyId, out var secret))
        {
            return null;
        }

        var known = _keys.TryGetValue(keyId, out var entry);

        // Always compute and compare, even for an unknown key ID, so response time does not
        // reveal which key IDs exist. FixedTimeEquals takes the same time wherever the bytes
        // differ, so an attacker cannot recover the hash byte by byte from timing either.
        var actual = ApiKeyHasher.Hash(_pepper, secret);
        var expected = known ? entry.Hash : _decoyHash;
        var matches = CryptographicOperations.FixedTimeEquals(actual, expected);

        return known && matches ? entry.ClientId : null;
    }
}
