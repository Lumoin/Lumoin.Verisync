using System.Collections.Generic;

namespace Lumoin.Verisync.Core;

/// <summary>
/// What one call to a versioned register's write methods has done: how many attempts it spent, whether any of them
/// proposed, and the records whose fate it has not established.
/// </summary>
/// <typeparam name="TValue">The application value type.</typeparam>
/// <remarks>
/// <para>
/// One instance belongs to one call and is dropped with it. The open records all stand at one version, because a
/// call proposes at a later version only after <see cref="Settle"/> has established that the earlier one was
/// decided as another record. Their number is therefore bounded by the attempts spent at that version, and no two
/// are equal, because each carries the lane of its own attempt.
/// </para>
/// <para>
/// This is what makes one call apply its update at most once. A version decides one record, so of the open
/// records at most one can be decided, and nothing is proposed at a later version while any of them could be.
/// </para>
/// </remarks>
internal sealed class QuePaxaWriteProposals<TValue>
{
    /// <summary>The number of attempts the call has spent, whether or not each proposed.</summary>
    public int Attempts { get; private set; }

    /// <summary>Whether the call has proposed anything, in any of its attempts.</summary>
    public bool HasProposed { get; private set; }

    /// <summary>Whether a proposed record's fate is not established.</summary>
    public bool HasOpen => Open.Count > 0;

    /// <summary>The proposed records whose fate is not established, all at one version.</summary>
    private List<VersionedValue<TValue>> Open { get; } = [];


    /// <summary>Records that the call spends an attempt.</summary>
    public void Spend()
    {
        Attempts++;
    }


    /// <summary>Records that the call is about to propose <paramref name="record"/>.</summary>
    /// <param name="record">The record, which is added before anything carrying it is sent.</param>
    public void Add(VersionedValue<TValue> record)
    {
        HasProposed = true;
        Open.Add(record);
    }


    /// <summary>
    /// Compares what the call proposed with what <paramref name="snapshot"/> knows of that version.
    /// </summary>
    /// <param name="snapshot">The register's knowledge, watching the version the open records stand at.</param>
    /// <returns>
    /// A committed outcome when the version was decided as one of the open records, a superseded one when it was
    /// decided as another record, an indeterminate one when the register has moved past the version without
    /// learning its record, and <see langword="null"/> when no record is open or the version is not known to be
    /// decided.
    /// </returns>
    public QuePaxaWriteOutcome<TValue>? Settle(QuePaxaRegisterSnapshot<TValue> snapshot)
    {
        if(!HasOpen)
        {
            return null;
        }

        if(snapshot.WatchedRecord is { } decided)
        {
            return Decided(decided, RecorderStep.Zero);
        }

        RegisterVersion version = Open[0].Version;

        return snapshot.Committed is { } committed && committed.Version >= version
            ? new QuePaxaWriteOutcome<TValue>(QuePaxaWriteStatus.Indeterminate, version, null, RecorderStep.Zero, Attempts, HasProposed, [.. Open])
            : null;
    }


    /// <summary>The outcome of the open records' version having been decided as <paramref name="decided"/>, which leaves no record open.</summary>
    /// <param name="decided">The record the version was decided at.</param>
    /// <param name="decidedAt">The step this call's own round decided it at, or <see cref="RecorderStep.Zero"/> when the record was learned.</param>
    /// <returns>A committed outcome when the call proposed that record, and a superseded one otherwise.</returns>
    /// <remarks>
    /// The comparison is over the whole record, the writer's epoch and lane included, and over every open record, so
    /// a record of equal value that another call or another register proposed does not match. A round can decide the
    /// record an earlier attempt of the same call left behind.
    /// </remarks>
    public QuePaxaWriteOutcome<TValue> Decided(VersionedValue<TValue> decided, RecorderStep decidedAt)
    {
        QuePaxaWriteStatus status = Open.Contains(decided) ? QuePaxaWriteStatus.Committed : QuePaxaWriteStatus.Superseded;
        Open.Clear();

        return new QuePaxaWriteOutcome<TValue>(status, decided.Version, decided, decidedAt, Attempts, HasProposed, []);
    }


    /// <summary>The outcome of an attempt at <paramref name="version"/> that established no decision.</summary>
    /// <param name="version">The version the attempt addressed.</param>
    /// <returns>An undecided outcome carrying the open records.</returns>
    public QuePaxaWriteOutcome<TValue> Undecided(RegisterVersion version)
    {
        return new QuePaxaWriteOutcome<TValue>(QuePaxaWriteStatus.Undecided, version, null, RecorderStep.Zero, Attempts, HasProposed, [.. Open]);
    }
}
