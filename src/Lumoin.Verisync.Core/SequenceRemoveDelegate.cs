namespace Lumoin.Verisync.Core;

/// <summary>
/// Removes the element identified by an anchor from a sequence CRDT.
/// </summary>
/// <typeparam name="TSequence">The sequence CRDT type.</typeparam>
/// <typeparam name="TAnchor">The stable addressing type elements are referred to by.</typeparam>
/// <param name="sequence">The sequence to remove from; immutable, never modified.</param>
/// <param name="anchor">The anchor of the element to remove.</param>
/// <param name="replica">The replica performing the removal; strategies with dotted removes mint the remove event on its axis, strategies whose removes are not yet dotted ignore it.</param>
/// <returns>The new sequence, or <paramref name="sequence"/> itself when the element is already removed.</returns>
/// <remarks>
/// An anchor outlives compaction, so a strategy resolves it by what its element has become: an element that
/// compaction kept under another address is removed there, an element that compaction dropped is already
/// removed and nothing changes, and a remove that could never take effect throws. A remove is never accepted
/// and then lost.
/// </remarks>
public delegate TSequence SequenceRemoveDelegate<TSequence, in TAnchor>(
    TSequence sequence,
    TAnchor anchor,
    ReplicaId replica);
