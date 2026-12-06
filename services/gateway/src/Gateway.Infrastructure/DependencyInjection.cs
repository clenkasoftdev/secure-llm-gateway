using Gateway.Core.Guardrails;
using Gateway.Core.Providers;
using Gateway.Infrastructure.Guardrails;
using Gateway.Infrastructure.Providers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Gateway.Infrastructure;

public enum LlmProviderKind
{
    Mock,
}

public sealed class LlmOptions
{
    public const string SectionName = "Llm";

    public LlmProviderKind Provider { get; set; } = LlmProviderKind.Mock;
}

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

        services.AddOptions<LlmOptions>()
            .Bind(configuration.GetSection(LlmOptions.SectionName))
            .ValidateOnStart();

        // The provider is chosen once at startup. An unknown value stops the app rather than
        // silently falling back to some default provider.
        var llm = configuration.GetSection(LlmOptions.SectionName).Get<LlmOptions>() ?? new LlmOptions();
        switch (llm.Provider)
        {
            case LlmProviderKind.Mock:
                services.AddSingleton<ILlmProvider, MockProvider>();
                break;
            default:
                throw new InvalidOperationException($"Unsupported LLM provider '{llm.Provider}'.");
        }

        return services;
    }

    // Uri trap: new Uri(new Uri("http://host/api"), "v1/inspect") gives http://host/v1/inspect,
    // because "api" is REPLACED. With a trailing slash it gives http://host/api/v1/inspect.
    // Normalizing here removes that configuration footgun.
    private static Uri WithTrailingSlash(Uri uri) =>
        uri.AbsoluteUri.EndsWith('/') ? uri : new Uri(uri.AbsoluteUri + "/");
}
