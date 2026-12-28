using System;
using System.Collections.Generic;
using System.Collections.Immutable;

namespace Lumoin.Verisync.Core;

/// <summary>
/// The outcome of a versioned register's write.
/// </summary>
/// <typeparam name="TValue">The application value type.</typeparam>
/// <param name="Status">What the call established.</param>
/// <param name="Version">
/// The version the status is about: the one the last attempt ran at, which a writer that stood down reports as
/// well, or the one whose record was not seen when the status is <see cref="QuePaxaWriteStatus.Indeterminate"/>.
/// </param>
/// <param name="Record">
/// The record the version was decided at, whoever wrote it, and <see langword="null"/> where no decided record
/// is known.
/// </param>
/// <param name="DecidedAt">
/// The protocol step this call's own round took the decision at, or <see cref="RecorderStep.Zero"/> when no
/// round of the call decided, which includes a decided record the register learned by another route.
/// </param>
/// <param name="Attempts">
/// The number of attempts of its budget the call spent. An attempt that stood down or found its version closed
/// counts although it proposed nothing. One refused for membership does not, and neither does a reconfiguration to
/// the membership already installed.
/// </param>
/// <param name="Activated">
/// Whether the call sent anything at all, in any of its attempts. A writer that stood down on its hedging delay
/// every time sent nothing, which is distinct from a write that ran and reached no decision.
/// </param>
/// <param name="Proposed">
/// The records this call proposed at <paramref name="Version"/> without establishing whether one of them was
/// decided. It is empty unless the status is <see cref="QuePaxaWriteStatus.Undecided"/> or
/// <see cref="QuePaxaWriteStatus.Indeterminate"/>.
/// </param>
/// <remarks>
/// <para>
/// THE DECIDED RECORD IS THE CARRIER AND THE VALUE AND WRITER ARE READ OFF IT. A record names the version, the
/// value, the writer and the membership the version after it runs under, so a caller learns what its write
/// established without reading the register again. That matters most where the write was a reconfiguration:
/// the membership a caller just installed is <see cref="VersionedValue{TValue}.NextConfiguration"/> of this
/// record, and reading it from <see cref="QuePaxaVersionedRegister{TValue}.ActiveConfiguration"/> instead
/// would read a memo any learn arriving meanwhile has already moved.
/// </para>
/// <para>
/// <see cref="Version"/> is carried beside the record rather than read from it, because it is reported where
/// no record exists at all. An undecided attempt, a writer that stood down, a write refused for membership and
/// an indeterminate one each name a version without a record. Where a record does exist the two agree:
/// <see cref="Record"/> is <see langword="null"/> or its version is <see cref="Version"/>, because a round
/// deciding a record of another version is refused rather than adopted.
/// </para>
/// <para>
/// A <see cref="DecidedAt"/> of <see cref="RecorderStep.RoundOnePhaseZero"/> is the leader's one-round-trip
/// commit, and any later step took the ordinary phases. Nothing else on this record distinguishes them.
/// </para>
/// <para>
/// A <see cref="QuePaxaWriteStatus.Superseded"/> outcome carries the record that won, so a caller retries by
/// recomputing from it rather than by reading again.
/// </para>
/// <para>
/// A caller that keeps the records in <see cref="Proposed"/> can tell what became of an unestablished write by
/// comparing them with the record decided at <see cref="Version"/>, once it sees that record. The comparison is over
/// the whole record, and a record names the replica, the epoch and the lane of the one attempt that proposed it. A
/// match therefore proves that this call's update was applied, and a different record at that version proves that it
/// was not, even where another call or another register computed an equal value at the same version. The proof rests
/// on what <see cref="ProposerEpoch"/> asks of the host: two registers that share an epoch can propose equal records.
/// A comparison of values alone proves neither.
/// </para>
/// </remarks>
public sealed record QuePaxaWriteOutcome<TValue>(
    QuePaxaWriteStatus Status,
    RegisterVersion Version,
    VersionedValue<TValue>? Record,
    RecorderStep DecidedAt,
    int Attempts,
    bool Activated,
    ImmutableArray<VersionedValue<TValue>> Proposed)
{
    /// <summary>
    /// The records this call proposed at <see cref="Version"/> without establishing whether one of them was
    /// decided. A default array reads as an empty one.
    /// </summary>
    public ImmutableArray<VersionedValue<TValue>> Proposed { get; init { field = value.IsDefault ? [] : value; } } = Proposed.IsDefault ? [] : Proposed;

    /// <summary>The decided value when the decided record is known, whoever wrote it; otherwise the default.</summary>
    public TValue? Value => Record is { } decided ? decided.Value : default;

    /// <summary>
    /// The replica whose record was decided, which is this register's own replica when <see cref="Status"/> is
    /// <see cref="QuePaxaWriteStatus.Committed"/> for a value write and the replica that superseded it when
    /// <see cref="Status"/> is <see cref="QuePaxaWriteStatus.Superseded"/>. It is <see langword="null"/> only
    /// where no decided record is known.
    /// </summary>
    /// <remarks>
    /// A superseding record can name this register's own replica, because a register that replica ran under
    /// another epoch may have written it. <see cref="Status"/> is what says whose write was decided, and
    /// <see cref="VersionedValue{TValue}.WriterEpoch"/> of <see cref="Record"/> tells the two apart.
    /// </remarks>
    public ReplicaId? Writer => Record?.Writer;

    /// <summary>Whether this call's own write was the one decided.</summary>
    public bool IsCommitted => Status == QuePaxaWriteStatus.Committed;

    /// <summary>
    /// Whether the decision was taken on the leader's fast path, which is one round trip rather than one
    /// round.
    /// </summary>
    /// <remarks>
    /// It is true only for a decision at the protocol's first step. It says nothing about which writer won,
    /// because a fast decision carries whichever proposal the recorders uniformly recorded first.
    /// </remarks>
    public bool TookFastPath => DecidedAt == RecorderStep.RoundOnePhaseZero;


    /// <summary>Whether <paramref name="other"/> states the same outcome.</summary>
    /// <param name="other">The outcome to compare with.</param>
    /// <returns><see langword="true"/> when every field is equal and the proposed records are equal in order.</returns>
    /// <remarks>
    /// The proposed records are compared element by element. A synthesized equality compares an
    /// <see cref="ImmutableArray{T}"/> by the identity of its backing array.
    /// </remarks>
    public bool Equals(QuePaxaWriteOutcome<TValue>? other)
    {
        return other is not null
            && Status == other.Status
            && Version == other.Version
            && EqualityComparer<VersionedValue<TValue>?>.Default.Equals(Record, other.Record)
            && DecidedAt == other.DecidedAt
            && Attempts == other.Attempts
            && Activated == other.Activated
            && Proposed.AsSpan().SequenceEqual(other.Proposed.AsSpan());
    }


    /// <inheritdoc/>
    public override int GetHashCode()
    {
        HashCode hash = new();
        hash.Add(Status);
        hash.Add(Version);
        hash.Add(Record);
        hash.Add(DecidedAt);
        hash.Add(Attempts);
        hash.Add(Activated);
        foreach(VersionedValue<TValue> proposed in Proposed)
        {
            hash.Add(proposed);
        }

        return hash.ToHashCode();
    }
}
