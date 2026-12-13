using System.Security.Cryptography;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Gateway.ApiTests;

/// <summary>
/// Issues Entra-ID-shaped tokens for tests, signed with an RSA key generated per test run.
/// The gateway is configured to trust this key instead of downloading Microsoft's keys, so the
/// tests exercise the real validation code without any network access or Azure tenant.
/// </summary>
internal static class TestTokens
{
    public const string TenantId = "00000000-0000-0000-0000-000000000001";
    public const string Issuer = $"https://login.microsoftonline.com/{TenantId}/v2.0";
    public const string Audience = "api://secure-llm-gateway-test";
    public const string AppId = "11111111-1111-1111-1111-111111111111";
    public const string Role = "Gateway.Invoke";

    public static readonly RsaSecurityKey SigningKey = new(RSA.Create(2048)) { KeyId = "test-signing-key" };

    // A second key the gateway does NOT trust, for forged-signature tests.
    private static readonly RsaSecurityKey ForeignKey = new(RSA.Create(2048)) { KeyId = "foreign-key" };

    public static string Create(
        string issuer = Issuer,
        string audience = Audience,
        string? clientClaim = "azp",
        string[]? roles = null,
        DateTime? expires = null,
        bool foreignKey = false)
    {
        var expiresAt = expires ?? DateTime.UtcNow.AddMinutes(10);
        var claims = new Dictionary<string, object> { ["roles"] = roles ?? [Role] };
        if (clientClaim is not null)
        {
            claims[clientClaim] = AppId;
        }

        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = audience,
            Claims = claims,
            IssuedAt = expiresAt.AddMinutes(-15),
            NotBefore = expiresAt.AddMinutes(-15),
            Expires = expiresAt,
            SigningCredentials = new SigningCredentials(foreignKey ? ForeignKey : SigningKey, SecurityAlgorithms.RsaSha256),
        });
    }

    /// <summary>A token with "alg": "none" and no signature: must never be accepted.</summary>
    public static string Unsigned()
    {
        static string Encode(string json) => Base64UrlEncoder.Encode(json);
        var header = Encode("""{"alg":"none","typ":"JWT"}""");
        var payload = Encode($$"""{"iss":"{{Issuer}}","aud":"{{Audience}}","azp":"{{AppId}}","roles":["{{Role}}"],"exp":{{DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds()}}}""");
        return $"{header}.{payload}.";
    }
}
