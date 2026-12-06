using System.Net.Http.Json;
using System.Text.Json;
using Gateway.Core.Guardrails;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Gateway.Infrastructure.Guardrails;

/// <summary>
/// HTTP client for the guardrails service. Fails closed: every failure mode — network error,
/// timeout, open circuit, non-success status, malformed or inconsistent response — becomes
/// <see cref="InspectionResult.Unavailable"/>. Only caller cancellation propagates.
/// Logs never contain segment content (ADR-0004).
/// </summary>
internal sealed partial class HttpGuardrailsClient(
    HttpClient httpClient,
    IOptions<GuardrailsOptions> options,
    ILogger<HttpGuardrailsClient> logger) : IGuardrailsClient
{
    internal const string InspectPath = "v1/inspect";

    // snake_case to match contracts/guardrails.openapi.yaml (redact_pii, max_chars, ...).
    internal static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    public async Task<InspectionResult> InspectAsync(
        InspectionDirection direction,
        IReadOnlyList<string> segments,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(segments);

        // The policy travels with every request, so guardrails stays stateless: it needs no
        // per-client configuration of its own, and any replica can answer any request.
        var policy = options.Value;
        var request = new InspectRequestDto(
            direction == InspectionDirection.Input ? "input" : "output",
            segments,
            new PolicyDto(policy.RedactPii, policy.DetectInjection, policy.MaxChars));

        InspectResponseDto? response;
        try
        {
            // Buffered rather than streamed: payloads are small, and a Content-Length header
            // works with every server and proxy (chunked request bodies do not). Found by an
            // end-to-end test against a minimal HTTP server; covered by a unit test now.
            using var content = JsonContent.Create(request, options: SerializerOptions);
            await content.LoadIntoBufferAsync(cancellationToken).ConfigureAwait(false);

            using var httpResponse = await httpClient
                .PostAsync(new Uri(InspectPath, UriKind.Relative), content, cancellationToken)
                .ConfigureAwait(false);

            // Any non-2xx status, including 4xx, means "no valid decision". A 422 from guardrails
            // would indicate a contract mismatch, which must fail closed too.
            if (!httpResponse.IsSuccessStatusCode)
            {
                var status = (int)httpResponse.StatusCode;
                LogUnexpectedStatus(logger, direction, status);
                return new InspectionResult.Unavailable($"status {status}");
            }

            response = await httpResponse.Content
                .ReadFromJsonAsync<InspectResponseDto>(SerializerOptions, cancellationToken)
                .ConfigureAwait(false);
        }
        // FAIL-CLOSED CATCH. Network errors, invalid JSON, an open circuit breaker and timeouts all
        // become "Unavailable". Subtle part: a TIMEOUT also throws OperationCanceledException, and it
        // must fail closed too. Only a cancellation the CALLER requested (their token is cancelled)
        // propagates, so an aborted HTTP request is not reported as a guardrails outage.
        // Only the exception type is logged: exception messages could quote request data.
#pragma warning disable CA1031 // Fail closed on any failure; caller cancellation still propagates.
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
        {
            LogCallFailed(logger, direction, ex.GetType().Name);
            return new InspectionResult.Unavailable(ex.GetType().Name);
        }

        var result = Map(response, segments.Count);
        if (result is InspectionResult.Unavailable invalid)
        {
            LogInvalidResponse(logger, direction, invalid.Reason);
        }

        return result;
    }

    /// <summary>
    /// Validates the response and maps it to the domain. The response comes from another process,
    /// so nothing is assumed: <c>{}</c> deserializes successfully with every field null.
    /// There is exactly one path to <see cref="InspectionResult.Allowed"/>; everything else fails closed.
    /// </summary>
    internal static InspectionResult Map(InspectResponseDto? response, int expectedSegments)
    {
        if (response is null)
        {
            return new InspectionResult.Unavailable("empty response");
        }

        // Findings feed metrics, audit events and budgets. A finding without a type or with a
        // count below 1 means guardrails is broken, so its redaction cannot be trusted either.
        if (response.Findings is null || response.Findings.Any(f => string.IsNullOrEmpty(f.Type) || f.Count < 1))
        {
            return new InspectionResult.Unavailable("invalid findings");
        }

        var findings = response.Findings.Select(f => new Finding(f.Type!, f.Count)).ToArray();

        return response.Decision switch
        {
            // The ONLY way to "Allowed": decision is allow AND there is exactly one redacted segment
            // per segment sent. The segment count is what lets the caller map them back to messages.
            "allow" when response.Segments is { } segments && segments.Count == expectedSegments
                => new InspectionResult.Allowed(segments, findings),
            "allow" => new InspectionResult.Unavailable("segment count mismatch"),
            "block" => new InspectionResult.Blocked(response.Reasons ?? [], findings),
            // Unknown or missing decision: fail closed rather than guess.
            _ => new InspectionResult.Unavailable("unknown decision"),
        };
    }

    // Source-generated, allocation-free logging. Parameters are deliberately limited to direction,
    // status, error type and reason: there is no way to pass segment content to these methods.

    [LoggerMessage(EventId = 2001, Level = LogLevel.Warning,
        Message = "Guardrails {Direction} inspection failed with {ErrorType}; failing closed")]
    private static partial void LogCallFailed(ILogger logger, InspectionDirection direction, string errorType);

    [LoggerMessage(EventId = 2002, Level = LogLevel.Warning,
        Message = "Guardrails {Direction} inspection returned status {StatusCode}; failing closed")]
    private static partial void LogUnexpectedStatus(ILogger logger, InspectionDirection direction, int statusCode);

    [LoggerMessage(EventId = 2003, Level = LogLevel.Warning,
        Message = "Guardrails {Direction} inspection returned an invalid response ({Reason}); failing closed")]
    private static partial void LogInvalidResponse(ILogger logger, InspectionDirection direction, string reason);
}
