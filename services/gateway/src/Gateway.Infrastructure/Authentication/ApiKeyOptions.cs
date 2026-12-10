using System.ComponentModel.DataAnnotations;

namespace Gateway.Infrastructure.Authentication;

/// <summary>
/// API key configuration. Contains only key IDs and HMAC hashes, never usable keys,
/// so this section can be stored in ordinary configuration. The pepper is the one secret:
/// it comes from a secret store (Key Vault, user secrets, environment), never from a committed file.
/// </summary>
public sealed class ApiKeyOptions
{
    public const string SectionName = "Authentication:ApiKeys";

    /// <summary>Base64-encoded server-side secret mixed into every key hash. At least 32 bytes.</summary>
    [Required]
    public string? Pepper { get; set; }

    public IList<ApiKeyEntry> Keys { get; } = [];
}

public sealed class ApiKeyEntry
{
    /// <summary>Public identifier of the key (16 lower-case hex characters); not a secret.</summary>
    [Required]
    [RegularExpression("^[0-9a-f]{16}$")]
    public string? KeyId { get; set; }

    /// <summary>The caller this key belongs to. Used for rate limits, budgets and audit.</summary>
    [Required]
    public string? ClientId { get; set; }

    /// <summary>HMAC-SHA256(pepper, secret) as 64 lower-case hex characters.</summary>
    [Required]
    [RegularExpression("^[0-9a-f]{64}$")]
    public string? SecretHash { get; set; }
}
