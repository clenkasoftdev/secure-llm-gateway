using Gateway.Infrastructure.Budgets;
using Microsoft.Extensions.Options;

namespace Gateway.UnitTests.Budgets;

public sealed class InMemoryTokenBudgetTests
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static InMemoryTokenBudget Create(long dailyLimit, ManualClock? clock = null, (string Client, long Limit)? overrideFor = null)
    {
        var options = new BudgetOptions { DailyTokenLimit = dailyLimit };
        if (overrideFor is { } custom)
        {
            options.Clients[custom.Client] = custom.Limit;
        }

        return new InMemoryTokenBudget(Options.Create(options), clock ?? new ManualClock(Noon));
    }

    [Fact]
    public void Reserves_up_to_the_limit_and_refuses_beyond_it()
    {
        var budget = Create(dailyLimit: 100);

        using var first = budget.TryReserve("a", 60);
        using var second = budget.TryReserve("a", 40);
        using var third = budget.TryReserve("a", 1);

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Null(third);
    }

    [Fact]
    public void Releasing_returns_the_tokens()
    {
        var budget = Create(dailyLimit: 100);

        budget.TryReserve("a", 100)!.Dispose();

        using var again = budget.TryReserve("a", 100);
        Assert.NotNull(again);
    }

    [Fact]
    public void Commit_charges_actual_usage_and_frees_the_rest()
    {
        var budget = Create(dailyLimit: 100);

        using (var reservation = budget.TryReserve("a", 100)!)
        {
            reservation.Commit(30);
        } // Dispose after Commit must NOT release the 30 committed tokens.

        using var fits = budget.TryReserve("a", 70);
        using var tooMuch = budget.TryReserve("a", 1);
        Assert.NotNull(fits);
        Assert.Null(tooMuch);
    }

    [Fact]
    public void Usage_above_the_estimate_is_charged_in_full()
    {
        var budget = Create(dailyLimit: 100);

        using (var reservation = budget.TryReserve("a", 10)!)
        {
            reservation.Commit(120);
        }

        using var next = budget.TryReserve("a", 1);
        Assert.Null(next);
    }

    [Fact]
    public void Clients_have_independent_budgets_and_overrides_apply()
    {
        var budget = Create(dailyLimit: 10, overrideFor: ("big-team", 1_000));

        using var small = budget.TryReserve("a", 11);
        using var other = budget.TryReserve("b", 10);
        using var big = budget.TryReserve("big-team", 1_000);

        Assert.Null(small);
        Assert.NotNull(other);
        Assert.NotNull(big);
    }

    [Fact]
    public void Budget_resets_at_utc_midnight()
    {
        var clock = new ManualClock(Noon);
        var budget = Create(dailyLimit: 100, clock);
        budget.TryReserve("a", 100)!.Commit(100);

        Assert.Equal(new DateTimeOffset(2026, 12, 14, 0, 0, 0, TimeSpan.Zero), budget.CurrentPeriodEndsAt);
        Assert.Null(budget.TryReserve("a", 1));

        clock.Now = new DateTimeOffset(2026, 12, 14, 0, 0, 1, TimeSpan.Zero);

        using var nextDay = budget.TryReserve("a", 100);
        Assert.NotNull(nextDay);
    }

    [Fact]
    public void Parallel_reservations_never_overspend()
    {
        // 1,000 concurrent attempts for 1 token each against a limit of 100: exactly 100 may succeed.
        var budget = Create(dailyLimit: 100);
        var granted = 0;

        Parallel.For(0, 1_000, _ =>
        {
            if (budget.TryReserve("a", 1) is not null)
            {
                Interlocked.Increment(ref granted);
            }
        });

        Assert.Equal(100, granted);
    }
}
