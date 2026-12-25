using Gateway.Core.Guardrails;

namespace Gateway.Core.Chat;

/// <summary>
/// Every way a chat request can end. A closed set: the private constructor means
/// only the cases nested here exist, so callers can handle them exhaustively.
/// </summary>
public abstract record ChatOutcome
{
    private ChatOutcome()
    {
    }

    public sealed record Succeeded(ChatCompletion Completion) : ChatOutcome;

    /// <summary>A guardrails policy rejected the input or the output.</summary>
    public sealed record Blocked(
        InspectionDirection Direction,
        IReadOnlyList<string> Reasons,
        IReadOnlyList<Finding> Findings) : ChatOutcome;

    /// <summary>Guardrails could not give a valid decision. The request failed closed.</summary>
    public sealed record GuardrailsUnavailable(InspectionDirection Direction, string Reason) : ChatOutcome;

    /// <summary>
    /// The client asked for a model that is not in the catalog. Nothing was reserved, inspected or sent.
    /// <see cref="RequestedModel"/> is the client's own input, kept for the audit trail.
    /// </summary>
    public sealed record ModelNotAvailable(string RequestedModel) : ChatOutcome;

    /// <summary>
    /// The provider's own policy (e.g. Azure's content filter) refused the prompt or the completion.
    /// <see cref="Reason"/> is a stable code, never text from the provider.
    /// </summary>
    public sealed record ProviderRefused(string Provider, InspectionDirection Direction, string Reason) : ChatOutcome;

    /// <summary>
    /// The model used the client's whole output allowance (<see cref="MaxTokens"/>) without producing an
    /// answer. The client can fix it by allowing more output; the billed tokens are charged.
    /// </summary>
    public sealed record OutputLimitReached(string Provider, int MaxTokens) : ChatOutcome;

    /// <summary>The LLM provider call failed. Only the kind of failure is kept, never content.</summary>
    public sealed record ProviderFailed(string Provider, string ErrorType) : ChatOutcome;

    /// <summary>The client's token budget for the current period is used up. Nothing was inspected or sent.</summary>
    public sealed record BudgetExceeded(DateTimeOffset ResetsAt) : ChatOutcome;
}
