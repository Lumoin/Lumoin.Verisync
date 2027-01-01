using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;

namespace Lumoin.Verisync.Core;

/// <summary>
/// Maps each <see cref="ReplicaId"/> to a monotonically increasing event counter, capturing the
/// happens-before partial order between replicas.
/// </summary>
/// <remarks>
/// <para>
/// A vector clock is an immutable value. <see cref="Increment(ReplicaId)"/> and
/// <see cref="Merge(VectorClock)"/> return new clocks and never mutate the receiver. An absent
/// replica is treated as having a counter of zero.
/// </para>
/// <para>
/// Keys are identified by <see cref="ReplicaId"/> byte-content equality, so distinct
/// <see cref="ReplicaId"/> instances carrying the same bytes address the same entry.
/// </para>
/// <para>
/// Counters are 64-bit. A clock a peer sends is that peer's word, so a host that merges one bounds it first
/// with <see cref="EnsureAdvanceWithin(VectorClock, long)"/>; merging any clock unbounded lets one forged entry
/// spend the counter space, after which every later increment throws.
/// </para>
/// </remarks>
[DebuggerDisplay("{DebuggerDisplay,nq}")]
public sealed class VectorClock: IEquatable<VectorClock>
{
    private FrozenDictionary<ReplicaId, long> Counts { get; }


    private VectorClock(FrozenDictionary<ReplicaId, long> counts)
    {
        Counts = counts;
    }


    /// <summary>An empty clock in which every replica has a counter of zero.</summary>
    public static VectorClock Empty { get; } = new(FrozenDictionary<ReplicaId, long>.Empty);


    /// <summary>
    /// Gets the counter for <paramref name="replica"/>, or zero if the replica is absent.
    /// </summary>
    /// <param name="replica">The replica whose counter to read.</param>
    /// <returns>The counter value, or zero when the replica has no entry.</returns>
    [SuppressMessage("Design", "CA1043:Use Integral Or String Argument For Indexers", Justification = "A vector clock is keyed by replica identity; the ReplicaId-keyed lookup is the entire point.")]
    public long this[ReplicaId replica]
    {
        get
        {
            return Counts.TryGetValue(replica, out long value) ? value : 0;
        }
    }


    /// <summary>The largest counter in the clock, or zero for the empty clock.</summary>
    /// <remarks>
    /// <see cref="IncrementPastAll(ReplicaId)"/> mints one more than this value, and no entry of the clock is
    /// above it.
    /// </remarks>
    public long LargestCounter
    {
        get
        {
            long largest = 0;
            foreach(KeyValuePair<ReplicaId, long> entry in Counts)
            {
                largest = Math.Max(largest, entry.Value);
            }

            return largest;
        }
    }


    /// <summary>
    /// Returns a new clock with <paramref name="replica"/>'s counter increased by one.
    /// </summary>
    /// <param name="replica">The replica whose counter to advance.</param>
    /// <returns>A new <see cref="VectorClock"/>; this clock is not modified.</returns>
    /// <exception cref="OverflowException">
    /// Thrown when the increment would push <paramref name="replica"/>'s counter past
    /// <see cref="long.MaxValue"/>. The addition is checked so an overflow throws rather than wrapping: these
    /// dot counters feed <see cref="Rga{TValue}"/> and the dotted-version-vector types, and a wrapped
    /// (smaller) counter would corrupt causality and the element-wise max merge. This clock is not modified
    /// when the throw occurs. Honest increments cannot reach the limit; a merged peer clock can, which is
    /// what <see cref="EnsureAdvanceWithin(VectorClock, long)"/> guards against.
    /// </exception>
    public VectorClock Increment(ReplicaId replica)
    {
        long next = checked(this[replica] + 1);

        var dict = new Dictionary<ReplicaId, long>(Counts.Count + 1);
        foreach(KeyValuePair<ReplicaId, long> entry in Counts)
        {
            dict[entry.Key] = entry.Value;
        }

        dict[replica] = next;

        return new VectorClock(dict.ToFrozenDictionary());
    }


    /// <summary>
    /// Returns a new clock with <paramref name="replica"/>'s counter advanced to one more than the
    /// largest counter in the clock, Lamport-style, so the new event's counter exceeds every counter
    /// this clock has observed.
    /// </summary>
    /// <param name="replica">The replica whose counter to advance.</param>
    /// <returns>A new <see cref="VectorClock"/>; this clock is not modified.</returns>
    /// <exception cref="OverflowException">
    /// Thrown when one more than the largest counter exceeds <see cref="long.MaxValue"/>. The addition is
    /// checked so an overflow throws rather than wrapping: these dot counters feed <see cref="Rga{TValue}"/>
    /// and the dotted-version-vector types, and a wrapped (smaller) counter would corrupt causality and the
    /// element-wise max merge. This clock is not modified when the throw occurs. An entry of any replica at the
    /// limit is enough, so a peer clock is measured with <see cref="EnsureAdvanceWithin(VectorClock, long)"/>
    /// before it is merged.
    /// </exception>
    public VectorClock IncrementPastAll(ReplicaId replica)
    {
        var dict = new Dictionary<ReplicaId, long>(Counts.Count + 1);
        long largest = 0;
        foreach(KeyValuePair<ReplicaId, long> entry in Counts)
        {
            dict[entry.Key] = entry.Value;
            if(entry.Value > largest)
            {
                largest = entry.Value;
            }
        }

        dict[replica] = checked(largest + 1);

        return new VectorClock(dict.ToFrozenDictionary());
    }


    /// <summary>
    /// Returns the element-wise maximum of this clock and <paramref name="other"/>.
    /// </summary>
    /// <param name="other">The clock to merge with.</param>
    /// <returns>A new <see cref="VectorClock"/>; neither operand is modified.</returns>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="other"/> is <see langword="null"/>.</exception>
    /// <remarks>
    /// The merge is a join, so it accepts every clock and cannot be undone: a counter it takes from a forged
    /// clock stays. A clock that comes from a peer is refused before the merge, with
    /// <see cref="EnsureAdvanceWithin(VectorClock, long)"/>.
    /// </remarks>
    public VectorClock Merge(VectorClock other)
    {
        ArgumentNullException.ThrowIfNull(other);

        var dict = new Dictionary<ReplicaId, long>(Counts.Count + other.Counts.Count);
        foreach(KeyValuePair<ReplicaId, long> entry in Counts)
        {
            dict[entry.Key] = entry.Value;
        }

        foreach(KeyValuePair<ReplicaId, long> entry in other.Counts)
        {
            dict[entry.Key] = dict.TryGetValue(entry.Key, out long existing) && existing > entry.Value
                ? existing
                : entry.Value;
        }

        return new VectorClock(dict.ToFrozenDictionary());
    }


    /// <summary>
    /// Measures how far merging <paramref name="peer"/> would raise a single replica's counter: the largest
    /// difference between a peer entry and this clock's entry for the same replica.
    /// </summary>
    /// <param name="peer">The peer's clock.</param>
    /// <returns>The largest advance over any one entry, or zero when this clock dominates the peer's.</returns>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="peer"/> is <see langword="null"/>.</exception>
    /// <remarks>
    /// The value counts the events missing from the replica furthest ahead when every replica advances with
    /// <see cref="Increment(ReplicaId)"/>. A replica that advances with <see cref="IncrementPastAll(ReplicaId)"/>
    /// moves its own entry past every other in one event, so there a large value is not evidence of a forged
    /// clock. It is never below <see cref="CounterAdvance(VectorClock)"/>.
    /// </remarks>
    public long EntryAdvance(VectorClock peer)
    {
        ArgumentNullException.ThrowIfNull(peer);

        //Both counters are non-negative, so the difference cannot overflow.
        long advance = 0;
        foreach(KeyValuePair<ReplicaId, long> entry in peer.Counts)
        {
            advance = Math.Max(advance, entry.Value - this[entry.Key]);
        }

        return advance;
    }


    /// <summary>
    /// Measures how far merging <paramref name="peer"/> would raise the largest counter in the clock, which is
    /// the value <see cref="IncrementPastAll(ReplicaId)"/> mints past.
    /// </summary>
    /// <param name="peer">The peer's clock.</param>
    /// <returns>The advance of <see cref="LargestCounter"/>, or zero when the peer's is not larger.</returns>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="peer"/> is <see langword="null"/>.</exception>
    /// <remarks>
    /// Neither <see cref="Increment(ReplicaId)"/> nor <see cref="IncrementPastAll(ReplicaId)"/> adds more than
    /// one to the largest counter, so between replicas that advance with them an honest value is at most the
    /// number of events the peer has observed and this clock has not. A host that builds its own context and
    /// takes a run of counters for one change raises the largest counter by the length of the run, so there an
    /// honest value is at most the number of counters taken.
    /// </remarks>
    public long CounterAdvance(VectorClock peer)
    {
        ArgumentNullException.ThrowIfNull(peer);

        return Math.Max(0, peer.LargestCounter - LargestCounter);
    }


    /// <summary>
    /// Refuses a peer's clock that would raise the largest counter in this clock by more than
    /// <paramref name="maxCounterAdvance"/>.
    /// </summary>
    /// <param name="peer">The peer's clock, before it is merged.</param>
    /// <param name="maxCounterAdvance">The largest <see cref="CounterAdvance(VectorClock)"/> to accept; at least one.</param>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="peer"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Thrown if <paramref name="maxCounterAdvance"/> is below one.</exception>
    /// <exception cref="PeerProtocolException">Thrown with <see cref="PeerProtocolViolation.CounterAdvanceExceeded"/> when the advance is above the bound.</exception>
    /// <remarks>
    /// <para>
    /// The bound covers every entry, not only the largest: an accepted clock leaves no counter above
    /// <see cref="LargestCounter"/> plus the bound. Taking a counter to <see cref="long.MaxValue"/> from
    /// <c>c</c> therefore needs at least <c>(long.MaxValue - c) / maxCounterAdvance</c> accepted clocks,
    /// whether the clock names a known replica or an invented one.
    /// </para>
    /// <para>
    /// The bound is on <see cref="CounterAdvance(VectorClock)"/> rather than on
    /// <see cref="EntryAdvance(VectorClock)"/>, because a first event minted with
    /// <see cref="IncrementPastAll(ReplicaId)"/> raises its replica's entry from zero past every other, which an
    /// honest peer does. <c>docs/anti-entropy.md</c> has the arithmetic for choosing the bound.
    /// </para>
    /// </remarks>
    public void EnsureAdvanceWithin(VectorClock peer, long maxCounterAdvance)
    {
        ArgumentNullException.ThrowIfNull(peer);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCounterAdvance, 1);

        long advance = CounterAdvance(peer);
        if(advance > maxCounterAdvance)
        {
            throw new PeerProtocolException(PeerProtocolViolation.CounterAdvanceExceeded, $"The peer's clock advances the largest counter by {advance}, above the maximum of {maxCounterAdvance}.");
        }
    }


    /// <summary>
    /// Compares this clock with <paramref name="other"/> in the happens-before partial order.
    /// </summary>
    /// <param name="other">The clock to compare with.</param>
    /// <returns>
    /// <see cref="Causality.Before"/>, <see cref="Causality.After"/>, <see cref="Causality.Equal"/>,
    /// or <see cref="Causality.Concurrent"/>.
    /// </returns>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="other"/> is <see langword="null"/>.</exception>
    public Causality Compare(VectorClock other)
    {
        ArgumentNullException.ThrowIfNull(other);

        bool greater = false;
        bool less = false;
        foreach(ReplicaId replica in UnionKeys(this, other))
        {
            long mine = this[replica];
            long theirs = other[replica];
            if(mine > theirs)
            {
                greater = true;
            }
            else if(mine < theirs)
            {
                less = true;
            }

            if(greater && less)
            {
                return Causality.Concurrent;
            }
        }

        return (greater, less) switch
        {
            (true, false) => Causality.After,
            (false, true) => Causality.Before,
            _ => Causality.Equal
        };
    }


    /// <summary>
    /// Returns the serializable state of this clock, for persistence or transfer.
    /// </summary>
    /// <returns>The clock's state.</returns>
    public VectorClockState ToState()
    {
        ImmutableArray<ReplicaCounterEntry>.Builder builder = ImmutableArray.CreateBuilder<ReplicaCounterEntry>(Counts.Count);
        foreach(KeyValuePair<ReplicaId, long> entry in Counts)
        {
            builder.Add(new ReplicaCounterEntry(ImmutableArray.Create(entry.Key.AsSpan()), entry.Value));
        }

        return new VectorClockState(builder.ToImmutable());
    }


    /// <summary>
    /// Reconstructs a clock from previously serialized <paramref name="state"/>.
    /// </summary>
    /// <param name="state">The state to reconstruct from.</param>
    /// <returns>The reconstructed clock.</returns>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="state"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// Thrown if any entry has a negative count: a clock counter only ever increases from zero, so no honest
    /// history produces a negative counter and accepting it would corrupt causality and the max merge. Also
    /// thrown if an entry is <see langword="null"/>, if two entries name one replica, a zero count included, or
    /// if the entries array is a default <see cref="ImmutableArray{T}"/>.
    /// </exception>
    /// <remarks>
    /// Zero-count entries are filtered out: an absent replica already has a counter of zero, so a stored
    /// zero carries no information. Keeping it would break the <see cref="Equals(VectorClock)"/>/
    /// <see cref="GetHashCode"/> contract, because <see cref="Equals(VectorClock)"/> compares over the union
    /// of replicas treating absent ones as zero while <see cref="GetHashCode"/> hashes only the stored
    /// entries — a stored zero would equal a clock without it yet hash differently.
    /// </remarks>
    public static VectorClock FromState(VectorClockState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if(state.Entries.IsDefault)
        {
            throw new ArgumentException("A vector clock state requires its entries array; a default array marks an absent field.", nameof(state));
        }

        var dict = new Dictionary<ReplicaId, long>(state.Entries.Length);
        var named = new HashSet<ReplicaId>(state.Entries.Length);
        foreach(ReplicaCounterEntry entry in state.Entries)
        {
            if(entry is null)
            {
                throw new ArgumentException("A vector clock state cannot carry a null entry.", nameof(state));
            }

            if(entry.Count < 0)
            {
                throw new ArgumentException("A vector clock entry cannot be negative.", nameof(state));
            }

            ReplicaId replica = ReplicaId.FromSpan(entry.Replica.AsSpan());
            if(!named.Add(replica))
            {
                throw new ArgumentException("A vector clock state names a replica more than once.", nameof(state));
            }

            if(entry.Count == 0)
            {
                continue;
            }

            dict[replica] = entry.Count;
        }

        return new VectorClock(dict.ToFrozenDictionary());
    }


    /// <inheritdoc/>
    public bool Equals([NotNullWhen(true)] VectorClock? other)
    {
        if(other is null)
        {
            return false;
        }

        if(ReferenceEquals(this, other))
        {
            return true;
        }

        foreach(ReplicaId replica in UnionKeys(this, other))
        {
            if(this[replica] != other[replica])
            {
                return false;
            }
        }

        return true;
    }


    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is VectorClock other && Equals(other);


    /// <inheritdoc/>
    public override int GetHashCode()
    {
        //Order-independent: a clock's entries have no inherent order, so combine per entry and XOR.
        int hash = 0;
        foreach(KeyValuePair<ReplicaId, long> entry in Counts)
        {
            hash ^= HashCode.Combine(entry.Key, entry.Value);
        }

        return hash;
    }


    private static HashSet<ReplicaId> UnionKeys(VectorClock left, VectorClock right)
    {
        var keys = new HashSet<ReplicaId>(left.Counts.Keys);
        keys.UnionWith(right.Counts.Keys);

        return keys;
    }


    private string DebuggerDisplay => Counts.Count == 0
        ? "VectorClock: []"
        : $"VectorClock: [{string.Join(", ", Counts.Select(entry => $"{entry.Key}={entry.Value}"))}]";
}
