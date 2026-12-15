using System.Net;
using System.Text;
using System.Text.Json;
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

    private sealed class FailingProvider : ILlmProvider
    {
        public string Name => "failing";

        public Task<ProviderCompletion> CompleteAsync(ProviderRequest request, CancellationToken cancellationToken) =>
            Task.FromException<ProviderCompletion>(new HttpRequestException($"upstream said: {InternalDetail}"));
    }
}
