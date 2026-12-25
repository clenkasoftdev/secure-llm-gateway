using Gateway.Core.Audit;
using Gateway.Core.Chat;
using Gateway.Core.Guardrails;
using Gateway.Infrastructure.Audit;
using Microsoft.Extensions.Logging;

namespace Gateway.UnitTests.Audit;

public sealed class AuditTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Duration = TimeSpan.FromMilliseconds(42);

    private static AuditEvent From(ChatOutcome outcome) => AuditEvent.FromOutcome("team-a", outcome, At, Duration, "trace-1");

    [Fact]
    public void Event_type_has_no_field_that_could_hold_content()
    {
        // A guard against well-meant additions: anyone adding e.g. a "Prompt" property must change this
        // list, and the review of that change is where ADR-0004 gets enforced.
        var properties = typeof(AuditEvent).GetProperties().Select(p => p.Name).Order();

        Assert.Equal(
            new[]
            {
                "BlockReasons", "BlockedDirection", "ClientId", "DurationMs", "InputFindings", "InputTokens",
                "Model", "Outcome", "OutputFindings", "OutputTokens", "Timestamp", "TraceId",
            },
            properties);
    }

    [Fact]
    public void Success_records_model_tokens_and_findings()
    {
        var completion = new ChatCompletion("mock-echo", "Echo: <EMAIL_1>", new TokenUsage(8, 9),
            [new Finding("EMAIL", 1)], []);

        var audit = From(new ChatOutcome.Succeeded(completion));

        Assert.Equal("succeeded", audit.Outcome);
        Assert.Equal("mock-echo", audit.Model);
        Assert.Equal(8, audit.InputTokens);
        Assert.Equal(9, audit.OutputTokens);
        Assert.Equal(new[] { new Finding("EMAIL", 1) }, audit.InputFindings);
        Assert.Equal("team-a", audit.ClientId);
        Assert.Equal("trace-1", audit.TraceId);
        Assert.Equal(42.0, audit.DurationMs);
    }

    [Theory]
    [InlineData(InspectionDirection.Input, "input")]
    [InlineData(InspectionDirection.Output, "output")]
    public void Block_records_direction_reasons_and_findings_on_the_right_side(InspectionDirection direction, string expected)
    {
        var audit = From(new ChatOutcome.Blocked(direction, ["PROMPT_INJECTION_SUSPECTED"], [new Finding("PROMPT_INJECTION", 1)]));

        Assert.Equal("blocked", audit.Outcome);
        Assert.Equal(expected, audit.BlockedDirection);
        Assert.Equal(new[] { "PROMPT_INJECTION_SUSPECTED" }, audit.BlockReasons);
        Assert.Single(direction == InspectionDirection.Input ? audit.InputFindings : audit.OutputFindings);
    }

    [Fact]
    public void Every_outcome_has_its_own_name()
    {
        Assert.Equal("guardrails_unavailable", From(new ChatOutcome.GuardrailsUnavailable(InspectionDirection.Input, "timeout")).Outcome);
        Assert.Equal("provider_failed", From(new ChatOutcome.ProviderFailed("mock", "HttpRequestException")).Outcome);
        Assert.Equal("budget_exceeded", From(new ChatOutcome.BudgetExceeded(At)).Outcome);
        Assert.Equal("model_not_available", From(new ChatOutcome.ModelNotAvailable("gpt-x")).Outcome);
        Assert.Equal("provider_refused", From(new ChatOutcome.ProviderRefused("azure.ai.openai", InspectionDirection.Input, "content_filter")).Outcome);
        Assert.Equal("output_limit_reached", From(new ChatOutcome.OutputLimitReached("azure.ai.openai", 200)).Outcome);
        Assert.Equal("invalid_request", AuditEvent.ForInvalidRequest("team-a", At, Duration, null).Outcome);
    }

    [Fact]
    public void No_outcome_type_falls_through_to_unknown()
    {
        // One instance of every outcome type. A new ChatOutcome case without an entry here fails the
        // first assertion; one without its own audit name fails the second.
        ChatOutcome[] outcomes =
        [
            new ChatOutcome.Succeeded(new ChatCompletion("m", "c", new TokenUsage(1, 1), [], [])),
            new ChatOutcome.Blocked(InspectionDirection.Input, ["r"], []),
            new ChatOutcome.GuardrailsUnavailable(InspectionDirection.Input, "timeout"),
            new ChatOutcome.BudgetExceeded(At),
            new ChatOutcome.ModelNotAvailable("gpt-x"),
            new ChatOutcome.ProviderRefused("p", InspectionDirection.Output, "content_filter"),
            new ChatOutcome.OutputLimitReached("p", 200),
            new ChatOutcome.ProviderFailed("p", "Timeout"),
        ];
        var outcomeTypes = typeof(ChatOutcome).GetNestedTypes().Where(t => t.IsSubclassOf(typeof(ChatOutcome)));

        Assert.Equal(outcomeTypes.Select(t => t.Name).Order(), outcomes.Select(o => o.GetType().Name).Order());
        Assert.DoesNotContain(outcomes, o => From(o).Outcome == "unknown");
    }

    [Fact]
    public void Model_not_available_records_the_requested_name()
    {
        var audit = From(new ChatOutcome.ModelNotAvailable("gpt-x"));

        Assert.Equal("gpt-x", audit.Model);
        Assert.Equal(0, audit.InputTokens);
    }

    [Theory]
    [InlineData(InspectionDirection.Input, "input")]
    [InlineData(InspectionDirection.Output, "output")]
    public void Provider_refusal_records_direction_and_reason(InspectionDirection direction, string expected)
    {
        var audit = From(new ChatOutcome.ProviderRefused("azure.ai.openai", direction, "content_filter"));

        Assert.Equal(expected, audit.BlockedDirection);
        Assert.Equal(new[] { "content_filter" }, audit.BlockReasons);
    }

    [Fact]
    public void Logging_sink_writes_one_entry_in_the_audit_category()
    {
        using var capture = new CapturingLoggerFactory();
        var sink = new LoggingAuditSink(capture);

        sink.Write(From(new ChatOutcome.Blocked(InspectionDirection.Input, ["PROMPT_INJECTION_SUSPECTED"], [new Finding("PROMPT_INJECTION", 1)])));

        var (category, message) = Assert.Single(capture.Entries);
        Assert.Equal("Gateway.Audit", category);
        Assert.Contains("outcome=blocked client=team-a", message, StringComparison.Ordinal);
        Assert.Contains("findings_in=PROMPT_INJECTION:1", message, StringComparison.Ordinal);
        Assert.Contains("reasons=PROMPT_INJECTION_SUSPECTED", message, StringComparison.Ordinal);
    }

    private sealed class CapturingLoggerFactory : ILoggerFactory
    {
        public List<(string Category, string Message)> Entries { get; } = [];

        public ILogger CreateLogger(string categoryName) => new Logger(categoryName, Entries);

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }

        private sealed class Logger(string category, List<(string, string)> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                entries.Add((category, formatter(state, exception)));
        }
    }
}
