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

        var inputSegments = request.Messages.Select(m => m.Content).ToArray();
        var input = await guardrails
            .InspectAsync(InspectionDirection.Input, inputSegments, cancellationToken)
            .ConfigureAwait(false);

        if (input is not InspectionResult.Allowed allowedInput)
        {
            return Reject(InspectionDirection.Input, input);
        }

        // Defence in depth: the client validates this too, but the provider call depends on it.
        if (allowedInput.Segments.Count != request.Messages.Count)
        {
            return new ChatOutcome.GuardrailsUnavailable(InspectionDirection.Input, "segment count mismatch");
        }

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
#pragma warning disable CA1031 // Any provider failure maps to one outcome; caller cancellation still propagates.
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
        {
            return new ChatOutcome.ProviderFailed(provider.Name, ex.GetType().Name);
        }

        var output = await guardrails
            .InspectAsync(InspectionDirection.Output, [completion.Content], cancellationToken)
            .ConfigureAwait(false);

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

    private static ChatOutcome Reject(InspectionDirection direction, InspectionResult result) => result switch
    {
        InspectionResult.Blocked blocked => new ChatOutcome.Blocked(direction, blocked.Reasons, blocked.Findings),
        InspectionResult.Unavailable unavailable => new ChatOutcome.GuardrailsUnavailable(direction, unavailable.Reason),
        _ => new ChatOutcome.GuardrailsUnavailable(direction, "unexpected inspection result"),
    };
}
