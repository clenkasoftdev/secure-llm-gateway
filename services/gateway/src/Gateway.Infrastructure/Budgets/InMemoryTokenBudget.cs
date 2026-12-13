using System.Collections.Concurrent;
using System.ComponentModel.DataAnnotations;
using Gateway.Core.Budgets;
using Microsoft.Extensions.Options;

namespace Gateway.Infrastructure.Budgets;

public sealed class BudgetOptions
{
    public const string SectionName = "Budgets";

    /// <summary>Tokens per client per UTC day, unless overridden in <see cref="Clients"/>.</summary>
    [Range(1, long.MaxValue)]
    public long DailyTokenLimit { get; set; } = 200_000;

    /// <summary>Per-client daily limits, by client ID.</summary>
    public IDictionary<string, long> Clients { get; } = new Dictionary<string, long>(StringComparer.Ordinal);
}

/// <summary>
/// Daily token budgets held in memory. Known limitation (documented in SECURITY.md): each gateway
/// replica keeps its own counts, so with N replicas a client can use up to N times its budget, and a
/// restart resets usage. A shared store (Redis, a database) would implement the same interface.
/// </summary>
internal sealed class InMemoryTokenBudget(IOptions<BudgetOptions> options, TimeProvider time) : ITokenBudget
{
    private readonly ConcurrentDictionary<(string ClientId, DateOnly Day), Usage> _usage = new();
    private int _cleanedUpToDayNumber;

    public DateTimeOffset CurrentPeriodEndsAt =>
        new(Today().AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

    public BudgetReservation? TryReserve(string clientId, long tokens)
    {
        ArgumentException.ThrowIfNullOrEmpty(clientId);
        ArgumentOutOfRangeException.ThrowIfNegative(tokens);

        var settings = options.Value;
        var limit = settings.Clients.TryGetValue(clientId, out var custom) ? custom : settings.DailyTokenLimit;
        var day = Today();
        RemovePreviousDays(day);

        var usage = _usage.GetOrAdd((clientId, day), _ => new Usage());
        lock (usage)
        {
            // In-flight reservations count against the budget: that is what stops many parallel
            // requests from each seeing "enough left" and overspending together.
            if (usage.Committed + usage.Reserved + tokens > limit)
            {
                return null;
            }

            usage.Reserved += tokens;
        }

        return new Reservation(usage, tokens);
    }

    private DateOnly Today() => DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);

    // A new day starts with a fresh entry per client. Old entries are dropped once per day; a request
    // still in flight from yesterday keeps a reference to its entry and settles against it harmlessly.
    private void RemovePreviousDays(DateOnly today)
    {
        var previous = Volatile.Read(ref _cleanedUpToDayNumber);
        if (previous >= today.DayNumber || Interlocked.CompareExchange(ref _cleanedUpToDayNumber, today.DayNumber, previous) != previous)
        {
            return;
        }

        foreach (var key in _usage.Keys)
        {
            if (key.Day < today)
            {
                _usage.TryRemove(key, out _);
            }
        }
    }

    private sealed class Usage
    {
        public long Committed { get; set; }

        public long Reserved { get; set; }
    }

    private sealed class Reservation(Usage usage, long tokens) : BudgetReservation(tokens)
    {
        // Actual usage can exceed the estimate. It is charged in full: the budget may then be slightly
        // over its limit, and the client's next request is rejected until the period resets.
        protected override void OnCommit(long actualTokens)
        {
            lock (usage)
            {
                usage.Reserved -= ReservedTokens;
                usage.Committed += actualTokens;
            }
        }

        protected override void OnRelease()
        {
            lock (usage)
            {
                usage.Reserved -= ReservedTokens;
            }
        }
    }
}
