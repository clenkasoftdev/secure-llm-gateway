using Gateway.Core.Audit;
using Gateway.Core.Budgets;
using Gateway.Core.Guardrails;
using Gateway.Core.Providers;
using Gateway.Core.Routing;
using Gateway.Infrastructure.Audit;
using Gateway.Infrastructure.Authentication;
using Gateway.Infrastructure.Budgets;
using Gateway.Infrastructure.Guardrails;
using Gateway.Infrastructure.Providers;
using Gateway.Infrastructure.Providers.AzureOpenAI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Gateway.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddGatewayInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        // ValidateOnStart: a misconfiguration (e.g. missing BaseAddress) stops the app at startup,
        // instead of surfacing as 503s on the first requests in production.
        services.AddOptions<GuardrailsOptions>()
            .Bind(configuration.GetSection(GuardrailsOptions.SectionName))
            .ValidateDataAnnotations()
            .Validate(o => o.TotalTimeout > o.AttemptTimeout, "Guardrails:TotalTimeout must be greater than Guardrails:AttemptTimeout.")
            .ValidateOnStart();

        // Typed client via IHttpClientFactory: pooled connections with periodic DNS refresh.
        // (new HttpClient per call exhausts sockets; one static HttpClient never sees DNS changes.)
        services.AddHttpClient<IGuardrailsClient, HttpGuardrailsClient>((sp, client) =>
            {
                var baseAddress = sp.GetRequiredService<IOptions<GuardrailsOptions>>().Value.BaseAddress!;
                client.BaseAddress = WithTrailingSlash(baseAddress);

                // HttpClient's own default timeout (100 s) would sit on top of the pipeline's
                // timeouts. One owner for timeouts: the resilience pipeline.
                client.Timeout = Timeout.InfiniteTimeSpan;
            })
            .AddGuardrailsResilience();

        // API keys: the section holds only key IDs and hashes; the pepper comes from a secret store.
        // A missing or too-short pepper stops the app at startup rather than weakening every key.
        services.AddOptions<ApiKeyOptions>()
            .Bind(configuration.GetSection(ApiKeyOptions.SectionName))
            .ValidateDataAnnotations()
            .Validate(o => IsStrongPepper(o.Pepper), "Authentication:ApiKeys:Pepper must be base64 and decode to at least 32 bytes.")
            .Validate(o => o.Keys.All(k => k.ClientId is not null && k.KeyId is not null && k.SecretHash is not null), "Every API key entry needs KeyId, ClientId and SecretHash.")
            .Validate(o => o.Keys.Select(k => k.KeyId).Distinct(StringComparer.Ordinal).Count() == o.Keys.Count, "API key IDs must be unique.")
            .ValidateOnStart();
        services.AddSingleton<ApiKeyValidator>();

        // Token budgets. TryAdd: tests can register their own TimeProvider before this runs.
        services.AddOptions<BudgetOptions>()
            .Bind(configuration.GetSection(BudgetOptions.SectionName))
            .ValidateDataAnnotations()
            .Validate(o => o.Clients.Values.All(limit => limit > 0), "Budgets:Clients limits must be positive.")
            .ValidateOnStart();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<ITokenBudget, InMemoryTokenBudget>();

        services.AddSingleton<IAuditSink, LoggingAuditSink>();

        // The LLM provider and its model catalog (ADR-0017). Invalid settings stop the app at startup.
        services.AddOptions<LlmOptions>()
            .Bind(configuration.GetSection(LlmOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<LlmOptions>, LlmOptionsValidator>();

        // The provider is chosen once at startup. An unknown value stops the app rather than
        // silently falling back to some default provider.
        var llm = configuration.GetSection(LlmOptions.SectionName).Get<LlmOptions>() ?? new LlmOptions();
        switch (llm.Provider)
        {
            case LlmProviderKind.Mock:
                services.AddSingleton<ILlmProvider, MockProvider>();
                break;
            case LlmProviderKind.AzureOpenAI:
                services.AddAzureOpenAIProvider(configuration);
                break;
            default:
                throw new InvalidOperationException($"Unsupported LLM provider '{llm.Provider}'.");
        }

        // Every route leads to the provider registered above. Built from the provider's own name, so a
        // test that swaps the provider gets a catalog that matches it.
        services.AddSingleton<IModelCatalog>(sp => new ModelCatalog(
            sp.GetRequiredService<ILlmProvider>().Name,
            sp.GetRequiredService<IOptions<LlmOptions>>().Value.Models));

        return services;
    }

    private static bool IsStrongPepper(string? pepper)
    {
        if (pepper is null)
        {
            return false;
        }

        var buffer = new byte[pepper.Length];
        return Convert.TryFromBase64String(pepper, buffer, out var length) && length >= 32;
    }

    // Uri trap: new Uri(new Uri("http://host/api"), "v1/inspect") gives http://host/v1/inspect,
    // because "api" is REPLACED. With a trailing slash it gives http://host/api/v1/inspect.
    // Normalizing here removes that configuration footgun.
    private static Uri WithTrailingSlash(Uri uri) =>
        uri.AbsoluteUri.EndsWith('/') ? uri : new Uri(uri.AbsoluteUri + "/");
}
