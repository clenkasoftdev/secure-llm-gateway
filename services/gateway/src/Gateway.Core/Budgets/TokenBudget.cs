namespace Gateway.Core.Budgets;

/// <summary>Per-client token allowance for the current budget period.</summary>
public interface ITokenBudget
{
    /// <summary>
    /// Reserves <paramref name="tokens"/> for <paramref name="clientId"/>, or returns null if the client's
    /// remaining budget cannot cover them. Reserved tokens count as used until committed or released.
    /// </summary>
    BudgetReservation? TryReserve(string clientId, long tokens);

    /// <summary>When the current period ends and budgets are reset (UTC).</summary>
    DateTimeOffset CurrentPeriodEndsAt { get; }
}

/// <summary>
/// Tokens held for one in-flight request. Exactly one of two things happens to it:
/// <see cref="Commit"/> charges the ACTUAL usage (the unused rest returns to the budget), or
/// <see cref="Dispose"/> releases everything. Dispose after Commit does nothing, so callers can wrap a
/// reservation in <c>using</c>: every path that does not commit (early return, exception) releases it.
/// </summary>
public abstract class BudgetReservation : IDisposable
{
    private int _settled;

    protected BudgetReservation(long reservedTokens)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(reservedTokens);
        ReservedTokens = reservedTokens;
    }

    public long ReservedTokens { get; }

    public void Commit(long actualTokens)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(actualTokens);

        // Interlocked: settle exactly once, even if Commit and Dispose race on different threads.
        if (Interlocked.Exchange(ref _settled, 1) == 0)
        {
            OnCommit(actualTokens);
        }
    }

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _settled, 1) == 0)
        {
            OnRelease();
        }
    }

    protected abstract void OnCommit(long actualTokens);

    protected abstract void OnRelease();
}

public static class TokenEstimator
{
    /// <summary>
    /// Roughly four characters per token, rounded up. Deliberately simple: the estimate only has to be
    /// good enough to RESERVE; what is CHARGED is the provider's own count of actual usage.
    /// </summary>
    public static long Estimate(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return (text.Length + 3L) / 4;
    }
}
