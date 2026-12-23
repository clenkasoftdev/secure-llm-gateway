using System.ClientModel;
using System.Net;
using System.Text.Json;
using Gateway.Core.Guardrails;
using Gateway.Core.Providers;
using Polly.CircuitBreaker;
using Polly.Timeout;

namespace Gateway.Infrastructure.Providers.AzureOpenAI;

/// <summary>
/// Translates what can go wrong in a call through the OpenAI library into the gateway's terms:
/// a refusal (a result) or a <see cref="ProviderFailureException"/> (a failure).
/// <para>
/// PRIVACY: the library copies the provider's error message into its exceptions, and Azure's messages
/// can quote the prompt. Nothing here reads or keeps a message: only HTTP status codes, exception types
/// and the machine-readable error code. No SDK exception leaves the adapter, not even as InnerException.
/// </para>
/// </summary>
internal static class AzureOpenAIErrors
{
    /// <summary>The error code Azure returns when its content filter rejects a prompt (HTTP 400).</summary>
    public const string ContentFilterCode = "content_filter";

    /// <summary>
    /// A prompt rejected by Azure's content filter is a refusal, not a failure: the client gets 422, the
    /// reservation is released (nothing was generated). Returns <see langword="null"/> for any other error.
    /// </summary>
    public static ProviderResult.Refused? AsInputRefusal(ClientResultException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception.Status == (int)HttpStatusCode.BadRequest && ErrorCode(exception) == ContentFilterCode
            ? new ProviderResult.Refused(InspectionDirection.Input, ContentFilterCode, Usage: null)
            : null;
    }

    /// <summary>Maps any exception from a provider call to a content-free failure.</summary>
    public static ProviderFailureException ToFailure(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception switch
        {
            // From our resilience pipeline (it sits below the library and its exceptions pass through).
            TimeoutRejectedException => new ProviderFailureException(ProviderFailureKind.Timeout),
            BrokenCircuitException => new ProviderFailureException(ProviderFailureKind.Unavailable),

            // Status 0: the request never got an answer; the library wraps the transport's exception.
            ClientResultException { Status: 0 } => new ProviderFailureException(ProviderFailureKind.Unavailable),
            ClientResultException result => FromStatus(result.Status),

            HttpRequestException => new ProviderFailureException(ProviderFailureKind.Unavailable),

            // Not the caller's cancellation (that is filtered out before): a timeout further down.
            OperationCanceledException => new ProviderFailureException(ProviderFailureKind.Timeout),

            // An answer the library could not read.
            JsonException or FormatException => new ProviderFailureException(ProviderFailureKind.InvalidResponse),

            _ => new ProviderFailureException(ProviderFailureKind.Unavailable),
        };
    }

    private static ProviderFailureException FromStatus(int status) => status switch
    {
        (int)HttpStatusCode.TooManyRequests => new ProviderFailureException(ProviderFailureKind.RateLimited, status),
        (int)HttpStatusCode.RequestTimeout => new ProviderFailureException(ProviderFailureKind.Timeout, status),
        >= 500 => new ProviderFailureException(ProviderFailureKind.Unavailable, status),

        // 400 (other than the content filter), 401, 403, 404, ...: our request or our access is wrong.
        // Retrying would not help; it needs a fix in configuration or code.
        _ => new ProviderFailureException(ProviderFailureKind.Rejected, status),
    };

    /// <summary>
    /// Reads only "error.code" from the response body ({"error": {"code": "content_filter", ...}}).
    /// The message next to it is never read.
    /// </summary>
    private static string? ErrorCode(ClientResultException exception)
    {
        if (exception.GetRawResponse()?.Content is not { } body)
        {
            return null;
        }

        try
        {
            using var json = JsonDocument.Parse(body);
            return json.RootElement.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.Object
                && error.TryGetProperty("code", out var code)
                && code.ValueKind == JsonValueKind.String
                    ? code.GetString()
                    : null;
        }
        catch (JsonException)
        {
            return null; // not JSON: certainly not a content filter decision
        }
    }
}
