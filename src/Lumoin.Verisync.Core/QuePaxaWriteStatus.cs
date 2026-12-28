namespace Lumoin.Verisync.Core;

/// <summary>
/// What a call to a versioned register's write methods established.
/// </summary>
/// <remarks>
/// A write that did not commit is one of several states and a caller acts on them differently. A write another
/// record beat is a conflict: the version closed, its record is known, and the caller re-reads and re-proposes.
/// A write that reached no decision established nothing, because its own value may yet be chosen by another
/// proposer carrying it. Treating that as a conflict abandons a write that is still live, and treating it as
/// a failure risks applying a non-idempotent update twice.
/// </remarks>
public enum QuePaxaWriteStatus
{
    /// <summary>
    /// The call reached no decision, through a missed quorum or a spent step budget. It is the default so
    /// that a zero value claims nothing.
    /// </summary>
    /// <remarks>
    /// Not decided means not known decided. Every recorder the call reached still recorded, so a record in
    /// <see cref="QuePaxaWriteOutcome{TValue}.Proposed"/> may be carried by another proposer and decided later,
    /// and a caller must not read this as evidence that its value was rejected. Another call remembers nothing
    /// of this one, so a caller that calls again accepts that the update may be applied twice.
    /// </remarks>
    Undecided = 0,

    /// <summary>The version was decided, and it carries a record this call did not propose.</summary>
    Superseded = 1,

    /// <summary>The version was decided and it carries a record this call proposed.</summary>
    /// <remarks>
    /// A reconfiguration whose change computes the membership already installed reports this as well, naming the
    /// record that carries that membership, provided that no record the call proposed is still in doubt.
    /// </remarks>
    Committed = 2,

    /// <summary>
    /// The attempt was not made, because this replica is outside the membership the instance runs under.
    /// </summary>
    /// <remarks>
    /// <para>
    /// It is a definite refusal where <see cref="Undecided"/> is a definite ignorance. No proposal of the call
    /// can be decided: the refused attempt proposed nothing, and an earlier attempt of the same call stood at a
    /// version that was decided as another record.
    /// </para>
    /// <para>
    /// A register reports it rather than throwing, because membership is a per-version fact and not a
    /// construction error. A replica removed by a configuration change reaches this at the first version
    /// after the change and a joiner reaches it at every version before the one that admits it, and both are
    /// states the protocol arrives at rather than misuse a caller can be blamed for.
    /// </para>
    /// </remarks>
    OutsideConfiguration = 3,

    /// <summary>
    /// The register moved past a version this call proposed at without learning which record that version was
    /// decided at, so whether the call's update was applied is not known.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The update was applied at most once, and the call ended rather than computing it again.
    /// <see cref="QuePaxaWriteOutcome{TValue}.Version"/> names the version whose record was not seen and
    /// <see cref="QuePaxaWriteOutcome{TValue}.Proposed"/> the records this call proposed there. That version is
    /// closed, so the answer is fixed: the update was applied exactly when the version was decided as one of those
    /// records. A record names the attempt that proposed it, so an equal value under another lane, epoch or replica
    /// is another call's write and answers that this one was not applied.
    /// </para>
    /// <para>
    /// A caller resolves it with the record decided at that version, from a history of decided records, by comparing
    /// whole records. The committed value answers only when the value itself shows whether the update is in it: a
    /// counter that reads as expected may have been moved there by another writer. Retrying without resolving it
    /// risks a second application.
    /// </para>
    /// </remarks>
    Indeterminate = 4
}
