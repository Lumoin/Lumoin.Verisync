using System;
using System.Diagnostics;

namespace Lumoin.Verisync.Core;

/// <summary>
/// Everything a versioned register knows at one instant: the committed record it holds, the membership and the
/// leader derivation that record implies, and what became of the version a write in flight addresses.
/// </summary>
/// <typeparam name="TValue">The application value type.</typeparam>
/// <remarks>
/// <para>
/// The parts are one immutable value because each is a consequence of the others. A register holds one reference
/// to a snapshot and replaces it whole, so a reader that takes the reference once cannot pair one record with
/// another record's membership.
/// </para>
/// <para>
/// The watched version is the one version a write in flight may have a proposal open at. A register retains only
/// its latest record, so a record learned at the watched version and then overtaken would otherwise be gone
/// before the write compares it with what it proposed. At most one record is kept this way.
/// </para>
/// </remarks>
[DebuggerDisplay("{DebuggerDisplay,nq}")]
internal sealed class QuePaxaRegisterSnapshot<TValue>
{
    private QuePaxaRegisterSnapshot(
        VersionedValue<TValue>? committed,
        QuePaxaConfiguration activeConfiguration,
        QuePaxaLeaderSchedule leaderSchedule,
        RegisterVersion? watchedVersion,
        VersionedValue<TValue>? watchedRecord)
    {
        Committed = committed;
        ActiveConfiguration = activeConfiguration;
        LeaderSchedule = leaderSchedule;
        WatchedVersion = watchedVersion;
        WatchedRecord = watchedRecord;
    }


    /// <summary>The highest committed record known, or <see langword="null"/> when none is.</summary>
    public VersionedValue<TValue>? Committed { get; }

    /// <summary>The membership the version after <see cref="Committed"/> runs under.</summary>
    public QuePaxaConfiguration ActiveConfiguration { get; }

    /// <summary>The leader derivation over <see cref="ActiveConfiguration"/>.</summary>
    public QuePaxaLeaderSchedule LeaderSchedule { get; }

    /// <summary>The version whose decided record is kept for a write in flight, or <see langword="null"/> when no write is.</summary>
    public RegisterVersion? WatchedVersion { get; }

    /// <summary>The record <see cref="WatchedVersion"/> was decided at, or <see langword="null"/> when it has not been learned.</summary>
    public VersionedValue<TValue>? WatchedRecord { get; }

    /// <summary>The instance a write starting from this snapshot addresses.</summary>
    /// <exception cref="ConsensusRefusedException">Thrown if the version range is spent, carrying <see cref="ConsensusRefusal.VersionRangeSpent"/>.</exception>
    public RegisterInstance Instance => Committed is { } record
        ? new RegisterInstance(record.Version.Next(), ActiveConfiguration, record.Writer, record.WriterEpoch)
        : new RegisterInstance(RegisterVersion.First, ActiveConfiguration, null, null);


    /// <summary>The snapshot of a register that holds no record.</summary>
    /// <param name="genesis">The chain's genesis membership.</param>
    /// <param name="baseDelay">The hedging delay increment per position.</param>
    /// <returns>The snapshot.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Thrown if <paramref name="baseDelay"/> is negative or large enough that the last position's delay would not fit in a <see cref="TimeSpan"/>.</exception>
    public static QuePaxaRegisterSnapshot<TValue> AtGenesis(QuePaxaConfiguration genesis, TimeSpan baseDelay)
    {
        return new QuePaxaRegisterSnapshot<TValue>(null, genesis, new QuePaxaLeaderSchedule(genesis.ScheduleWith(baseDelay)), null, null);
    }


    /// <summary>This snapshot with what <paramref name="decided"/> adds to it.</summary>
    /// <param name="decided">A decided record of this register's own chain.</param>
    /// <returns>The resulting snapshot, which is this instance when the record adds nothing.</returns>
    /// <remarks>
    /// A record newer than <see cref="Committed"/> moves the record, the membership and the leader derivation
    /// together, and one that is not newer moves none of them. A record at <see cref="WatchedVersion"/> is kept
    /// in either case, because a version overtaken before its record arrived is still answered by that record.
    /// </remarks>
    public QuePaxaRegisterSnapshot<TValue> Learning(VersionedValue<TValue> decided)
    {
        bool advances = Committed is not { } held || decided.Version > held.Version;
        bool answersWatch = WatchedRecord is null && WatchedVersion == decided.Version;
        if(!advances && !answersWatch)
        {
            return this;
        }

        VersionedValue<TValue>? watchedRecord = answersWatch ? decided : WatchedRecord;

        return advances
            ? new QuePaxaRegisterSnapshot<TValue>(
                decided,
                decided.NextConfiguration,
                new QuePaxaLeaderSchedule(decided.NextConfiguration.ScheduleWith(LeaderSchedule.Schedule.BaseDelay)),
                WatchedVersion,
                watchedRecord)
            : new QuePaxaRegisterSnapshot<TValue>(Committed, ActiveConfiguration, LeaderSchedule, WatchedVersion, watchedRecord);
    }


    /// <summary>This snapshot watching the version of <see cref="Instance"/>.</summary>
    /// <returns>The resulting snapshot, which is this instance when it watches that version already.</returns>
    /// <exception cref="ConsensusRefusedException">Thrown if the version range is spent, carrying <see cref="ConsensusRefusal.VersionRangeSpent"/>.</exception>
    public QuePaxaRegisterSnapshot<TValue> WatchingInstance()
    {
        RegisterVersion version = Instance.Version;

        return WatchedVersion == version
            ? this
            : new QuePaxaRegisterSnapshot<TValue>(Committed, ActiveConfiguration, LeaderSchedule, version, null);
    }


    /// <summary>This snapshot watching no version.</summary>
    /// <returns>The resulting snapshot, which is this instance when it watches none already.</returns>
    public QuePaxaRegisterSnapshot<TValue> Unwatched()
    {
        return WatchedVersion is null
            ? this
            : new QuePaxaRegisterSnapshot<TValue>(Committed, ActiveConfiguration, LeaderSchedule, null, null);
    }


    private string DebuggerDisplay => $"QuePaxaRegisterSnapshot: version={Committed?.Version.Value}, members={ActiveConfiguration.Members.Length}, watched={WatchedVersion?.Value}";
}
