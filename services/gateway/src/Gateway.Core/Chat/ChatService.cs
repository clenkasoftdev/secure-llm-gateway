using Gateway.Core.Guardrails;
using Gateway.Core.Providers;

namespace Gateway.Core.Chat;

/// <summary>
/// Orchestrates one chat request: inspect input, call the provider, inspect output.
/// Nothing reaches the provider unless input inspection explicitly allowed it, and
/// nothing reaches the caller unless output inspection allowed it (ADR-0005).
/// </summary>
public sealed class ChatService(IGuardrailsClient guardrails, ILlmProvider provider)
{
    public async Task<ChatOutcome> CompleteAsync(ChatRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        // All messages go to guardrails in ONE call, so placeholder numbering is consistent
        // across the conversation: the same address is <EMAIL_1> in every message.
        var inputSegments = request.Messages.Select(m => m.Content).ToArray();
        var input = await guardrails
            .InspectAsync(InspectionDirection.Input, inputSegments, cancellationToken)
            .ConfigureAwait(false);

        // FAIL-CLOSED GATE. Proceeding requires a positive "Allowed". Blocked, Unavailable and any
        // result type added in future all take the reject path. Allowlist, not denylist:
        // forgetting a case can only ever stop a request, never let one through.
        if (input is not InspectionResult.Allowed allowedInput)
        {
            return Reject(InspectionDirection.Input, input);
        }

        // The redacted segments are mapped back to messages by index below. If guardrails returned
        // a different number of segments, messages would be misaligned, or an unredacted one could
        // slip through. The client validates this too; this check is defence in depth because the
        // provider call depends on it.
        if (allowedInput.Segments.Count != request.Messages.Count)
        {
            return new ChatOutcome.GuardrailsUnavailable(InspectionDirection.Input, "segment count mismatch");
        }

        // From here on, only redacted content exists for the provider: the original message
        // contents are not passed further. Roles and order are kept.
        var redactedMessages = request.Messages
            .Select((message, i) => message with { Content = allowedInput.Segments[i] })
            .ToArray();

        ProviderCompletion completion;
        try
        {
            completion = await provider
                .CompleteAsync(new ProviderRequest(request.Model, redactedMessages, request.MaxOutputTokens), cancellationToken)
                .ConfigureAwait(false);
        }
        // Every provider failure becomes one outcome (HTTP 502). Only the exception TYPE is kept:
        // provider exceptions can contain response bodies that echo the prompt (ADR-0004).
        // The filter is false when the caller cancelled, so cancellation propagates instead of
        // being misreported as a provider failure.
#pragma warning disable CA1031 // Any provider failure maps to one outcome; caller cancellation still propagates.
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
        {
            return new ChatOutcome.ProviderFailed(provider.Name, ex.GetType().Name);
        }

        // Output is inspected too: a model can echo or invent sensitive data, and the caller must
        // get guardrails' version of the output, never the provider's raw output.
        var output = await guardrails
            .InspectAsync(InspectionDirection.Output, [completion.Content], cancellationToken)
            .ConfigureAwait(false);

        // Same fail-closed gate as for input.
        if (output is not InspectionResult.Allowed allowedOutput)
        {
            return Reject(InspectionDirection.Output, output);
        }

        if (allowedOutput.Segments.Count != 1)
        {
            return new ChatOutcome.GuardrailsUnavailable(InspectionDirection.Output, "segment count mismatch");
        }

        return new ChatOutcome.Succeeded(new ChatCompletion(
            completion.Model,
            allowedOutput.Segments[0],
            completion.Usage,
            allowedInput.Findings,
            allowedOutput.Findings));
    }

    // Unknown result types map to "unavailable", never to "allowed": the safe default.
    private static ChatOutcome Reject(InspectionDirection direction, InspectionResult result) => result switch
    {
        InspectionResult.Blocked blocked => new ChatOutcome.Blocked(direction, blocked.Reasons, blocked.Findings),
        InspectionResult.Unavailable unavailable => new ChatOutcome.GuardrailsUnavailable(direction, unavailable.Reason),
        _ => new ChatOutcome.GuardrailsUnavailable(direction, "unexpected inspection result"),
    };
}
