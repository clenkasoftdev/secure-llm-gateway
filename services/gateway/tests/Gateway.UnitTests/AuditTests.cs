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
        Assert.Equal("invalid_request", AuditEvent.ForInvalidRequest("team-a", At, Duration, null).Outcome);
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
