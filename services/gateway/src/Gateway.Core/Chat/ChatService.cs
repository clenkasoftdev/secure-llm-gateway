using Gateway.Core.Budgets;
using Gateway.Core.Guardrails;
using Gateway.Core.Providers;
using Gateway.Core.Routing;
using Gateway.Core.Telemetry;

namespace Gateway.Core.Chat;

/// <summary>
/// Orchestrates one chat request: resolve the model, reserve budget, inspect input, call the provider,
/// inspect output. Nothing reaches the provider unless input inspection explicitly allowed it, and
/// nothing reaches the caller unless output inspection allowed it (ADR-0005).
/// </summary>
public sealed class ChatService(
    IGuardrailsClient guardrails, ILlmProvider provider, ITokenBudget budget, IModelCatalog models)
{
    public async Task<ChatOutcome> CompleteAsync(string clientId, ChatRequest request, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(clientId);
        ArgumentNullException.ThrowIfNull(request);

        // The model first: a name that is not in the catalog costs nothing and reaches nobody
        // (ADR-0017). Which models exist is a policy decision, not the client's.
        if (!models.TryResolve(request.Model, out var route))
        {
            return new ChatOutcome.ModelNotAvailable(request.Model ?? ModelCatalog.DefaultAlias);
        }

        // Reserve the WORST case: all input tokens plus the full output allowance. Because the
        // reservation counts immediately, parallel requests cannot together exceed the budget.
        // Checked before guardrails, so a client without budget does not consume their capacity either.
        var estimate = request.Messages.Sum(m => TokenEstimator.Estimate(m.Content)) + request.MaxOutputTokens;
        using var reservation = budget.TryReserve(clientId, estimate);
        if (reservation is null)
        {
            return new ChatOutcome.BudgetExceeded(budget.CurrentPeriodEndsAt);
        }

        // From here on, every return that does not Commit releases the reservation through "using":
        // blocked input, guardrails unavailable, a refused prompt and provider failures cost the client
        // nothing, unless the provider reports tokens it billed anyway.

        // All messages go to guardrails in ONE call, so placeholder numbering is consistent
        // across the conversation: the same address is <EMAIL_1> in every message.
        var inputSegments = request.Messages.Select(m => m.Content).ToArray();
        var input = await InspectAsync(InspectionDirection.Input, inputSegments, cancellationToken)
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

        var providerRequest = new ProviderRequest(route.Model, redactedMessages, request.MaxOutputTokens);
        var call = await CallProviderAsync(clientId, providerRequest, cancellationToken).ConfigureAwait(false);

        // Tokens the provider generated were paid for, whatever happens next: charge its ACTUAL usage
        // as soon as it is known. A refused prompt reports none and so costs the client nothing.
        if (call.Usage is { } usage)
        {
            reservation.Commit(usage.InputTokens + usage.OutputTokens);
        }

        if (call.Outcome is { } ended)
        {
            return ended;
        }

        var completion = call.Completion
            ?? throw new InvalidOperationException("A provider call ended with neither a completion nor an outcome.");

        // Output is inspected too: a model can echo or invent sensitive data, and the caller must
        // get guardrails' version of the output, never the provider's raw output.
        var output = await InspectAsync(InspectionDirection.Output, [completion.Content], cancellationToken)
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

    /// <summary>
    /// Calls the provider inside one span (OpenTelemetry GenAI conventions, no content) and reduces
    /// whatever happens to a <see cref="ProviderCall"/>: either a completion to inspect, or the outcome
    /// that ends the request. Usage is reported in both cases where the provider billed tokens.
    /// </summary>
    private async Task<ProviderCall> CallProviderAsync(
        string clientId, ProviderRequest request, CancellationToken cancellationToken)
    {
        using var activity = GatewayTelemetry.StartProviderCall(provider.Name, request);
        ProviderResult result;
        try
        {
            result = await provider.CompleteAsync(request, cancellationToken).ConfigureAwait(false);
        }
        // Every provider failure becomes one outcome (HTTP 502). Only the KIND of failure is kept:
        // provider exceptions can contain response bodies that echo the prompt (ADR-0004). Adapters
        // throw ProviderFailureException with a kind; any other exception is recorded by its type.
        // The filter is false when the caller cancelled, so cancellation propagates instead of
        // being misreported as a provider failure.
#pragma warning disable CA1031 // Any provider failure maps to one outcome; caller cancellation still propagates.
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
        {
            GatewayTelemetry.ProviderFailed(activity, ex);
            return ex is ProviderFailureException failure
                ? ProviderCall.Ended(new ChatOutcome.ProviderFailed(provider.Name, failure.Kind.ToString()), failure.BilledUsage)
                : ProviderCall.Ended(new ChatOutcome.ProviderFailed(provider.Name, ex.GetType().Name), usage: null);
        }

        switch (result)
        {
            case ProviderResult.Completed completed:
                GatewayTelemetry.ProviderSucceeded(activity, provider.Name, request.Model, completed.Completion, clientId);
                return ProviderCall.Succeeded(completed.Completion);

            case ProviderResult.Refused refused:
                GatewayTelemetry.ProviderRefused(activity, provider.Name, request.Model, refused, clientId);
                return ProviderCall.Ended(
                    new ChatOutcome.ProviderRefused(provider.Name, refused.Direction, refused.Reason), refused.Usage);

            case ProviderResult.OutputLimitReached limit:
                GatewayTelemetry.ProviderOutputLimitReached(activity, provider.Name, request.Model, limit.Usage, clientId);
                return ProviderCall.Ended(
                    new ChatOutcome.OutputLimitReached(provider.Name, request.MaxOutputTokens), limit.Usage);

            // Unreachable while ProviderResult stays a closed set. If a case is ever added without
            // being handled here, the request fails as a provider failure: never as a success.
            default:
                GatewayTelemetry.ProviderFailed(activity, new InvalidOperationException(result.GetType().Name));
                return ProviderCall.Ended(
                    new ChatOutcome.ProviderFailed(provider.Name, nameof(ProviderFailureKind.InvalidResponse)), usage: null);
        }
    }

    // One span per inspection; the HTTP call to guardrails becomes its child, and guardrails
    // continues the same trace (W3C traceparent).
    private async Task<InspectionResult> InspectAsync(
        InspectionDirection direction, IReadOnlyList<string> segments, CancellationToken cancellationToken)
    {
        using var activity = GatewayTelemetry.StartInspection(direction);
        var result = await guardrails.InspectAsync(direction, segments, cancellationToken).ConfigureAwait(false);
        GatewayTelemetry.EndInspection(activity, direction, result);
        return result;
    }

    // Unknown result types map to "unavailable", never to "allowed": the safe default.
    private static ChatOutcome Reject(InspectionDirection direction, InspectionResult result) => result switch
    {
        InspectionResult.Blocked blocked => new ChatOutcome.Blocked(direction, blocked.Reasons, blocked.Findings),
        InspectionResult.Unavailable unavailable => new ChatOutcome.GuardrailsUnavailable(direction, unavailable.Reason),
        _ => new ChatOutcome.GuardrailsUnavailable(direction, "unexpected inspection result"),
    };

    /// <summary>
    /// What the provider step hands back to the orchestration: exactly one of a completion to inspect
    /// or an outcome that ends the request, plus the tokens billed, if any.
    /// </summary>
    private readonly record struct ProviderCall(ProviderCompletion? Completion, ChatOutcome? Outcome, TokenUsage? Usage)
    {
        public static ProviderCall Succeeded(ProviderCompletion completion) => new(completion, null, completion.Usage);

        public static ProviderCall Ended(ChatOutcome outcome, TokenUsage? usage) => new(null, outcome, usage);
    }
}
