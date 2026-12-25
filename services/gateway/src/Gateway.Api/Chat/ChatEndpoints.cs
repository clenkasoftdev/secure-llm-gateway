using System.Diagnostics;
using System.Globalization;
using System.Security.Claims;
using Gateway.Api.Authentication;
using Gateway.Api.RateLimiting;
using Gateway.Core.Audit;
using Gateway.Core.Chat;
using Gateway.Core.Guardrails;
using Gateway.Core.Routing;
using Gateway.Core.Telemetry;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Gateway.Api.Chat;

internal static partial class ChatEndpoints
{
    // Stable, machine-readable problem types (RFC 9457). Clients branch on "type", not on the
    // human-readable "title", so titles can be reworded without breaking anyone.
    public const string BlockedProblemType = "urn:secure-llm-gateway:problem:blocked";
    public const string GuardrailsUnavailableProblemType = "urn:secure-llm-gateway:problem:guardrails-unavailable";
    public const string ProviderFailedProblemType = "urn:secure-llm-gateway:problem:provider-failed";
    public const string BudgetExceededProblemType = "urn:secure-llm-gateway:problem:budget-exceeded";
    public const string ModelNotAvailableProblemType = "urn:secure-llm-gateway:problem:model-not-available";
    public const string ProviderRefusedProblemType = "urn:secure-llm-gateway:problem:provider-refused";
    public const string OutputLimitReachedProblemType = "urn:secure-llm-gateway:problem:output-limit-reached";

    public static IEndpointRouteBuilder MapChatEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/v1/chat", HandleAsync)
            .WithName("CreateChatCompletion")
            .Accepts<ChatRequestDto>("application/json")
            .RequireRateLimiting(RateLimitingSetup.ChatPolicy);

        return app;
    }

    // The typed Results<...> union lists every response this endpoint can produce; the compiler
    // rejects returning anything else, and OpenAPI tooling can read the possible responses from it.
    private static async Task<Results<Ok<ChatResponseDto>, ValidationProblem, ProblemHttpResult>> HandleAsync(
        ChatRequestDto body,
        ClaimsPrincipal user,
        HttpContext httpContext,
        ChatService chat,
        IModelCatalog models,
        IAuditSink audit,
        TimeProvider time,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        // The fallback authorization policy guarantees this claim; a missing one is a wiring bug.
        var clientId = user.GetClientId()
            ?? throw new InvalidOperationException("Authenticated request without a client_id claim.");

        var started = time.GetTimestamp();

        // The trace ID links this audit entry to the request's logs and its distributed trace.
        var traceId = Activity.Current?.TraceId.ToString() ?? httpContext.TraceIdentifier;

        if (!ChatRequestValidator.TryValidate(body, out var request, out var errors))
        {
            var invalid = AuditEvent.ForInvalidRequest(clientId, time.GetUtcNow(), time.GetElapsedTime(started), traceId);
            audit.Write(invalid);
            GatewayTelemetry.RecordRequest(invalid.Outcome, clientId);
            return TypedResults.ValidationProblem(errors);
        }

        var outcome = await chat.CompleteAsync(clientId, request!, cancellationToken).ConfigureAwait(false);

        // Every outcome is audited, refusals included: "who was turned away, and why" matters as much
        // as "who used what". The event carries metadata only (see AuditEvent).
        // The request metric uses the same outcome names, so audit trail and dashboards agree.
        var auditEvent = AuditEvent.FromOutcome(clientId, outcome, time.GetUtcNow(), time.GetElapsedTime(started), traceId);
        audit.Write(auditEvent);
        GatewayTelemetry.RecordRequest(auditEvent.Outcome, clientId);
        var logger = loggerFactory.CreateLogger(typeof(ChatEndpoints));

        // Each outcome maps to exactly one status code, chosen so a client can tell what to do:
        //   400 – the requested model does not exist here: choose one of the listed models.
        //   422 – the content itself was refused, by guardrails or by the provider's own policy, or
        //         max_tokens was too small for any answer: retrying the same request will fail again.
        //   503 – our safety dependency is down: retry later (fail closed, ADR-0005).
        //   502 – the upstream provider failed: retry later, or try another model.
        //   429 – the client's token budget is used up: retry after the period resets (Retry-After).
        switch (outcome)
        {
            case ChatOutcome.Succeeded succeeded:
                return TypedResults.Ok(ToResponse(succeeded.Completion));

            case ChatOutcome.Blocked blocked:
                // Reasons and finding types/counts are returned so the client knows WHY it was
                // blocked. Matched values never are: they are not in the outcome at all (ADR-0004).
                LogBlocked(logger, blocked.Direction, blocked.Reasons);
                return TypedResults.Problem(
                    statusCode: StatusCodes.Status422UnprocessableEntity,
                    type: BlockedProblemType,
                    title: "Request blocked by guardrails policy",
                    extensions: new Dictionary<string, object?>
                    {
                        ["direction"] = ToWire(blocked.Direction),
                        ["reasons"] = blocked.Reasons,
                        ["findings"] = ToDto(blocked.Findings),
                    });

            case ChatOutcome.GuardrailsUnavailable unavailable:
                // The internal reason (e.g. "status 500", "HttpRequestException") is logged but not
                // returned: it describes our internals, which callers do not need to know.
                LogGuardrailsUnavailable(logger, unavailable.Direction, unavailable.Reason);
                return TypedResults.Problem(
                    statusCode: StatusCodes.Status503ServiceUnavailable,
                    type: GuardrailsUnavailableProblemType,
                    title: "Guardrails unavailable; request rejected (fail closed)");

            case ChatOutcome.BudgetExceeded exceeded:
                // Distinct from the rate-limit 429 by its problem type: waiting a few seconds will not
                // help, the client has to wait for the next budget period.
                var secondsUntilReset = Math.Max(1, (long)Math.Ceiling((exceeded.ResetsAt - time.GetUtcNow()).TotalSeconds));
                httpContext.Response.Headers.RetryAfter = secondsUntilReset.ToString(CultureInfo.InvariantCulture);
                LogBudgetExceeded(logger, clientId);
                return TypedResults.Problem(
                    statusCode: StatusCodes.Status429TooManyRequests,
                    type: BudgetExceededProblemType,
                    title: "Token budget used up for the current period",
                    extensions: new Dictionary<string, object?> { ["resets_at"] = exceeded.ResetsAt });

            case ChatOutcome.ModelNotAvailable notAvailable:
                // The available names are public by design (they are what clients are meant to send);
                // the provider-side models behind them are not returned.
                LogModelNotAvailable(logger, clientId, notAvailable.RequestedModel);
                return TypedResults.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    type: ModelNotAvailableProblemType,
                    title: "The requested model is not available",
                    extensions: new Dictionary<string, object?> { ["available_models"] = models.Aliases.Order(StringComparer.Ordinal).ToArray() });

            case ChatOutcome.ProviderRefused refused:
                // A different problem type from a guardrails block: the decision was the provider's, so
                // the client cannot expect our policy settings to explain it.
                LogProviderRefused(logger, refused.Provider, refused.Direction, refused.Reason);
                return TypedResults.Problem(
                    statusCode: StatusCodes.Status422UnprocessableEntity,
                    type: ProviderRefusedProblemType,
                    title: "Request refused by the LLM provider's content policy",
                    extensions: new Dictionary<string, object?>
                    {
                        ["direction"] = ToWire(refused.Direction),
                        ["reason"] = refused.Reason,
                    });

            case ChatOutcome.OutputLimitReached limit:
                // The client's own limit, not a provider fault: say so, and how to fix it. Reasoning
                // models spend part of the allowance before they write, so small limits can leave none.
                LogOutputLimitReached(logger, limit.Provider, clientId, limit.MaxTokens);
                return TypedResults.Problem(
                    statusCode: StatusCodes.Status422UnprocessableEntity,
                    type: OutputLimitReachedProblemType,
                    title: "The output limit was reached before the model produced an answer",
                    detail: "The model's reasoning used the whole max_tokens allowance. Send the request with a higher max_tokens, or without it for the default.",
                    extensions: new Dictionary<string, object?> { ["max_tokens"] = limit.MaxTokens });

            case ChatOutcome.ProviderFailed failed:
                LogProviderFailed(logger, failed.Provider, failed.ErrorType);
                return TypedResults.Problem(
                    statusCode: StatusCodes.Status502BadGateway,
                    type: ProviderFailedProblemType,
                    title: "LLM provider call failed");

            // Unreachable while ChatOutcome stays a closed set. If a case is ever added without
            // being handled here, this fails loudly (500) instead of returning something wrong.
            default:
                throw new InvalidOperationException($"Unhandled outcome {outcome.GetType().Name}.");
        }
    }

    private static ChatResponseDto ToResponse(ChatCompletion completion) => new(
        Id: $"chat_{Guid.NewGuid():N}",
        Model: completion.Model,
        Message: new ChatMessageDto("assistant", completion.Content),
        Usage: new UsageDto(completion.Usage.InputTokens, completion.Usage.OutputTokens),
        Guardrails: new GuardrailsSummaryDto(ToDto(completion.InputFindings), ToDto(completion.OutputFindings)));

    private static FindingDto[] ToDto(IReadOnlyList<Finding> findings) =>
        findings.Select(f => new FindingDto(f.Type, f.Count)).ToArray();

    private static string ToWire(InspectionDirection direction) =>
        direction == InspectionDirection.Input ? "input" : "output";

    // Logs carry direction, reasons, provider and error type only — never message content.

    [LoggerMessage(EventId = 1001, Level = LogLevel.Information,
        Message = "Chat request blocked on {Direction}: {Reasons}")]
    private static partial void LogBlocked(ILogger logger, InspectionDirection direction, IReadOnlyList<string> reasons);

    [LoggerMessage(EventId = 1002, Level = LogLevel.Warning,
        Message = "Chat request rejected, guardrails unavailable on {Direction}: {Reason}")]
    private static partial void LogGuardrailsUnavailable(ILogger logger, InspectionDirection direction, string reason);

    [LoggerMessage(EventId = 1004, Level = LogLevel.Warning,
        Message = "Token budget used up for {ClientId}")]
    private static partial void LogBudgetExceeded(ILogger logger, string clientId);

    [LoggerMessage(EventId = 1005, Level = LogLevel.Information,
        Message = "Model {RequestedModel} requested by {ClientId} is not in the catalog")]
    private static partial void LogModelNotAvailable(ILogger logger, string clientId, string requestedModel);

    [LoggerMessage(EventId = 1006, Level = LogLevel.Information,
        Message = "LLM provider {Provider} refused the {Direction}: {Reason}")]
    private static partial void LogProviderRefused(ILogger logger, string provider, InspectionDirection direction, string reason);

    [LoggerMessage(EventId = 1007, Level = LogLevel.Information,
        Message = "LLM provider {Provider} used the whole output limit of {MaxTokens} tokens for {ClientId} without an answer")]
    private static partial void LogOutputLimitReached(ILogger logger, string provider, string clientId, int maxTokens);

    [LoggerMessage(EventId = 1003, Level = LogLevel.Error,
        Message = "LLM provider {Provider} failed with {ErrorType}")]
    private static partial void LogProviderFailed(ILogger logger, string provider, string errorType);
}
