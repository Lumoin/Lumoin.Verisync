using System;

namespace Lumoin.Verisync.Core;

/// <summary>
/// The fault of a call that was still open when the loop of its runner ended on a failure. The call did not fail on its
/// own account, and <see cref="Status"/> says how the loop ended.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="QuePaxaVersionedRunner{TValue}"/> and <see cref="RaftRunner{TCommand}"/> fault their open and queued calls
/// with it, the ones made while the <see cref="ObserveLoopEndDelegate"/> runs included. When the runner's token ended the
/// loop those calls are cancelled instead. A call made after the end has completed them faults with
/// <see cref="System.Threading.Channels.ChannelClosedException"/>.
/// </para>
/// <para>
/// <see cref="Exception.InnerException"/> is the <see cref="LoopStatus.Failure"/> of <see cref="Status"/>.
/// </para>
/// </remarks>
public sealed class LoopEndedException: InvalidOperationException
{
    /// <summary>Initializes an exception naming no loop.</summary>
    public LoopEndedException()
    {
        Status = LoopStatus.NotStarted;
    }


    /// <summary>Initializes an exception naming no loop, with <paramref name="message"/>.</summary>
    /// <param name="message">The message that describes the end.</param>
    public LoopEndedException(string? message): base(message)
    {
        Status = LoopStatus.NotStarted;
    }


    /// <summary>Initializes an exception with <paramref name="message"/> and the failure that ended the loop.</summary>
    /// <param name="message">The message that describes the end.</param>
    /// <param name="innerException">The failure that ended the loop, or <see langword="null"/> to name no loop.</param>
    public LoopEndedException(string? message, Exception? innerException): base(message, innerException)
    {
        Status = innerException is null ? LoopStatus.NotStarted : LoopStatus.Faulted(innerException);
    }


    /// <summary>Initializes an exception for a call left open by a loop that ended with <paramref name="status"/>.</summary>
    /// <param name="status">The status the loop ended with.</param>
    /// <param name="message">The message that describes the end.</param>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="status"/> is <see langword="null"/>.</exception>
    public LoopEndedException(LoopStatus status, string? message): base(message, FailureOf(status))
    {
        Status = status;
    }


    /// <summary>
    /// The status the loop ended with, which is the instance the runner's <c>LoopStatus</c> property reads when a runner
    /// raised this exception. It is a <see cref="LoopState.NotStarted"/> status when the exception names no loop.
    /// </summary>
    public LoopStatus Status { get; }


    /// <summary>Returns the failure a status carries, rejecting a missing status.</summary>
    private static Exception? FailureOf(LoopStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);

        return status.Failure;
    }
}
