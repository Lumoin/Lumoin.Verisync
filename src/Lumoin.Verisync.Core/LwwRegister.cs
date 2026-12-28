using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;

namespace Lumoin.Verisync.Core;

/// <summary>
/// A last-writer-wins register: a single value tagged with the <see cref="Timestamp"/> and
/// <see cref="ReplicaId"/> of the write that produced it. Merge keeps the value with the higher
/// (timestamp, writer) pair.
/// </summary>
/// <typeparam name="TValue">The type of the stored value.</typeparam>
/// <remarks>
/// <para>
/// A <see cref="LwwRegister{TValue}"/> is an immutable value. <see cref="Write(TValue, Timestamp, ReplicaId)"/>
/// returns a new register and <see cref="Merge(LwwRegister{TValue})"/> returns one of its operands. Neither
/// modifies the receiver or the other operand.
/// </para>
/// <para>
/// One (<see cref="Timestamp"/>, writer) pair names one write, and a write carries one value. Timestamps are
/// compared first and the writing <see cref="ReplicaId"/> breaks ties, so the pair decides every merge and
/// merge is commutative, associative, and idempotent. Both write members keep the rule by giving each write a
/// pair strictly above the held one. A writer therefore never reuses a pair while each of its writes is made on
/// a register that has observed its earlier ones, whatever its clock does. A writer that writes from two
/// diverged copies, or from a copy restored without its latest write, can still issue one pair twice, and
/// <see cref="Merge(LwwRegister{TValue})"/> refuses the result.
/// </para>
/// <para>
/// <typeparamref name="TValue"/> must carry value equality, because <see cref="Merge(LwwRegister{TValue})"/>
/// compares the values under an equal pair with <see cref="EqualityComparer{T}.Default"/>. A reference-equality
/// type compares honest copies of one value unequal after a serialization boundary, and an honest merge is then
/// refused.
/// </para>
/// </remarks>
[DebuggerDisplay("{DebuggerDisplay,nq}")]
public sealed class LwwRegister<TValue>: IEquatable<LwwRegister<TValue>>
{
    private readonly TValue? value;


    private LwwRegister(bool hasValue, TValue? value, Timestamp timestamp, ReplicaId? writer)
    {
        HasValue = hasValue;
        this.value = value;
        Timestamp = timestamp;
        Writer = writer;
    }


    /// <summary>An empty register that holds no value and loses to any written register on merge.</summary>
    public static LwwRegister<TValue> Empty { get; } = new(false, default, default, null);


    /// <summary>Whether the register currently holds a value.</summary>
    public bool HasValue { get; }


    /// <summary>The stored value.</summary>
    /// <exception cref="InvalidOperationException">Thrown if the register holds no value.</exception>
    public TValue Value => HasValue ? value! : throw new InvalidOperationException("The register holds no value.");


    /// <summary>The timestamp of the current value, or the default timestamp when empty.</summary>
    public Timestamp Timestamp { get; }


    /// <summary>The replica that wrote the current value, or <see langword="null"/> when empty.</summary>
    public ReplicaId? Writer { get; }


    /// <summary>
    /// Returns a new register holding <paramref name="value"/>, stamped with <paramref name="timestamp"/>
    /// and <paramref name="writer"/>.
    /// </summary>
    /// <param name="value">The value to write.</param>
    /// <param name="timestamp">The write timestamp, typically obtained from a <see cref="TimeProvider"/> at a higher level.</param>
    /// <param name="writer">The replica performing the write.</param>
    /// <returns>A new <see cref="LwwRegister{TValue}"/>; this register is not modified.</returns>
    /// <exception cref="ArgumentException">
    /// Thrown if (<paramref name="timestamp"/>, <paramref name="writer"/>) is not strictly above the pair this
    /// register holds. For the writer of the held value that means a timestamp no later than the held one.
    /// </exception>
    /// <remarks>
    /// The timestamp is the caller's own, possibly shared across several registers, so it is refused rather than
    /// changed. The rule binds every writer: <paramref name="writer"/> may have written at that timestamp before
    /// another writer's value took its place here, and a write below the held pair would lose to the value it
    /// replaces at the next merge. <see cref="Write(TValue, ReplicaId, TimeProvider)"/> picks a timestamp that
    /// advances.
    /// </remarks>
    public LwwRegister<TValue> Write(TValue value, Timestamp timestamp, ReplicaId writer)
    {
        if(HasValue && ComparePairs(timestamp, writer, Timestamp, Writer!.Value) <= 0)
        {
            throw new ArgumentException($"A write must take a (timestamp, writer) pair strictly above the held one; the timestamp {timestamp.UtcTicks} does not advance the held timestamp {Timestamp.UtcTicks} for this writer.", nameof(timestamp));
        }

        return new LwwRegister<TValue>(true, value, timestamp, writer);
    }


    /// <summary>
    /// Returns a new register holding <paramref name="value"/>, stamped with a timestamp read from
    /// <paramref name="timeProvider"/>, or with one tick above the held timestamp when the reading does not
    /// advance the held (timestamp, writer) pair.
    /// </summary>
    /// <param name="value">The value to write.</param>
    /// <param name="writer">The replica performing the write.</param>
    /// <param name="timeProvider">The clock used to stamp this single write.</param>
    /// <returns>A new <see cref="LwwRegister{TValue}"/>; this register is not modified.</returns>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="timeProvider"/> is <see langword="null"/>.</exception>
    /// <exception cref="OverflowException">
    /// Thrown when the held timestamp is <see cref="long.MaxValue"/> ticks and the reading does not advance the
    /// held pair, because no later timestamp exists. Honest clocks do not reach the limit; a merged peer register
    /// can carry it.
    /// </exception>
    /// <remarks>
    /// Two writes inside one clock tick, and a write after the clock was set back, take successive timestamps, so
    /// the write is always the latest this register knows of. A held timestamp ahead of the local clock carries
    /// its lead into the write, so a host that takes registers from peers decides how far ahead it accepts one and
    /// holds each to that with <see cref="EnsureAdvanceWithin(LwwRegister{TValue}, Timestamp, TimeSpan)"/>.
    /// </remarks>
    public LwwRegister<TValue> Write(TValue value, ReplicaId writer, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);

        var timestamp = new Timestamp(timeProvider.GetUtcNow().UtcTicks);
        if(HasValue && ComparePairs(timestamp, writer, Timestamp, Writer!.Value) <= 0)
        {
            timestamp = new Timestamp(checked(Timestamp.UtcTicks + 1));
        }

        return Write(value, timestamp, writer);
    }


    /// <summary>
    /// Returns the merge of this register and <paramref name="other"/>: the value with the higher
    /// (timestamp, writer) pair. An empty register loses to any register that holds a value.
    /// </summary>
    /// <param name="other">The register to merge with.</param>
    /// <returns>
    /// The operand that holds the higher (timestamp, writer) pair, or the operand that holds a value when the other
    /// is empty. This register is returned when both hold the same pair. Neither operand is modified.
    /// </returns>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="other"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">
    /// Thrown, in either operand order, when the operands carry different values under one (timestamp, writer)
    /// pair. A pair names one write and a write carries one value, so the state is forged, or one replica identity
    /// wrote from two diverged states; keeping either value would let merge order choose silently.
    /// </exception>
    /// <remarks>
    /// <para>
    /// Values under an equal pair are compared with <see cref="EqualityComparer{T}.Default"/>, the comparison
    /// <see cref="Equals(LwwRegister{TValue})"/> uses, so <typeparamref name="TValue"/> must carry value equality:
    /// a reference-equality type compares honest copies of one value unequal after a serialization boundary, and
    /// an honest merge is then refused.
    /// </para>
    /// <para>
    /// The merge is a join, so it accepts every timestamp and cannot be undone. A register that comes from a peer
    /// is held to a limit before the merge, with
    /// <see cref="EnsureAdvanceWithin(LwwRegister{TValue}, Timestamp, TimeSpan)"/>.
    /// </para>
    /// </remarks>
    public LwwRegister<TValue> Merge(LwwRegister<TValue> other)
    {
        ArgumentNullException.ThrowIfNull(other);

        if(!HasValue)
        {
            return other;
        }

        if(!other.HasValue)
        {
            return this;
        }

        int comparison = ComparePairs(Timestamp, Writer!.Value, other.Timestamp, other.Writer!.Value);
        if(comparison == 0 && !EqualityComparer<TValue>.Default.Equals(value, other.value))
        {
            throw new InvalidOperationException("The operands carry conflicting values for one (timestamp, writer) pair: a pair names exactly one write and a write carries exactly one value, so this state is forged, or one replica identity wrote from two diverged states. Merging would let merge order choose silently; the divergent member must rejoin by wholesale adoption.");
        }

        return comparison >= 0 ? this : other;
    }


    /// <summary>
    /// Measures how far past <paramref name="reference"/> merging <paramref name="peer"/> would move this
    /// register's timestamp.
    /// </summary>
    /// <param name="peer">The peer's register.</param>
    /// <param name="reference">The local instant to measure from: a reading of the host's own clock taken for this measurement.</param>
    /// <returns>
    /// How far the peer's timestamp is ahead of <paramref name="reference"/>, or zero when it is not ahead, when the
    /// peer's register is empty, or when this register's timestamp is already as late, so the merge does not raise
    /// it. A distance too large for a <see cref="TimeSpan"/> is reported as <see cref="TimeSpan.MaxValue"/>.
    /// </returns>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="peer"/> is <see langword="null"/>.</exception>
    /// <remarks>
    /// The distance is measured from the local clock and not from this register's timestamp. A register holds the
    /// time of its last write, which can be arbitrarily long ago, so an honest peer's lead over it has no bound. A
    /// lead over the held timestamp would also start afresh after each merge, so a peer could raise the register
    /// step by step.
    /// </remarks>
    public TimeSpan TimestampAdvance(LwwRegister<TValue> peer, Timestamp reference)
    {
        ArgumentNullException.ThrowIfNull(peer);

        if(!peer.HasValue || (HasValue && peer.Timestamp <= Timestamp) || peer.Timestamp <= reference)
        {
            return TimeSpan.Zero;
        }

        //Timestamps span the whole signed range, so the distance between two of them can exceed it.
        Int128 ticks = (Int128)peer.Timestamp.UtcTicks - reference.UtcTicks;

        return ticks > long.MaxValue ? TimeSpan.MaxValue : new TimeSpan((long)ticks);
    }


    /// <summary>
    /// Refuses a peer's register that would move this register's timestamp more than
    /// <paramref name="maxTimestampAdvance"/> past <paramref name="reference"/>.
    /// </summary>
    /// <param name="peer">The peer's register, before it is merged.</param>
    /// <param name="reference">The local instant to measure from: a reading of the host's own clock taken for this check.</param>
    /// <param name="maxTimestampAdvance">The largest <see cref="TimestampAdvance(LwwRegister{TValue}, Timestamp)"/> to accept; above zero.</param>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="peer"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Thrown if <paramref name="maxTimestampAdvance"/> is zero or negative.</exception>
    /// <exception cref="PeerProtocolException">Thrown with <see cref="PeerProtocolViolation.TimestampAdvanceExceeded"/> when the advance is above the bound.</exception>
    /// <remarks>
    /// <para>
    /// <see cref="Merge(LwwRegister{TValue})"/> accepts every timestamp, and the timestamp it keeps passes to every
    /// replica that merges later. An unbounded merge of a register far ahead of real time makes that value win over
    /// every write stamped from an honest clock, and gives <see cref="Write(TValue, ReplicaId, TimeProvider)"/> the
    /// same lead to carry on. At <see cref="long.MaxValue"/> ticks no local clock write can follow. After an
    /// accepted merge this register's timestamp is at most the bound past <paramref name="reference"/>, unless it
    /// was later before the merge.
    /// </para>
    /// <para>
    /// The bound has to exceed the largest difference between two members' clocks, including what the clock of a
    /// member drifts while it is out of contact. The absence itself adds nothing, because
    /// <paramref name="reference"/> is read when the peer's register arrives and a write made during the absence is
    /// in the past by then. A caller that passes an older instant, such as the time of the last contact, has to add
    /// the time since that instant to the bound. A bound that is too low refuses honest peers, and one that is too
    /// high lets a forged value outrank honest writes for as long as the bound.
    /// </para>
    /// <para>
    /// A refusal need not be final: the same register is accepted once the local clock comes within the bound of
    /// its timestamp. A member whose clock is behind can therefore refuse for a while a register near the bound
    /// that another member has accepted. <see cref="TimeSpan.MaxValue"/> as the bound accepts every register.
    /// </para>
    /// </remarks>
    public void EnsureAdvanceWithin(LwwRegister<TValue> peer, Timestamp reference, TimeSpan maxTimestampAdvance)
    {
        ArgumentNullException.ThrowIfNull(peer);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxTimestampAdvance, TimeSpan.Zero);

        TimeSpan advance = TimestampAdvance(peer, reference);
        if(advance > maxTimestampAdvance)
        {
            throw new PeerProtocolException(PeerProtocolViolation.TimestampAdvanceExceeded, $"The peer's register advances the timestamp {advance.Ticks} ticks past the reference instant, above the maximum of {maxTimestampAdvance.Ticks}.");
        }
    }


    /// <summary>Orders two (timestamp, writer) pairs, by timestamp first and by writer at an equal timestamp.</summary>
    /// <param name="timestamp">The first pair's timestamp.</param>
    /// <param name="writer">The first pair's writer.</param>
    /// <param name="otherTimestamp">The second pair's timestamp.</param>
    /// <param name="otherWriter">The second pair's writer.</param>
    /// <returns>Negative when the first pair is below the second, zero when they are equal, positive when it is above.</returns>
    private static int ComparePairs(Timestamp timestamp, ReplicaId writer, Timestamp otherTimestamp, ReplicaId otherWriter)
    {
        int comparison = timestamp.CompareTo(otherTimestamp);

        return comparison != 0 ? comparison : writer.CompareTo(otherWriter);
    }


    /// <summary>
    /// Returns the serializable state of this register, for persistence or transfer.
    /// </summary>
    /// <returns>The register's state.</returns>
    public LwwRegisterState<TValue> ToState()
    {
        return HasValue
            ? new LwwRegisterState<TValue>(true, value, Timestamp.UtcTicks, ImmutableArray.Create(Writer!.Value.AsSpan()))
            : new LwwRegisterState<TValue>(false, default, 0, ImmutableArray<byte>.Empty);
    }


    /// <summary>
    /// Reconstructs a register from previously serialized <paramref name="state"/>.
    /// </summary>
    /// <param name="state">The state to reconstruct from.</param>
    /// <returns>The reconstructed register.</returns>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="state"/> is <see langword="null"/>.</exception>
    public static LwwRegister<TValue> FromState(LwwRegisterState<TValue> state)
    {
        ArgumentNullException.ThrowIfNull(state);

        if(!state.HasValue)
        {
            return Empty;
        }

        return new LwwRegister<TValue>(true, state.Value, new Timestamp(state.UtcTicks), ReplicaId.FromSpan(state.Writer.AsSpan()));
    }


    /// <inheritdoc/>
    public bool Equals([NotNullWhen(true)] LwwRegister<TValue>? other)
    {
        if(other is null)
        {
            return false;
        }

        if(ReferenceEquals(this, other))
        {
            return true;
        }

        if(HasValue != other.HasValue)
        {
            return false;
        }

        if(!HasValue)
        {
            return true;
        }

        return Timestamp.Equals(other.Timestamp)
            && Writer!.Value.Equals(other.Writer!.Value)
            && EqualityComparer<TValue>.Default.Equals(value, other.value);
    }


    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is LwwRegister<TValue> other && Equals(other);


    /// <inheritdoc/>
    public override int GetHashCode()
    {
        return HasValue
            ? HashCode.Combine(Timestamp, Writer, value)
            : 0;
    }


    private string DebuggerDisplay => HasValue
        ? $"LwwRegister: {value} @ {Timestamp.UtcTicks}"
        : "LwwRegister: (empty)";
}
