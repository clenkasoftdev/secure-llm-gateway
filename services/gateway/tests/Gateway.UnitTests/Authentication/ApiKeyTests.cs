using System.Security.Cryptography;
using Gateway.Infrastructure.Authentication;
using Microsoft.Extensions.Options;

namespace Gateway.UnitTests.Authentication;

public sealed class ApiKeyTests
{
    // Known-answer vector, computed independently with Python's hmac module:
    //   hmac.new(b"0123456789abcdef0123456789abcdef", b"test-secret", hashlib.sha256).hexdigest()
    private const string Pepper = "MDEyMzQ1Njc4OWFiY2RlZjAxMjM0NTY3ODlhYmNkZWY=";
    private const string KnownAnswer = "3eff21ef1f015ead36109adf256b6cb992b791563b103d1b56c6e4b2e589f8cd";

    private const string KeyId = "0123456789abcdef";
    private const string Secret = "AbCdEfGhIjKlMnOpQrStUvWxYz0123456789-_AbCdE"; // 43 base64url chars
    private const string ValidKey = $"slg_{KeyId}.{Secret}";

    private static ApiKeyValidator CreateValidator()
    {
        var options = new ApiKeyOptions { Pepper = Pepper };
        options.Keys.Add(new ApiKeyEntry
        {
            KeyId = KeyId,
            ClientId = "team-a",
            SecretHash = Convert.ToHexStringLower(ApiKeyHasher.Hash(Convert.FromBase64String(Pepper), Secret)),
        });
        return new ApiKeyValidator(Options.Create(options));
    }

    [Fact]
    public void Hasher_matches_an_independent_hmac_implementation() =>
        Assert.Equal(KnownAnswer, Convert.ToHexStringLower(ApiKeyHasher.Hash(Convert.FromBase64String(Pepper), "test-secret")));

    [Fact]
    public void Valid_key_resolves_to_its_client() =>
        Assert.Equal("team-a", CreateValidator().Validate(ValidKey));

    [Fact]
    public void Wrong_secret_is_rejected()
    {
        var tampered = ValidKey[..^1] + (ValidKey[^1] == 'A' ? 'B' : 'A');

        Assert.Null(CreateValidator().Validate(tampered));
    }

    [Fact]
    public void Unknown_key_id_is_rejected() =>
        Assert.Null(CreateValidator().Validate($"slg_fedcba9876543210.{Secret}"));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0123456789abcdef.AbCdEfGhIjKlMnOpQrStUvWxYz0123456789-_AbCdE")] // no prefix
    [InlineData("slg_0123456789abcdef-AbCdEfGhIjKlMnOpQrStUvWxYz0123456789-_AbCdE")] // wrong separator
    [InlineData("slg_0123456789ABCDEF.AbCdEfGhIjKlMnOpQrStUvWxYz0123456789-_AbCdE")] // upper-case key id
    [InlineData("slg_0123456789abcdef.AbCdEfGhIjKlMnOpQrStUvWxYz0123456789+/AbCdE")] // not base64url
    [InlineData("slg_0123456789abcdef.short")] // wrong length
    public void Malformed_keys_are_rejected(string? presented) =>
        Assert.Null(CreateValidator().Validate(presented));

    [Fact]
    public void Oversized_input_is_rejected_by_length_alone() =>
        Assert.False(ApiKeyFormat.TryParse("slg_" + new string('a', 100_000), out _, out _));

    [Fact]
    public void Generated_keys_round_trip_through_the_parser()
    {
        // Same construction as tools/new-api-key.cs.
        var keyId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
        var secret = System.Buffers.Text.Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

        Assert.True(ApiKeyFormat.TryParse($"slg_{keyId}.{secret}", out var parsedId, out var parsedSecret));
        Assert.Equal(keyId, parsedId);
        Assert.Equal(secret, parsedSecret);
    }
}
