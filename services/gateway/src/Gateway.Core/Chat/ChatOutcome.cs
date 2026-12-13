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

    /// <summary>The LLM provider call failed. Only the error type is kept, never content.</summary>
    public sealed record ProviderFailed(string Provider, string ErrorType) : ChatOutcome;

    /// <summary>The client's token budget for the current period is used up. Nothing was inspected or sent.</summary>
    public sealed record BudgetExceeded(DateTimeOffset ResetsAt) : ChatOutcome;
}
