using System.ClientModel.Primitives;
using System.Net;
using Gateway.Core.Chat;
using Gateway.Core.Providers;
using Gateway.Infrastructure.Providers.AzureOpenAI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Gateway.UnitTests.Providers.AzureOpenAI;

/// <summary>
/// The provider as the container builds it: options binding, the token policy, and the resilience
/// pipeline between the library and the network. Only the network and Entra ID are replaced.
/// </summary>
public sealed class AzureOpenAIRegistrationTests : IDisposable
{
    private const string ClientId = "00000000-0000-0000-0000-000000000002";

    private readonly ScriptedAzureOpenAI _endpoint = new();
    private ServiceProvider? _services;

    public void Dispose()
    {
        _services?.Dispose();
        _endpoint.Dispose();
    }

    private ServiceProvider Build(Dictionary<string, string?>? settings = null)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(settings ?? new Dictionary<string, string?>
            {
                ["Llm:AzureOpenAI:Endpoint"] = "https://oai-test.openai.azure.com/",
                ["AZURE_CLIENT_ID"] = ClientId,
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAzureOpenAIProvider(configuration);

        // Replace what leaves the process: the network, and the token request to Entra ID.
        services.ConfigureHttpClientDefaults(http => http.ConfigurePrimaryHttpMessageHandler(() => _endpoint));
        services.AddKeyedSingleton<AuthenticationPolicy>(AzureOpenAIProvider.ProviderName, new FakeAuthenticationPolicy());

        return _services = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
    }

    private static Task<ProviderResult> CompleteAsync(ServiceProvider services) =>
        services.GetRequiredService<ILlmProvider>().CompleteAsync(
            new ProviderRequest("chat", [new ChatMessage(ChatRole.User, "Hi")], 50),
            TestContext.Current.CancellationToken);

    [Fact]
    public void Takes_the_identity_from_AZURE_CLIENT_ID_like_telemetry_does()
    {
        var options = Build().GetRequiredService<IOptions<AzureOpenAIOptions>>().Value;

        Assert.Equal(ClientId, options.ManagedIdentityClientId);
    }

    [Fact]
    public void An_explicit_identity_wins_over_AZURE_CLIENT_ID()
    {
        const string explicitId = "00000000-0000-0000-0000-000000000003";
        var options = Build(new Dictionary<string, string?>
        {
            ["Llm:AzureOpenAI:Endpoint"] = "https://oai-test.openai.azure.com/",
            ["Llm:AzureOpenAI:ManagedIdentityClientId"] = explicitId,
            ["AZURE_CLIENT_ID"] = ClientId,
        }).GetRequiredService<IOptions<AzureOpenAIOptions>>().Value;

        Assert.Equal(explicitId, options.ManagedIdentityClientId);
    }

    [Fact]
    public void Invalid_configuration_fails_at_startup()
    {
        var services = Build(new Dictionary<string, string?> { ["Llm:AzureOpenAI:Endpoint"] = "http://insecure.example/" });

        // What the host runs before it starts (ValidateOnStart). It validates every options type and
        // aggregates; the resilience options read these options too, so the failures can appear twice.
        var exception = Assert.ThrowsAny<Exception>(() => services.GetRequiredService<IStartupValidator>().Validate());
        var failures = (exception is AggregateException aggregate ? aggregate.InnerExceptions : [exception])
            .Select(e => Assert.IsType<OptionsValidationException>(e))
            .SelectMany(e => e.Failures)
            .ToArray();
        Assert.Contains(failures, f => f.Contains("Endpoint", StringComparison.Ordinal));
        Assert.Contains(failures, f => f.Contains("ManagedIdentityClientId", StringComparison.Ordinal));
    }

    [Fact]
    public void The_real_token_policy_uses_the_managed_identity_without_calling_it_yet()
    {
        // Without the test's replacement: building the policy must not contact Entra ID, so the app can
        // start before the identity endpoint is reachable. The token is requested on the first call.
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Llm:AzureOpenAI:Endpoint"] = "https://oai-test.openai.azure.com/",
            ["AZURE_CLIENT_ID"] = ClientId,
        }).Build();
        using var services = new ServiceCollection().AddLogging().AddAzureOpenAIProvider(configuration).BuildServiceProvider();

        var policy = services.GetRequiredKeyedService<AuthenticationPolicy>(AzureOpenAIProvider.ProviderName);

        Assert.IsType<BearerTokenPolicy>(policy);
        Assert.Same(policy, services.GetRequiredKeyedService<AuthenticationPolicy>(AzureOpenAIProvider.ProviderName));
    }

    [Fact]
    public async Task Retries_a_throttled_call_once_with_the_library_retries_switched_off()
    {
        // Exactly two requests: one 429 and the retry. With the library's own retries left on, there
        // would be more, multiplied inside each of ours.
        _endpoint
            .Then(() => AzureOpenAIResponses.Error(HttpStatusCode.TooManyRequests, "429", retryAfter: "0"))
            .Then(() => AzureOpenAIResponses.Completion());

        var result = await CompleteAsync(Build());

        Assert.IsType<ProviderResult.Completed>(result);
        Assert.Equal(2, _endpoint.CallCount);
    }

    [Fact]
    public async Task Gives_up_after_the_configured_retries()
    {
        _endpoint.Then(() => AzureOpenAIResponses.Error(HttpStatusCode.ServiceUnavailable, "server_error", retryAfter: "0"));

        var failure = await Assert.ThrowsAsync<ProviderFailureException>(() => CompleteAsync(Build()));

        Assert.Equal(ProviderFailureKind.Unavailable, failure.Kind);
        Assert.Equal(1 + new AzureOpenAIOptions().MaxRetries, _endpoint.CallCount);
    }

    [Fact]
    public async Task Does_not_retry_a_content_filter_decision()
    {
        // A filtered prompt is an answer: the same prompt would be filtered again, and billed again.
        _endpoint.Then(() => AzureOpenAIResponses.Error(HttpStatusCode.BadRequest, "content_filter"));

        var result = await CompleteAsync(Build());

        Assert.IsType<ProviderResult.Refused>(result);
        Assert.Equal(1, _endpoint.CallCount);
    }
}
