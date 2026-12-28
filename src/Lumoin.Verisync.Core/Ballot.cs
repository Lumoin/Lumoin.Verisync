using System;
using System.Diagnostics;

namespace Lumoin.Verisync.Core;

/// <summary>
/// A CASPaxos ballot number: a monotonically increasing round paired with the proposing
/// <see cref="ReplicaId"/>, giving every ballot a unique position in a total order.
/// </summary>
/// <remarks>
/// Ballots are ordered by round first and by proposer second, so two proposers that pick the same round
/// still produce distinct, totally ordered ballots. This total order is what lets acceptors reject stale
/// proposals and lets a higher ballot supersede a lower one.
/// <para>
/// A ballot belongs to one change and carries one value. The library allocates none, so the caller never
/// builds the same round and proposer for two changes, restarts of the proposing process included. It either
/// makes a round durable before it prepares at it, or takes a fresh proposer identity for each lifetime of
/// that process.
/// </para>
/// </remarks>
[DebuggerDisplay("Ballot({Round}, {Proposer})")]
public readonly record struct Ballot: IComparable<Ballot>
{
    /// <summary>Initializes a new <see cref="Ballot"/>.</summary>
    /// <param name="Round">The proposer's monotonically increasing round number. Must be positive.</param>
    /// <param name="Proposer">The replica that issued the ballot.</param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown if <paramref name="Round"/> is less than one. A round is monotonically increasing from one, so a
    /// non-positive round (in particular a negative round produced by counter overflow) is rejected at
    /// construction rather than admitted into the ballot total order.
    /// </exception>
    public Ballot(int Round, ReplicaId Proposer)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(Round, 1);

        this.Round = Round;
        this.Proposer = Proposer;
    }


    /// <summary>
    /// The proposer's monotonically increasing round number, which is zero only in the zero ballot.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Thrown if the assigned round is less than one.</exception>
    public int Round
    {
        get;
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            field = value;
        }
    }


    /// <summary>The replica that issued the ballot.</summary>
    public ReplicaId Proposer { get; init; }


    /// <summary>
    /// Whether this is the zero ballot, the default value, which names no round and which no proposer may use.
    /// </summary>
    public bool IsZero => Round == 0;


    /// <inheritdoc/>
    public int CompareTo(Ballot other)
    {
        int byRound = Round.CompareTo(other.Round);

        return byRound != 0 ? byRound : Proposer.CompareTo(other.Proposer);
    }

    /// <summary>Determines whether <paramref name="left"/> orders before <paramref name="right"/>.</summary>
    public static bool operator <(Ballot left, Ballot right) => left.CompareTo(right) < 0;

    /// <summary>Determines whether <paramref name="left"/> orders before or equal to <paramref name="right"/>.</summary>
    public static bool operator <=(Ballot left, Ballot right) => left.CompareTo(right) <= 0;

    /// <summary>Determines whether <paramref name="left"/> orders after <paramref name="right"/>.</summary>
    public static bool operator >(Ballot left, Ballot right) => left.CompareTo(right) > 0;

    /// <summary>Determines whether <paramref name="left"/> orders after or equal to <paramref name="right"/>.</summary>
    public static bool operator >=(Ballot left, Ballot right) => left.CompareTo(right) >= 0;
}
