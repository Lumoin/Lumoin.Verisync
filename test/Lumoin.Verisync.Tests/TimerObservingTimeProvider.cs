using Microsoft.Extensions.Time.Testing;
using System.Threading.Channels;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// A fake clock that reports each timer once it is registered, so a test advances past a delay only after the code
/// under test has started to wait on it.
/// </summary>
/// <remarks>
/// Advancing a fake clock fires the timers registered by then and no later one. A test whose code waits more than
/// once awaits <see cref="NextTimerAsync"/> before each advance.
/// </remarks>
internal sealed class TimerObservingTimeProvider: FakeTimeProvider
{
    /// <summary>The due times of the timers registered and not yet read, in the order they were registered.</summary>
    private Channel<TimeSpan> Registered { get; } = Channel.CreateUnbounded<TimeSpan>();


    /// <summary>Registers a timer and then reports it.</summary>
    /// <param name="callback">The callback to invoke when the timer fires.</param>
    /// <param name="state">The state for the callback.</param>
    /// <param name="dueTime">The time until the timer fires.</param>
    /// <param name="period">The period.</param>
    /// <returns>The timer.</returns>
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        ITimer timer = base.CreateTimer(callback, state, dueTime, period);
        _ = Registered.Writer.TryWrite(dueTime);

        return timer;
    }


    /// <summary>Waits until a timer not yet reported is registered. Each timer is reported to one caller.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The due time of the timer.</returns>
    public Task<TimeSpan> NextTimerAsync(CancellationToken cancellationToken)
    {
        return Registered.Reader.ReadAsync(cancellationToken).AsTask();
    }
}
