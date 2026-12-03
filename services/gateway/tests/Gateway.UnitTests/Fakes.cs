using Gateway.Core.Chat;
using Gateway.Core.Guardrails;
using Gateway.Core.Providers;

namespace Gateway.UnitTests;

/// <summary>Returns scripted results in order and records every call.</summary>
internal sealed class FakeGuardrailsClient : IGuardrailsClient
{
    private readonly Queue<Func<IReadOnlyList<string>, InspectionResult>> _results = new();

    public List<(InspectionDirection Direction, IReadOnlyList<string> Segments)> Calls { get; } = [];

    public FakeGuardrailsClient Then(Func<IReadOnlyList<string>, InspectionResult> result)
    {
        _results.Enqueue(result);
        return this;
    }

    public FakeGuardrailsClient ThenAllowUnchanged() => Then(segments => new InspectionResult.Allowed(segments, []));

    public Task<InspectionResult> InspectAsync(
        InspectionDirection direction,
        IReadOnlyList<string> segments,
        CancellationToken cancellationToken)
    {
        Calls.Add((direction, segments));
        return Task.FromResult(_results.Dequeue()(segments));
    }
}

/// <summary>Records what it received; echoes the last message or throws a configured exception.</summary>
internal sealed class RecordingProvider : ILlmProvider
{
    public Exception? ThrowOnCall { get; init; }

    public ProviderRequest? LastRequest { get; private set; }

    public int CallCount { get; private set; }

    public string Name => "recording";

    public Task<ProviderCompletion> CompleteAsync(ProviderRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CallCount++;
        LastRequest = request;

        if (ThrowOnCall is not null)
        {
            throw ThrowOnCall;
        }

        return Task.FromResult(new ProviderCompletion("test-model", "reply to: " + request.Messages[^1].Content, new TokenUsage(10, 5)));
    }
}
