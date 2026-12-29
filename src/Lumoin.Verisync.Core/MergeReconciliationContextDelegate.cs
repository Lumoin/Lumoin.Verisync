using System.Threading;
using System.Threading.Tasks;

namespace Lumoin.Verisync.Core;

/// <summary>
/// The fold of the peer's whole causal context in a remove-aware session, awaited exactly once per side when that
/// side's incoming transfer is whole: on an initiator after the last part of its fetch answer, or after the decode
/// when it fetches nothing, and on a responder at a completion frame whose count agrees. The host folds the context
/// into the local one, an element-wise maximum, so both sides end at the merged context.
/// </summary>
/// <param name="peerContext">The peer's whole causal context, its <see cref="VectorClockState"/>, to fold into the local one.</param>
/// <param name="cancellationToken">The cancellation token.</param>
/// <returns>A task that completes once the peer's context has been folded.</returns>
/// <remarks>
/// The fold is idempotent: folding a context already merged leaves it unchanged.
/// <para>
/// The session awaits this only from its single consumer loop, so an implementation needs no synchronization of
/// its own. On a responder, throwing <see cref="ReconciliationRefusedException"/> refuses the exchange: the context
/// must not have been folded, and the peer is answered with the exception's words. On an initiator that exception,
/// and on either role any other, fails closed: it propagates out of the session's run loop and ends it.
/// </para>
/// <para>
/// The session bounds <paramref name="peerContext"/> with
/// <see cref="AntiEntropySession{TElement}.MaxCounterAdvance"/> against the context it was built with. It does not
/// know which replica this is, so refusing a context that names this replica's own id above the counter it has
/// durably issued is the implementation's: the peer forged it, or this replica was restored from older state and
/// must take a new identity before it writes again.
/// </para>
/// </remarks>
public delegate ValueTask MergeReconciliationContextDelegate(VectorClockState peerContext, CancellationToken cancellationToken);
