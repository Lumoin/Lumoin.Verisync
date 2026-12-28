using System;

namespace Lumoin.Verisync.Core;

/// <summary>
/// The reply to an <see cref="AppendEntriesRequest{TCommand}"/> (Raft paper, Figure 2, AppendEntries RPC
/// results), with the cause of a refusal in place of the paper's bare success flag.
/// </summary>
/// <param name="Term">
/// The follower's current term. A leader that sees a term greater than its own here steps down to follower.
/// </param>
/// <param name="Refusal">
/// Why the request was refused, or <see cref="AppendEntriesRefusal.None"/> when the entries were stored.
/// </param>
/// <param name="MatchIndex">
/// The highest log index now known to be replicated on the follower as a result of this request. Meaningful
/// only when <see cref="Success"/> is <see langword="true"/>; ignored otherwise. Carrying it in the
/// reply (rather than re-deriving it on the leader) keeps the leader's <c>matchIndex</c> bookkeeping correct
/// even when replies arrive out of order.
/// </param>
public sealed record AppendEntriesReply(Term Term, AppendEntriesRefusal Refusal, LogIndex MatchIndex)
{
    /// <summary>
    /// Why the request was refused, or <see cref="AppendEntriesRefusal.None"/> when the entries were stored. It
    /// is validated on construction and on a <c>with</c> expression alike.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown if the value is not a member of <see cref="AppendEntriesRefusal"/>.
    /// </exception>
    public AppendEntriesRefusal Refusal { get; init { field = ValidateRefusal(value); } } = ValidateRefusal(Refusal);

    /// <summary>
    /// <see langword="true"/> if the follower's log contained an entry matching <c>PrevLogIndex</c> and
    /// <c>PrevLogTerm</c> and the entries were stored.
    /// </summary>
    public bool Success => Refusal == AppendEntriesRefusal.None;

    /// <summary>
    /// Whether the refusal says that the two logs disagree where they cannot, which no longer run of entries
    /// repairs.
    /// </summary>
    public bool IsDivergence => Refusal is AppendEntriesRefusal.CommittedEntryConflict or AppendEntriesRefusal.InadmissibleEntryTerms;


    /// <summary>Refuses a value outside the enumeration.</summary>
    /// <param name="value">The value to check.</param>
    /// <returns>The value.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown if <paramref name="value"/> is not a member of the enumeration.
    /// </exception>
    private static AppendEntriesRefusal ValidateRefusal(AppendEntriesRefusal value)
    {
        //The members are contiguous, so the two ends bound them. The parameter name is stated rather than
        //inferred, because the caller sees a refusal and not the validator's own parameter.
        ArgumentOutOfRangeException.ThrowIfLessThan((int)value, (int)AppendEntriesRefusal.None, nameof(Refusal));
        ArgumentOutOfRangeException.ThrowIfGreaterThan((int)value, (int)AppendEntriesRefusal.InadmissibleEntryTerms, nameof(Refusal));

        return value;
    }
}
