namespace Lumoin.Verisync.Core;

/// <summary>
/// Where the loop of a runner is in its life, as <see cref="LoopStatus.State"/> reports it.
/// </summary>
/// <remarks>
/// A loop moves from <see cref="NotStarted"/> to <see cref="Running"/> and from there to one of the three ended
/// values, or from <see cref="NotStarted"/> to <see cref="Faulted"/> when its start fails. An ended value is final.
/// </remarks>
public enum LoopState
{
    /// <summary>No call has started the loop. It is the zero value.</summary>
    NotStarted = 0,

    /// <summary>
    /// The loop has taken its node and serves its queue. It can still be read for a moment after the ending loop has
    /// released the node.
    /// </summary>
    Running = 1,

    /// <summary>The loop ended because its queue was completed and drained.</summary>
    Completed = 2,

    /// <summary>The loop ended because the token it was started with was signalled.</summary>
    Cancelled = 3,

    /// <summary>The loop ended on a failure, or its start failed. <see cref="LoopStatus.Failure"/> carries the exception.</summary>
    Faulted = 4
}
