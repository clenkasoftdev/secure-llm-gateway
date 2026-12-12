using System.Net;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;

namespace Gateway.ApiTests;

public sealed class AuthenticationTests(GatewayApiFactory factory) : IClassFixture<GatewayApiFactory>
{
    private const string Body = """{"messages":[{"role":"user","content":"hi"}]}""";

    // Same key ID, last character of the secret changed.
    private const string WrongSecret = "Bearer slg_0123456789abcdef.AbCdEfGhIjKlMnOpQrStUvWxYz0123456789-_AbCdX";
    private const string UnknownKeyId = "Bearer slg_ffffffffffffffff.AbCdEfGhIjKlMnOpQrStUvWxYz0123456789-_AbCdE";

    private async Task<(HttpStatusCode Status, string? Challenge, string? ContentType)> PostAsync(string? authorization)
    {
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/v1/chat", UriKind.Relative))
        {
            Content = new StringContent(Body, Encoding.UTF8, "application/json"),
        };
        if (authorization is not null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", authorization);
        }

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        return (
            response.StatusCode,
            response.Headers.WwwAuthenticate.ToString(),
            response.Content.Headers.ContentType?.MediaType);
    }

    [Theory]
    [InlineData(null)]                                  // no credentials
    [InlineData("Basic dXNlcjpwYXNz")]                  // other scheme
    [InlineData("Bearer not-an-api-key")]               // bearer token that is not ours
    [InlineData("Bearer slg_tooshort")]                 // malformed key
    [InlineData(WrongSecret)]                           // valid key ID, wrong secret
    [InlineData(UnknownKeyId)]                          // well-formed, unknown key ID
    public async Task Rejected_requests_get_an_identical_401(string? authorization)
    {
        var (status, challenge, contentType) = await PostAsync(authorization);

        // Identical for every case: the response never reveals WHY a key was rejected.
        Assert.Equal(HttpStatusCode.Unauthorized, status);
        Assert.Equal("Bearer", challenge);
        Assert.Equal("application/problem+json", contentType);
    }

    [Theory]
    [InlineData("Bearer " + GatewayApiFactory.ApiKey)]
    [InlineData("bearer " + GatewayApiFactory.ApiKey)] // scheme names are case-insensitive (RFC 9110)
    public async Task Valid_key_is_accepted(string authorization)
    {
        var (status, _, _) = await PostAsync(authorization);

        Assert.Equal(HttpStatusCode.OK, status);
    }

    [Fact]
    public async Task Keys_never_appear_in_logs()
    {
        await PostAsync("Bearer " + GatewayApiFactory.ApiKey);
        await PostAsync(WrongSecret);

        Assert.NotEmpty(factory.Logs.Entries);
        Assert.DoesNotContain(factory.Logs.Entries, e => e.Contains(GatewayApiFactory.Secret, StringComparison.Ordinal));
        Assert.DoesNotContain(factory.Logs.Entries, e => e.Contains("AbCdX", StringComparison.Ordinal));
    }

    [Fact]
    public void Startup_fails_without_a_strong_pepper()
    {
        // 16 bytes: valid base64, but below the 32-byte minimum.
        using var weak = factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration(
            (_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Authentication:ApiKeys:Pepper"] = Convert.ToBase64String(new byte[16]),
            })));

        var error = Assert.ThrowsAny<Exception>(() => weak.CreateClient());

        Assert.Contains("Authentication:ApiKeys:Pepper", error.ToString(), StringComparison.Ordinal);
    }
}
