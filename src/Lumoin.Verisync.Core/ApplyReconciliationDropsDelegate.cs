using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Lumoin.Verisync.Core;

/// <summary>
/// How a remove propagates into the local replica. The session awaits this for the initiator's own local drops,
/// the entries it holds that the peer's context proves were observed and removed, and on a responder for a received
/// drop message, the initiator's tombstones. For each dot the host removes the present entry that dot names.
/// </summary>
/// <param name="dots">The dots whose present entries the local replica must drop.</param>
/// <param name="cancellationToken">The cancellation token.</param>
/// <returns>A task that completes once the entries have been dropped.</returns>
/// <remarks>
/// The local context is left as it is: it already covers every dot named, so a dropped entry never resurrects on a
/// later reconcile. A dot whose entry is no longer held is not a fault.
/// <para>
/// The session awaits this only from its single consumer loop, so an implementation needs no synchronization of its
/// own. On a responder, throwing <see cref="ReconciliationRefusedException"/> refuses the exchange: none of the dots
/// may have been dropped, the peer is answered with the exception's words at once, and nothing further is handed
/// over. On an initiator that exception, and on either role any other, fails closed: it propagates out of
/// <see cref="AntiEntropySession{TElement}.RunAsync"/> and ends the loop.
/// </para>
/// <para>
/// A responder is handed only dots of entries it served in the same exchange.
/// </para>
/// </remarks>
public delegate ValueTask ApplyReconciliationDropsDelegate(IReadOnlyList<DotState> dots, CancellationToken cancellationToken);
