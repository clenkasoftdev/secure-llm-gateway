using Gateway.Core.Chat;
using Gateway.Core.Guardrails;
using Gateway.Core.Providers;
using Gateway.Core.Budgets;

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

/// <summary>
/// Records what it received. By default it completes with a reply to the last message; set
/// <see cref="Result"/> to return something else (e.g. a refusal), or <see cref="ThrowOnCall"/> to fail.
/// </summary>
internal sealed class RecordingProvider : ILlmProvider
{
    public static readonly TokenUsage DefaultUsage = new(10, 5);

    public Exception? ThrowOnCall { get; init; }

    public ProviderResult? Result { get; init; }

    public ProviderRequest? LastRequest { get; private set; }

    public int CallCount { get; private set; }

    public string Name => "recording";

    public Task<ProviderResult> CompleteAsync(ProviderRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CallCount++;
        LastRequest = request;

        if (ThrowOnCall is not null)
        {
            throw ThrowOnCall;
        }

        return Task.FromResult(Result ?? new ProviderResult.Completed(
            new ProviderCompletion("test-model", "reply to: " + request.Messages[^1].Content, DefaultUsage)));
    }
}

/// <summary>Grants or refuses every reservation and records what happened to each one.</summary>
internal sealed class FakeTokenBudget : ITokenBudget
{
    public bool Allow { get; init; } = true;

    public List<FakeReservation> Reservations { get; } = [];

    public DateTimeOffset CurrentPeriodEndsAt { get; } = new(2026, 12, 14, 0, 0, 0, TimeSpan.Zero);

    public BudgetReservation? TryReserve(string clientId, long tokens)
    {
        if (!Allow)
        {
            return null;
        }

        var reservation = new FakeReservation(clientId, tokens);
        Reservations.Add(reservation);
        return reservation;
    }
}

internal sealed class FakeReservation(string clientId, long tokens) : BudgetReservation(tokens)
{
    public string ClientId { get; } = clientId;

    public long? Committed { get; private set; }

    public bool Released { get; private set; }

    protected override void OnCommit(long actualTokens) => Committed = actualTokens;

    protected override void OnRelease() => Released = true;
}
