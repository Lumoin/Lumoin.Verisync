using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Lumoin.Verisync.Core;

/// <summary>
/// How received elements enter the local replica. The session awaits this once for each part of a transfer: on the
/// initiator a part of the answer to its fetch, on the responder a part of the initiator's push. The host adds every
/// entry under its dot and folds <paramref name="foldContext"/> into the local context, an element-wise maximum, in
/// one step.
/// </summary>
/// <typeparam name="TElement">The application element type carried by each entry.</typeparam>
/// <param name="entries">
/// The entries to add. The list is empty when every entry of the part was one this side had observed and removed; the
/// context is folded then too.
/// </param>
/// <param name="foldContext">
/// The part of the peer's causal context that the entries received so far account for: the peer's counter for every
/// replica ordered below the replica of the part's last entry, the counter of that entry for its own replica, and
/// nothing for a replica above. It is the empty clock's state in an add-only session, where there is nothing to fold.
/// </param>
/// <param name="cancellationToken">The cancellation token.</param>
/// <returns>A task that completes once the entries have been added and the context folded.</returns>
/// <remarks>
/// The entries and the fold become durable together or not at all. A context without its entries would cover dots
/// this side never received, and entries without the context would be ones the replica holds and has not observed.
/// After the step the replica is in a state an ordinary exchange could have left, so an exchange that ends between
/// two parts keeps what it applied.
/// <para>
/// The session awaits this only from its single consumer loop, so an implementation needs no synchronization of its
/// own. On a responder, throwing <see cref="ReconciliationRefusedException"/> refuses the exchange: nothing of the
/// part may have been applied or folded, the peer is answered with the exception's words at once, and nothing
/// further is handed over. On an initiator that exception, and on either role any other, fails closed: it propagates
/// out of <see cref="AntiEntropySession{TElement}.RunAsync"/> and ends the loop.
/// </para>
/// <para>
/// The session has checked that each entry's dot is within the peer's context, that the entries ascend, and that
/// the context stays within <see cref="AntiEntropySession{TElement}.MaxCounterAdvance"/>. It does not know which
/// replica this is, so one check is the implementation's, made before anything is applied: a fold context that names
/// this replica's own id above the counter it has durably issued is refused. The peer forged it, or this replica was
/// restored from older state and must take a new identity before it writes again.
/// </para>
/// </remarks>
public delegate ValueTask ApplyReconciliationElementsDelegate<TElement>(IReadOnlyList<ReconciliationElementEntry<TElement>> entries, VectorClockState foldContext, CancellationToken cancellationToken);
