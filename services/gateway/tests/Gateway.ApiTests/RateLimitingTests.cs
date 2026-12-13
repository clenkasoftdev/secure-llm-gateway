using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;

namespace Gateway.ApiTests;

public sealed class RateLimitingTests(GatewayApiFactory factory) : IClassFixture<GatewayApiFactory>
{
    private const string Body = """{"messages":[{"role":"user","content":"hi"}]}""";
    private const string WrongKey = "slg_0123456789abcdef.AbCdEfGhIjKlMnOpQrStUvWxYz0123456789-_AbCdX";

    // Each call builds a fresh app, so every test starts with full buckets. A one-hour replenishment
    // period means no token comes back during the test: the outcome does not depend on timing.
    private WebApplicationFactory<Program> WithLimits(int clients, int anonymous) =>
        factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration(
            (_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["RateLimiting:Clients:TokenLimit"] = clients.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["RateLimiting:Clients:ReplenishmentPeriod"] = "01:00:00",
                ["RateLimiting:Anonymous:TokenLimit"] = anonymous.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["RateLimiting:Anonymous:ReplenishmentPeriod"] = "01:00:00",
            })));

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string? bearerToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/v1/chat", UriKind.Relative))
        {
            Content = new StringContent(Body, Encoding.UTF8, "application/json"),
        };
        if (bearerToken is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        }

        return await client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Client_is_limited_after_its_burst()
    {
        using var app = WithLimits(clients: 2, anonymous: 100);
        using var client = app.CreateClient();

        using var first = await PostAsync(client, GatewayApiFactory.ApiKey);
        using var second = await PostAsync(client, GatewayApiFactory.ApiKey);
        using var third = await PostAsync(client, GatewayApiFactory.ApiKey);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, third.StatusCode);

        // Retry-After tells the client when to come back; the body is problem details with a stable type.
        Assert.True(third.Headers.RetryAfter?.Delta > TimeSpan.Zero);
        Assert.Contains(
            "urn:secure-llm-gateway:problem:rate-limited",
            await third.Content.ReadAsStringAsync(TestContext.Current.CancellationToken),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task Clients_have_separate_buckets()
    {
        using var app = WithLimits(clients: 1, anonymous: 100);
        using var client = app.CreateClient();

        using var apiKeyFirst = await PostAsync(client, GatewayApiFactory.ApiKey);
        using var apiKeySecond = await PostAsync(client, GatewayApiFactory.ApiKey);
        using var entraIdClient = await PostAsync(client, TestTokens.Create());

        Assert.Equal(HttpStatusCode.OK, apiKeyFirst.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, apiKeySecond.StatusCode);
        // A different client (here: an Entra ID app) is unaffected by the first client's usage.
        Assert.Equal(HttpStatusCode.OK, entraIdClient.StatusCode);
    }

    [Fact]
    public async Task Requests_with_wrong_credentials_are_throttled_too()
    {
        using var app = WithLimits(clients: 100, anonymous: 2);
        using var client = app.CreateClient();

        using var first = await PostAsync(client, WrongKey);
        using var second = await PostAsync(client, WrongKey);
        using var third = await PostAsync(client, WrongKey);

        Assert.Equal(HttpStatusCode.Unauthorized, first.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, second.StatusCode);
        // Key guessing hits the limit as well: the limiter runs before authorization.
        Assert.Equal(HttpStatusCode.TooManyRequests, third.StatusCode);
    }

    [Fact]
    public async Task Health_probes_are_never_limited()
    {
        using var app = WithLimits(clients: 1, anonymous: 1);
        using var client = app.CreateClient();

        for (var i = 0; i < 5; i++)
        {
            using var response = await client.GetAsync(new Uri("/healthz", UriKind.Relative), TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
    }

    [Fact]
    public void Startup_fails_with_invalid_limits()
    {
        using var app = WithLimits(clients: 0, anonymous: 10);

        var error = Assert.ThrowsAny<Exception>(() => app.CreateClient());

        Assert.Contains("RateLimiting", error.ToString(), StringComparison.Ordinal);
    }
}
