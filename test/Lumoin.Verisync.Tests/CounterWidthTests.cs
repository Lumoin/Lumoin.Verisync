using Lumoin.Verisync.Core;
using Lumoin.Verisync.Json;
using System.Buffers;
using System.Collections.Immutable;
using System.Globalization;
using System.Text;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// The 64-bit width of every logical counter in the CRDT layer: construction, increments, merges, comparisons,
/// and state round trips at the 32-bit boundary, one past it, and the top of the range, and the bounds that keep a
/// peer's word about a counter from being taken without measure.
/// </summary>
[TestClass]
internal sealed class CounterWidthTests
{
    /// <summary>A counter whose low 32 bits read one, so a cast to 32 bits turns it into the first event.</summary>
    private const long AliasOfOne = (1L << 32) + 1;

    /// <summary>The replica that acts locally.</summary>
    private static ReplicaId R1 { get; } = Replica(1);

    /// <summary>A second replica.</summary>
    private static ReplicaId R2 { get; } = Replica(2);

    /// <summary>A third replica.</summary>
    private static ReplicaId R3 { get; } = Replica(3);


    /// <summary>A clock holds, merges, compares, and round-trips a counter anywhere in the range.</summary>
    /// <param name="counter">The counter carried.</param>
    [TestMethod]
    [DataRow((long)int.MaxValue)]
    [DataRow(int.MaxValue + 1L)]
    [DataRow(long.MaxValue)]
    public void AClockHoldsCountersAcrossTheRange(long counter)
    {
        VectorClock clock = Clock((R1, counter));
        VectorClock below = Clock((R1, counter - 1));
        VectorClock reloaded = VectorClock.FromState(clock.ToState());

        Assert.AreEqual(counter, clock[R1]);
        Assert.AreEqual(counter, clock.LargestCounter);
        Assert.AreEqual(clock, reloaded);
        Assert.AreEqual(clock.GetHashCode(), reloaded.GetHashCode());
        Assert.AreEqual(Causality.After, clock.Compare(below));
        Assert.AreEqual(Causality.Before, below.Compare(clock));
        Assert.AreEqual(Causality.Concurrent, clock.Compare(Clock((R2, 1))));

        VectorClock merged = below.Merge(Clock((R1, counter), (R2, counter)));
        Assert.AreEqual(counter, merged[R1]);
        Assert.AreEqual(counter, merged[R2]);
    }


    /// <summary>Both increments mint past the 32-bit range and throw only at the top of the 64-bit range.</summary>
    /// <param name="counter">The largest counter held.</param>
    [TestMethod]
    [DataRow((long)int.MaxValue)]
    [DataRow(int.MaxValue + 1L)]
    [DataRow(long.MaxValue - 1)]
    public void AnIncrementContinuesPastThe32BitRange(long counter)
    {
        VectorClock clock = Clock((R1, counter), (R2, 5));

        Assert.AreEqual(counter + 1, clock.Increment(R1)[R1]);
        Assert.AreEqual(6L, clock.Increment(R2)[R2]);
        Assert.AreEqual(counter + 1, clock.IncrementPastAll(R2)[R2]);
        Assert.AreEqual(counter + 1, clock.IncrementPastAll(R3)[R3]);
    }


    /// <summary>Counters that agree in their low 32 bits stay distinct in every identity and comparison.</summary>
    [TestMethod]
    public void CountersThatAgreeInTheirLow32BitsAreDistinct()
    {
        VectorClock one = Clock((R1, 1));
        VectorClock alias = Clock((R1, AliasOfOne));
        ReconciliationDrop dropOne = new([DotStateOf(R1, 1)]);
        ReconciliationDrop dropAlias = new([DotStateOf(R1, AliasOfOne)]);

        Assert.AreNotEqual(new Dot(R1, 1), new Dot(R1, AliasOfOne));
        Assert.AreNotEqual(one, alias);
        Assert.AreEqual(Causality.After, alias.Compare(one));
        Assert.AreNotEqual(dropOne, dropAlias);
        Assert.AreEqual(dropAlias, new ReconciliationDrop([DotStateOf(R1, AliasOfOne)]));
        Assert.HasCount(2, new ReconciliationDrop([DotStateOf(R1, 1), DotStateOf(R1, AliasOfOne)]).Dots);

        //The set holds both dots, and a context that covers only the lower one does not claim the higher.
        DottedVersionVectorSet<string> both = Set(AliasOfOne, (1, "first"), (AliasOfOne, "later"));
        DottedVersionVectorSet<string> observedFirst = Set(1);
        DottedVersionVectorSet<string> merged = both.Merge(observedFirst);
        string[] expected = ["later"];
        Assert.AreEqual(2, both.Count);
        Assert.AreSequenceEqual(expected, merged.Values.ToArray());
    }


    /// <summary>The set, its observed-remove and multi-value wrappers, and their contexts work across the range.</summary>
    /// <param name="counter">The counter of the entry held.</param>
    [TestMethod]
    [DataRow((long)int.MaxValue)]
    [DataRow(int.MaxValue + 1L)]
    [DataRow(long.MaxValue - 1)]
    public void DottedSetsWorkAcrossTheRange(long counter)
    {
        DottedVersionVectorSet<string> set = Set(counter, (counter, "x"));
        DottedVersionVectorSet<string> added = set.Add(R1, "y");
        Assert.AreEqual(set, DottedVersionVectorSet<string>.FromState(set.ToState()));
        Assert.AreEqual(counter + 1, added.Context[R1]);
        Assert.Contains(counter + 1, added.ToState().Entries.Select(entry => entry.Counter));
        Assert.AreEqual(added, set.Merge(added));

        OrSet<string> elements = OrSet<string>.FromState(new OrSetState<string>(set.ToState()));
        Assert.AreEqual(counter, elements.CausalContext[R1]);
        Assert.IsTrue(elements.Add("y", R1).Contains("y"));
        Assert.AreEqual(counter + 1, elements.Add("y", R1).CausalContext[R1]);
        Assert.IsFalse(elements.Remove("x").Merge(elements).Contains("x"));

        MvRegister<string> register = MvRegister<string>.FromState(new MvRegisterState<string>(set.ToState()));
        MvRegister<string> written = register.Write("y", R1);
        string[] expected = ["y"];
        Assert.AreEqual(counter, register.CausalContext[R1]);
        Assert.AreEqual(counter + 1, written.CausalContext[R1]);
        Assert.AreSequenceEqual(expected, written.Merge(register).Values.ToArray());
    }


    /// <summary>At the top of the range every type that mints a dot throws, and leaves its receiver as it was.</summary>
    [TestMethod]
    public void MintingPastTheTopOfTheRangeThrows()
    {
        DottedVersionVectorSet<string> set = Set(long.MaxValue, (long.MaxValue, "x"));
        Rga<string> array = Rga<string>.FromState(new RgaState<string>(ClockState(R1, long.MaxValue), [], []));
        OffsetAnchoredSequence<string> offset = OffsetAt(long.MaxValue);

        Assert.ThrowsExactly<OverflowException>(() => set.Add(R1, "y"));
        Assert.ThrowsExactly<OverflowException>(() => array.InsertAtHead("y", R2));
        Assert.ThrowsExactly<OverflowException>(() => offset.InsertAtHead("y", R2));
        Assert.AreEqual(long.MaxValue, set.Context[R1]);
        Assert.AreEqual(long.MaxValue, array.CausalContext[R1]);
        Assert.AreEqual(long.MaxValue, offset.CausalContext[R1]);
    }


    /// <summary>
    /// The array mints, removes, compacts, and run-length encodes dots above 2^32, and both span kinds carry the
    /// whole counters.
    /// </summary>
    [TestMethod]
    public void TheArrayAndItsSpansWorkAboveThe32BitRange()
    {
        Rga<string> array = Rga<string>.FromState(new RgaState<string>(ClockState(R1, AliasOfOne), [], []));
        (array, Dot a) = array.InsertAtHead("a", R1);
        (array, Dot b) = array.InsertAfter(a, "b", R1);
        (array, Dot c) = array.InsertAfter(b, "c", R1);
        (array, Dot d) = array.InsertAfter(c, "d", R2);
        Rga<string> removed = array.Remove(b, R1).Remove(c, R1);

        Assert.AreEqual(new Dot(R1, AliasOfOne + 1), a);
        Assert.AreEqual(new Dot(R2, AliasOfOne + 4), d);

        RgaRunState<string> runs = removed.ToRunState();
        RgaTombstoneSpan span = Assert.ContainsSingle(runs.TombstoneSpans);
        Assert.AreEqual(AliasOfOne + 2, span.TargetFrom);
        Assert.AreEqual(AliasOfOne + 3, span.TargetTo);
        Assert.AreEqual(AliasOfOne + 4, span.RemoveFrom);
        Assert.AreEqual(removed, Rga<string>.FromRunState(runs, maxSpanDots: 2));
        Assert.AreEqual(removed, array.Merge(removed));

        //The trailing vertex is the child of a removed one, so its remove lets the whole tail drop.
        Rga<string> tail = removed.Remove(d, R2);
        Rga<string> compacted = tail.Compact(tail.CausalContext, tail.CertifiedProjection(tail.CausalContext));
        RgaRunState<string> compactedRuns = compacted.ToRunState();
        RgaTranslationSpan translation = Assert.ContainsSingle(compactedRuns.TranslationSpans);
        Assert.AreEqual(AliasOfOne + 2, translation.FromCounter);
        Assert.AreEqual(AliasOfOne + 3, translation.ToCounter);
        Rga<string> reloaded = Rga<string>.FromRunState(compactedRuns, maxSpanDots: 2);
        Assert.AreEqual(compacted, reloaded);
        Assert.AreEqual(Translated.Nearest(a), reloaded.TranslateAnchor(c));
    }


    /// <summary>The offset-anchored sequence mints, removes, compacts, and reloads dots above 2^32.</summary>
    [TestMethod]
    public void TheOffsetSequenceWorksAboveThe32BitRange()
    {
        (OffsetAnchoredSequence<string> sequence, OffsetAddress kept) = OffsetAt(AliasOfOne).InsertAtHead("kept", R1);
        (sequence, OffsetAddress dropped) = sequence.InsertAfter(kept, "dropped", R2);
        sequence = sequence.Remove(dropped, R1);

        Assert.AreEqual(new Dot(R1, AliasOfOne + 1), kept.Anchor.LiveId);
        Assert.AreEqual(new Dot(R2, AliasOfOne + 2), dropped.Anchor.LiveId);
        Assert.AreEqual(AliasOfOne + 2, sequence.CausalContext[R1]);
        Assert.AreEqual(sequence, OffsetAnchoredSequence<string>.FromState(sequence.ToState()));

        OffsetAnchoredSequence<string> compacted = sequence.Compact(sequence.CausalContext, sequence.CertifiedProjection(sequence.CausalContext));
        string[] expected = ["kept", "base"];
        Assert.AreSequenceEqual(expected, compacted.Values.ToArray());
        Assert.AreEqual(compacted, OffsetAnchoredSequence<string>.FromState(compacted.ToState()));
        Assert.IsNotNull(compacted.TranslateAnchor(dropped));
    }


    /// <summary>The digest comparison and the stability minimum read whole counters.</summary>
    [TestMethod]
    public void DigestsAndTheStabilityFrontierReadWholeCounters()
    {
        GossipDigest ahead = new(R1, Clock((R1, long.MaxValue), (R2, AliasOfOne)));
        GossipDigest behind = new(R2, Clock((R1, AliasOfOne), (R2, AliasOfOne + 1)));

        Assert.IsTrue(new GossipDigest(R3, Clock((R1, 2))).IsBehind(behind));
        Assert.AreEqual(Clock((R1, AliasOfOne), (R2, AliasOfOne)), StabilityFrontier.Compute([ahead, behind]));
    }


    /// <summary>The causal context and the drop frames carry the full range as bare numbers and refuse everything outside it.</summary>
    [TestMethod]
    public void TheReconciliationFramesCarryTheFullRange()
    {
        //The number is replaced in the encoded frame, so every row differs from a valid frame in that number alone.
        const long placeholder = 1234567;
        SerializeMessageDelegate<ReconciliationEnvelope<string>> serialize = ReconciliationJson.CreateEnvelopeSerializer<string>((writer, value) => writer.WriteStringValue(value));
        DeserializeMessageDelegate<ReconciliationEnvelope<string>> deserialize = ReconciliationJson.CreateEnvelopeDeserializer<string>(ReconciliationSessionProbe.Contract, element => element.GetString()!);
        string context = Encode(ReconciliationEnvelope<string>.ForContext(new ReconciliationContext(ClockState(R1, placeholder))));
        string drop = Encode(ReconciliationEnvelope<string>.ForDrop(new ReconciliationDrop([DotStateOf(R1, placeholder)])));

        foreach(long counter in new[] { 1L, int.MaxValue, int.MaxValue + 1L, long.MaxValue })
        {
            string number = counter.ToString(CultureInfo.InvariantCulture);
            Assert.AreEqual(counter, Decode(context, number).Context!.Clock.Entries[0].Count);
            Assert.AreEqual(counter, Decode(drop, number).Drop!.Dots[0].Counter);
            Assert.AreEqual(With(context, number), Encode(ReconciliationEnvelope<string>.ForContext(new ReconciliationContext(ClockState(R1, counter)))));
            Assert.AreEqual(With(drop, number), Encode(ReconciliationEnvelope<string>.ForDrop(new ReconciliationDrop([DotStateOf(R1, counter)]))));
        }

        Assert.AreEqual(0L, Decode(context, "0").Context!.Clock.Entries[0].Count);
        Assert.AreEqual("A context entry count cannot be negative, got -1.", Refusal(context, "-1"));
        Assert.EndsWith("must be a 64-bit integer.", Refusal(context, "9223372036854775808"));
        Assert.EndsWith("must be a 64-bit integer.", Refusal(context, "4294967297.5"));
        Assert.EndsWith("must be a 64-bit integer.", Refusal(context, "\"1\""));
        Assert.EndsWith("must be a 64-bit integer.", Refusal(drop, "9223372036854775808"));
        Assert.EndsWith("must be a 64-bit integer.", Refusal(drop, "4294967297.5"));
        Assert.IsNotNull(Refusal(drop, "0"));
        Assert.IsNotNull(Refusal(drop, "-1"));

        string Encode(ReconciliationEnvelope<string> envelope)
        {
            ArrayBufferWriter<byte> buffer = new();
            serialize(envelope, buffer);

            return Encoding.UTF8.GetString(buffer.WrittenSpan);
        }

        ReconciliationEnvelope<string> Decode(string json, string number)
        {
            return deserialize(new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(With(json, number))));
        }

        string Refusal(string json, string number)
        {
            return Assert.ThrowsExactly<MessageDeserializationException>(() => Decode(json, number)).InnerException!.Message;
        }

        static string With(string json, string number)
        {
            return json.Replace(placeholder.ToString(CultureInfo.InvariantCulture), number, StringComparison.Ordinal);
        }
    }


    /// <summary>The two measures differ where a replica the clock does not know has minted past every other.</summary>
    [TestMethod]
    public void TheAdvanceMeasuresReadTheEntryAndTheMaximum()
    {
        VectorClock local = Clock((R1, 100), (R2, 40));

        Assert.AreEqual(0L, VectorClock.Empty.LargestCounter);
        Assert.AreEqual(100L, local.LargestCounter);

        //A first event minted past all of 100 raises that replica's entry by 101 and the maximum by one.
        VectorClock joined = local.IncrementPastAll(R3);
        Assert.AreEqual(101L, local.EntryAdvance(joined));
        Assert.AreEqual(1L, local.CounterAdvance(joined));

        //A dominated clock advances nothing, and an entry behind the maximum moves only its own measure.
        Assert.AreEqual(0L, joined.EntryAdvance(local));
        Assert.AreEqual(0L, joined.CounterAdvance(local));
        Assert.AreEqual(30L, local.EntryAdvance(Clock((R2, 70))));
        Assert.AreEqual(0L, local.CounterAdvance(Clock((R2, 70))));
        Assert.AreEqual(long.MaxValue, VectorClock.Empty.EntryAdvance(Clock((R1, long.MaxValue))));
        Assert.AreEqual(long.MaxValue, VectorClock.Empty.CounterAdvance(Clock((R1, long.MaxValue))));
        Assert.ThrowsExactly<ArgumentNullException>(() => local.EntryAdvance(null!));
        Assert.ThrowsExactly<ArgumentNullException>(() => local.CounterAdvance(null!));
    }


    /// <summary>The guard accepts a clock exactly at the bound and refuses the next one, for known and unknown replicas alike.</summary>
    [TestMethod]
    public void TheAdvanceGuardAcceptsTheBoundAndRefusesOnePastIt()
    {
        VectorClock local = Clock((R1, 100), (R2, 40));

        foreach(ReplicaId replica in new[] { R1, R2, R3 })
        {
            local.EnsureAdvanceWithin(Clock((replica, 107)), 7);
            PeerProtocolException refused = Assert.ThrowsExactly<PeerProtocolException>(() => local.EnsureAdvanceWithin(Clock((replica, 108)), 7));

            Assert.AreEqual(PeerProtocolViolation.CounterAdvanceExceeded, refused.Violation);
            Assert.AreEqual("The peer's clock advances the largest counter by 8, above the maximum of 7.", refused.Message);
        }

        Assert.ThrowsExactly<PeerProtocolException>(() => local.EnsureAdvanceWithin(Clock((R3, long.MaxValue)), int.MaxValue));
        VectorClock.Empty.EnsureAdvanceWithin(Clock((R3, long.MaxValue)), long.MaxValue);
        local.EnsureAdvanceWithin(VectorClock.Empty, 1);
        Assert.AreEqual("maxCounterAdvance", Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => local.EnsureAdvanceWithin(local, 0)).ParamName);
        Assert.ThrowsExactly<ArgumentNullException>(() => local.EnsureAdvanceWithin(null!, 1));
    }


    /// <summary>Clocks at the edge of the bound need the stated number of accepted merges to spend a counter range.</summary>
    [TestMethod]
    public void AcceptedClocksAdvanceTheMaximumByAtMostTheBoundEach()
    {
        const long bound = 1L << 60;
        VectorClock local = Clock((R1, 1));

        //The range from one holds seven whole steps of 2^60 below 2^63 - 1.
        for(int accepted = 1; accepted <= 7; accepted++)
        {
            VectorClock hostile = Clock((R3, local.LargestCounter + bound));
            local.EnsureAdvanceWithin(hostile, bound);
            local = local.Merge(hostile);

            Assert.AreEqual(1 + accepted * bound, local.LargestCounter);
        }

        Assert.IsLessThan(bound, long.MaxValue - local.LargestCounter);
        Assert.AreEqual(local.LargestCounter + 1, local.IncrementPastAll(R1)[R1]);
    }


    /// <summary>
    /// The spans of a run state expand up to the limit the host names, both kinds counted together, and one dot
    /// more is refused.
    /// </summary>
    [TestMethod]
    public void RunStateSpansAreRefusedPastTheHostsLimit()
    {
        VectorClockState context = new([Entry(R1, 1), Entry(R2, 10), Entry(R3, 10)]);
        RgaRunState<string> state = new(
            context,
            [new RgaRunEntry<string>(DotStateOf(R1, 1), null, ["a"])],
            [new RgaTombstoneSpan(Bytes(R2), 1, 3, Bytes(R3), 1)],
            [],
            [],
            [new RgaTranslationSpan(Bytes(R2), 5, 6, DotStateOf(R1, 1))]);

        Rga<string> loaded = Rga<string>.FromRunState(state, maxSpanDots: 5);
        ArgumentException refused = Assert.ThrowsExactly<ArgumentException>(() => Rga<string>.FromRunState(state, maxSpanDots: 4));

        Assert.AreEqual(Translated.Nearest(new Dot(R1, 1)), loaded.TranslateAnchor(new Dot(R2, 6)));
        Assert.Contains("cover more than the maximum of 4 dots", refused.Message);
        Assert.AreEqual("maxSpanDots", Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => Rga<string>.FromRunState(state, maxSpanDots: -1)).ParamName);
    }


    /// <summary>A span that declares the whole counter range is refused by its size, whatever limit the host names.</summary>
    [TestMethod]
    public void ASpanOverTheWholeRangeIsRefusedUnexpanded()
    {
        VectorClockState context = new([Entry(R1, 1), Entry(R2, long.MaxValue), Entry(R3, long.MaxValue)]);
        RgaRunEntry<string> run = new(DotStateOf(R1, 1), null, ["a"]);
        RgaTombstoneSpan tombstones = new(Bytes(R2), 1, long.MaxValue, Bytes(R3), 1);
        RgaTranslationSpan translations = new(Bytes(R2), 1, long.MaxValue, DotStateOf(R1, 1));

        ArgumentException tombstonesRefused = Assert.ThrowsExactly<ArgumentException>(() => Rga<string>.FromRunState(new RgaRunState<string>(context, [run], [tombstones], [], [], []), int.MaxValue));
        ArgumentException translationsRefused = Assert.ThrowsExactly<ArgumentException>(() => Rga<string>.FromRunState(new RgaRunState<string>(context, [run], [], [], [], [translations]), int.MaxValue));

        Assert.Contains("cover more than the maximum of 2147483647 dots", tombstonesRefused.Message);
        Assert.Contains("cover more than the maximum of 2147483647 dots", translationsRefused.Message);
    }


    /// <summary>An offset sequence over a one-element base whose context names one replica at a counter.</summary>
    private static OffsetAnchoredSequence<string> OffsetAt(long counter)
    {
        return OffsetAnchoredSequence<string>.FromState(new OffsetAnchoredSequenceState<string>(["base"], new VectorClockState([]), 0, [], ClockState(R1, counter), [], [], [], []));
    }


    /// <summary>A dotted set whose context holds the first replica at a counter and whose entries are that replica's.</summary>
    private static DottedVersionVectorSet<string> Set(long context, params (long Counter, string Value)[] entries)
    {
        return DottedVersionVectorSet<string>.FromState(new DottedVersionVectorSetState<string>(
            ClockState(R1, context),
            [.. entries.Select(entry => new DottedEntry<string>(Bytes(R1), entry.Counter, entry.Value))]));
    }


    /// <summary>A clock with the given entries.</summary>
    private static VectorClock Clock(params (ReplicaId Replica, long Counter)[] entries)
    {
        return VectorClock.FromState(new VectorClockState([.. entries.Select(entry => Entry(entry.Replica, entry.Counter))]));
    }


    /// <summary>A clock state with one entry.</summary>
    private static VectorClockState ClockState(ReplicaId replica, long counter) => new([Entry(replica, counter)]);


    /// <summary>A clock entry.</summary>
    private static ReplicaCounterEntry Entry(ReplicaId replica, long counter) => new(Bytes(replica), counter);


    /// <summary>A serialized dot.</summary>
    private static DotState DotStateOf(ReplicaId replica, long counter) => new(Bytes(replica), counter);


    /// <summary>A replica's bytes.</summary>
    private static ImmutableArray<byte> Bytes(ReplicaId replica) => ImmutableArray.Create(replica.AsSpan());


    /// <summary>A replica id whose first byte is the seed.</summary>
    private static ReplicaId Replica(byte id)
    {
        Span<byte> buffer = stackalloc byte[ReplicaId.Size];
        buffer[0] = id;

        return ReplicaId.FromSpan(buffer);
    }
}
