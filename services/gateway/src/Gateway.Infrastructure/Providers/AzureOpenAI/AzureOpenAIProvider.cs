using System.ClientModel;
using System.ClientModel.Primitives;
using Gateway.Core.Chat;
using Gateway.Core.Guardrails;
using Gateway.Core.Providers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OpenAI;
using OpenAI.Chat;
using CoreChatMessage = Gateway.Core.Chat.ChatMessage;
using SdkChatCompletion = OpenAI.Chat.ChatCompletion;
using SdkChatMessage = OpenAI.Chat.ChatMessage;

namespace Gateway.Infrastructure.Providers.AzureOpenAI;

/// <summary>
/// Azure OpenAI through its v1 endpoint, with the official OpenAI library (ADR-0017). An adapter in the
/// strict sense: library types stay in here, the domain only sees <see cref="ProviderResult"/> and
/// <see cref="ProviderFailureException"/>.
/// <list type="bullet">
/// <item>Authentication: a bearer token from the runtime's managed identity, never a key.</item>
/// <item>Transport: the <see cref="HttpClient"/> from IHttpClientFactory with the gateway's resilience
/// pipeline (timeouts, retries, circuit breaker). The library's own retries and timeout are switched off,
/// so there is exactly one owner of each.</item>
/// </list>
/// A typed client: a new instance per resolution, with a pooled handler underneath. The library client
/// is built per call; that is cheap, and the token policy that caches the token is shared.
/// </summary>
internal sealed class AzureOpenAIProvider(
    HttpClient httpClient,
    [FromKeyedServices(AzureOpenAIProvider.ProviderName)] AuthenticationPolicy authentication,
    IOptions<AzureOpenAIOptions> options) : ILlmProvider
{
    /// <summary>The GenAI semantic conventions' name for Azure OpenAI, also used in logs and audit events.</summary>
    public const string ProviderName = "azure.ai.openai";

    /// <summary>The reason code for a model that declined to answer (its own safety training, not a filter).</summary>
    public const string ModelRefusalReason = "model_refusal";

    public string Name => ProviderName;

    public async Task<ProviderResult> CompleteAsync(ProviderRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        // Built outside the try: a request that cannot be built is a bug here, not a provider failure,
        // and must surface as such instead of being reported as "Unavailable".
        var client = CreateClient(request.Model);
        var messages = ToSdkMessages(request.Messages);
        var completionOptions = CreateCompletionOptions(request);

        ClientResult<SdkChatCompletion> result;
        try
        {
            result = await client.CompleteChatAsync(messages, completionOptions, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The caller gave up: not a provider failure. ChatService lets this propagate.
            throw;
        }
        catch (ClientResultException ex) when (AzureOpenAIErrors.AsInputRefusal(ex) is { } refusal)
        {
            return refusal;
        }
#pragma warning disable CA1031 // Every other exception is translated; the original must not leave the adapter.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            // Deliberately without the original as InnerException: its message can quote the prompt.
            throw AzureOpenAIErrors.ToFailure(ex);
        }

        return ToProviderResult(result.Value, request.Model);
    }

    private ChatClient CreateClient(string deployment)
    {
        var settings = options.Value;
        var clientOptions = new OpenAIClientOptions
        {
            Endpoint = new Uri(WithTrailingSlash(settings.Endpoint!), "openai/v1/"),
            Transport = new HttpClientPipelineTransport(httpClient),

            // One owner for retries and timeouts: the HttpClient's resilience pipeline. The library would
            // otherwise retry on its own (three times by default) inside our attempts, and stop calls after
            // its own 100 s regardless of our settings.
            RetryPolicy = new ClientRetryPolicy(maxRetries: 0),
            NetworkTimeout = Timeout.InfiniteTimeSpan,
        };

        // OPENAI001: the library marks the constructor with an authentication policy as experimental. It
        // is the only way to authenticate with Entra ID instead of a key, and Microsoft's own examples use
        // it. A breaking change would show up as a build or test failure on the Renovate update.
#pragma warning disable OPENAI001
        return new ChatClient(deployment, authentication, clientOptions);
#pragma warning restore OPENAI001
    }

    private ChatCompletionOptions CreateCompletionOptions(ProviderRequest request)
    {
        var completionOptions = new ChatCompletionOptions
        {
            // Sent as max_completion_tokens: the GPT-5 family rejects the older max_tokens. Reasoning
            // tokens count against it too.
            MaxOutputTokenCount = request.MaxOutputTokens,
        };

        // OPENAI001: experimental in the library, but a plain request field ("reasoning_effort"); the
        // adapter's tests check it is sent.
        if (!string.IsNullOrWhiteSpace(options.Value.ReasoningEffort))
        {
#pragma warning disable OPENAI001
            completionOptions.ReasoningEffortLevel = new ChatReasoningEffortLevel(options.Value.ReasoningEffort);
#pragma warning restore OPENAI001
        }

        return completionOptions;
    }

    private static SdkChatMessage[] ToSdkMessages(IReadOnlyList<CoreChatMessage> messages) =>
        messages.Select(ToSdkMessage).ToArray();

    private static SdkChatMessage ToSdkMessage(CoreChatMessage message) => message.Role switch
    {
        ChatRole.System => new SystemChatMessage(message.Content),
        ChatRole.User => new UserChatMessage(message.Content),
        ChatRole.Assistant => new AssistantChatMessage(message.Content),

        // ChatRole is validated at the API; an unknown role here is a bug, and must not be sent as something else.
        _ => throw new ArgumentOutOfRangeException(nameof(message), message.Role, "Unsupported chat role."),
    };

    /// <summary>
    /// Turns the library's completion into a domain result. Everything the provider returned without a
    /// usable answer becomes a refusal (filtered, or declined by the model) or an invalid response.
    /// </summary>
    private static ProviderResult ToProviderResult(SdkChatCompletion completion, string requestedModel)
    {
        // Usage is what the budget charges. Azure always reports it; an answer without it cannot be billed
        // correctly, so it is not accepted.
        if (completion.Usage is not { } reported)
        {
            throw new ProviderFailureException(ProviderFailureKind.InvalidResponse);
        }

        var usage = new TokenUsage(reported.InputTokenCount, reported.OutputTokenCount);

        // Azure's content filter stopped the completion: generated and billed, but withheld.
        if (completion.FinishReason == ChatFinishReason.ContentFilter)
        {
            return new ProviderResult.Refused(InspectionDirection.Output, AzureOpenAIErrors.ContentFilterCode, usage);
        }

        // The model itself declined (a refusal message instead of content). Its wording is not passed on.
        if (!string.IsNullOrEmpty(completion.Refusal))
        {
            return new ProviderResult.Refused(InspectionDirection.Output, ModelRefusalReason, usage);
        }

        var text = string.Concat(completion.Content
            .Where(part => part.Kind == ChatMessageContentPartKind.Text)
            .Select(part => part.Text));

        if (string.IsNullOrEmpty(text))
        {
            // Reasoning used up the whole output allowance before any answer (finish_reason "length"):
            // the request's own limit, reported as such so the client can raise it.
            if (completion.FinishReason == ChatFinishReason.Length)
            {
                return new ProviderResult.OutputLimitReached(usage);
            }

            // No text for no stated reason: not a success, but billed, so the tokens are reported.
            throw new ProviderFailureException(ProviderFailureKind.InvalidResponse, billedUsage: usage);
        }

        // The model Azure reports (e.g. "gpt-5.4-mini-2026-03-17") is more precise than the deployment name.
        return new ProviderResult.Completed(new ProviderCompletion(
            string.IsNullOrEmpty(completion.Model) ? requestedModel : completion.Model, text, usage));
    }

    // new Uri(base, "openai/v1/") replaces the last path segment unless the base ends with "/".
    private static Uri WithTrailingSlash(Uri uri) =>
        uri.AbsoluteUri.EndsWith('/') ? uri : new Uri(uri.AbsoluteUri + "/");
}
