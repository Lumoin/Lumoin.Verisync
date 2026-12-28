namespace Lumoin.Verisync.Core;

/// <summary>
/// Tells the host that the loop of its runner has ended and how, so the host can start a fresh runner, raise an alarm
/// or stop.
/// </summary>
/// <param name="status">
/// The ended status, which is the very instance the runner's <c>LoopStatus</c> property reads from then on.
/// </param>
/// <remarks>
/// <para>
/// The call of <see cref="QuePaxaVersionedRunner{TValue}.RunAsync"/> or <see cref="RaftRunner{TCommand}.RunAsync"/>
/// that owns the run calls this exactly once, on every end: a drained queue, the runner's token, a failure, and a start
/// that fails over another null delegate or over a node another runner owns. A call that does not own the run never
/// calls it.
/// </para>
/// <para>
/// It is called after the runner has released its claim on the node, where it held one, and after the runner's
/// <c>LoopStatus</c> reads <paramref name="status"/>, and before the end completes any open or queued call. The status is
/// therefore final, a fresh runner over the same node is not refused on this runner's account, and every call the end
/// leaves open is still incomplete. Those calls are completed once this returns or throws, and the task of the ending
/// runner's <c>RunAsync</c> completes after them. Waiting here for one of those calls or for that task, directly or
/// through something this starts, therefore never ends.
/// </para>
/// <para>
/// The runner still accepts calls while this runs, unless its <c>Complete</c> was called. A call made then ends with
/// the other open ones: faulted with <see cref="LoopEndedException"/>, or cancelled when the runner's token ended the
/// loop. An envelope or a trigger given to a <see cref="RaftRunner{TCommand}"/> then is dropped undispatched. A call
/// made after the open calls were completed faults with <see cref="System.Threading.Channels.ChannelClosedException"/>.
/// </para>
/// <para>
/// It is called on the thread that ends the loop and should return promptly. It may start a fresh runner.
/// </para>
/// <para>
/// A throw changes neither the status nor how the open calls are completed. When the loop ended on a failure or by its
/// token, or its start was refused, the runner's <c>RunAsync</c> then throws an <see cref="System.AggregateException"/>
/// whose first inner exception is the one that ended the loop or refused its start and whose second is the one thrown
/// here, also when that is an <see cref="System.OperationCanceledException"/>. When the loop completed, <c>RunAsync</c>
/// throws the exception thrown here itself.
/// </para>
/// </remarks>
public delegate void ObserveLoopEndDelegate(LoopStatus status);
