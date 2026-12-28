namespace Lumoin.Verisync.Core;

/// <summary>
/// How a remove-aware side learns the dot of an element. The session calls this once for each entry it receives, to
/// check the entry and to tell an addition from a tombstone, and for each entry it is about to send, to check it
/// against <see cref="ReadReconciliationItemDotDelegate"/>.
/// </summary>
/// <typeparam name="TElement">The application element type that carries the dot.</typeparam>
/// <param name="element">The element.</param>
/// <returns>The dot the element carries, with a replica of exactly <see cref="ReplicaId.Size"/> bytes.</returns>
/// <remarks>
/// The function is pure and runs synchronously from the session's single consumer loop. It returns the counter a
/// received element carries as it is: the session refuses the peer for one below one or above the peer's context. A
/// dot that is <see langword="null"/> or whose replica is malformed is a defect of this host, as is a sent element
/// whose dot is not the one its item has; each ends the session with an
/// <see cref="System.InvalidOperationException"/>. An exception it throws propagates out of
/// <see cref="AntiEntropySession{TElement}.RunAsync"/>.
/// </remarks>
public delegate DotState ReadReconciliationElementDotDelegate<TElement>(TElement element);
