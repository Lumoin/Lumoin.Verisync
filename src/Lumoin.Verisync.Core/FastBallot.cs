using System;
using System.Diagnostics;

namespace Lumoin.Verisync.Core;

/// <summary>
/// A Fast CASPaxos ballot: a round paired with an optional proposer. A <see langword="null"/> proposer is
/// the shared <em>fast-round</em> ballot that every acceptor is pre-promised to; a non-null proposer owns a
/// <em>classic</em> recovery ballot.
/// </summary>
/// <param name="Round">The round number.</param>
/// <param name="Proposer">The owning proposer, or <see langword="null"/> for the shared fast-round ballot.</param>
/// <remarks>
/// Ballots order by round, then the fast ballot before any classic ballot of the same round, then by
/// proposer. So a classic recovery ballot at round <c>r</c> always supersedes the fast ballot at round
/// <c>r</c> — which is how a leadered recovery round takes over from a contended leaderless fast round.
/// <para>
/// A fast ballot is shared by design: any writer may propose at it, and recovery counts the values it finds
/// there. A classic ballot names one value. The library allocates neither, so the caller that builds a classic
/// ballot owes its uniqueness, as <see cref="Classic"/> states.
/// </para>
/// </remarks>
[DebuggerDisplay("{DebuggerDisplay,nq}")]
public readonly record struct FastBallot(int Round, ReplicaId? Proposer): IComparable<FastBallot>
{
    /// <summary>
    /// The zero ballot, below every real ballot, held before anything has been accepted. It is never a ballot
    /// to propose at, and every member that takes a proposing ballot refuses it.
    /// </summary>
    public static FastBallot Zero => default;

    /// <summary>Whether this is the zero/uninitialized ballot.</summary>
    public bool IsZero => Round == 0 && Proposer is null;

    /// <summary>
    /// Whether this ballot has no owning proposer. That holds for every shared fast-round ballot and for the
    /// zero ballot, which <see cref="IsZero"/> tells apart.
    /// </summary>
    public bool IsFast => Proposer is null;


    /// <summary>The initial shared fast-round ballot, round one.</summary>
    public static FastBallot InitialFast() => new(1, null);

    /// <summary>The shared fast-round ballot for the given round.</summary>
    /// <param name="round">The round number. Must be positive.</param>
    /// <remarks>
    /// Only the initial fast round is pre-promised and therefore blind-writable; acceptors accept a fast
    /// ballot only while it equals their promise, so fast rounds beyond <see cref="InitialFast"/> exist for
    /// ordering purposes but cannot carry writes — a contended fast round is superseded by a classic
    /// recovery ballot, never by a higher fast round.
    /// </remarks>
    public static FastBallot Fast(int round)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(round, 1);

        return new FastBallot(round, null);
    }

    /// <summary>A classic recovery ballot owned by <paramref name="proposer"/> at the given round.</summary>
    /// <param name="round">The round number. Must be positive.</param>
    /// <param name="proposer">The owning proposer.</param>
    /// <returns>The classic ballot.</returns>
    /// <remarks>
    /// <para>
    /// A classic ballot belongs to one recovery and carries one value. The caller therefore never builds the
    /// same round and proposer twice for two recoveries, restarts included. A round counter kept in memory
    /// returns to its start when its process restarts, so it does not meet this alone. The caller either makes
    /// a round durable before it prepares at it, or takes a fresh <paramref name="proposer"/> identity for
    /// each lifetime of the proposing process. The identity only separates and orders ballots and is checked
    /// against no membership.
    /// </para>
    /// <para>
    /// Two values accepted at one classic ballot by different acceptors look like one accepted ballot to a
    /// later recovery, which adopts the first it reads and can so lose a chosen value. The acceptor enforces
    /// what it can see alone: it promises a ballot at most once and refuses a second value at its accepted
    /// ballot. That stops a repeated ballot at the prepare of <see cref="FastProposer{TValue}.RecoverAsync"/>
    /// while the acceptors keep their durable state, and costs the caller that recovery. It does not stop an
    /// accept sent with no prepare before it.
    /// </para>
    /// </remarks>
    public static FastBallot Classic(int round, ReplicaId proposer)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(round, 1);

        return new FastBallot(round, proposer);
    }


    /// <inheritdoc/>
    public int CompareTo(FastBallot other)
    {
        int byRound = Round.CompareTo(other.Round);
        if(byRound != 0)
        {
            return byRound;
        }

        if(Proposer is null)
        {
            return other.Proposer is null ? 0 : -1;
        }

        return other.Proposer is null ? 1 : Proposer.Value.CompareTo(other.Proposer.Value);
    }

    /// <summary>Determines whether <paramref name="left"/> orders before <paramref name="right"/>.</summary>
    public static bool operator <(FastBallot left, FastBallot right) => left.CompareTo(right) < 0;

    /// <summary>Determines whether <paramref name="left"/> orders before or equal to <paramref name="right"/>.</summary>
    public static bool operator <=(FastBallot left, FastBallot right) => left.CompareTo(right) <= 0;

    /// <summary>Determines whether <paramref name="left"/> orders after <paramref name="right"/>.</summary>
    public static bool operator >(FastBallot left, FastBallot right) => left.CompareTo(right) > 0;

    /// <summary>Determines whether <paramref name="left"/> orders after or equal to <paramref name="right"/>.</summary>
    public static bool operator >=(FastBallot left, FastBallot right) => left.CompareTo(right) >= 0;


    private string DebuggerDisplay => IsZero ? "FastBallot(zero)" : IsFast ? $"FastBallot(r{Round}, fast)" : $"FastBallot(r{Round}, {Proposer})";
}
