using System;
using System.Collections.Generic;

namespace Lumoin.Verisync.Core;

/// <summary>
/// How a side reads the entries it is about to send: a responder for a part of its answer to a fetch, an initiator
/// for a part of its push. The session calls this with the items of one part and with no others.
/// </summary>
/// <typeparam name="TElement">The application element type the items identify.</typeparam>
/// <param name="items">The fixed-width items to read. Their memory is valid only during the call.</param>
/// <returns>
/// Exactly one place for each item, in the order the items were given: the item's entry, or <see langword="null"/>
/// when the pinned snapshot does not hold the item.
/// </returns>
/// <remarks>
/// <para>
/// The entries come from the snapshot the session pinned, which must stay readable for as long as the exchange runs.
/// Reading is synchronous, run from the single consumer loop. When a part does not fit one frame the session sends
/// fewer of the entries it read, and reads the rest again for a later part.
/// </para>
/// <para>
/// What a <see langword="null"/> place means depends on who named the item. On an add-only responder the peer's fetch
/// did, and nothing has checked it before, so the session faults the peer with a <see cref="PeerProtocolException"/>
/// for <see cref="PeerProtocolViolation.FetchNamesUnheldItem"/>. On a remove-aware responder
/// <see cref="ReadReconciliationItemDotDelegate"/> has already returned a dot for the item, so the snapshot is
/// inconsistent and this host is at fault. On an initiator the host itself resolved the item to push, so this host is
/// at fault as well.
/// </para>
/// <para>
/// A defect of this host ends the session with an <see cref="InvalidOperationException"/>. A <see langword="null"/>
/// list, a missing or surplus place, and an entry out of order are such defects on every side. An exception the
/// reader throws propagates out of <see cref="AntiEntropySession{TElement}.RunAsync"/>.
/// </para>
/// </remarks>
public delegate IReadOnlyList<ReconciliationElementEntry<TElement>?> ReadReconciliationEntriesDelegate<TElement>(IReadOnlyList<ReadOnlyMemory<byte>> items);
