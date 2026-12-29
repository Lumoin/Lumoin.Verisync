using Lumoin.Verisync.Core;
using Microsoft.Extensions.Time.Testing;
using System.Buffers;
using System.Diagnostics.CodeAnalysis;

namespace Lumoin.Verisync.Tests;

[TestClass]
internal sealed class LwwRegisterTests
{
    private static ReplicaId R1 { get; } = Replica(1);
    private static ReplicaId R2 { get; } = Replica(2);


    [TestMethod]
    public void EmptyHasNoValue()
    {
        Assert.IsFalse(LwwRegister<string>.Empty.HasValue);
        Assert.ThrowsExactly<InvalidOperationException>(() => _ = LwwRegister<string>.Empty.Value);
    }


    [TestMethod]
    public void WriteSetsValue()
    {
        LwwRegister<string> register = LwwRegister<string>.Empty.Write("a", new Timestamp(1), R1);

        Assert.IsTrue(register.HasValue);
        Assert.AreEqual("a", register.Value);
        Assert.AreEqual(new Timestamp(1), register.Timestamp);
        Assert.AreEqual(R1, register.Writer);
    }


    [TestMethod]
    public void WriteWithTimeProviderStampsFromClock()
    {
        FakeTimeProvider clock = new();
        LwwRegister<string> register = LwwRegister<string>.Empty.Write("a", R1, clock);

        Assert.AreEqual(clock.GetUtcNow().UtcTicks, register.Timestamp.UtcTicks);
    }


    [TestMethod]
    public void WriteWithTimeProviderRejectsNullClock()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() => LwwRegister<string>.Empty.Write("a", R1, null!));
    }


    [TestMethod]
    public void MergeHigherTimestampWins()
    {
        LwwRegister<string> earlier = LwwRegister<string>.Empty.Write("a", new Timestamp(1), R1);
        LwwRegister<string> later = LwwRegister<string>.Empty.Write("b", new Timestamp(2), R1);

        Assert.AreEqual("b", earlier.Merge(later).Value);
        Assert.AreEqual("b", later.Merge(earlier).Value);
    }


    [TestMethod]
    public void MergeBreaksTimestampTieByWriter()
    {
        LwwRegister<string> fromR1 = LwwRegister<string>.Empty.Write("a", new Timestamp(5), R1);
        LwwRegister<string> fromR2 = LwwRegister<string>.Empty.Write("b", new Timestamp(5), R2);

        //R2 ([2]) sorts after R1 ([1]), so its write wins.
        Assert.AreEqual("b", fromR1.Merge(fromR2).Value);
        Assert.AreEqual("b", fromR2.Merge(fromR1).Value);
    }


    [TestMethod]
    public void MergeEmptyLosesToWritten()
    {
        LwwRegister<string> written = LwwRegister<string>.Empty.Write("a", new Timestamp(1), R1);

        Assert.AreEqual("a", LwwRegister<string>.Empty.Merge(written).Value);
        Assert.AreEqual("a", written.Merge(LwwRegister<string>.Empty).Value);
    }


    [TestMethod]
    public void WriteDoesNotMutateOriginal()
    {
        LwwRegister<string> original = LwwRegister<string>.Empty;
        _ = original.Write("a", new Timestamp(1), R1);

        Assert.IsFalse(original.HasValue);
    }


    [TestMethod]
    public void EqualityHoldsForSameWrite()
    {
        LwwRegister<string> a = LwwRegister<string>.Empty.Write("a", new Timestamp(1), R1);
        LwwRegister<string> b = LwwRegister<string>.Empty.Write("a", new Timestamp(1), R1);

        Assert.AreEqual(a, b);
    }


    [TestMethod]
    public void EqualityFailsForDifferentValue()
    {
        LwwRegister<string> a = LwwRegister<string>.Empty.Write("a", new Timestamp(1), R1);
        LwwRegister<string> b = LwwRegister<string>.Empty.Write("b", new Timestamp(1), R1);

        Assert.AreNotEqual(a, b);
    }


    /// <summary>Pins that <see cref="LwwRegister{TValue}.Equals(LwwRegister{TValue}?)"/> refuses operands whose <see cref="LwwRegister{TValue}.HasValue"/> differ.</summary>
    [TestMethod]
    public void EqualsWhenHasValueDiffersReturnsFalse()
    {
        LwwRegister<string> empty = LwwRegister<string>.Empty;
        LwwRegister<string> written = LwwRegister<string>.Empty.Write("a", new Timestamp(1), R1);

        Assert.IsFalse(empty.Equals(written));
        Assert.IsFalse(written.Equals(empty));
    }


    /// <summary>Pins that <see cref="LwwRegister{TValue}.Merge"/> rejects a null operand.</summary>
    [TestMethod]
    public void MergeRejectsNullOther()
    {
        LwwRegister<string> register = LwwRegister<string>.Empty.Write("a", new Timestamp(1), R1);

        Assert.ThrowsExactly<ArgumentNullException>(() => register.Merge(null!));
    }


    /// <summary>
    /// Pins that a register holding a value hashes differently from the empty register, so the value branch of
    /// GetHashCode is taken rather than folded to the empty register's zero.
    /// </summary>
    [TestMethod]
    public void GetHashCodeWithValueDiffersFromEmpty()
    {
        Timestamp timestamp = new(7);
        LwwRegister<string> register = LwwRegister<string>.Empty.Write("a", timestamp, R1);

        Assert.AreNotEqual(LwwRegister<string>.Empty.GetHashCode(), register.GetHashCode());
    }


    /// <summary>Pins that <see cref="LwwRegister{TValue}.Equals(LwwRegister{TValue}?)"/> refuses a null operand.</summary>
    [TestMethod]
    public void EqualsWithNullOtherReturnsFalse()
    {
        LwwRegister<string> register = LwwRegister<string>.Empty.Write("a", new Timestamp(1), R1);

        Assert.IsFalse(register.Equals(NullRegister()));
    }


    /// <summary>Returns a null LwwRegister for the equality vector.</summary>
    private static LwwRegister<string>? NullRegister() => null;


    /// <summary>Pins that <see cref="LwwRegister{TValue}.Equals(LwwRegister{TValue}?)"/> requires the timestamp to match even when the writer and value already do.</summary>
    [TestMethod]
    public void EqualsWhenTimestampsDifferButWriterAndValueMatchReturnsFalse()
    {
        LwwRegister<string> earlier = LwwRegister<string>.Empty.Write("a", new Timestamp(1), R1);
        LwwRegister<string> later = LwwRegister<string>.Empty.Write("a", new Timestamp(2), R1);

        Assert.IsFalse(earlier.Equals(later));
    }


    /// <summary>
    /// Two values under one (timestamp, writer) pair are refused in both operand orders, and the same pair with
    /// equal values merges.
    /// </summary>
    [TestMethod]
    public void MergeRefusesTwoValuesUnderOnePair()
    {
        LwwRegister<string> left = LwwRegister<string>.Empty.Write("left", new Timestamp(5), R1);
        LwwRegister<string> right = LwwRegister<string>.Empty.Write("right", new Timestamp(5), R1);
        LwwRegister<string> leftAgain = LwwRegister<string>.Empty.Write("left", new Timestamp(5), R1);

        Assert.AreEqual(left, RestorableMerge.Check(left.Merge(leftAgain)));
        Assert.AreEqual(left, RestorableMerge.Check(leftAgain.Merge(left)));
        Assert.Contains("conflicting values for one (timestamp, writer) pair", Assert.ThrowsExactly<InvalidOperationException>(() => left.Merge(right)).Message);
        Assert.Contains("conflicting values for one (timestamp, writer) pair", Assert.ThrowsExactly<InvalidOperationException>(() => right.Merge(left)).Message);
    }


    /// <summary>
    /// A merge of two registers holding equal values under one (timestamp, writer) pair returns the receiver, in
    /// either operand order.
    /// </summary>
    [TestMethod]
    public void MergeOfOnePairReturnsTheReceiver()
    {
        LwwRegister<string> left = LwwRegister<string>.Empty.Write("a", new Timestamp(5), R1);
        LwwRegister<string> right = LwwRegister<string>.Empty.Write("a", new Timestamp(5), R1);

        Assert.AreSame(left, left.Merge(right));
        Assert.AreSame(right, right.Merge(left));
    }


    /// <summary>
    /// A value type without value equality compares honest copies of one write unequal, so their merge is refused,
    /// and one shared instance merges. This is the documented cost of such a type.
    /// </summary>
    [TestMethod]
    public void MergeRefusesCopiesOfAReferenceEqualityValue()
    {
        byte[] value = [1];
        LwwRegister<byte[]> original = LwwRegister<byte[]>.Empty.Write(value, new Timestamp(5), R1);
        LwwRegister<byte[]> shared = LwwRegister<byte[]>.Empty.Write(value, new Timestamp(5), R1);
        LwwRegister<byte[]> copied = LwwRegister<byte[]>.Empty.Write([1], new Timestamp(5), R1);

        Assert.AreEqual(original, original.Merge(shared));
        Assert.ThrowsExactly<InvalidOperationException>(() => original.Merge(copied));
        Assert.ThrowsExactly<InvalidOperationException>(() => copied.Merge(original));
    }


    /// <summary>
    /// A writer that writes twice inside one clock tick issues two timestamps, so a replica holding the first write
    /// and one holding the second converge on the second in both merge orders, directly and through their state.
    /// </summary>
    [TestMethod]
    public void TwoWritesInOneTickConvergeInBothMergeOrders()
    {
        FakeTimeProvider clock = new();
        long tick = clock.GetUtcNow().UtcTicks;
        LwwRegister<string> first = LwwRegister<string>.Empty.Write("first", R1, clock);
        LwwRegister<string> second = first.Write("second", R1, clock);

        Assert.AreEqual(tick, first.Timestamp.UtcTicks);
        Assert.AreEqual(tick + 1, second.Timestamp.UtcTicks);
        Assert.AreEqual(second, RestorableMerge.Check(first.Merge(second)));
        Assert.AreEqual(second, RestorableMerge.Check(second.Merge(first)));

        LwwRegister<string> restored = LwwRegister<string>.FromState(second.ToState());
        Assert.AreEqual(second, restored);
        Assert.AreEqual(second, restored.Merge(first));
        Assert.AreEqual(tick + 2, restored.Write("third", R1, clock).Timestamp.UtcTicks);
    }


    /// <summary>
    /// A writer whose value was replaced by another writer's at the same tick still takes a new timestamp, because
    /// the held pair alone does not show what the writer has issued.
    /// </summary>
    [TestMethod]
    public void AWriteAfterMergingAnotherWritersValueInTheSameTickTakesANewPair()
    {
        FakeTimeProvider clock = new();
        LwwRegister<string> first = LwwRegister<string>.Empty.Write("first", R1, clock);
        LwwRegister<string> merged = first.Merge(LwwRegister<string>.Empty.Write("other", R2, clock));
        Assert.AreEqual(R2, merged.Writer);

        LwwRegister<string> second = merged.Write("second", R1, clock);

        Assert.AreNotEqual(first.Timestamp, second.Timestamp);
        Assert.AreEqual(second, first.Merge(second));
        Assert.AreEqual(second, second.Merge(first));
        Assert.AreEqual(second, merged.Merge(second));

        //The higher writer's pair already stands above the held one at the same tick, so its reading is kept.
        Assert.AreEqual(first.Timestamp, first.Write("higher", R2, clock).Timestamp);
        Assert.ThrowsExactly<ArgumentException>(() => merged.Write("second", first.Timestamp, R1));
    }


    /// <summary>
    /// A clock reading behind the held timestamp is raised to one tick above it, and a reading ahead of it is kept.
    /// </summary>
    [TestMethod]
    public void WriteWithTimeProviderAdvancesPastTheHeldTimestamp()
    {
        FakeTimeProvider clock = new();
        long now = clock.GetUtcNow().UtcTicks;
        LwwRegister<string> ahead = LwwRegister<string>.Empty.Write("ahead", new Timestamp(now + 100), R1);
        LwwRegister<string> behind = LwwRegister<string>.Empty.Write("behind", new Timestamp(now - 100), R1);

        Assert.AreEqual(now + 101, ahead.Write("next", R1, clock).Timestamp.UtcTicks);
        Assert.AreEqual(now + 101, ahead.Write("next", R2, clock).Timestamp.UtcTicks);
        Assert.AreEqual(now, behind.Write("next", R1, clock).Timestamp.UtcTicks);
    }


    /// <summary>
    /// A supplied timestamp that does not advance the held one is refused for the writer of the held value, equal
    /// value included, and the next tick is accepted.
    /// </summary>
    [TestMethod]
    public void WriteRefusesASuppliedTimestampThatDoesNotAdvance()
    {
        LwwRegister<string> held = LwwRegister<string>.Empty.Write("held", new Timestamp(5), R1);

        ArgumentException equal = Assert.ThrowsExactly<ArgumentException>(() => held.Write("next", new Timestamp(5), R1));
        ArgumentException earlier = Assert.ThrowsExactly<ArgumentException>(() => held.Write("next", new Timestamp(4), R1));

        Assert.AreEqual("timestamp", equal.ParamName);
        Assert.AreEqual("timestamp", earlier.ParamName);
        Assert.ThrowsExactly<ArgumentException>(() => held.Write("held", new Timestamp(5), R1));
        Assert.AreEqual("next", held.Write("next", new Timestamp(6), R1).Value);
        Assert.AreEqual("next", held.Write("next", new Timestamp(5), R2).Value);
    }


    /// <summary>
    /// A write onto the last timestamp throws instead of wrapping to one that loses every merge, and a write one
    /// tick below the last takes it.
    /// </summary>
    [TestMethod]
    public void WriteWithTimeProviderThrowsWhenNoLaterTimestampExists()
    {
        FakeTimeProvider clock = new();
        LwwRegister<string> last = LwwRegister<string>.Empty.Write("last", new Timestamp(long.MaxValue), R1);
        LwwRegister<string> beforeLast = LwwRegister<string>.Empty.Write("before", new Timestamp(long.MaxValue - 1), R1);

        Assert.ThrowsExactly<OverflowException>(() => last.Write("next", R1, clock));
        Assert.AreEqual(long.MaxValue, beforeLast.Write("next", R1, clock).Timestamp.UtcTicks);
    }


    /// <summary>
    /// The timestamp advance is the peer's lead over the reference instant, whatever this register holds, and zero
    /// where the merge does not raise this register's timestamp past that instant.
    /// </summary>
    [TestMethod]
    public void TimestampAdvanceMeasuresThePeersLeadOverTheReference()
    {
        Timestamp reference = new(1000);
        LwwRegister<string> empty = LwwRegister<string>.Empty;

        Assert.AreEqual(new TimeSpan(7), empty.TimestampAdvance(At(1007), reference));
        Assert.AreEqual(new TimeSpan(7), At(1).TimestampAdvance(At(1007), reference));
        Assert.AreEqual(new TimeSpan(7), At(1006).TimestampAdvance(At(1007), reference), "The advance was measured from the held timestamp.");

        Assert.AreEqual(TimeSpan.Zero, At(1007).TimestampAdvance(At(1007), reference));
        Assert.AreEqual(TimeSpan.Zero, At(1008).TimestampAdvance(At(1007), reference));
        Assert.AreEqual(TimeSpan.Zero, At(1).TimestampAdvance(At(1000), reference));
        Assert.AreEqual(TimeSpan.Zero, At(1).TimestampAdvance(At(999), reference));
        Assert.AreEqual(TimeSpan.Zero, At(1).TimestampAdvance(empty, new Timestamp(-5)));
        Assert.AreEqual(new TimeSpan(3), empty.TimestampAdvance(At(-2), new Timestamp(-5)), "The empty register's default timestamp was read as a held one.");
        Assert.ThrowsExactly<ArgumentNullException>(() => empty.TimestampAdvance(null!, reference));
    }


    /// <summary>The distance between timestamps at the two ends of the range is reported as the largest time span, and never wraps.</summary>
    [TestMethod]
    public void TimestampAdvanceSaturatesAtTheEndsOfTheRange()
    {
        LwwRegister<string> empty = LwwRegister<string>.Empty;

        Assert.AreEqual(TimeSpan.MaxValue, empty.TimestampAdvance(At(long.MaxValue), new Timestamp(long.MinValue)));
        Assert.AreEqual(TimeSpan.MaxValue, empty.TimestampAdvance(At(long.MaxValue), new Timestamp(-1)));
        Assert.AreEqual(TimeSpan.MaxValue, empty.TimestampAdvance(At(long.MaxValue), new Timestamp(0)));
        Assert.AreEqual(new TimeSpan(long.MaxValue - 1), empty.TimestampAdvance(At(long.MaxValue), new Timestamp(1)));
        Assert.AreEqual(TimeSpan.Zero, empty.TimestampAdvance(At(long.MinValue), new Timestamp(long.MaxValue)));

        PeerProtocolException refused = Assert.ThrowsExactly<PeerProtocolException>(
            () => empty.EnsureAdvanceWithin(At(long.MaxValue), new Timestamp(long.MinValue), new TimeSpan(long.MaxValue - 1)));
        Assert.AreEqual(PeerProtocolViolation.TimestampAdvanceExceeded, refused.Violation);
        empty.EnsureAdvanceWithin(At(long.MaxValue), new Timestamp(long.MinValue), TimeSpan.MaxValue);
    }


    /// <summary>
    /// The guard accepts a peer's register at the bound and refuses one a tick past it, for an empty and a written
    /// local register alike, and accepts the refused one when the reference has moved a tick on.
    /// </summary>
    [TestMethod]
    public void TheTimestampGuardAcceptsTheBoundAndRefusesOneTickPastIt()
    {
        Timestamp reference = new(1000);
        TimeSpan bound = new(7);

        foreach(LwwRegister<string> local in new[] { LwwRegister<string>.Empty, At(1), At(1006) })
        {
            local.EnsureAdvanceWithin(At(1007), reference, bound);
            PeerProtocolException refused = Assert.ThrowsExactly<PeerProtocolException>(() => local.EnsureAdvanceWithin(At(1008), reference, bound));

            Assert.AreEqual(PeerProtocolViolation.TimestampAdvanceExceeded, refused.Violation);
            Assert.AreEqual("The peer's register advances the timestamp 8 ticks past the reference instant, above the maximum of 7.", refused.Message);
            local.EnsureAdvanceWithin(At(1008), new Timestamp(1001), bound);
        }

        //A register that already holds the timestamp loses nothing by the merge.
        At(1008).EnsureAdvanceWithin(At(1008), reference, bound);
        LwwRegister<string>.Empty.EnsureAdvanceWithin(LwwRegister<string>.Empty, reference, bound);
        Assert.ThrowsExactly<ArgumentNullException>(() => At(1).EnsureAdvanceWithin(null!, reference, bound));
    }


    /// <summary>A bound of zero or below is refused as an argument, and one tick is a bound.</summary>
    [TestMethod]
    public void TheTimestampGuardRefusesABoundThatIsNotPositive()
    {
        Timestamp reference = new(1000);
        LwwRegister<string> local = At(1);

        foreach(TimeSpan bound in new[] { TimeSpan.Zero, new TimeSpan(-1), TimeSpan.MinValue })
        {
            ArgumentOutOfRangeException thrown = Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => local.EnsureAdvanceWithin(At(2), reference, bound));

            Assert.AreEqual("maxTimestampAdvance", thrown.ParamName);
        }

        local.EnsureAdvanceWithin(At(2), reference, new TimeSpan(1));
    }


    /// <summary>
    /// The timestamp guard names the peer when the peer is null and the bound is not positive, because the peer is
    /// checked first.
    /// </summary>
    [TestMethod]
    public void TheTimestampGuardReportsANullPeerAheadOfABoundThatIsNotPositive()
    {
        ArgumentNullException thrown = Assert.ThrowsExactly<ArgumentNullException>(() => At(1).EnsureAdvanceWithin(null!, new Timestamp(1000), TimeSpan.Zero));

        Assert.AreEqual("peer", thrown.ParamName);
    }


    /// <summary>
    /// A host that checks a peer's register before each merge keeps its clock writes possible and near its clock,
    /// while the merge itself still takes any timestamp.
    /// </summary>
    [TestMethod]
    public void AGuardedMergeKeepsLocalClockWritesWithinTheBound()
    {
        FakeTimeProvider clock = new();
        Timestamp now = new(clock.GetUtcNow().UtcTicks);
        TimeSpan bound = TimeSpan.FromMinutes(1);
        LwwRegister<string> local = LwwRegister<string>.Empty.Write("local", R1, clock);
        LwwRegister<string> forged = At(long.MaxValue);
        LwwRegister<string> skewed = At(now.UtcTicks + bound.Ticks);

        Assert.ThrowsExactly<PeerProtocolException>(() => local.EnsureAdvanceWithin(forged, now, bound));
        Assert.ThrowsExactly<OverflowException>(() => local.Merge(forged).Write("next", R1, clock));

        local.EnsureAdvanceWithin(skewed, now, bound);
        Assert.AreEqual(now.UtcTicks + bound.Ticks + 1, RestorableMerge.Check(local.Merge(skewed)).Write("next", R1, clock).Timestamp.UtcTicks);
    }


    /// <summary>A register the second replica wrote at a timestamp.</summary>
    /// <param name="ticks">The timestamp's ticks.</param>
    /// <returns>The register.</returns>
    private static LwwRegister<string> At(long ticks) => LwwRegister<string>.Empty.Write("peer", new Timestamp(ticks), R2);


    /// <summary>Pins that <see cref="LwwRegister{TValue}.GetHashCode"/> is zero for the empty register.</summary>
    [TestMethod]
    public void GetHashCodeWhenEmptyIsZero()
    {
        Assert.AreEqual(0, LwwRegister<string>.Empty.GetHashCode());
    }


    private static ReplicaId Replica(byte id)
    {
        Span<byte> buffer = stackalloc byte[ReplicaId.Size];
        buffer[0] = id;

        return ReplicaId.FromSpan(buffer);
    }
}
