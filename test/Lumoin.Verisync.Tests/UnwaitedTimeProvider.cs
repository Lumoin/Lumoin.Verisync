using Microsoft.Extensions.Time.Testing;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// The clock of a test whose code under test must not wait. It stands still, and it refuses a timer that would
/// ever fire, so an unexpected hedging delay fails the test at once instead of waiting on the machine's clock.
/// </summary>
/// <remarks>
/// A timer without a due time is allowed, because an unbounded deadline registers one that never fires. A test
/// whose code is meant to wait passes a <see cref="FakeTimeProvider"/> and advances it.
/// </remarks>
internal sealed class UnwaitedTimeProvider: FakeTimeProvider
{
    /// <summary>Creates a timer that never fires.</summary>
    /// <param name="callback">The callback, which is never invoked.</param>
    /// <param name="state">The state for the callback.</param>
    /// <param name="dueTime">The due time, which has to be infinite.</param>
    /// <param name="period">The period.</param>
    /// <returns>The timer.</returns>
    /// <exception cref="InvalidOperationException">Thrown when the timer has a due time.</exception>
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        if(dueTime != Timeout.InfiniteTimeSpan)
        {
            throw new InvalidOperationException($"The code under test waits {dueTime} on a clock no test advances; pass a FakeTimeProvider and advance it.");
        }

        return base.CreateTimer(callback, state, dueTime, period);
    }
}
