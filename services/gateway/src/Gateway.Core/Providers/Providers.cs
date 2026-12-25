using Gateway.Core.Chat;
using Gateway.Core.Guardrails;

namespace Gateway.Core.Providers;

/// <summary>
/// What a provider receives: messages that have already been redacted, and the provider-side model
/// (for Azure OpenAI, the deployment name) that the model catalog resolved from the client's request.
/// </summary>
public sealed record ProviderRequest(string Model, IReadOnlyList<ChatMessage> Messages, int MaxOutputTokens);

/// <summary>A generated completion. <see cref="Model"/> is the model the provider reports, which can be more specific than the one requested.</summary>
public sealed record ProviderCompletion(string Model, string Content, TokenUsage Usage);

/// <summary>
/// Every way a provider call can end without an error. A closed set, like <see cref="ChatOutcome"/>:
/// the private constructor means only the cases nested here exist.
/// <para>
/// Refusals are results, not exceptions: a provider's content filter turning a request down is an
/// expected answer, and the caller must handle it on purpose. Exceptions are for calls that failed
/// (see <see cref="ProviderFailureException"/>).
/// </para>
/// </summary>
public abstract record ProviderResult
{
    private ProviderResult()
    {
    }

    public sealed record Completed(ProviderCompletion Completion) : ProviderResult;

    /// <summary>
    /// The provider's own policy refused the request: the prompt (<see cref="InspectionDirection.Input"/>)
    /// or the completion it generated (<see cref="InspectionDirection.Output"/>). <see cref="Reason"/> is a
    /// short, stable code such as "content_filter", never text from the provider's response.
    /// <see cref="Usage"/> is set when tokens were generated and billed before the refusal.
    /// </summary>
    public sealed record Refused(InspectionDirection Direction, string Reason, TokenUsage? Usage) : ProviderResult;

    /// <summary>
    /// The model used the whole output allowance (<see cref="ProviderRequest.MaxOutputTokens"/>) before it
    /// produced any answer, typically on reasoning. An answer, not a failure: the request's own limit
    /// was too small, a retry with the same limit ends the same way, and the tokens were billed.
    /// </summary>
    public sealed record OutputLimitReached(TokenUsage Usage) : ProviderResult;
}

public interface ILlmProvider
{
    /// <summary>Short, stable name used in logs, audit events and telemetry, e.g. "mock" or "azure.ai.openai".</summary>
    string Name { get; }

    /// <summary>
    /// Calls the provider once. Returns a result for every answer the provider gave, refusals included;
    /// throws <see cref="ProviderFailureException"/> (or another exception) when there was no usable answer.
    /// Cancellation by the caller surfaces as <see cref="OperationCanceledException"/>.
    /// </summary>
    Task<ProviderResult> CompleteAsync(ProviderRequest request, CancellationToken cancellationToken);
}

/// <summary>Why a provider call failed, in terms the gateway acts on. Stable names: they appear in logs and audit events.</summary>
public enum ProviderFailureKind
{
    /// <summary>No answer within the time allowed, retries included.</summary>
    Timeout,

    /// <summary>The provider throttled the call (HTTP 429) and retrying did not help in time.</summary>
    RateLimited,

    /// <summary>The provider could not be reached or answered with a server error.</summary>
    Unavailable,

    /// <summary>The provider rejected the request itself (authentication, permissions, a malformed request).</summary>
    Rejected,

    /// <summary>
    /// The provider answered, but with nothing usable: unparsable, or an empty completion for no stated
    /// reason. An empty completion because the output limit was reached is
    /// <see cref="ProviderResult.OutputLimitReached"/>, not this.
    /// </summary>
    InvalidResponse,
}

/// <summary>
/// A provider call that produced no usable answer. Carries only a <see cref="Kind"/> and, where there was
/// one, the HTTP status code: never the provider's error message or response body, which can echo the
/// prompt (ADR-0004). Adapters translate their SDK's exceptions into this type and drop the original
/// message; the original exception is deliberately not kept as <see cref="Exception.InnerException"/>.
/// </summary>
public sealed class ProviderFailureException : Exception
{
    public ProviderFailureException(ProviderFailureKind kind, int? statusCode = null, TokenUsage? billedUsage = null)
        : base(statusCode is null ? $"Provider call failed: {kind}." : $"Provider call failed: {kind} (HTTP {statusCode}).")
    {
        Kind = kind;
        StatusCode = statusCode;
        BilledUsage = billedUsage;
    }

    public ProviderFailureKind Kind { get; }

    public int? StatusCode { get; }

    /// <summary>
    /// Tokens the provider billed although the answer was unusable (e.g. an empty completion because
    /// reasoning used up the output allowance). Charged to the client's budget like any generated tokens.
    /// </summary>
    public TokenUsage? BilledUsage { get; }
}
