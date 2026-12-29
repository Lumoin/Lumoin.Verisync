using System;

namespace Lumoin.Verisync.Core;

/// <summary>
/// The state of a runner's loop together with the exception that ended it. The state and the reference to the exception
/// never change, and the exception is the very instance the loop threw, not a copy.
/// </summary>
/// <remarks>
/// <see cref="QuePaxaVersionedRunner{TValue}.LoopStatus"/> and <see cref="RaftRunner{TCommand}.LoopStatus"/> report
/// it. A status that was read does not follow the loop, so a host reads the property again to learn of a later state.
/// </remarks>
public sealed class LoopStatus
{
    /// <summary>Initializes a status.</summary>
    /// <param name="state">The state of the loop.</param>
    /// <param name="failure">The exception that ended the loop, which is given exactly for <see cref="LoopState.Faulted"/>.</param>
    private LoopStatus(LoopState state, Exception? failure)
    {
        State = state;
        Failure = failure;
    }


    /// <summary>The state of the loop.</summary>
    public LoopState State { get; }


    /// <summary>
    /// The exception that ended the loop, which is the instance the call that ran the loop throws. It is
    /// <see langword="null"/> in every state other than <see cref="LoopState.Faulted"/> and never in that one.
    /// </summary>
    /// <remarks>
    /// When the <see cref="ObserveLoopEndDelegate"/> throws after a failure, that call throws an
    /// <see cref="AggregateException"/> instead, whose first inner exception is this instance. A
    /// <see cref="LoopState.Cancelled"/> or <see cref="LoopState.Completed"/> loop has no failure, whatever that call
    /// throws.
    /// </remarks>
    public Exception? Failure { get; }


    /// <summary>The shared status of a loop no call has started.</summary>
    internal static LoopStatus NotStarted { get; } = new(LoopState.NotStarted, null);


    /// <summary>The shared status of a loop that serves its queue.</summary>
    internal static LoopStatus Running { get; } = new(LoopState.Running, null);


    /// <summary>The shared status of a loop that drained its completed queue.</summary>
    internal static LoopStatus Completed { get; } = new(LoopState.Completed, null);


    /// <summary>The shared status of a loop its own token ended.</summary>
    internal static LoopStatus Cancelled { get; } = new(LoopState.Cancelled, null);


    /// <summary>Creates the status of a loop that ended on a failure.</summary>
    /// <param name="failure">The exception that ended the loop.</param>
    /// <returns>The status.</returns>
    internal static LoopStatus Faulted(Exception failure) => new(LoopState.Faulted, failure);
}
