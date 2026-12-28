using System;
using System.Diagnostics;

namespace Lumoin.Verisync.Core;

/// <summary>
/// The proposer identity a proposal is attributed to: a replica, the epoch of the register instance proposing
/// for it, and the lane that instance proposed on. The epoch keeps a register rebuilt after a restart apart from
/// the one it replaced, and the lane distinguishes the proposals one register instance makes for one consensus
/// instance.
/// </summary>
/// <param name="Replica">The replica the proposal is attributed to.</param>
/// <param name="Epoch">The epoch of the register instance proposing under the replica.</param>
/// <param name="Lane">The lane within the epoch. Must not be negative.</param>
/// <remarks>
/// <para>
/// The protocol orders proposals by priority and then by proposer identity, so the identity needs a total
/// order; this type supplies one lexicographically, replica first, epoch second and lane third. A lane carries
/// no meaning outside a proposer identity, and the recorder's leader binding binds all three rather than the
/// replica alone.
/// </para>
/// <para>
/// The epoch and the lane together make <see cref="ProposalKey"/>'s uniqueness contract enforceable. A replica
/// with two concurrent callers writing at one version, or one that restarted and wrote again at a version it had
/// already proposed at, would otherwise attach one key to two values, and the aggregate fold would become
/// arrival-order dependent. The reserved priority is granted to one exact identity rather than to a replica for
/// the same reason: two identities of the leader's own replica each claiming the reserved priority would
/// reproduce the divergence hazard from inside the leader.
/// </para>
/// <para>
/// Lanes and epochs leave the number of proposer identities at one consensus instance unbounded, whatever the number
/// of replicas. The model configurations each check a fixed number of proposers, so they are evidence for the widths
/// they run and not for every width a deployment can reach.
/// </para>
/// <para>
/// The <see langword="default"/> value is lane zero of the first epoch of the all-zero replica identity, which
/// is degenerate rather than illegal. No accessor can defend a default value, so the zero value of this type
/// must stay a legal one.
/// </para>
/// </remarks>
[DebuggerDisplay("{DebuggerDisplay,nq}")]
public readonly record struct ProposerLane(ReplicaId Replica, ProposerEpoch Epoch, int Lane): IComparable<ProposerLane>
{
    /// <summary>
    /// The lane within <see cref="Epoch"/>. It is validated on construction and on a <c>with</c> expression
    /// alike, because the initializer writes the backing field directly and no accessor runs for it.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Thrown if the lane is negative.</exception>
    public int Lane { get; init { field = Validate(value); } } = Validate(Lane);


    /// <summary>Lane zero of <paramref name="replica"/> under <see cref="ProposerEpoch.First"/>.</summary>
    /// <param name="replica">The proposing replica.</param>
    /// <returns>Lane zero of the replica's first epoch.</returns>
    /// <remarks>
    /// Proposing under this identity claims to be the first proposer the replica ever started on the chain. A
    /// caller that cannot say so names its own epoch with <see cref="For(ReplicaId, ProposerEpoch)"/>.
    /// </remarks>
    public static ProposerLane For(ReplicaId replica) => new(replica, ProposerEpoch.First, 0);


    /// <summary>
    /// Lane zero of <paramref name="epoch"/> under <paramref name="replica"/>, which is the lane a single-flight
    /// caller proposes on.
    /// </summary>
    /// <param name="replica">The proposing replica.</param>
    /// <param name="epoch">The epoch of the register instance proposing under it.</param>
    /// <returns>The epoch's lane zero.</returns>
    public static ProposerLane For(ReplicaId replica, ProposerEpoch epoch) => new(replica, epoch, 0);


    /// <summary>
    /// Compares this identity with <paramref name="other"/> lexicographically: the replica first in
    /// <see cref="ReplicaId.CompareTo(ReplicaId)"/>'s byte order, then the epoch, then the lane.
    /// </summary>
    /// <param name="other">The identity to compare with.</param>
    /// <returns>A negative value, zero, or a positive value per the standard comparison contract.</returns>
    public int CompareTo(ProposerLane other)
    {
        int byReplica = Replica.CompareTo(other.Replica);
        if(byReplica != 0)
        {
            return byReplica;
        }

        int byEpoch = Epoch.CompareTo(other.Epoch);
        if(byEpoch != 0)
        {
            return byEpoch;
        }

        return Lane.CompareTo(other.Lane);
    }


    /// <summary>Determines whether <paramref name="left"/> orders before <paramref name="right"/>.</summary>
    public static bool operator <(ProposerLane left, ProposerLane right) => left.CompareTo(right) < 0;

    /// <summary>Determines whether <paramref name="left"/> orders before or equal to <paramref name="right"/>.</summary>
    public static bool operator <=(ProposerLane left, ProposerLane right) => left.CompareTo(right) <= 0;

    /// <summary>Determines whether <paramref name="left"/> orders after <paramref name="right"/>.</summary>
    public static bool operator >(ProposerLane left, ProposerLane right) => left.CompareTo(right) > 0;

    /// <summary>Determines whether <paramref name="left"/> orders after or equal to <paramref name="right"/>.</summary>
    public static bool operator >=(ProposerLane left, ProposerLane right) => left.CompareTo(right) >= 0;


    private static int Validate(int value)
    {
        //The parameter name is stated rather than inferred, because the caller sees a lane and not the
        //validator's own parameter, and an exception naming "value" would send a reader to the wrong place.
        ArgumentOutOfRangeException.ThrowIfNegative(value, nameof(Lane));

        return value;
    }


    private string DebuggerDisplay => $"ProposerLane: {Replica}, epoch {Epoch.Value}, lane {Lane}";
}
