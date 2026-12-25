using System.Diagnostics;
using System.Diagnostics.Metrics;
using Gateway.Core.Chat;
using Gateway.Core.Guardrails;
using Gateway.Core.Providers;

namespace Gateway.Core.Telemetry;

/// <summary>
/// The gateway's own spans and metrics (ADR-0016). Built on System.Diagnostics, which is part of .NET:
/// the domain stays free of SDKs, and without a listener (tests, no exporter configured) every call
/// here costs next to nothing.
/// <para>
/// PRIVACY: nothing here ever receives message content. Spans and metrics carry types, counts,
/// decisions, model and provider names, token numbers and the client ID: the same metadata as the
/// audit event (ADR-0004). Errors are recorded by exception type only; a message can echo the prompt.
/// </para>
/// </summary>
public static class GatewayTelemetry
{
    /// <summary>Name of the ActivitySource and the Meter; the telemetry setup subscribes to it.</summary>
    public const string Name = "SecureLlmGateway.Gateway";

    private static readonly ActivitySource Source = new(Name);
    private static readonly Meter Meter = new(Name);

    // gen_ai.response.finish_reasons is an array in the conventions; one instance, never changed.
    private static readonly string[] LengthFinishReason = ["length"];

    private static readonly Counter<long> Requests = Meter.CreateCounter<long>(
        "slg.chat.requests", "{request}", "Chat requests by outcome, as in the audit event.");

    private static readonly Counter<long> Findings = Meter.CreateCounter<long>(
        "slg.guardrails.findings", "{finding}", "Guardrails findings by direction and type (never values).");

    private static readonly Counter<long> Blocks = Meter.CreateCounter<long>(
        "slg.guardrails.blocks", "{block}", "Requests blocked by guardrails, by direction and reason.");

    // Name, unit and attributes from the OpenTelemetry GenAI semantic conventions, so that any
    // GenAI-aware backend reads it without configuration. The conventions are still marked
    // "development": names can change with a later version (ADR-0016).
    // Bucket boundaries as the conventions recommend for this metric (powers of 4); .NET's defaults
    // end at 10,000, below what one long prompt can use.
    private static readonly Histogram<long> TokenUsageMetric = Meter.CreateHistogram<long>(
        "gen_ai.client.token.usage",
        "{token}",
        "Tokens per provider call, by token type (input, output).",
        tags: null,
        advice: new InstrumentAdvice<long>
        {
            HistogramBucketBoundaries = [1, 4, 16, 64, 256, 1_024, 4_096, 16_384, 65_536, 262_144, 1_048_576, 4_194_304],
        });

    /// <summary>Counts one finished chat request. <paramref name="outcome"/> is the audit event's outcome.</summary>
    public static void RecordRequest(string outcome, string clientId) =>
        Requests.Add(1, Tag("slg.outcome", outcome), Tag("slg.client.id", clientId));

    internal static Activity? StartInspection(InspectionDirection direction)
    {
        var activity = Source.StartActivity("guardrails.inspect", ActivityKind.Internal);
        activity?.SetTag("slg.guardrails.direction", ToWire(direction));
        return activity;
    }

    /// <summary>Records the decision on the span and in the metrics. Findings are types and counts only.</summary>
    internal static void EndInspection(Activity? activity, InspectionDirection direction, InspectionResult result)
    {
        var wire = ToWire(direction);
        string decision;
        IReadOnlyList<Finding> findings = [];
        IReadOnlyList<string> reasons = [];
        string? unavailableReason = null;

        if (result is InspectionResult.Allowed allowed)
        {
            decision = "allowed";
            findings = allowed.Findings;
        }
        else if (result is InspectionResult.Blocked blocked)
        {
            decision = "blocked";
            findings = blocked.Findings;
            reasons = blocked.Reasons;
        }
        else
        {
            // Unavailable, or a result type added later: both are a failed inspection (fail closed).
            decision = "unavailable";
            unavailableReason = (result as InspectionResult.Unavailable)?.Reason ?? "unexpected inspection result";
        }

        // Metrics are recorded whether or not anyone traces.
        foreach (var finding in findings)
        {
            Findings.Add(finding.Count, Tag("slg.guardrails.direction", wire), Tag("slg.finding.type", finding.Type));
        }

        foreach (var reason in reasons)
        {
            Blocks.Add(1, Tag("slg.guardrails.direction", wire), Tag("slg.guardrails.reason", reason));
        }

        if (activity is null)
        {
            return;
        }

        activity.SetTag("slg.guardrails.decision", decision);
        activity.SetTag("slg.guardrails.finding_types", findings.Select(f => f.Type).ToArray());
        activity.SetTag("slg.guardrails.finding_count", findings.Sum(f => f.Count));
        if (reasons.Count > 0)
        {
            activity.SetTag("slg.guardrails.reasons", reasons.ToArray());
        }

        if (unavailableReason is not null)
        {
            // The reason is diagnostic and content-free by contract (InspectionResult.Unavailable).
            activity.SetStatus(ActivityStatusCode.Error, unavailableReason);
        }
    }

    /// <summary>Starts the provider call span, named and tagged after the GenAI conventions.</summary>
    internal static Activity? StartProviderCall(string provider, ProviderRequest request)
    {
        var activity = Source.StartActivity($"chat {request.Model}", ActivityKind.Client);
        if (activity is null)
        {
            return null;
        }

        activity.SetTag("gen_ai.operation.name", "chat");
        activity.SetTag("gen_ai.provider.name", provider);
        activity.SetTag("gen_ai.request.model", request.Model);
        activity.SetTag("gen_ai.request.max_tokens", request.MaxOutputTokens);

        // Deliberately never set: gen_ai.input.messages, gen_ai.output.messages, gen_ai.system_instructions.
        // The conventions make them opt-in; here they are ruled out (ADR-0004).
        return activity;
    }

    internal static void ProviderSucceeded(
        Activity? activity, string provider, string requestedModel, ProviderCompletion completion, string clientId)
    {
        RecordTokenUsage(provider, requestedModel, completion.Model, completion.Usage, clientId);

        if (activity is null)
        {
            return;
        }

        activity.SetTag("gen_ai.response.model", completion.Model);
        activity.SetTag("gen_ai.usage.input_tokens", completion.Usage.InputTokens);
        activity.SetTag("gen_ai.usage.output_tokens", completion.Usage.OutputTokens);
    }

    /// <summary>
    /// Records a refusal by the provider's own policy. Not an error of the call: the provider answered.
    /// Billed tokens, if any, still count in the usage metric, because they were paid for.
    /// </summary>
    internal static void ProviderRefused(
        Activity? activity, string provider, string requestedModel, ProviderResult.Refused refused, string clientId)
    {
        if (refused.Usage is { } usage)
        {
            RecordTokenUsage(provider, requestedModel, responseModel: null, usage, clientId);
        }

        if (activity is null)
        {
            return;
        }

        activity.SetTag("slg.provider.refusal.direction", ToWire(refused.Direction));
        activity.SetTag("slg.provider.refusal.reason", refused.Reason);
        if (refused.Usage is { } billed)
        {
            activity.SetTag("gen_ai.usage.input_tokens", billed.InputTokens);
            activity.SetTag("gen_ai.usage.output_tokens", billed.OutputTokens);
        }
    }

    /// <summary>
    /// Records a call that used the whole output allowance without an answer. Not an error of the call
    /// either: the provider answered as asked. Finish reason "length" as in the GenAI conventions; the
    /// billed tokens count in the usage metric.
    /// </summary>
    internal static void ProviderOutputLimitReached(
        Activity? activity, string provider, string requestedModel, TokenUsage usage, string clientId)
    {
        RecordTokenUsage(provider, requestedModel, responseModel: null, usage, clientId);

        if (activity is null)
        {
            return;
        }

        activity.SetTag("gen_ai.response.finish_reasons", LengthFinishReason);
        activity.SetTag("gen_ai.usage.input_tokens", usage.InputTokens);
        activity.SetTag("gen_ai.usage.output_tokens", usage.OutputTokens);
    }

    /// <summary>Marks the provider call as failed, by exception TYPE only (ADR-0004).</summary>
    internal static void ProviderFailed(Activity? activity, Exception exception)
    {
        if (activity is null)
        {
            return;
        }

        var type = exception.GetType();
        activity.SetTag("error.type", type.FullName);
        activity.SetStatus(ActivityStatusCode.Error, type.Name);
    }

    // One histogram point per token type, tagged after the GenAI conventions.
    private static void RecordTokenUsage(
        string provider, string requestedModel, string? responseModel, TokenUsage usage, string clientId)
    {
        var tags = new TagList
        {
            { "gen_ai.operation.name", "chat" },
            { "gen_ai.provider.name", provider },
            { "gen_ai.request.model", requestedModel },
            { "slg.client.id", clientId },
        };
        if (responseModel is not null)
        {
            tags.Add("gen_ai.response.model", responseModel);
        }

        var inputTags = tags;
        inputTags.Add("gen_ai.token.type", "input");
        TokenUsageMetric.Record(usage.InputTokens, inputTags);

        var outputTags = tags;
        outputTags.Add("gen_ai.token.type", "output");
        TokenUsageMetric.Record(usage.OutputTokens, outputTags);
    }

    private static string ToWire(InspectionDirection direction) =>
        direction == InspectionDirection.Input ? "input" : "output";

    private static KeyValuePair<string, object?> Tag(string key, object? value) => new(key, value);
}
