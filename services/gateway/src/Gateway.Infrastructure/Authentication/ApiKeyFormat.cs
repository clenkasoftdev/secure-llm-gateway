using System.Diagnostics.CodeAnalysis;

namespace Gateway.Infrastructure.Authentication;

/// <summary>
/// Key format: <c>slg_&lt;keyId&gt;.&lt;secret&gt;</c>, for example <c>slg_9f3a1c0b7d2e4f68.Xy...</c>
/// <list type="bullet">
/// <item><c>slg_</c> prefix: identifies the token type (routing between API key and JWT), and lets
/// secret scanners recognise a leaked key.</item>
/// <item>keyId: 8 random bytes as 16 hex characters. Public; selects the stored hash in O(1).</item>
/// <item>secret: 32 random bytes (256 bits) as 43 base64url characters. The actual secret.</item>
/// <item>"." as separator: it never occurs in base64url, so parsing is unambiguous.</item>
/// </list>
/// </summary>
public static class ApiKeyFormat
{
    public const string Prefix = "slg_";

    private const int KeyIdLength = 16;
    private const int SecretLength = 43;

    // prefix + keyId + "." + secret
    private const int KeyLength = 4 + KeyIdLength + 1 + SecretLength;

    public static bool LooksLikeApiKey(string token) =>
        token.StartsWith(Prefix, StringComparison.Ordinal);

    public static bool TryParse(
        string? presented,
        [NotNullWhen(true)] out string? keyId,
        [NotNullWhen(true)] out string? secret)
    {
        keyId = null;
        secret = null;

        // Exact length first: rejects oversized input before any further work is done on it.
        if (presented is null || presented.Length != KeyLength || !LooksLikeApiKey(presented))
        {
            return false;
        }

        var id = presented.AsSpan(Prefix.Length, KeyIdLength);
        var separator = presented[Prefix.Length + KeyIdLength];
        var value = presented.AsSpan(Prefix.Length + KeyIdLength + 1);

        if (separator != '.' || !IsLowerHex(id) || !IsBase64Url(value))
        {
            return false;
        }

        keyId = id.ToString();
        secret = value.ToString();
        return true;
    }

    private static bool IsLowerHex(ReadOnlySpan<char> text)
    {
        foreach (var c in text)
        {
            if (c is not ((>= '0' and <= '9') or (>= 'a' and <= 'f')))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsBase64Url(ReadOnlySpan<char> text)
    {
        foreach (var c in text)
        {
            if (c is not ((>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-' or '_'))
            {
                return false;
            }
        }

        return true;
    }
}
