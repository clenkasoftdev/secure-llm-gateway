using System.ClientModel.Primitives;
using System.Net;
using System.Text;

namespace Gateway.UnitTests.Providers.AzureOpenAI;

/// <summary>
/// Stands in for the managed identity's token policy: sets a fixed bearer token, so tests can check
/// that every request is authenticated without reaching Entra ID.
/// </summary>
internal sealed class FakeAuthenticationPolicy : AuthenticationPolicy
{
    public const string Token = "test-token";

    public override void Process(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
    {
        ArgumentNullException.ThrowIfNull(message);
        message.Request.Headers.Set("Authorization", $"Bearer {Token}");
        ProcessNext(message, pipeline, currentIndex);
    }

    public override async ValueTask ProcessAsync(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
    {
        ArgumentNullException.ThrowIfNull(message);
        message.Request.Headers.Set("Authorization", $"Bearer {Token}");
        await ProcessNextAsync(message, pipeline, currentIndex).ConfigureAwait(false);
    }
}

/// <summary>
/// The Azure OpenAI endpoint, scripted: answers requests in order from a queue (the last one repeats)
/// and records what was sent.
/// </summary>
internal sealed class ScriptedAzureOpenAI : HttpMessageHandler
{
    private readonly Queue<Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>> _script = new();
    private Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? _last;

    public int CallCount { get; private set; }

    public HttpRequestMessage? LastRequest { get; private set; }

    public string? LastRequestBody { get; private set; }

    public ScriptedAzureOpenAI Then(Func<HttpResponseMessage> respond) =>
        Then((_, _) => Task.FromResult(respond()));

    public ScriptedAzureOpenAI ThenThrow(Exception exception) =>
        Then((_, _) => Task.FromException<HttpResponseMessage>(exception));

    public ScriptedAzureOpenAI ThenHang() =>
        Then(async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            throw new InvalidOperationException("unreachable");
        });

    public ScriptedAzureOpenAI Then(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
    {
        _script.Enqueue(respond);
        return this;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        CallCount++;
        LastRequest = request;
        LastRequestBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        var respond = _script.Count > 0 ? _last = _script.Dequeue() : _last
            ?? throw new InvalidOperationException("No scripted response.");
        return await respond(request, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>Response bodies in the shape Azure OpenAI's v1 endpoint returns them (recorded with the probe).</summary>
internal static class AzureOpenAIResponses
{
    public const string Model = "gpt-5.4-mini-2026-03-17";

    /// <summary>A string that stands for prompt text. It must never appear in an exception the adapter throws.</summary>
    public const string PromptEcho = "SECRET-PROMPT-ECHO jane@example.com";

    public static HttpResponseMessage Completion(
        string? content = "Hello there",
        string finishReason = "stop",
        string? refusal = null,
        bool withUsage = true,
        string model = Model)
    {
        var message = $$"""{"role":"assistant","content":{{JsonString(content)}},"refusal":{{JsonString(refusal)}}""" + "}";
        var usage = withUsage ? ""","usage":{"prompt_tokens":12,"completion_tokens":7,"total_tokens":19}""" : "";
        var choice = $$"""{"index":0,"message":{{message}},"finish_reason":"{{finishReason}}"}""";
        var body = $$"""{"id":"chatcmpl-1","object":"chat.completion","created":1766400000,"model":"{{model}}","choices":[{{choice}}]{{usage}}""";
        return Json(HttpStatusCode.OK, body + "}");
    }

    /// <summary>An error as Azure sends it: a machine-readable code, and a message that can quote the prompt.</summary>
    public static HttpResponseMessage Error(HttpStatusCode status, string code, string? retryAfter = null)
    {
        var error = $$"""{"code":"{{code}}","param":"prompt","message":"The prompt '{{PromptEcho}}' was rejected."}""";
        var response = Json(status, $$"""{"error":{{error}}""" + "}");
        if (retryAfter is not null)
        {
            response.Headers.TryAddWithoutValidation("Retry-After", retryAfter);
        }

        return response;
    }

    public static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static string JsonString(string? value) =>
        value is null ? "null" : System.Text.Json.JsonSerializer.Serialize(value);
}
