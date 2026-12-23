using System.ClientModel.Primitives;
using Azure.Identity;
using Gateway.Core.Providers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Options;

namespace Gateway.Infrastructure.Providers.AzureOpenAI;

internal static class AzureOpenAIRegistration
{
    /// <summary>
    /// Registers the Azure OpenAI provider: options (validated at startup), the managed identity's token
    /// policy, and a typed HttpClient with a resilience pipeline tuned for a model's latency.
    /// </summary>
    public static IServiceCollection AddAzureOpenAIProvider(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<AzureOpenAIOptions>()
            .Bind(configuration.GetSection(AzureOpenAIOptions.SectionName))
            // The same identity as telemetry unless set explicitly: one setting in Azure, not two.
            .PostConfigure(o => o.ManagedIdentityClientId ??= configuration["AZURE_CLIENT_ID"])
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<AzureOpenAIOptions>, AzureOpenAIOptionsValidator>();

        // One token policy for the process: it caches the token and refreshes it before it expires, so
        // the identity endpoint is not asked on every call. ManagedIdentityCredential and nothing else:
        // in Azure there is exactly one acceptable credential, and DefaultAzureCredential would also
        // try others (ADR-0017). Keyed, so no other component picks it up by accident.
        services.AddKeyedSingleton<AuthenticationPolicy>(AzureOpenAIProvider.ProviderName, (sp, _) =>
        {
            var settings = sp.GetRequiredService<IOptions<AzureOpenAIOptions>>().Value;
            var credential = new ManagedIdentityCredential(
                ManagedIdentityId.FromUserAssignedClientId(settings.ManagedIdentityClientId!));
            return new BearerTokenPolicy(credential, settings.TokenScope);
        });

        // Typed client via IHttpClientFactory: pooled connections with periodic DNS refresh.
        services.AddHttpClient<ILlmProvider, AzureOpenAIProvider>(client =>
            {
                // One owner for timeouts: the resilience pipeline, not HttpClient's own 100 s default.
                client.Timeout = Timeout.InfiniteTimeSpan;
            })
            .AddAzureOpenAIResilience();

        return services;
    }

    /// <summary>
    /// Standard resilience pipeline, tuned for a slow external dependency. Strategies, outermost first:
    /// rate limiter → total timeout → retry → circuit breaker → attempt timeout.
    /// </summary>
    private static IHttpClientBuilder AddAzureOpenAIResilience(this IHttpClientBuilder builder)
    {
        builder.AddStandardResilienceHandler().Configure((HttpStandardResilienceOptions resilience, IServiceProvider services) =>
        {
            var settings = services.GetRequiredService<IOptions<AzureOpenAIOptions>>().Value;

            resilience.AttemptTimeout.Timeout = settings.AttemptTimeout;
            resilience.TotalRequestTimeout.Timeout = settings.TotalTimeout;

            // Retries for 429, 5xx, 408 and timeouts, the handler's defaults. A Retry-After header from
            // Azure (sent with 429) is honoured. Retrying a completion is safe: it has no side effects,
            // but a retried attempt that the provider had already processed is billed again, which is
            // why the number is small.
            resilience.Retry.MaxRetryAttempts = settings.MaxRetries;
            resilience.Retry.Delay = TimeSpan.FromSeconds(1);

            // Stop calling a provider that keeps failing: after half of at least 10 calls in the window
            // fail, reject at once for 30 s. A content filter decision (400) is an answer, not a failure,
            // and does not count. The window must be at least twice the attempt timeout.
            resilience.CircuitBreaker.SamplingDuration = settings.AttemptTimeout * 2;
            resilience.CircuitBreaker.MinimumThroughput = 10;
            resilience.CircuitBreaker.FailureRatio = 0.5;
            resilience.CircuitBreaker.BreakDuration = TimeSpan.FromSeconds(30);
        });

        return builder;
    }
}
