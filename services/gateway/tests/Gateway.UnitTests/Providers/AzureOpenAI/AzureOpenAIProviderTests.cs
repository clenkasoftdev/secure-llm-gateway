using System.ClientModel;
using System.Net;
using System.Text.Json;
using Gateway.Core.Chat;
using Gateway.Core.Guardrails;
using Gateway.Core.Providers;
using Gateway.Infrastructure.Providers.AzureOpenAI;
using Microsoft.Extensions.Options;
using Polly.CircuitBreaker;
using Polly.Timeout;

namespace Gateway.UnitTests.Providers.AzureOpenAI;

/// <summary>
/// The adapter on its own, against a scripted endpoint and without the resilience pipeline
/// (that is covered by <see cref="AzureOpenAIRegistrationTests"/>).
/// </summary>
public sealed class AzureOpenAIProviderTests : IDisposable
{
    private const string Deployment = "chat";
    private static readonly Uri Endpoint = new("https://oai-test.openai.azure.com/");

    private readonly ScriptedAzureOpenAI _endpoint = new();
    private readonly HttpClient _http;
    private readonly AzureOpenAIOptions _options = new()
    {
        Endpoint = Endpoint,
        ManagedIdentityClientId = "00000000-0000-0000-0000-000000000001",
    };

    public AzureOpenAIProviderTests() => _http = new HttpClient(_endpoint);

    public void Dispose()
    {
        _http.Dispose();
        _endpoint.Dispose();
    }

    private AzureOpenAIProvider Provider() => new(_http, new FakeAuthenticationPolicy(), Options.Create(_options));

    private static ProviderRequest Request(int maxOutputTokens = 200) => new(Deployment,
    [
        new ChatMessage(ChatRole.System, "Be brief."),
        new ChatMessage(ChatRole.User, "Hi <EMAIL_1>"),
        new ChatMessage(ChatRole.Assistant, "Hello."),
        new ChatMessage(ChatRole.User, "Again"),
    ], maxOutputTokens);

    private Task<ProviderResult> CompleteAsync(CancellationToken? cancellationToken = null) =>
        Provider().CompleteAsync(Request(), cancellationToken ?? TestContext.Current.CancellationToken);

    private async Task<ProviderFailureException> FailAsync()
    {
        var failure = await Assert.ThrowsAsync<ProviderFailureException>(() => CompleteAsync());

        // PRIVACY (ADR-0004): whatever the provider said stays out of the exception, which is what reaches
        // logs, spans and audit events.
        Assert.DoesNotContain(AzureOpenAIResponses.PromptEcho, failure.ToString(), StringComparison.Ordinal);
        Assert.Null(failure.InnerException);
        return failure;
    }

    // --- Request ---------------------------------------------------------------------------------

    [Fact]
    public async Task Sends_a_v1_chat_completions_request_with_a_bearer_token()
    {
        _endpoint.Then(() => AzureOpenAIResponses.Completion());

        await CompleteAsync();

        var request = _endpoint.LastRequest!;
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal(new Uri(Endpoint, "openai/v1/chat/completions"), request.RequestUri);
        Assert.Equal($"Bearer {FakeAuthenticationPolicy.Token}", request.Headers.Authorization?.ToString());

        // The v1 endpoint has no api-version, and no key is ever sent (local auth is disabled).
        Assert.DoesNotContain("api-version", request.RequestUri!.Query, StringComparison.Ordinal);
        Assert.False(request.Headers.Contains("api-key"));
    }

    [Theory]
    [InlineData("https://oai-test.openai.azure.com")]
    [InlineData("https://oai-test.openai.azure.com/")]
    public async Task Appends_the_v1_path_with_or_without_a_trailing_slash(string endpoint)
    {
        _options.Endpoint = new Uri(endpoint);
        _endpoint.Then(() => AzureOpenAIResponses.Completion());

        await CompleteAsync();

        Assert.Equal("https://oai-test.openai.azure.com/openai/v1/chat/completions", _endpoint.LastRequest!.RequestUri!.AbsoluteUri);
    }

    [Fact]
    public async Task Sends_the_deployment_messages_and_limits()
    {
        _endpoint.Then(() => AzureOpenAIResponses.Completion());

        await CompleteAsync();

        using var body = JsonDocument.Parse(_endpoint.LastRequestBody!);
        var root = body.RootElement;
        Assert.Equal(Deployment, root.GetProperty("model").GetString());

        // max_completion_tokens: the GPT-5 family rejects the older max_tokens.
        Assert.Equal(200, root.GetProperty("max_completion_tokens").GetInt32());
        Assert.False(root.TryGetProperty("max_tokens", out _));
        Assert.Equal("low", root.GetProperty("reasoning_effort").GetString());

        var messages = root.GetProperty("messages").EnumerateArray()
            .Select(m => (m.GetProperty("role").GetString(), m.GetProperty("content").ValueKind == JsonValueKind.String
                ? m.GetProperty("content").GetString()
                : m.GetProperty("content")[0].GetProperty("text").GetString()))
            .ToArray();
        Assert.Equal(
            new (string?, string?)[] { ("system", "Be brief."), ("user", "Hi <EMAIL_1>"), ("assistant", "Hello."), ("user", "Again") },
            messages);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public async Task Sends_no_reasoning_effort_when_none_is_configured(string? effort)
    {
        _options.ReasoningEffort = effort;
        _endpoint.Then(() => AzureOpenAIResponses.Completion());

        await CompleteAsync();

        using var body = JsonDocument.Parse(_endpoint.LastRequestBody!);
        Assert.False(body.RootElement.TryGetProperty("reasoning_effort", out _));
    }

    [Fact]
    public async Task Rejects_an_unknown_role_instead_of_sending_it_as_something_else()
    {
        var request = new ProviderRequest(Deployment, [new ChatMessage((ChatRole)42, "x")], 10);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            Provider().CompleteAsync(request, TestContext.Current.CancellationToken));
        Assert.Equal(0, _endpoint.CallCount);
    }

    // --- Answers ---------------------------------------------------------------------------------

    [Fact]
    public async Task Maps_a_completion_with_the_reported_model_and_usage()
    {
        _endpoint.Then(() => AzureOpenAIResponses.Completion("Hello there"));

        var completed = Assert.IsType<ProviderResult.Completed>(await CompleteAsync());

        Assert.Equal(new ProviderCompletion(AzureOpenAIResponses.Model, "Hello there", new TokenUsage(12, 7)), completed.Completion);
    }

    [Fact]
    public async Task Falls_back_to_the_deployment_when_no_model_is_reported()
    {
        _endpoint.Then(() => AzureOpenAIResponses.Completion(model: ""));

        var completed = Assert.IsType<ProviderResult.Completed>(await CompleteAsync());

        Assert.Equal(Deployment, completed.Completion.Model);
    }

    [Fact]
    public async Task Maps_a_filtered_completion_to_an_output_refusal_that_is_charged()
    {
        _endpoint.Then(() => AzureOpenAIResponses.Completion(content: null, finishReason: "content_filter"));

        var refused = Assert.IsType<ProviderResult.Refused>(await CompleteAsync());

        Assert.Equal(new ProviderResult.Refused(InspectionDirection.Output, "content_filter", new TokenUsage(12, 7)), refused);
    }

    [Fact]
    public async Task Maps_a_model_refusal_without_passing_on_its_wording()
    {
        _endpoint.Then(() => AzureOpenAIResponses.Completion(content: null, refusal: AzureOpenAIResponses.PromptEcho));

        var refused = Assert.IsType<ProviderResult.Refused>(await CompleteAsync());

        Assert.Equal(new ProviderResult.Refused(InspectionDirection.Output, AzureOpenAIProvider.ModelRefusalReason, new TokenUsage(12, 7)), refused);
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public async Task Reports_an_answer_cut_off_by_the_output_limit_as_such(string? content)
    {
        // Reasoning used up the whole allowance before any text (finish_reason "length"): the request's
        // own limit, not a provider fault. Recorded from gpt-5.4-mini with max_tokens 200 (25 Dec 2026).
        _endpoint.Then(() => AzureOpenAIResponses.Completion(content: content, finishReason: "length"));

        var limit = Assert.IsType<ProviderResult.OutputLimitReached>(await CompleteAsync());

        Assert.Equal(new TokenUsage(12, 7), limit.Usage);
    }

    [Fact]
    public async Task Treats_an_empty_answer_for_no_stated_reason_as_invalid_but_reports_the_billed_tokens()
    {
        _endpoint.Then(() => AzureOpenAIResponses.Completion(content: "", finishReason: "stop"));

        var failure = await FailAsync();

        Assert.Equal(ProviderFailureKind.InvalidResponse, failure.Kind);
        Assert.Equal(new TokenUsage(12, 7), failure.BilledUsage);
    }

    [Fact]
    public async Task Returns_a_truncated_answer_with_text_as_a_completion()
    {
        // Text, but cut off by the limit: the usual OpenAI behaviour, and still an answer.
        _endpoint.Then(() => AzureOpenAIResponses.Completion(content: "Hello the", finishReason: "length"));

        var completed = Assert.IsType<ProviderResult.Completed>(await CompleteAsync());

        Assert.Equal("Hello the", completed.Completion.Content);
    }

    [Fact]
    public async Task Treats_an_answer_without_usage_as_invalid()
    {
        _endpoint.Then(() => AzureOpenAIResponses.Completion(withUsage: false));

        Assert.Equal(ProviderFailureKind.InvalidResponse, (await FailAsync()).Kind);
    }

    [Fact]
    public async Task Treats_an_unreadable_answer_as_invalid()
    {
        _endpoint.Then(() => AzureOpenAIResponses.Json(HttpStatusCode.OK, "{ not json"));

        Assert.Equal(ProviderFailureKind.InvalidResponse, (await FailAsync()).Kind);
    }

    // --- Errors ----------------------------------------------------------------------------------

    [Fact]
    public async Task Maps_a_filtered_prompt_to_an_input_refusal_that_costs_nothing()
    {
        _endpoint.Then(() => AzureOpenAIResponses.Error(HttpStatusCode.BadRequest, "content_filter"));

        var refused = Assert.IsType<ProviderResult.Refused>(await CompleteAsync());

        Assert.Equal(new ProviderResult.Refused(InspectionDirection.Input, "content_filter", Usage: null), refused);
        Assert.DoesNotContain(AzureOpenAIResponses.PromptEcho, refused.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, "429", ProviderFailureKind.RateLimited)]
    [InlineData(HttpStatusCode.RequestTimeout, "timeout", ProviderFailureKind.Timeout)]
    [InlineData(HttpStatusCode.InternalServerError, "server_error", ProviderFailureKind.Unavailable)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "server_error", ProviderFailureKind.Unavailable)]
    [InlineData(HttpStatusCode.BadRequest, "invalid_request_error", ProviderFailureKind.Rejected)]
    [InlineData(HttpStatusCode.Unauthorized, "401", ProviderFailureKind.Rejected)]
    [InlineData(HttpStatusCode.Forbidden, "PermissionDenied", ProviderFailureKind.Rejected)]
    [InlineData(HttpStatusCode.NotFound, "DeploymentNotFound", ProviderFailureKind.Rejected)]
    public async Task Maps_error_statuses_to_failure_kinds(HttpStatusCode status, string code, ProviderFailureKind expected)
    {
        _endpoint.Then(() => AzureOpenAIResponses.Error(status, code));

        var failure = await FailAsync();

        Assert.Equal(expected, failure.Kind);
        Assert.Equal((int)status, failure.StatusCode);
    }

    [Theory]
    [InlineData("not json at all")]
    [InlineData("""{"error":"content_filter"}""")]
    [InlineData("""{"error":{"code":42}}""")]
    [InlineData("""{"message":"content_filter"}""")]
    public async Task Only_a_well_formed_content_filter_code_makes_a_400_a_refusal(string body)
    {
        _endpoint.Then(() => AzureOpenAIResponses.Json(HttpStatusCode.BadRequest, body));

        Assert.Equal(ProviderFailureKind.Rejected, (await FailAsync()).Kind);
    }

    public static TheoryData<Exception, ProviderFailureKind> TransportFailures => new()
    {
        { new HttpRequestException(AzureOpenAIResponses.PromptEcho), ProviderFailureKind.Unavailable },

        // Not the caller's cancellation: a timeout further down.
        { new TaskCanceledException(AzureOpenAIResponses.PromptEcho), ProviderFailureKind.Timeout },

        // From the resilience pipeline, which sits below the library.
        { new TimeoutRejectedException(AzureOpenAIResponses.PromptEcho), ProviderFailureKind.Timeout },
        { new BrokenCircuitException(AzureOpenAIResponses.PromptEcho), ProviderFailureKind.Unavailable },
        { new InvalidOperationException(AzureOpenAIResponses.PromptEcho), ProviderFailureKind.Unavailable },
    };

    [Theory]
    [MemberData(nameof(TransportFailures))]
    public async Task Maps_transport_failures_without_their_messages(Exception thrown, ProviderFailureKind expected)
    {
        _endpoint.ThenThrow(thrown);

        Assert.Equal(expected, (await FailAsync()).Kind);
    }

    [Fact]
    public async Task Lets_the_callers_cancellation_propagate()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        _endpoint.ThenHang();

        var call = CompleteAsync(cancellation.Token);
        await cancellation.CancelAsync();

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        Assert.IsNotType<ProviderFailureException>(exception);
    }

    // --- Error translation on its own -----------------------------------------------------------

    [Fact]
    public void Translates_a_result_exception_without_a_response_to_unavailable()
    {
        var failure = AzureOpenAIErrors.ToFailure(new ClientResultException(AzureOpenAIResponses.PromptEcho));

        Assert.Equal(ProviderFailureKind.Unavailable, failure.Kind);
        Assert.Null(AzureOpenAIErrors.AsInputRefusal(new ClientResultException(AzureOpenAIResponses.PromptEcho)));
    }

    [Fact]
    public void Translates_a_format_error_to_invalid_response() =>
        Assert.Equal(ProviderFailureKind.InvalidResponse, AzureOpenAIErrors.ToFailure(new FormatException()).Kind);
}
