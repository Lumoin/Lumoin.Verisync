namespace Lumoin.Verisync.Core;

/// <summary>
/// Why a follower refused an <see cref="AppendEntriesRequest{TCommand}"/>, which decides what the leader does
/// about it.
/// </summary>
/// <remarks>
/// <see cref="PrefixMismatch"/> is the ordinary answer of a follower whose log is behind or carries an
/// uncommitted suffix of an earlier term, and a leader answers it with a longer run of entries.
/// <see cref="CommittedEntryConflict"/> and <see cref="InadmissibleEntryTerms"/> are divergences: no elected
/// leader of this membership sends such a request while every member kept its durable state, so no other run of
/// entries repairs one and the hosts are told instead.
/// </remarks>
public enum AppendEntriesRefusal
{
    /// <summary>Nothing was refused, and the entries of the request are in the follower's log.</summary>
    None = 0,

    /// <summary>The request names a term below the follower's own, or a leader outside the follower's membership.</summary>
    LeaderNotRecognized = 1,

    /// <summary>
    /// The follower's log holds no entry of the preceding term at the preceding index, above everything it knows
    /// committed.
    /// </summary>
    PrefixMismatch = 2,

    /// <summary>
    /// The request disagrees with an entry the follower knows committed, so applying it would remove that entry.
    /// </summary>
    CommittedEntryConflict = 3,

    /// <summary>The entry terms decrease, or one of them is above the term of the request, which no leader's log does.</summary>
    InadmissibleEntryTerms = 4
}
