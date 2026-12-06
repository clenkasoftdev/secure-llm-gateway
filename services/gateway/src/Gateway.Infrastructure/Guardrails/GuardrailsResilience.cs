using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Options;

namespace Gateway.Infrastructure.Guardrails;

internal static class GuardrailsResilience
{
    /// <summary>
    /// Standard resilience pipeline, tuned for a fast internal dependency on the request path (ADR-0005).
    /// Strategies, outermost first: rate limiter → total timeout → retry → circuit breaker → attempt timeout.
    /// </summary>
    public static IHttpClientBuilder AddGuardrailsResilience(this IHttpClientBuilder builder)
    {
        builder.AddStandardResilienceHandler().Configure((HttpStandardResilienceOptions resilience, IServiceProvider services) =>
        {
            var guardrails = services.GetRequiredService<IOptions<GuardrailsOptions>>().Value;

            // Guardrails is internal and fast. A slow answer is a broken answer: give up quickly
            // and fail closed (503) rather than hold the caller's request open.
            resilience.AttemptTimeout.Timeout = guardrails.AttemptTimeout;
            resilience.TotalRequestTimeout.Timeout = guardrails.TotalTimeout;

            // One retry covers a dropped keep-alive connection or a replica restart. More retries
            // would only delay the inevitable 503. Retrying a POST is normally unsafe, but
            // POST /v1/inspect is stateless and has no side effects.
            resilience.Retry.MaxRetryAttempts = 1;
            resilience.Retry.Delay = TimeSpan.FromMilliseconds(200);

            // Stop calling a dead service: after half of at least 10 calls fail, reject immediately
            // for 15 s. Requests then fail closed in microseconds instead of waiting for timeouts.
            // The pipeline validates at startup that the sampling window is at least twice the
            // attempt timeout; deriving it here keeps any AttemptTimeout setting valid.
            resilience.CircuitBreaker.SamplingDuration =
                TimeSpan.FromTicks(Math.Max(TimeSpan.FromSeconds(30).Ticks, guardrails.AttemptTimeout.Ticks * 2));
            resilience.CircuitBreaker.MinimumThroughput = 10;
            resilience.CircuitBreaker.FailureRatio = 0.5;
            resilience.CircuitBreaker.BreakDuration = TimeSpan.FromSeconds(15);
        });

        return builder;
    }
}
