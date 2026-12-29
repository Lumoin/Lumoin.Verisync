using System;

namespace Lumoin.Verisync.Core;

/// <summary>
/// How a remove-aware side learns the dot of an item it holds without reading the item's value. The session orders
/// what it sends by these dots, and a responder refuses a fetch that names an item it does not hold.
/// </summary>
/// <param name="item">The fixed-width item. Its memory is valid only during the call.</param>
/// <returns>
/// The dot the item is stored under, with a replica of exactly <see cref="ReplicaId.Size"/> bytes and a counter of at
/// least one, or <see langword="null"/> when the pinned snapshot does not hold the item.
/// </returns>
/// <remarks>
/// The function is pure over the pinned snapshot, runs synchronously from the session's single consumer loop, and
/// returns the dot <see cref="ReadReconciliationElementDotDelegate{TElement}"/> reads from the item's element. No two
/// items share a dot. A malformed dot, one that two items share, and a <see langword="null"/> for an item this side
/// resolved to push are defects of this host and end the session with an <see cref="InvalidOperationException"/>.
/// </remarks>
public delegate DotState? ReadReconciliationItemDotDelegate(ReadOnlyMemory<byte> item);
