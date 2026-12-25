using System.Net;
using System.Text;
using System.Text.Json;
using Gateway.Core.Chat;
using Gateway.Core.Guardrails;
using Gateway.Core.Providers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Gateway.ApiTests;

public sealed class ProviderFailureTests(GatewayApiFactory factory) : IClassFixture<GatewayApiFactory>
{
    // Stands in for whatever an upstream error might carry: hostnames, request IDs, account details.
    private const string InternalDetail = "upstream-internal-detail-7f3a";

    [Fact]
    public async Task Provider_failure_returns_502_without_internal_details()
    {
        // Same host as every other API test, with only the provider replaced by one that fails.
        using var failing = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<ILlmProvider>();
            services.AddSingleton<ILlmProvider>(new FailingProvider());
        }));
        using var client = failing.CreateAuthenticatedClient();
        using var content = new StringContent(
            """{"messages":[{"role":"user","content":"hi"}]}""", Encoding.UTF8, "application/json");

        using var response = await client.PostAsync(
            new Uri("/v1/chat", UriKind.Relative), content, TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        using var json = JsonDocument.Parse(body);
        Assert.Equal(
            "urn:secure-llm-gateway:problem:provider-failed",
            json.RootElement.GetProperty("type").GetString());

        // The caller learns THAT the provider failed, never what it said: no message, no exception type.
        Assert.DoesNotContain(InternalDetail, body, StringComparison.Ordinal);
        Assert.DoesNotContain(nameof(HttpRequestException), body, StringComparison.Ordinal);

        // Logs keep only the exception type (for operators), not the message.
        Assert.DoesNotContain(factory.Logs.Entries, entry => entry.Contains(InternalDetail, StringComparison.Ordinal));

        // And the failure is audited like every other outcome.
        Assert.Contains(factory.Audit.Events, e =>
            e.Outcome == "provider_failed" && e.ClientId == GatewayApiFactory.ClientId);
    }

    [Theory]
    [InlineData(InspectionDirection.Input, "input")]
    [InlineData(InspectionDirection.Output, "output")]
    public async Task Provider_refusal_returns_422_as_its_own_problem_type(InspectionDirection direction, string expected)
    {
        using var refusing = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<ILlmProvider>();
            services.AddSingleton<ILlmProvider>(new RefusingProvider(direction));
        }));
        using var client = refusing.CreateAuthenticatedClient();
        using var content = new StringContent(
            """{"messages":[{"role":"user","content":"hi"}]}""", Encoding.UTF8, "application/json");

        using var response = await client.PostAsync(
            new Uri("/v1/chat", UriKind.Relative), content, TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        // 422 like a guardrails block (retrying will not help), but a separate type: the decision was
        // the provider's, so the client must not look for it in our policy.
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        using var json = JsonDocument.Parse(body);
        Assert.Equal("urn:secure-llm-gateway:problem:provider-refused", json.RootElement.GetProperty("type").GetString());
        Assert.Equal(expected, json.RootElement.GetProperty("direction").GetString());
        Assert.Equal("content_filter", json.RootElement.GetProperty("reason").GetString());

        Assert.Contains(factory.Audit.Events, e =>
            e.Outcome == "provider_refused" && e.BlockedDirection == expected && e.ClientId == GatewayApiFactory.ClientId);
    }

    [Fact]
    public async Task Output_limit_reached_returns_422_with_the_limit_and_a_hint()
    {
        using var limited = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<ILlmProvider>();
            services.AddSingleton<ILlmProvider>(new LimitReachingProvider());
        }));
        using var client = limited.CreateAuthenticatedClient();
        using var content = new StringContent(
            """{"messages":[{"role":"user","content":"hi"}],"max_tokens":200}""", Encoding.UTF8, "application/json");

        using var response = await client.PostAsync(
            new Uri("/v1/chat", UriKind.Relative), content, TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        // Not a 502: nothing failed upstream, and retrying with the same limit would end the same way.
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        using var json = JsonDocument.Parse(body);
        Assert.Equal("urn:secure-llm-gateway:problem:output-limit-reached", json.RootElement.GetProperty("type").GetString());
        Assert.Equal(200, json.RootElement.GetProperty("max_tokens").GetInt32());
        Assert.Contains("max_tokens", json.RootElement.GetProperty("detail").GetString(), StringComparison.Ordinal);

        Assert.Contains(factory.Audit.Events, e =>
            e.Outcome == "output_limit_reached" && e.ClientId == GatewayApiFactory.ClientId);
    }

    private sealed class LimitReachingProvider : ILlmProvider
    {
        public string Name => "limited";

        public Task<ProviderResult> CompleteAsync(ProviderRequest request, CancellationToken cancellationToken) =>
            Task.FromResult<ProviderResult>(new ProviderResult.OutputLimitReached(new TokenUsage(10, request.MaxOutputTokens)));
    }

    private sealed class RefusingProvider(InspectionDirection direction) : ILlmProvider
    {
        public string Name => "refusing";

        public Task<ProviderResult> CompleteAsync(ProviderRequest request, CancellationToken cancellationToken) =>
            Task.FromResult<ProviderResult>(new ProviderResult.Refused(direction, "content_filter", Usage: null));
    }

    private sealed class FailingProvider : ILlmProvider
    {
        public string Name => "failing";

        public Task<ProviderResult> CompleteAsync(ProviderRequest request, CancellationToken cancellationToken) =>
            Task.FromException<ProviderResult>(new HttpRequestException($"upstream said: {InternalDetail}"));
    }
}
