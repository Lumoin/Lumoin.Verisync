using Lumoin.Verisync.Core;
using System.Buffers;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;

namespace Lumoin.Verisync.Tests;

[TestClass]
internal sealed class GCounterTests
{
    private static ReplicaId R1 { get; } = Replica(1);
    private static ReplicaId R2 { get; } = Replica(2);


    [TestMethod]
    public void EmptyHasZeroValue()
    {
        Assert.AreEqual(0, GCounter.Empty.Value);
    }


    [TestMethod]
    public void IncrementAddsOneToValue()
    {
        GCounter counter = GCounter.Empty.Increment(R1);

        Assert.AreEqual(1, counter.Value);
    }


    [TestMethod]
    public void IncrementByAmountAddsThatAmount()
    {
        GCounter counter = GCounter.Empty.Increment(R1, 5);

        Assert.AreEqual(5, counter.Value);
    }


    [TestMethod]
    public void IncrementRejectsZeroAmount()
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => GCounter.Empty.Increment(R1, 0));
    }


    [TestMethod]
    public void IncrementRejectsNegativeAmount()
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => GCounter.Empty.Increment(R1, -1));
    }


    [TestMethod]
    public void IncrementDoesNotMutateOriginal()
    {
        GCounter original = GCounter.Empty;
        _ = original.Increment(R1);

        Assert.AreEqual(0, original.Value);
    }


    [TestMethod]
    public void ValueIsSumOfCounters()
    {
        GCounter counter = GCounter.Empty.Increment(R1, 2).Increment(R2, 3);

        Assert.AreEqual(5, counter.Value);
    }


    [TestMethod]
    public void MergeIsElementWiseMax()
    {
        GCounter a = GCounter.Empty.Increment(R1, 2).Increment(R2, 1);
        GCounter b = GCounter.Empty.Increment(R1, 1).Increment(R2, 3);

        GCounter merged = a.Merge(b);

        Assert.AreEqual(5, merged.Value);
    }


    [TestMethod]
    public void MergeDoesNotMutateOperands()
    {
        GCounter a = GCounter.Empty.Increment(R1, 2);
        GCounter b = GCounter.Empty.Increment(R2, 3);

        _ = a.Merge(b);

        Assert.AreEqual(2, a.Value);
        Assert.AreEqual(3, b.Value);
    }


    [TestMethod]
    public void EqualityHoldsForSameIncrements()
    {
        GCounter a = GCounter.Empty.Increment(R1, 2).Increment(R2, 1);
        GCounter b = GCounter.Empty.Increment(R2, 1).Increment(R1, 2);

        Assert.AreEqual(a, b);
    }


    [TestMethod]
    public void EqualityFailsForDifferentCounters()
    {
        GCounter a = GCounter.Empty.Increment(R1, 2);
        GCounter b = GCounter.Empty.Increment(R1, 3);

        Assert.AreNotEqual(a, b);
    }


    [TestMethod]
    public void IncrementThrowsOnOverflowAndLeavesOriginalUnchanged()
    {
        GCounter atMax = GCounter.Empty.Increment(R1, long.MaxValue);

        Assert.ThrowsExactly<OverflowException>(() => atMax.Increment(R1, 1));

        //Immutability means the throw cannot have altered the receiver; assert it explicitly.
        Assert.AreEqual(long.MaxValue, atMax.Value);
    }


    /// <summary>A total above long.MaxValue throws, although every sub-counter is in range.</summary>
    [TestMethod]
    public void ValueThrowsWhenTheTotalOverflows()
    {
        GCounter overflowing = GCounter.Empty.Increment(R1, long.MaxValue).Increment(R2, 1);

        Assert.ThrowsExactly<OverflowException>(() => overflowing.Value);
    }


    [TestMethod]
    public void FromStateRejectsNegativeCount()
    {
        var state = new GCounterState([new ReplicaCounterEntry(Bytes(R1), -1)]);

        Assert.ThrowsExactly<ArgumentException>(() => GCounter.FromState(state));
    }


    /// <summary>A state naming one replica twice is refused, and the same entries under two replicas restore.</summary>
    [TestMethod]
    public void FromStateRejectsARepeatedReplica()
    {
        var accepted = new GCounterState([new ReplicaCounterEntry(Bytes(R1), 2), new ReplicaCounterEntry(Bytes(R2), 3)]);
        var repeated = new GCounterState([new ReplicaCounterEntry(Bytes(R1), 2), new ReplicaCounterEntry(Bytes(R1), 3)]);

        Assert.AreEqual(5, GCounter.FromState(accepted).Value);
        Assert.ThrowsExactly<ArgumentException>(() => GCounter.FromState(repeated));
    }


    /// <summary>A repeated replica is refused when the second entry's count is zero and would be filtered out.</summary>
    [TestMethod]
    public void FromStateRejectsAReplicaRepeatedWithAZeroCount()
    {
        var accepted = new GCounterState([new ReplicaCounterEntry(Bytes(R1), 2), new ReplicaCounterEntry(Bytes(R2), 0)]);
        var repeated = new GCounterState([new ReplicaCounterEntry(Bytes(R1), 2), new ReplicaCounterEntry(Bytes(R1), 0)]);

        Assert.AreEqual(2, GCounter.FromState(accepted).Value);
        Assert.ThrowsExactly<ArgumentException>(() => GCounter.FromState(repeated));
    }


    /// <summary>A default entries array is refused, and an empty one restores the empty counter.</summary>
    [TestMethod]
    public void FromStateRejectsADefaultEntriesArray()
    {
        Assert.AreEqual(GCounter.Empty, GCounter.FromState(new GCounterState([])));
        Assert.ThrowsExactly<ArgumentException>(() => GCounter.FromState(new GCounterState(default)));
    }


    /// <summary>
    /// A null entry is refused as an argument, in the counter and in either half of a two-way one, and the state
    /// without it restores.
    /// </summary>
    [TestMethod]
    public void FromStateRejectsANullEntry()
    {
        var accepted = new GCounterState([new ReplicaCounterEntry(Bytes(R1), 2)]);
        var holed = new GCounterState([new ReplicaCounterEntry(Bytes(R1), 2), null!]);

        Assert.AreEqual("state", Assert.ThrowsExactly<ArgumentException>(() => GCounter.FromState(holed)).ParamName);
        Assert.ThrowsExactly<ArgumentException>(() => PNCounter.FromState(new PNCounterState(holed, accepted)));
        Assert.ThrowsExactly<ArgumentException>(() => PNCounter.FromState(new PNCounterState(accepted, holed)));
        Assert.AreEqual(2, GCounter.FromState(accepted).Value);
        Assert.AreEqual(0, PNCounter.FromState(new PNCounterState(accepted, accepted)).Value);
    }


    [TestMethod]
    public void FromStateFiltersZeroCountEntry()
    {
        //A stored zero must be dropped so the result equals one built without the entry and hashes identically.
        var withZero = new GCounterState([new ReplicaCounterEntry(Bytes(R1), 3), new ReplicaCounterEntry(Bytes(R2), 0)]);
        GCounter reconstructed = GCounter.FromState(withZero);
        GCounter expected = GCounter.Empty.Increment(R1, 3);

        Assert.AreEqual(expected, reconstructed);
        Assert.AreEqual(expected.GetHashCode(), reconstructed.GetHashCode());
    }


    /// <summary>Pins that <see cref="GCounter.Equals(GCounter)"/> returns false when the argument is null.</summary>
    [TestMethod]
    public void EqualsReturnsFalseForNull()
    {
        GCounter counter = GCounter.Empty.Increment(R1);

        Assert.IsFalse(counter.Equals(NullCounter()));
    }


    /// <summary>Pins that <see cref="GCounter.Equals(GCounter)"/> is reflexive when passed the same reference.</summary>
    [TestMethod]
    public void EqualsIsReflexiveForSameReference()
    {
        GCounter counter = GCounter.Empty.Increment(R1, 2).Increment(R2, 3);

        Assert.IsTrue(counter.Equals(counter));
    }


    /// <summary>Pins that <see cref="GCounter.GetHashCode"/> does not collapse to zero for a non-empty counter.</summary>
    [TestMethod]
    public void GetHashCodeIsNotZeroForNonEmptyCounter()
    {
        GCounter counter = GCounter.Empty.Increment(R1, 2).Increment(R2, 3);

        Assert.AreNotEqual(0, counter.GetHashCode());
    }


    /// <summary>
    /// Two counters over many replicas, differing in one sub-counter, hash differently, so every sub-counter
    /// stays visible in the hash however many others there are.
    /// </summary>
    [TestMethod]
    public void GetHashCodeReflectsAChangedCountAmongManyReplicas()
    {
        const byte count = 64;
        GCounter baseline = GCounter.Empty;
        GCounter altered = GCounter.Empty;
        for(byte i = 1; i <= count; i++)
        {
            baseline = baseline.Increment(Replica(i));
            altered = altered.Increment(Replica(i), i == count ? 2 : 1);
        }

        Assert.AreNotEqual(baseline, altered);
        Assert.AreNotEqual(baseline.GetHashCode(), altered.GetHashCode());
    }


    /// <summary>Pins that <see cref="GCounter.Merge(GCounter)"/> rejects a null argument.</summary>
    [TestMethod]
    public void MergeRejectsNullOther()
    {
        GCounter counter = GCounter.Empty.Increment(R1);

        ArgumentNullException ex = Assert.ThrowsExactly<ArgumentNullException>(() => counter.Merge(null!));

        Assert.AreEqual("other", ex.ParamName);
    }


    private static ImmutableArray<byte> Bytes(ReplicaId replica) => ImmutableArray.Create(replica.AsSpan());


    private static ReplicaId Replica(byte id)
    {
        Span<byte> buffer = stackalloc byte[ReplicaId.Size];
        buffer[0] = id;

        return ReplicaId.FromSpan(buffer);
    }


    /// <summary>Returns a null GCounter for the equality vector.</summary>
    private static GCounter? NullCounter() => null;
}
