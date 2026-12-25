using Gateway.Core.Chat;
using Gateway.Core.Guardrails;

namespace Gateway.Core.Audit;

/// <summary>
/// One record per chat request: who, when, which model, how many tokens, what was found, how it ended.
/// By design this type has NO field for message content: prompts and completions cannot end up in the
/// audit trail by accident (ADR-0004). Findings are types and counts, never values.
/// </summary>
public sealed record AuditEvent(
    DateTimeOffset Timestamp,
    string ClientId,
    string Outcome,
    string? Model,
    long InputTokens,
    long OutputTokens,
    IReadOnlyList<Finding> InputFindings,
    IReadOnlyList<Finding> OutputFindings,
    string? BlockedDirection,
    IReadOnlyList<string> BlockReasons,
    double DurationMs,
    string? TraceId)
{
    public const string InvalidRequest = "invalid_request";

    /// <summary>Builds the event from a chat outcome. Each outcome type contributes only metadata.</summary>
    public static AuditEvent FromOutcome(
        string clientId, ChatOutcome outcome, DateTimeOffset timestamp, TimeSpan duration, string? traceId)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        var empty = new AuditEvent(timestamp, clientId, "", null, 0, 0, [], [], null, [], duration.TotalMilliseconds, traceId);

        return outcome switch
        {
            ChatOutcome.Succeeded s => empty with
            {
                Outcome = "succeeded",
                Model = s.Completion.Model,
                InputTokens = s.Completion.Usage.InputTokens,
                OutputTokens = s.Completion.Usage.OutputTokens,
                InputFindings = s.Completion.InputFindings,
                OutputFindings = s.Completion.OutputFindings,
            },
            ChatOutcome.Blocked b => empty with
            {
                Outcome = "blocked",
                BlockedDirection = ToWire(b.Direction),
                BlockReasons = b.Reasons,
                InputFindings = b.Direction == InspectionDirection.Input ? b.Findings : [],
                OutputFindings = b.Direction == InspectionDirection.Output ? b.Findings : [],
            },
            ChatOutcome.GuardrailsUnavailable => empty with { Outcome = "guardrails_unavailable" },
            // The requested name is the client's own input (at most 100 characters, validated), kept so
            // that "who asked for what" stays answerable; it is a model name, not message content.
            ChatOutcome.ModelNotAvailable m => empty with { Outcome = "model_not_available", Model = m.RequestedModel },
            ChatOutcome.ProviderRefused r => empty with
            {
                Outcome = "provider_refused",
                BlockedDirection = ToWire(r.Direction),
                BlockReasons = [r.Reason],
            },
            ChatOutcome.OutputLimitReached => empty with { Outcome = "output_limit_reached" },
            ChatOutcome.ProviderFailed => empty with { Outcome = "provider_failed" },
            ChatOutcome.BudgetExceeded => empty with { Outcome = "budget_exceeded" },
            _ => empty with { Outcome = "unknown" },
        };
    }

    public static AuditEvent ForInvalidRequest(
        string clientId, DateTimeOffset timestamp, TimeSpan duration, string? traceId) =>
        new(timestamp, clientId, InvalidRequest, null, 0, 0, [], [], null, [], duration.TotalMilliseconds, traceId);

    private static string ToWire(InspectionDirection direction) =>
        direction == InspectionDirection.Input ? "input" : "output";
}

/// <summary>Where audit events go. The default writes structured logs; a database or stream could replace it.</summary>
public interface IAuditSink
{
    void Write(AuditEvent auditEvent);
}
