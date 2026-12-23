using Gateway.Core.Providers;
using Gateway.Core.Routing;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Gateway.ApiTests;

/// <summary>
/// Llm:Provider selects the adapter at startup. These tests build the host only: they make no request,
/// so nothing contacts Azure or Entra ID.
/// </summary>
public sealed class ProviderSelectionTests(GatewayApiFactory factory) : IClassFixture<GatewayApiFactory>
{
    private static readonly Dictionary<string, string?> AzureOpenAI = new()
    {
        ["Llm:Provider"] = "AzureOpenAI",
        ["Llm:Models:default"] = "chat",
        ["Llm:AzureOpenAI:Endpoint"] = "https://oai-test.openai.azure.com/",
        ["Llm:AzureOpenAI:ManagedIdentityClientId"] = "00000000-0000-0000-0000-000000000001",
    };

    // UseSetting, not ConfigureAppConfiguration: the provider is chosen while services are registered,
    // and with minimal hosting only settings given to the builder up front are visible at that point.
    private WebApplicationFactory<Program> WithSettings(Dictionary<string, string?> settings) =>
        factory.WithWebHostBuilder(builder =>
        {
            foreach (var (key, value) in settings)
            {
                builder.UseSetting(key, value);
            }
        });

    [Fact]
    public void The_mock_is_the_default()
    {
        Assert.Equal("mock", factory.Services.GetRequiredService<ILlmProvider>().Name);
    }

    [Fact]
    public void AzureOpenAI_is_selected_and_routes_the_default_alias_to_its_deployment()
    {
        using var app = WithSettings(AzureOpenAI);

        var provider = app.Services.GetRequiredService<ILlmProvider>();
        Assert.Equal("azure.ai.openai", provider.Name);

        Assert.True(app.Services.GetRequiredService<IModelCatalog>().TryResolve(null, out var route));
        Assert.Equal(new ModelRoute("default", "azure.ai.openai", "chat"), route);
    }

    [Fact]
    public void AzureOpenAI_without_an_endpoint_does_not_start()
    {
        var settings = new Dictionary<string, string?>(AzureOpenAI) { ["Llm:AzureOpenAI:Endpoint"] = "" };
        using var app = WithSettings(settings);

        // Fail fast at startup (ValidateOnStart), not on the first chat request.
        var exception = Assert.ThrowsAny<Exception>(() => app.Services);
        var failures = Flatten(exception).OfType<OptionsValidationException>().SelectMany(e => e.Failures);
        Assert.Contains(failures, f => f.Contains("Llm:AzureOpenAI:Endpoint", StringComparison.Ordinal));
    }

    private static IEnumerable<Exception> Flatten(Exception exception) =>
        exception is AggregateException aggregate
            ? aggregate.InnerExceptions.SelectMany(Flatten)
            : exception.InnerException is null ? [exception] : [exception, .. Flatten(exception.InnerException)];
}
