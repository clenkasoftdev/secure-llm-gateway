using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;

namespace Gateway.ApiTests;

public sealed class BudgetTests(GatewayApiFactory factory) : IClassFixture<GatewayApiFactory>
{
    // max_tokens 1024 (the default) is reserved up front, so a 100-token daily limit refuses this request.
    private const string LargeRequest = """{"messages":[{"role":"user","content":"hi"}]}""";

    private WebApplicationFactory<Program> WithBudget(long dailyLimit, long? apiKeyClientLimit = null) =>
        factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration(
            (_, configuration) =>
            {
                var settings = new Dictionary<string, string?>
                {
                    ["Budgets:DailyTokenLimit"] = dailyLimit.ToString(System.Globalization.CultureInfo.InvariantCulture),
                };
                if (apiKeyClientLimit is { } limit)
                {
                    settings[$"Budgets:Clients:{GatewayApiFactory.ClientId}"] = limit.ToString(System.Globalization.CultureInfo.InvariantCulture);
                }

                configuration.AddInMemoryCollection(settings);
            }));

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string bearerToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/v1/chat", UriKind.Relative))
        {
            Content = new StringContent(LargeRequest, Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        return await client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Exhausted_budget_returns_429_with_reset_time()
    {
        using var app = WithBudget(dailyLimit: 100);
        using var client = app.CreateClient();

        using var response = await PostAsync(client, GatewayApiFactory.ApiKey);

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.True(response.Headers.RetryAfter?.Delta > TimeSpan.Zero);

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        // Not the rate-limit type: the client must wait for the next period, not a few seconds.
        Assert.Equal("urn:secure-llm-gateway:problem:budget-exceeded", json.RootElement.GetProperty("type").GetString());
        Assert.True(json.RootElement.GetProperty("resets_at").GetDateTimeOffset() > DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task Per_client_override_applies_only_to_that_client()
    {
        using var app = WithBudget(dailyLimit: 100, apiKeyClientLimit: 1_000_000);
        using var client = app.CreateClient();

        using var apiKeyClient = await PostAsync(client, GatewayApiFactory.ApiKey);
        using var entraIdClient = await PostAsync(client, TestTokens.Create());

        Assert.Equal(HttpStatusCode.OK, apiKeyClient.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, entraIdClient.StatusCode);
    }

    [Fact]
    public void Startup_fails_with_a_non_positive_limit()
    {
        using var app = WithBudget(dailyLimit: 0);

        var error = Assert.ThrowsAny<Exception>(() => app.CreateClient());

        Assert.Contains("DailyTokenLimit", error.ToString(), StringComparison.Ordinal);
    }
}
