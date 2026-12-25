using Gateway.Core.Chat;
using Gateway.Core.Guardrails;
using Gateway.Core.Providers;
using Gateway.Core.Routing;

namespace Gateway.UnitTests.Chat;

public sealed class ChatServiceTests
{
    private const string Email = "jane@example.com";
    private const string ClientId = "team-a";

    // "default" and one further alias, each mapped to a provider-side deployment name.
    private static readonly ModelCatalog Catalog = new("recording", new Dictionary<string, string>
    {
        [ModelCatalog.DefaultAlias] = "default-deployment",
        ["large"] = "large-deployment",
    });

    private static ChatRequest Request(params ChatMessage[] messages) => new(Model: null, messages, MaxOutputTokens: 100);

    private static ChatRequest TwoMessageRequest() => Request(
        new ChatMessage(ChatRole.System, "Be brief."),
        new ChatMessage(ChatRole.User, $"Mail {Email}"));

    private static InspectionResult.Allowed RedactEmail(IReadOnlyList<string> segments) => new(
        segments.Select(s => s.Replace(Email, "<EMAIL_1>", StringComparison.Ordinal)).ToArray(),
        [new Finding("EMAIL", 1)]);

    [Fact]
    public async Task Provider_receives_redacted_messages_only()
    {
        var guardrails = new FakeGuardrailsClient().Then(RedactEmail).ThenAllowUnchanged();
        var provider = new RecordingProvider();
        var sut = new ChatService(guardrails, provider, new FakeTokenBudget(), Catalog);

        var outcome = await sut.CompleteAsync(ClientId, TwoMessageRequest(), TestContext.Current.CancellationToken);

        var succeeded = Assert.IsType<ChatOutcome.Succeeded>(outcome);
        Assert.NotNull(provider.LastRequest);
        Assert.All(provider.LastRequest.Messages, m => Assert.DoesNotContain(Email, m.Content, StringComparison.Ordinal));
        Assert.Equal("Mail <EMAIL_1>", provider.LastRequest.Messages[1].Content);
        Assert.Equal(ChatRole.System, provider.LastRequest.Messages[0].Role);
        Assert.Equal(new[] { new Finding("EMAIL", 1) }, succeeded.Completion.InputFindings);
    }

    [Fact]
    public async Task All_messages_are_inspected_in_one_call_then_output_once()
    {
        var guardrails = new FakeGuardrailsClient().ThenAllowUnchanged().ThenAllowUnchanged();
        var sut = new ChatService(guardrails, new RecordingProvider(), new FakeTokenBudget(), Catalog);

        await sut.CompleteAsync(ClientId, TwoMessageRequest(), TestContext.Current.CancellationToken);

        Assert.Equal(2, guardrails.Calls.Count);
        Assert.Equal(InspectionDirection.Input, guardrails.Calls[0].Direction);
        Assert.Equal(new[] { "Be brief.", $"Mail {Email}" }, guardrails.Calls[0].Segments);
        Assert.Equal(InspectionDirection.Output, guardrails.Calls[1].Direction);
        Assert.Equal(new[] { $"reply to: Mail {Email}" }, guardrails.Calls[1].Segments);
    }

    [Fact]
    public async Task Output_is_returned_as_redacted_by_guardrails()
    {
        var guardrails = new FakeGuardrailsClient()
            .ThenAllowUnchanged()
            .Then(_ => new InspectionResult.Allowed(["clean output"], [new Finding("PHONE", 2)]));
        var sut = new ChatService(guardrails, new RecordingProvider(), new FakeTokenBudget(), Catalog);

        var outcome = await sut.CompleteAsync(ClientId, TwoMessageRequest(), TestContext.Current.CancellationToken);

        var completion = Assert.IsType<ChatOutcome.Succeeded>(outcome).Completion;
        Assert.Equal("clean output", completion.Content);
        Assert.Equal("test-model", completion.Model);
        Assert.Equal(new TokenUsage(10, 5), completion.Usage);
        Assert.Equal(new[] { new Finding("PHONE", 2) }, completion.OutputFindings);
    }

    [Fact]
    public async Task Blocked_input_never_reaches_provider()
    {
        var guardrails = new FakeGuardrailsClient()
            .Then(_ => new InspectionResult.Blocked(["PROMPT_INJECTION_SUSPECTED"], [new Finding("PROMPT_INJECTION", 1)]));
        var provider = new RecordingProvider();
        var sut = new ChatService(guardrails, provider, new FakeTokenBudget(), Catalog);

        var outcome = await sut.CompleteAsync(ClientId, TwoMessageRequest(), TestContext.Current.CancellationToken);

        var blocked = Assert.IsType<ChatOutcome.Blocked>(outcome);
        Assert.Equal(InspectionDirection.Input, blocked.Direction);
        Assert.Equal(new[] { "PROMPT_INJECTION_SUSPECTED" }, blocked.Reasons);
        Assert.Equal(0, provider.CallCount);
    }

    [Fact]
    public async Task Unavailable_input_inspection_fails_closed()
    {
        var guardrails = new FakeGuardrailsClient().Then(_ => new InspectionResult.Unavailable("timeout"));
        var provider = new RecordingProvider();
        var sut = new ChatService(guardrails, provider, new FakeTokenBudget(), Catalog);

        var outcome = await sut.CompleteAsync(ClientId, TwoMessageRequest(), TestContext.Current.CancellationToken);

        Assert.Equal(new ChatOutcome.GuardrailsUnavailable(InspectionDirection.Input, "timeout"), outcome);
        Assert.Equal(0, provider.CallCount);
    }

    [Fact]
    public async Task Segment_count_mismatch_fails_closed()
    {
        var guardrails = new FakeGuardrailsClient().Then(_ => new InspectionResult.Allowed(["only one"], []));
        var provider = new RecordingProvider();
        var sut = new ChatService(guardrails, provider, new FakeTokenBudget(), Catalog);

        var outcome = await sut.CompleteAsync(ClientId, TwoMessageRequest(), TestContext.Current.CancellationToken);

        Assert.IsType<ChatOutcome.GuardrailsUnavailable>(outcome);
        Assert.Equal(0, provider.CallCount);
    }

    [Fact]
    public async Task Blocked_output_is_not_returned()
    {
        var guardrails = new FakeGuardrailsClient()
            .ThenAllowUnchanged()
            .Then(_ => new InspectionResult.Blocked(["MAX_CHARS_EXCEEDED"], []));
        var sut = new ChatService(guardrails, new RecordingProvider(), new FakeTokenBudget(), Catalog);

        var outcome = await sut.CompleteAsync(ClientId, TwoMessageRequest(), TestContext.Current.CancellationToken);

        var blocked = Assert.IsType<ChatOutcome.Blocked>(outcome);
        Assert.Equal(InspectionDirection.Output, blocked.Direction);
    }

    [Fact]
    public async Task Unavailable_output_inspection_fails_closed()
    {
        var guardrails = new FakeGuardrailsClient()
            .ThenAllowUnchanged()
            .Then(_ => new InspectionResult.Unavailable("status 503"));
        var sut = new ChatService(guardrails, new RecordingProvider(), new FakeTokenBudget(), Catalog);

        var outcome = await sut.CompleteAsync(ClientId, TwoMessageRequest(), TestContext.Current.CancellationToken);

        Assert.Equal(new ChatOutcome.GuardrailsUnavailable(InspectionDirection.Output, "status 503"), outcome);
    }

    [Fact]
    public async Task Provider_failure_maps_to_provider_failed_without_output_inspection()
    {
        var guardrails = new FakeGuardrailsClient().ThenAllowUnchanged();
        var provider = new RecordingProvider { ThrowOnCall = new HttpRequestException("boom") };
        var sut = new ChatService(guardrails, provider, new FakeTokenBudget(), Catalog);

        var outcome = await sut.CompleteAsync(ClientId, TwoMessageRequest(), TestContext.Current.CancellationToken);

        Assert.Equal(new ChatOutcome.ProviderFailed("recording", nameof(HttpRequestException)), outcome);
        Assert.Single(guardrails.Calls);
    }

    [Fact]
    public async Task Caller_cancellation_propagates()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var guardrails = new FakeGuardrailsClient().ThenAllowUnchanged();
        var sut = new ChatService(guardrails, new RecordingProvider(), new FakeTokenBudget(), Catalog);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sut.CompleteAsync(ClientId, TwoMessageRequest(), cts.Token));
    }

    // --- Budgets -------------------------------------------------------------------------------

    [Fact]
    public async Task Exhausted_budget_stops_before_guardrails_and_provider()
    {
        var guardrails = new FakeGuardrailsClient();
        var provider = new RecordingProvider();
        var budget = new FakeTokenBudget { Allow = false };
        var sut = new ChatService(guardrails, provider, budget, Catalog);

        var outcome = await sut.CompleteAsync(ClientId, TwoMessageRequest(), TestContext.Current.CancellationToken);

        Assert.Equal(new ChatOutcome.BudgetExceeded(budget.CurrentPeriodEndsAt), outcome);
        Assert.Empty(guardrails.Calls);
        Assert.Equal(0, provider.CallCount);
    }

    [Fact]
    public async Task Reserves_the_worst_case_for_the_client()
    {
        var budget = new FakeTokenBudget();
        var sut = new ChatService(new FakeGuardrailsClient().ThenAllowUnchanged().ThenAllowUnchanged(), new RecordingProvider(), budget, Catalog);

        await sut.CompleteAsync(ClientId, TwoMessageRequest(), TestContext.Current.CancellationToken);

        // "Be brief." = 9 chars -> 3 tokens, "Mail jane@example.com" = 21 chars -> 6 tokens, plus max output 100.
        var reservation = Assert.Single(budget.Reservations);
        Assert.Equal(ClientId, reservation.ClientId);
        Assert.Equal(3 + 6 + 100, reservation.ReservedTokens);
    }

    [Fact]
    public async Task Commits_actual_usage_after_a_successful_call()
    {
        var budget = new FakeTokenBudget();
        var sut = new ChatService(new FakeGuardrailsClient().ThenAllowUnchanged().ThenAllowUnchanged(), new RecordingProvider(), budget, Catalog);

        await sut.CompleteAsync(ClientId, TwoMessageRequest(), TestContext.Current.CancellationToken);

        // RecordingProvider reports 10 input + 5 output tokens.
        Assert.Equal(15, budget.Reservations[0].Committed);
    }

    [Fact]
    public async Task Blocked_input_costs_nothing()
    {
        var budget = new FakeTokenBudget();
        var guardrails = new FakeGuardrailsClient().Then(_ => new InspectionResult.Blocked(["PROMPT_INJECTION_SUSPECTED"], []));
        var sut = new ChatService(guardrails, new RecordingProvider(), budget, Catalog);

        await sut.CompleteAsync(ClientId, TwoMessageRequest(), TestContext.Current.CancellationToken);

        Assert.True(budget.Reservations[0].Released);
        Assert.Null(budget.Reservations[0].Committed);
    }

    [Fact]
    public async Task Provider_failure_costs_nothing()
    {
        var budget = new FakeTokenBudget();
        var provider = new RecordingProvider { ThrowOnCall = new HttpRequestException("boom") };
        var sut = new ChatService(new FakeGuardrailsClient().ThenAllowUnchanged(), provider, budget, Catalog);

        await sut.CompleteAsync(ClientId, TwoMessageRequest(), TestContext.Current.CancellationToken);

        Assert.True(budget.Reservations[0].Released);
        Assert.Null(budget.Reservations[0].Committed);
    }

    [Fact]
    public async Task Blocked_output_is_still_charged()
    {
        // The provider generated the tokens; blocking the answer does not undo their cost.
        var budget = new FakeTokenBudget();
        var guardrails = new FakeGuardrailsClient()
            .ThenAllowUnchanged()
            .Then(_ => new InspectionResult.Blocked(["MAX_CHARS_EXCEEDED"], []));
        var sut = new ChatService(guardrails, new RecordingProvider(), budget, Catalog);

        var outcome = await sut.CompleteAsync(ClientId, TwoMessageRequest(), TestContext.Current.CancellationToken);

        Assert.IsType<ChatOutcome.Blocked>(outcome);
        Assert.Equal(15, budget.Reservations[0].Committed);
        Assert.False(budget.Reservations[0].Released);
    }

    // --- Models ----------------------------------------------------------------------------------

    [Fact]
    public async Task Request_without_a_model_goes_to_the_default_deployment()
    {
        var provider = new RecordingProvider();
        var sut = new ChatService(new FakeGuardrailsClient().ThenAllowUnchanged().ThenAllowUnchanged(), provider, new FakeTokenBudget(), Catalog);

        await sut.CompleteAsync(ClientId, TwoMessageRequest(), TestContext.Current.CancellationToken);

        Assert.Equal("default-deployment", provider.LastRequest?.Model);
    }

    [Fact]
    public async Task Named_model_goes_to_its_deployment()
    {
        var provider = new RecordingProvider();
        var sut = new ChatService(new FakeGuardrailsClient().ThenAllowUnchanged().ThenAllowUnchanged(), provider, new FakeTokenBudget(), Catalog);

        await sut.CompleteAsync(ClientId, TwoMessageRequest() with { Model = "large" }, TestContext.Current.CancellationToken);

        Assert.Equal("large-deployment", provider.LastRequest?.Model);
    }

    [Fact]
    public async Task Unknown_model_stops_before_budget_guardrails_and_provider()
    {
        var guardrails = new FakeGuardrailsClient();
        var provider = new RecordingProvider();
        var budget = new FakeTokenBudget();
        var sut = new ChatService(guardrails, provider, budget, Catalog);

        // A provider-side deployment name is not a public alias either: clients cannot bypass the catalog.
        var outcome = await sut.CompleteAsync(ClientId, TwoMessageRequest() with { Model = "large-deployment" }, TestContext.Current.CancellationToken);

        Assert.Equal(new ChatOutcome.ModelNotAvailable("large-deployment"), outcome);
        Assert.Empty(budget.Reservations);
        Assert.Empty(guardrails.Calls);
        Assert.Equal(0, provider.CallCount);
    }

    // --- Provider results ------------------------------------------------------------------------

    [Fact]
    public async Task Refused_prompt_ends_the_request_and_costs_nothing()
    {
        var guardrails = new FakeGuardrailsClient().ThenAllowUnchanged();
        var provider = new RecordingProvider { Result = new ProviderResult.Refused(InspectionDirection.Input, "content_filter", Usage: null) };
        var budget = new FakeTokenBudget();
        var sut = new ChatService(guardrails, provider, budget, Catalog);

        var outcome = await sut.CompleteAsync(ClientId, TwoMessageRequest(), TestContext.Current.CancellationToken);

        Assert.Equal(new ChatOutcome.ProviderRefused("recording", InspectionDirection.Input, "content_filter"), outcome);
        Assert.Single(guardrails.Calls); // no output inspection: there is no output
        Assert.True(budget.Reservations[0].Released);
        Assert.Null(budget.Reservations[0].Committed);
    }

    [Fact]
    public async Task Refused_completion_is_charged_with_the_billed_usage()
    {
        // The provider generated tokens and then withheld them: they were billed, so they count.
        var provider = new RecordingProvider
        {
            Result = new ProviderResult.Refused(InspectionDirection.Output, "content_filter", new TokenUsage(40, 7)),
        };
        var budget = new FakeTokenBudget();
        var sut = new ChatService(new FakeGuardrailsClient().ThenAllowUnchanged(), provider, budget, Catalog);

        var outcome = await sut.CompleteAsync(ClientId, TwoMessageRequest(), TestContext.Current.CancellationToken);

        Assert.Equal(new ChatOutcome.ProviderRefused("recording", InspectionDirection.Output, "content_filter"), outcome);
        Assert.Equal(47, budget.Reservations[0].Committed);
    }

    [Fact]
    public async Task Provider_failure_reports_the_failure_kind_not_the_message()
    {
        var provider = new RecordingProvider { ThrowOnCall = new ProviderFailureException(ProviderFailureKind.RateLimited, 429) };
        var sut = new ChatService(new FakeGuardrailsClient().ThenAllowUnchanged(), provider, new FakeTokenBudget(), Catalog);

        var outcome = await sut.CompleteAsync(ClientId, TwoMessageRequest(), TestContext.Current.CancellationToken);

        Assert.Equal(new ChatOutcome.ProviderFailed("recording", nameof(ProviderFailureKind.RateLimited)), outcome);
    }

    [Fact]
    public async Task Provider_failure_with_billed_tokens_charges_them()
    {
        // An empty answer (reasoning used up the allowance) is a failure for the client, but the
        // provider billed it; the budget must see those tokens.
        var budget = new FakeTokenBudget();
        var provider = new RecordingProvider
        {
            ThrowOnCall = new ProviderFailureException(ProviderFailureKind.InvalidResponse, billedUsage: new TokenUsage(30, 100)),
        };
        var sut = new ChatService(new FakeGuardrailsClient().ThenAllowUnchanged(), provider, budget, Catalog);

        var outcome = await sut.CompleteAsync(ClientId, TwoMessageRequest(), TestContext.Current.CancellationToken);

        Assert.Equal(new ChatOutcome.ProviderFailed("recording", nameof(ProviderFailureKind.InvalidResponse)), outcome);
        Assert.Equal(130, budget.Reservations[0].Committed);
    }

    [Fact]
    public async Task Output_limit_reached_is_its_own_outcome_and_charges_the_billed_tokens()
    {
        var guardrails = new FakeGuardrailsClient().ThenAllowUnchanged();
        var budget = new FakeTokenBudget();
        var provider = new RecordingProvider { Result = new ProviderResult.OutputLimitReached(new TokenUsage(30, 200)) };
        var sut = new ChatService(guardrails, provider, budget, Catalog);
        var request = TwoMessageRequest();

        var outcome = await sut.CompleteAsync(ClientId, request, TestContext.Current.CancellationToken);

        Assert.Equal(new ChatOutcome.OutputLimitReached("recording", request.MaxOutputTokens), outcome);
        Assert.Equal(230, budget.Reservations[0].Committed);

        // Nothing to inspect on the way out: there is no output.
        Assert.Equal(InspectionDirection.Input, Assert.Single(guardrails.Calls).Direction);
    }
}
