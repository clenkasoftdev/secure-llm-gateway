using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace Gateway.ApiTests;

public sealed class EntraIdAuthenticationTests(GatewayApiFactory factory) : IClassFixture<GatewayApiFactory>
{
    private const string Body = """{"messages":[{"role":"user","content":"hi"}]}""";

    private async Task<(HttpStatusCode Status, string Challenge)> PostWithTokenAsync(string token)
    {
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var content = new StringContent(Body, Encoding.UTF8, "application/json");
        using var response = await client.PostAsync(new Uri("/v1/chat", UriKind.Relative), content, TestContext.Current.CancellationToken);
        return (response.StatusCode, response.Headers.WwwAuthenticate.ToString());
    }

    [Fact]
    public async Task Token_with_app_role_is_accepted()
    {
        var (status, _) = await PostWithTokenAsync(TestTokens.Create());

        Assert.Equal(HttpStatusCode.OK, status);
    }

    [Fact]
    public async Task V1_token_with_appid_instead_of_azp_is_accepted()
    {
        var (status, _) = await PostWithTokenAsync(TestTokens.Create(clientClaim: "appid"));

        Assert.Equal(HttpStatusCode.OK, status);
    }

    public static TheoryData<string, string> RejectedTokens() => new()
    {
        { "missing app role", TestTokens.Create(roles: []) },
        { "other app role", TestTokens.Create(roles: ["Something.Else"]) },
        { "no calling app", TestTokens.Create(clientClaim: null) },
        { "wrong audience", TestTokens.Create(audience: "api://another-api") },
        { "wrong issuer", TestTokens.Create(issuer: "https://login.microsoftonline.com/another-tenant/v2.0") },
        { "expired", TestTokens.Create(expires: DateTime.UtcNow.AddMinutes(-5)) },
        { "signed by untrusted key", TestTokens.Create(foreignKey: true) },
        { "unsigned (alg none)", TestTokens.Unsigned() },
        { "not a jwt", "not-a-token" },
    };

    [Theory]
    [MemberData(nameof(RejectedTokens))]
    public async Task Invalid_tokens_get_an_identical_401(string reason, string token)
    {
        var (status, challenge) = await PostWithTokenAsync(token);

        Assert.True(status == HttpStatusCode.Unauthorized, reason);
        // No error details in the header: the reason for the rejection is never revealed.
        Assert.Equal("Bearer", challenge);
    }

    [Fact]
    public async Task Api_keys_still_work_alongside_entra_id()
    {
        var (status, _) = await PostWithTokenAsync(GatewayApiFactory.ApiKey);

        Assert.Equal(HttpStatusCode.OK, status);
    }
}
