using Lumoin.Verisync.Core;
using Lumoin.Verisync.Json;
using System.Buffers;
using System.Collections.Immutable;
using System.Text.Json;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// Deterministic, hand-built coverage of <see cref="OffsetAnchoredSequence{TValue}"/> state round-trips:
/// fresh, edited, compacted, pending-removed, legacy, and ghost-witness generations; the deterministic
/// ordering of <c>ToState</c>; and every fail-closed guard <c>FromState</c> raises against state no honest
/// history produces — one DISTINCT discriminating case per validation clause, each crafted so no earlier
/// guard masks the one under test. Valid state records are obtained from real sequences and then mutated
/// one field at a time with <c>with</c> expressions. The base generation ordinal is genesis exactly when
/// the base frontier is empty, so a compacted fixture carries generation 1 and a genesis fixture carries 0.
/// </summary>
/// <remarks>
/// <c>ToState</c> determinism is asserted over the canonical serialized bytes rather than raw record
/// equality: the state record's <see cref="ImmutableArray{T}"/> members compare by backing-array reference,
/// not content, so two records built from separate <c>ToState</c> calls are never reference-equal even when
/// their ordering is identical — the deterministic byte encoding is the property under test.
/// </remarks>
[TestClass]
internal sealed class OffsetAnchoredSequenceStateTests
{
    private static ReplicaId R1 { get; } = Replica(1);
    private static ReplicaId R2 { get; } = Replica(2);
    private static ReplicaId R3 { get; } = Replica(3);

    /// <summary>
    /// Reused so the byte arrays behind the DotState records keep reference identity (DotState compares by
    /// reference), and to satisfy CA1861 by hoisting the base array.
    /// </summary>
    private static ImmutableArray<int> BaseValues { get; } = [10, 20, 30];

    private static ImmutableArray<byte> R1Bytes { get; } = ImmutableArray.Create(R1.AsSpan());

    private static ImmutableArray<byte> R2Bytes { get; } = ImmutableArray.Create(R2.AsSpan());

    private static ImmutableArray<byte> R3Bytes { get; } = ImmutableArray.Create(R3.AsSpan());


    [TestMethod]
    public void FreshGenerationRoundTripsThroughState()
    {
        OffsetAnchoredSequence<int> sequence = OffsetAnchoredSequence<int>.WithBase(BaseValues);

        OffsetAnchoredSequence<int> back = OffsetAnchoredSequence<int>.FromState(sequence.ToState());

        Assert.AreEqual(sequence, back);
    }


    [TestMethod]
    public void EmptyGenerationRoundTripsThroughState()
    {
        OffsetAnchoredSequence<int> back = OffsetAnchoredSequence<int>.FromState(OffsetAnchoredSequence<int>.Empty.ToState());

        Assert.AreEqual(OffsetAnchoredSequence<int>.Empty, back);
    }


    /// <summary>
    /// An edited generation — head, base, and live-anchored inserts plus a dotted base removal and a dotted
    /// live removal — survives the round-trip exactly.
    /// </summary>
    [TestMethod]
    public void EditedGenerationRoundTripsThroughState()
    {
        OffsetAnchoredSequence<int> sequence = Edited();

        OffsetAnchoredSequence<int> back = OffsetAnchoredSequence<int>.FromState(sequence.ToState());

        Assert.AreEqual(sequence, back);
    }


    /// <summary>
    /// A compacted generation carrying both translation maps (dropped-dot anchors and anchor-typed rebased base
    /// offsets) plus the stamped generation identity round-trips with its servability intact.
    /// </summary>
    [TestMethod]
    public void CompactedGenerationWithBothMapsRoundTripsThroughState()
    {
        OffsetAnchoredSequence<int> compacted = CompactedWithBothMaps();

        OffsetAnchoredSequence<int> back = OffsetAnchoredSequence<int>.FromState(compacted.ToState());

        Assert.AreEqual(compacted, back);

        //The maps survived: a previous-generation base address still translates through the map arm.
        Assert.IsNotNull(back.TranslateAnchor(new OffsetAddress(OffsetAnchor.AtBase(1), 0)));
    }


    /// <summary>
    /// A pending-removed conversion — an uncertified-removed vertex materialized into the base with its
    /// remove-dot keyed to the new offset — round-trips, stays hidden, and keeps its marking.
    /// </summary>
    [TestMethod]
    public void APendingRemovedGenerationRoundTripsThroughState()
    {
        OffsetAnchoredSequence<int> pending = PendingRemoved();

        OffsetAnchoredSequence<int> back = OffsetAnchoredSequence<int>.FromState(pending.ToState());

        Assert.AreEqual(pending, back);
        Assert.AreSequenceEqual(BaseValues.ToArray(), back.Values.ToArray());

        OffsetBaseRemovalEntry marking = back.ToState().RemovedBaseOffsets[0];
        Assert.AreEqual(1, marking.Offset);
        Assert.HasCount(1, marking.RemoveDots);
    }


    /// <summary>
    /// Gate 9: legacy (empty remove-dot set) removals on BOTH axes round-trip, stay hidden, and are
    /// retained forever — a compaction converts the legacy tombstone pending-removed with its EMPTY set and
    /// keeps the legacy base slot, because an empty set can never be certified.
    /// </summary>
    [TestMethod]
    public void ALegacyStateRoundTripsAndIsRetainedForever()
    {
        OffsetAnchoredSequence<int> sequence = OffsetAnchoredSequence<int>.WithBase(BaseValues);
        (sequence, OffsetAddress x) = sequence.InsertAfter(new OffsetAddress(OffsetAnchor.AtBase(0), 0), 50, R1);
        OffsetAnchoredSequenceState<int> legacy = sequence.ToState() with
        {
            Tombstones = [new OffsetTombstoneEntry(new DotState(R1Bytes, 1), [])],
            RemovedBaseOffsets = [new OffsetBaseRemovalEntry(2, [])]
        };

        OffsetAnchoredSequence<int> back = OffsetAnchoredSequence<int>.FromState(legacy);
        int[] hidden = [10, 20];
        Assert.AreSequenceEqual(hidden, back.Values.ToArray());
        Assert.AreEqual(back, OffsetAnchoredSequence<int>.FromState(back.ToState()));
        Assert.AreEqual(Translated.Exact(x), back.TranslateAnchor(x));

        //The state's own context certifies every dot it covers, yet neither legacy removal is
        //reclaimable: the tombstone converts pending-removed carrying its empty set, the slot stays.
        VectorClock frontier = back.CausalContext;
        OffsetAnchoredSequence<int> compacted = back.Compact(frontier, back.CertifiedProjection(frontier));
        Assert.AreSequenceEqual(hidden, compacted.Values.ToArray());
        ImmutableArray<OffsetBaseRemovalEntry> markings = compacted.ToState().RemovedBaseOffsets;
        Assert.HasCount(2, markings);
        Assert.AreEqual(1, markings[0].Offset);
        Assert.IsEmpty(markings[0].RemoveDots);
        Assert.AreEqual(3, markings[1].Offset);
        Assert.IsEmpty(markings[1].RemoveDots);
    }


    /// <summary>
    /// The legal half of the W-shape rule: a ghost re-entered by merge sits live WITH its tombstone while the
    /// witness entry remains — that state round-trips; only the untombstoned form is rejected.
    /// </summary>
    [TestMethod]
    public void AGhostWitnessShapeRoundTripsThroughState()
    {
        OffsetAnchoredSequence<int> merged = GhostWitnessMerge();

        OffsetAnchoredSequence<int> back = OffsetAnchoredSequence<int>.FromState(merged.ToState());

        Assert.AreEqual(merged, back);
    }


    /// <summary>
    /// ToState twice on the same instance yields the same canonical encoding, so its ordering is deterministic.
    /// </summary>
    [TestMethod]
    public void ToStateIsDeterministicForTheSameInstance()
    {
        OffsetAnchoredSequence<int> sequence = Edited();

        Assert.AreSequenceEqual(Encode(sequence.ToState()), Encode(sequence.ToState()));
    }


    /// <summary>
    /// Two sequences built by different merge orders carry equal state: each ToState reconstructs to the same
    /// sequence, so ToState does not depend on insertion history.
    /// </summary>
    /// <remarks>
    /// The states are compared by reconstruction rather than by record equality because DotState compares its
    /// replica bytes by reference, and the ordered-section comparison is exercised by the same-instance
    /// determinism test above.
    /// </remarks>
    [TestMethod]
    public void MergeCommutativityPairYieldsEqualStates()
    {
        OffsetAnchoredSequence<int> shared = OffsetAnchoredSequence<int>.WithBase(BaseValues);
        (OffsetAnchoredSequence<int> byFirst, _) = shared.InsertAfter(new OffsetAddress(OffsetAnchor.AtBase(0), 0), 100, R1);
        (OffsetAnchoredSequence<int> bySecond, _) = shared.InsertAfter(new OffsetAddress(OffsetAnchor.AtBase(0), 0), 200, R2);

        OffsetAnchoredSequence<int> oneWay = byFirst.Merge(bySecond);
        OffsetAnchoredSequence<int> otherWay = bySecond.Merge(byFirst);

        Assert.AreEqual(oneWay, otherWay);
        Assert.AreEqual(
            OffsetAnchoredSequence<int>.FromState(oneWay.ToState()),
            OffsetAnchoredSequence<int>.FromState(otherWay.ToState()));
    }


    [TestMethod]
    public void FromStateRejectsNull()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() => OffsetAnchoredSequence<int>.FromState(null!));
    }


    [TestMethod]
    public void FromStateRejectsARemovedOffsetOutsideTheBase()
    {
        //The remove-dot is covered, positive, and collision-free, so only the range guard can fire.
        OffsetAnchoredSequenceState<int> state = Edited().ToState() with
        {
            RemovedBaseOffsets = [new OffsetBaseRemovalEntry(BaseValues.Length, [new DotState(R2Bytes, 1)])]
        };

        Assert.ThrowsExactly<ArgumentException>(() => OffsetAnchoredSequence<int>.FromState(state));
    }


    [TestMethod]
    public void FromStateRejectsADuplicatedRemovedOffset()
    {
        //Two distinct, covered, collision-free remove-dots on one offset key only the duplicate guard.
        OffsetAnchoredSequenceState<int> state = Edited().ToState() with
        {
            RemovedBaseOffsets =
            [
                new OffsetBaseRemovalEntry(1, [new DotState(R2Bytes, 1)]),
                new OffsetBaseRemovalEntry(1, [new DotState(R1Bytes, 2)])
            ]
        };

        Assert.ThrowsExactly<ArgumentException>(() => OffsetAnchoredSequence<int>.FromState(state));
    }


    [TestMethod]
    public void FromStateRejectsADuplicateVertexId()
    {
        OffsetAnchoredSequenceState<int> valid = Edited().ToState();
        OffsetVertexEntry<int> first = valid.Vertices[0];
        OffsetAnchoredSequenceState<int> state = valid with { Vertices = [first, first] };

        Assert.ThrowsExactly<ArgumentException>(() => OffsetAnchoredSequence<int>.FromState(state));
    }


    [TestMethod]
    public void FromStateRejectsAVertexAnchorThatViolatesTheCanonicalShape()
    {
        OffsetAnchoredSequenceState<int> valid = Edited().ToState();
        OffsetVertexEntry<int> entry = valid.Vertices[0];

        //A non-null LiveId with BaseOffset != -1 is a shape no honest anchor takes.
        OffsetVertexEntry<int> malformed = entry with { Anchor = new OffsetAnchorState(0, new DotState(R1Bytes, 1)) };
        OffsetAnchoredSequenceState<int> state = valid with { Vertices = [malformed] };

        Assert.ThrowsExactly<ArgumentException>(() => OffsetAnchoredSequence<int>.FromState(state));
    }


    [TestMethod]
    public void FromStateRejectsABaseAnchorAtOrBeyondTheBase()
    {
        OffsetAnchoredSequenceState<int> valid = Edited().ToState();
        OffsetVertexEntry<int> entry = valid.Vertices[0];

        OffsetVertexEntry<int> outOfRange = entry with { Anchor = new OffsetAnchorState(BaseValues.Length, null) };
        OffsetAnchoredSequenceState<int> state = valid with { Vertices = [outOfRange] };

        Assert.ThrowsExactly<ArgumentException>(() => OffsetAnchoredSequence<int>.FromState(state));
    }


    /// <summary>
    /// Of several vertices anchored beyond the base, the refusal names the offset of the one the state lists first.
    /// </summary>
    [TestMethod]
    public void FromStateNamesTheFirstListedBaseAnchorBeyondTheBase()
    {
        OffsetVertexEntry<int> first = new(new DotState(R1Bytes, 1), new OffsetAnchorState(BaseValues.Length + 4, null), 1);
        OffsetVertexEntry<int> second = new(new DotState(R1Bytes, 2), new OffsetAnchorState(BaseValues.Length + 6, null), 2);
        OffsetAnchoredSequenceState<int> state = Edited().ToState() with { Vertices = [first, second] };

        ArgumentException refusal = Assert.ThrowsExactly<ArgumentException>(() => OffsetAnchoredSequence<int>.FromState(state));

        Assert.Contains($"A base anchor offset {BaseValues.Length + 4} is at or beyond the base", refusal.Message);
    }


    [TestMethod]
    public void FromStateRejectsALiveAnchorNamingANonVertexDot()
    {
        OffsetAnchoredSequenceState<int> valid = Edited().ToState();
        OffsetVertexEntry<int> entry = valid.Vertices[0];

        OffsetVertexEntry<int> dangling = entry with { Anchor = new OffsetAnchorState(-1, new DotState(R1Bytes, 999)) };
        OffsetAnchoredSequenceState<int> state = valid with { Vertices = [dangling] };

        Assert.ThrowsExactly<ArgumentException>(() => OffsetAnchoredSequence<int>.FromState(state));
    }


    [TestMethod]
    public void FromStateRejectsATranslationTargetThatViolatesTheCanonicalShape()
    {
        OffsetAnchoredSequenceState<int> valid = CompactedWithBothMaps().ToState();
        OffsetTranslationEntry entry = valid.CompactedDotAnchors[0];

        OffsetTranslationEntry malformed = entry with { Target = new OffsetAnchorState(0, new DotState(R1Bytes, 1)) };
        OffsetAnchoredSequenceState<int> state = valid with { CompactedDotAnchors = [malformed] };

        Assert.ThrowsExactly<ArgumentException>(() => OffsetAnchoredSequence<int>.FromState(state));
    }


    [TestMethod]
    public void FromStateRejectsACycleInTheLiveAnchorGraph()
    {
        OffsetAnchoredSequenceState<int> valid = Edited().ToState();

        //Two vertices each anchored at the other through AtLive links: the anchor walk never reaches a
        //head or base anchor. Both dots are context-covered so the coverage guard cannot mask the cycle.
        DotState idLeft = new(R1Bytes, 2);
        DotState idRight = new(R2Bytes, 1);
        OffsetVertexEntry<int> left = new(idLeft, new OffsetAnchorState(-1, idRight), 1);
        OffsetVertexEntry<int> right = new(idRight, new OffsetAnchorState(-1, idLeft), 2);
        OffsetAnchoredSequenceState<int> state = valid with { Vertices = [left, right] };

        Assert.ThrowsExactly<ArgumentException>(() => OffsetAnchoredSequence<int>.FromState(state));
    }


    /// <summary>
    /// Restoring a chain that arrives head first allocates no more than restoring as many vertices that are all
    /// anchored at one, so the check of the live anchors holds no path to the head for a vertex whose anchor has
    /// already been checked.
    /// </summary>
    /// <remarks>
    /// The two states differ only in which vertex each anchor names, so everything else restoring allocates is
    /// the same for both. A set that held the path would take at least a reference for each vertex, and the bound
    /// is one byte for each. The smallest of several readings is compared, because an allocation unrelated to the
    /// walk can only add to a reading. The walk visits the vertices in the order the state lists them, so a state
    /// listed head first holds no path.
    /// </remarks>
    [TestMethod]
    public void RestoringAHeadFirstChainOfLiveAnchorsHoldsNoPathToTheHead()
    {
        const int count = 1024;
        OffsetAnchoredSequenceState<int> chain = StateOf(isChain: true);
        OffsetAnchoredSequenceState<int> star = StateOf(isChain: false);

        long chainBytes = long.MaxValue;
        long starBytes = long.MaxValue;
        for(int reading = 0; reading < 5; reading++)
        {
            chainBytes = Math.Min(chainBytes, AllocatedByRestoring(chain));
            starBytes = Math.Min(starBytes, AllocatedByRestoring(star));
        }

        Assert.IsLessThan(count, chainBytes - starBytes, "Restoring a chain of live anchors allocated for the path to its head.");

        static OffsetAnchoredSequenceState<int> StateOf(bool isChain)
        {
            return OffsetAnchoredSequence<int>.Empty.ToState() with
            {
                Context = ClockState((R1, count)),
                Vertices = [.. Enumerable.Range(1, count).Select(counter => new OffsetVertexEntry<int>(
                    new DotState(R1Bytes, counter),
                    counter == 1 ? new OffsetAnchorState(-1, null) : new OffsetAnchorState(-1, new DotState(R1Bytes, isChain ? counter - 1 : 1)),
                    counter))]
            };
        }

        static long AllocatedByRestoring(OffsetAnchoredSequenceState<int> state)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            OffsetAnchoredSequence<int> restored = OffsetAnchoredSequence<int>.FromState(state);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.HasCount(count, restored.Values);

            return allocated;
        }
    }


    [TestMethod]
    public void FromStateRejectsACompactedBaseOffsetWithNegativePrevious()
    {
        OffsetAnchoredSequenceState<int> valid = CompactedWithBothMaps().ToState();
        OffsetAnchoredSequenceState<int> state = valid with
        {
            CompactedBaseOffsets = [new OffsetBaseAnchorEntry(-1, new OffsetAnchorState(0, null), AnchorTranslationKind.Exact)]
        };

        Assert.ThrowsExactly<ArgumentException>(() => OffsetAnchoredSequence<int>.FromState(state));
    }


    [TestMethod]
    public void FromStateRejectsACompactedBaseAnchorTargetOutsideTheBase()
    {
        OffsetAnchoredSequenceState<int> valid = CompactedWithBothMaps().ToState();
        OffsetAnchoredSequenceState<int> state = valid with
        {
            CompactedBaseOffsets = [new OffsetBaseAnchorEntry(0, new OffsetAnchorState(valid.Base.Length, null), AnchorTranslationKind.Exact)]
        };

        Assert.ThrowsExactly<ArgumentException>(() => OffsetAnchoredSequence<int>.FromState(state));
    }


    [TestMethod]
    public void FromStateRejectsACompactedBaseAnchorTargetWithACanonicalShapeViolation()
    {
        OffsetAnchoredSequenceState<int> valid = CompactedWithBothMaps().ToState();
        OffsetAnchoredSequenceState<int> state = valid with
        {
            CompactedBaseOffsets = [new OffsetBaseAnchorEntry(0, new OffsetAnchorState(0, new DotState(R1Bytes, 1)), AnchorTranslationKind.Exact)]
        };

        Assert.ThrowsExactly<ArgumentException>(() => OffsetAnchoredSequence<int>.FromState(state));
    }


    [TestMethod]
    public void FromStateRejectsADuplicatedCompactedBaseOffsetPrevious()
    {
        OffsetAnchoredSequenceState<int> valid = CompactedWithBothMaps().ToState();
        OffsetAnchoredSequenceState<int> state = valid with
        {
            CompactedBaseOffsets =
            [
                new OffsetBaseAnchorEntry(3, new OffsetAnchorState(0, null), AnchorTranslationKind.Exact),
                new OffsetBaseAnchorEntry(3, new OffsetAnchorState(1, null), AnchorTranslationKind.Exact)
            ]
        };

        Assert.ThrowsExactly<ArgumentException>(() => OffsetAnchoredSequence<int>.FromState(state));
    }


    /// <summary>
    /// A base-offset translation whose target is a LIVE anchor is a forged state: honest base-offset
    /// translations point only at base positions or the head, and a live target would dangle uncomposed through
    /// a drop-only compaction (which keeps this map verbatim while the vertex may drop).
    /// </summary>
    /// <remarks>
    /// (R2,3) is a retained live vertex of the compacted fixture, so the live-target guard fires before the
    /// target-anchor validation would otherwise accept it; the base- and head-targeting twins both load fine.
    /// </remarks>
    [TestMethod]
    public void ABaseOffsetTranslationTargetingALiveAnchorFailsClosed()
    {
        OffsetAnchoredSequenceState<int> valid = CompactedWithBothMaps().ToState();

        OffsetAnchoredSequenceState<int> liveTarget = valid with
        {
            CompactedBaseOffsets = [new OffsetBaseAnchorEntry(0, new OffsetAnchorState(-1, new DotState(R2Bytes, 3)), AnchorTranslationKind.Nearest)]
        };
        Assert.ThrowsExactly<ArgumentException>(() => OffsetAnchoredSequence<int>.FromState(liveTarget));

        OffsetAnchoredSequenceState<int> baseTarget = valid with
        {
            CompactedBaseOffsets = [new OffsetBaseAnchorEntry(0, new OffsetAnchorState(0, null), AnchorTranslationKind.Nearest)]
        };
        Assert.IsNotNull(OffsetAnchoredSequence<int>.FromState(baseTarget));

        OffsetAnchoredSequenceState<int> headTarget = valid with
        {
            CompactedBaseOffsets = [new OffsetBaseAnchorEntry(0, new OffsetAnchorState(-1, null), AnchorTranslationKind.Nearest)]
        };
        Assert.IsNotNull(OffsetAnchoredSequence<int>.FromState(headTarget));
    }


    /// <summary>
    /// A consumed dot listed twice is refused. The duplicated entry is the dropped dot's: it is neither live nor
    /// tombstoned and its kind is nearest, so neither the W-shape guard nor the shared-target guard over exact
    /// entries can mask the duplicate.
    /// </summary>
    [TestMethod]
    public void FromStateRejectsADuplicatedCompactedDotAnchor()
    {
        OffsetAnchoredSequenceState<int> valid = CompactedWithBothMaps().ToState();
        OffsetTranslationEntry entry = valid.CompactedDotAnchors[1];
        Assert.AreEqual(AnchorTranslationKind.Nearest, entry.Kind);
        OffsetAnchoredSequenceState<int> state = valid with { CompactedDotAnchors = [entry, entry] };

        ArgumentException thrown = Assert.ThrowsExactly<ArgumentException>(() => OffsetAnchoredSequence<int>.FromState(state));

        Assert.Contains("consumed dot is duplicated", thrown.Message);
    }


    /// <summary>
    /// A consumed dot must be a dot compaction can have consumed: its counter is positive and the context covers
    /// it. Each refused state differs from the loadable fixture in the dropped entry's counter alone.
    /// </summary>
    /// <param name="counter">The forged counter.</param>
    /// <param name="message">The words of the rule that refuses it.</param>
    [TestMethod]
    [DataRow(0, "consumed dot counter must be positive")]
    [DataRow(3, "consumed dot is not covered by the context")]
    public void FromStateRejectsAConsumedDotNoCompactionConsumed(int counter, string message)
    {
        OffsetAnchoredSequenceState<int> valid = CompactedWithBothMaps().ToState();
        Assert.IsNotNull(OffsetAnchoredSequence<int>.FromState(valid));
        OffsetTranslationEntry forged = valid.CompactedDotAnchors[1] with { Consumed = new DotState(R1Bytes, counter) };

        ArgumentException thrown = Assert.ThrowsExactly<ArgumentException>(() => OffsetAnchoredSequence<int>.FromState(valid with { CompactedDotAnchors = [valid.CompactedDotAnchors[0], forged] }));

        Assert.Contains(message, thrown.Message);
    }


    /// <summary>
    /// An entry of either map whose kind is neither exact nor nearest is refused, so an absent distinction is
    /// never read as one of the two.
    /// </summary>
    /// <param name="kind">The undefined kind.</param>
    [TestMethod]
    [DataRow(AnchorTranslationKind.None)]
    [DataRow((AnchorTranslationKind)3)]
    public void FromStateRejectsAnUndefinedTranslationKindOnEitherMap(AnchorTranslationKind kind)
    {
        OffsetAnchoredSequenceState<int> valid = CompactedWithBothMaps().ToState();
        OffsetAnchoredSequenceState<int> dot = valid with { CompactedDotAnchors = valid.CompactedDotAnchors.SetItem(0, valid.CompactedDotAnchors[0] with { Kind = kind }) };
        OffsetAnchoredSequenceState<int> offset = valid with { CompactedBaseOffsets = valid.CompactedBaseOffsets.SetItem(0, valid.CompactedBaseOffsets[0] with { Kind = kind }) };

        Assert.Contains("either exact or nearest", Assert.ThrowsExactly<ArgumentException>(() => OffsetAnchoredSequence<int>.FromState(dot)).Message);
        Assert.Contains("either exact or nearest", Assert.ThrowsExactly<ArgumentException>(() => OffsetAnchoredSequence<int>.FromState(offset)).Message);
    }


    /// <summary>
    /// An exact entry names a base element: the head and a live anchor are refused, and each loads as a nearest
    /// position.
    /// </summary>
    /// <param name="live">Whether the target is the fixture's live vertex rather than the head.</param>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void FromStateRejectsAnExactEntryThatNamesNoBaseElement(bool live)
    {
        OffsetAnchoredSequenceState<int> valid = CompactedWithBothMaps().ToState();
        OffsetAnchorState target = new(-1, live ? new DotState(R2Bytes, 3) : null);
        OffsetTranslationEntry nearest = valid.CompactedDotAnchors[1] with { Target = target };
        OffsetTranslationEntry exact = nearest with { Kind = AnchorTranslationKind.Exact };

        Assert.IsNotNull(OffsetAnchoredSequence<int>.FromState(valid with { CompactedDotAnchors = [valid.CompactedDotAnchors[0], nearest] }));
        ArgumentException thrown = Assert.ThrowsExactly<ArgumentException>(() => OffsetAnchoredSequence<int>.FromState(valid with { CompactedDotAnchors = [valid.CompactedDotAnchors[0], exact] }));

        Assert.Contains("must target a base element", thrown.Message);
    }


    /// <summary>
    /// Two exact entries of one map cannot name one base element; a second entry there loads as nearest.
    /// </summary>
    [TestMethod]
    public void FromStateRejectsTwoExactEntriesNamingOneBaseElement()
    {
        OffsetAnchoredSequenceState<int> valid = CompactedWithBothMaps().ToState();
        OffsetTranslationEntry nearest = valid.CompactedDotAnchors[1] with { Target = valid.CompactedDotAnchors[0].Target };
        OffsetBaseAnchorEntry shared = valid.CompactedBaseOffsets[1] with { Target = valid.CompactedBaseOffsets[0].Target };

        Assert.IsNotNull(OffsetAnchoredSequence<int>.FromState(valid with { CompactedDotAnchors = [valid.CompactedDotAnchors[0], nearest] }));
        ArgumentException dot = Assert.ThrowsExactly<ArgumentException>(() => OffsetAnchoredSequence<int>.FromState(valid with { CompactedDotAnchors = [valid.CompactedDotAnchors[0], nearest with { Kind = AnchorTranslationKind.Exact }] }));
        ArgumentException offset = Assert.ThrowsExactly<ArgumentException>(() => OffsetAnchoredSequence<int>.FromState(valid with { CompactedBaseOffsets = valid.CompactedBaseOffsets.SetItem(1, shared) }));

        Assert.Contains("Two exact translation entries", dot.Message);
        Assert.Contains("Two exact translation entries", offset.Message);
    }


    /// <summary>
    /// A converted dot is no tombstone target, because the tombstone would hide nothing; a dropped dot may be one.
    /// </summary>
    [TestMethod]
    public void FromStateRejectsATombstoneForAConvertedDot()
    {
        OffsetAnchoredSequenceState<int> valid = CompactedWithBothMaps().ToState();

        Assert.IsNotNull(OffsetAnchoredSequence<int>.FromState(valid with { Tombstones = [new OffsetTombstoneEntry(valid.CompactedDotAnchors[1].Consumed, [])] }));
        ArgumentException thrown = Assert.ThrowsExactly<ArgumentException>(() => OffsetAnchoredSequence<int>.FromState(valid with { Tombstones = [new OffsetTombstoneEntry(valid.CompactedDotAnchors[0].Consumed, [])] }));

        Assert.Contains("also a tombstone target", thrown.Message);
    }


    /// <summary>
    /// W-shape rejection: a translation entry whose dropped dot is simultaneously a LIVE untombstoned vertex is
    /// a forged state.
    /// </summary>
    /// <remarks>
    /// The ghost-plus-witness shape stays legal (see the round-trip above).
    /// </remarks>
    [TestMethod]
    public void FromStateRejectsAWShapeTranslation()
    {
        OffsetAnchoredSequenceState<int> valid = CompactedWithBothMaps().ToState();

        //(R2,3) is the retained live, untombstoned vertex of the compacted fixture.
        OffsetAnchoredSequenceState<int> state = valid with
        {
            CompactedDotAnchors =
            [
                .. valid.CompactedDotAnchors,
                new OffsetTranslationEntry(new DotState(R2Bytes, 3), new OffsetAnchorState(0, null), AnchorTranslationKind.Nearest)
            ]
        };

        Assert.ThrowsExactly<ArgumentException>(() => OffsetAnchoredSequence<int>.FromState(state));
    }


    /// <summary>
    /// Invariant CC over vertex dots.
    /// </summary>
    [TestMethod]
    public void FromStateRejectsAVertexDotNotCoveredByTheContext()
    {
        OffsetAnchoredSequenceState<int> valid = Edited().ToState();
        OffsetAnchoredSequenceState<int> state = valid with
        {
            Vertices = [.. valid.Vertices, new OffsetVertexEntry<int>(new DotState(R1Bytes, 99), new OffsetAnchorState(-1, null), 77)]
        };

        Assert.ThrowsExactly<ArgumentException>(() => OffsetAnchoredSequence<int>.FromState(state));
    }


    /// <summary>
    /// Invariant CC over live remove-dots: the target is a real vertex, the dot is positive and collision-free,
    /// so only the coverage guard can fire.
    /// </summary>
    [TestMethod]
    public void FromStateRejectsALiveRemoveDotNotCoveredByTheContext()
    {
        OffsetAnchoredSequenceState<int> valid = Edited().ToState();
        OffsetAnchoredSequenceState<int> state = valid with
        {
            Tombstones = [.. valid.Tombstones, new OffsetTombstoneEntry(new DotState(R2Bytes, 2), [new DotState(R2Bytes, 99)])]
        };

        Assert.ThrowsExactly<ArgumentException>(() => OffsetAnchoredSequence<int>.FromState(state));
    }


    /// <summary>
    /// Invariant CC over base remove-dots — base removals are never exempt.
    /// </summary>
    [TestMethod]
    public void FromStateRejectsABaseRemoveDotNotCoveredByTheContext()
    {
        OffsetAnchoredSequenceState<int> valid = Edited().ToState();
        OffsetAnchoredSequenceState<int> state = valid with
        {
            RemovedBaseOffsets = [.. valid.RemovedBaseOffsets, new OffsetBaseRemovalEntry(1, [new DotState(R1Bytes, 99)])]
        };

        Assert.ThrowsExactly<ArgumentException>(() => OffsetAnchoredSequence<int>.FromState(state));
    }


    /// <summary>
    /// The coverage exemption is exactly the orphan live TARGET — its insert may not have arrived — and never
    /// the orphan's remove-dots.
    /// </summary>
    [TestMethod]
    public void AnOrphanTombstoneTargetIsExemptFromCoverageButItsRemoveDotsAreNot()
    {
        OffsetAnchoredSequenceState<int> valid = Edited().ToState();

        OffsetAnchoredSequenceState<int> accepted = valid with
        {
            Tombstones = [.. valid.Tombstones, new OffsetTombstoneEntry(new DotState(R3Bytes, 50), [new DotState(R2Bytes, 1)])]
        };
        OffsetAnchoredSequence<int> back = OffsetAnchoredSequence<int>.FromState(accepted);
        Assert.AreSequenceEqual(Edited().Values.ToArray(), back.Values.ToArray());

        OffsetAnchoredSequenceState<int> rejected = valid with
        {
            Tombstones = [.. valid.Tombstones, new OffsetTombstoneEntry(new DotState(R3Bytes, 50), [new DotState(R3Bytes, 1)])]
        };
        Assert.ThrowsExactly<ArgumentException>(() => OffsetAnchoredSequence<int>.FromState(rejected));
    }


    /// <summary>
    /// Counter positivity on both remove axes and on an orphan target: a zero counter passes the coverage
    /// comparison, so positivity is the only guard that can fire.
    /// </summary>
    [TestMethod]
    public void FromStateRejectsANonPositiveDotCounterOnEitherRemoveAxis()
    {
        OffsetAnchoredSequenceState<int> valid = Edited().ToState();

        OffsetAnchoredSequenceState<int> liveAxis = valid with
        {
            Tombstones = [.. valid.Tombstones, new OffsetTombstoneEntry(new DotState(R2Bytes, 2), [new DotState(R2Bytes, 0)])]
        };
        Assert.ThrowsExactly<ArgumentException>(() => OffsetAnchoredSequence<int>.FromState(liveAxis));

        OffsetAnchoredSequenceState<int> baseAxis = valid with
        {
            RemovedBaseOffsets = [.. valid.RemovedBaseOffsets, new OffsetBaseRemovalEntry(1, [new DotState(R1Bytes, 0)])]
        };
        Assert.ThrowsExactly<ArgumentException>(() => OffsetAnchoredSequence<int>.FromState(baseAxis));

        OffsetAnchoredSequenceState<int> orphanTarget = valid with
        {
            Tombstones = [.. valid.Tombstones, new OffsetTombstoneEntry(new DotState(R3Bytes, 0), [new DotState(R2Bytes, 1)])]
        };
        Assert.ThrowsExactly<ArgumentException>(() => OffsetAnchoredSequence<int>.FromState(orphanTarget));
    }


    /// <summary>
    /// THE cross-axis clause (§14.5): one dot pool spans both remove axes, so a remove-dot appearing as a live
    /// remove AND a base remove is rejected even though each entry is valid on its own.
    /// </summary>
    [TestMethod]
    public void FromStateRejectsARemoveDotSharedAcrossTheAxes()
    {
        OffsetAnchoredSequenceState<int> valid = Edited().ToState();
        DotState shared = new(R2Bytes, 1);
        OffsetAnchoredSequenceState<int> state = valid with
        {
            Tombstones = [.. valid.Tombstones, new OffsetTombstoneEntry(new DotState(R2Bytes, 2), [shared])],
            RemovedBaseOffsets = [.. valid.RemovedBaseOffsets, new OffsetBaseRemovalEntry(1, [shared])]
        };

        Assert.ThrowsExactly<ArgumentException>(() => OffsetAnchoredSequence<int>.FromState(state));
    }


    [TestMethod]
    public void FromStateRejectsADuplicateRemoveDotWithinATombstone()
    {
        OffsetAnchoredSequenceState<int> valid = Edited().ToState();
        OffsetAnchoredSequenceState<int> state = valid with
        {
            Tombstones = [.. valid.Tombstones, new OffsetTombstoneEntry(new DotState(R2Bytes, 2), [new DotState(R2Bytes, 1), new DotState(R2Bytes, 1)])]
        };

        Assert.ThrowsExactly<ArgumentException>(() => OffsetAnchoredSequence<int>.FromState(state));
    }


    [TestMethod]
    public void FromStateRejectsARemoveDotSharedByTwoTombstones()
    {
        OffsetAnchoredSequenceState<int> valid = Edited().ToState();
        OffsetAnchoredSequenceState<int> state = valid with
        {
            Tombstones =
            [
                new OffsetTombstoneEntry(new DotState(R1Bytes, 1), [new DotState(R2Bytes, 1)]),
                new OffsetTombstoneEntry(new DotState(R2Bytes, 2), [new DotState(R2Bytes, 1)])
            ]
        };

        Assert.ThrowsExactly<ArgumentException>(() => OffsetAnchoredSequence<int>.FromState(state));
    }


    [TestMethod]
    public void FromStateRejectsADuplicateRemoveDotWithinABaseRemoval()
    {
        OffsetAnchoredSequenceState<int> valid = Edited().ToState();
        OffsetAnchoredSequenceState<int> state = valid with
        {
            RemovedBaseOffsets = [new OffsetBaseRemovalEntry(1, [new DotState(R2Bytes, 1), new DotState(R2Bytes, 1)])]
        };

        Assert.ThrowsExactly<ArgumentException>(() => OffsetAnchoredSequence<int>.FromState(state));
    }


    /// <summary>
    /// Remove-dot and vertex-id disjointness, live axis: (R2,2) is a vertex id of the fixture.
    /// </summary>
    [TestMethod]
    public void FromStateRejectsARemoveDotEqualToAVertexId()
    {
        OffsetAnchoredSequenceState<int> valid = Edited().ToState();
        OffsetAnchoredSequenceState<int> state = valid with
        {
            Tombstones = [.. valid.Tombstones, new OffsetTombstoneEntry(new DotState(R1Bytes, 1), [new DotState(R2Bytes, 2)])]
        };

        Assert.ThrowsExactly<ArgumentException>(() => OffsetAnchoredSequence<int>.FromState(state));
    }


    /// <summary>
    /// Remove-dot and vertex-id disjointness crosses the axes too: a base remove-dot aliasing a vertex id would
    /// let an honest live certification reclaim an unremoved base slot.
    /// </summary>
    [TestMethod]
    public void FromStateRejectsABaseRemoveDotEqualToAVertexId()
    {
        OffsetAnchoredSequenceState<int> valid = Edited().ToState();
        OffsetAnchoredSequenceState<int> state = valid with
        {
            RemovedBaseOffsets = [.. valid.RemovedBaseOffsets, new OffsetBaseRemovalEntry(1, [new DotState(R1Bytes, 1)])]
        };

        Assert.ThrowsExactly<ArgumentException>(() => OffsetAnchoredSequence<int>.FromState(state));
    }


    /// <summary>
    /// An absent array is not the same statement as an explicitly empty one: every default ImmutableArray,
    /// including a per-entry RemoveDots, fails closed.
    /// </summary>
    [TestMethod]
    public void FromStateFailsClosedOnDefaultArrays()
    {
        OffsetAnchoredSequenceState<int> valid = Edited().ToState();

        Assert.ThrowsExactly<ArgumentException>(() => OffsetAnchoredSequence<int>.FromState(valid with { Base = default }));
        Assert.ThrowsExactly<ArgumentException>(() => OffsetAnchoredSequence<int>.FromState(valid with { Vertices = default }));
        Assert.ThrowsExactly<ArgumentException>(() => OffsetAnchoredSequence<int>.FromState(valid with { Tombstones = default }));
        Assert.ThrowsExactly<ArgumentException>(() => OffsetAnchoredSequence<int>.FromState(valid with { RemovedBaseOffsets = default }));
        Assert.ThrowsExactly<ArgumentException>(() => OffsetAnchoredSequence<int>.FromState(valid with { CompactedDotAnchors = default }));
        Assert.ThrowsExactly<ArgumentException>(() => OffsetAnchoredSequence<int>.FromState(valid with { CompactedBaseOffsets = default }));
        Assert.ThrowsExactly<ArgumentException>(() => OffsetAnchoredSequence<int>.FromState(valid with { Tombstones = [valid.Tombstones[0] with { RemoveDots = default }] }));
        Assert.ThrowsExactly<ArgumentException>(() => OffsetAnchoredSequence<int>.FromState(valid with { RemovedBaseOffsets = [valid.RemovedBaseOffsets[0] with { RemoveDots = default }] }));
    }


    /// <summary>
    /// A null in any array of entries or remove-dots is refused by the rule naming that array, and the state
    /// that differs by the null alone restores.
    /// </summary>
    [TestMethod]
    public void FromStateRejectsANullInAnyArray()
    {
        //No one generation fills every section, so the edited one carries the removes and the compacted one the maps.
        OffsetAnchoredSequenceState<int> edited = Edited().ToState();
        OffsetAnchoredSequenceState<int> compacted = CompactedWithBothMaps().ToState();
        OffsetTombstoneEntry tombstone = edited.Tombstones[0];
        OffsetBaseRemovalEntry removal = edited.RemovedBaseOffsets[0];

        Assert.AreEqual(Edited(), OffsetAnchoredSequence<int>.FromState(edited));
        Assert.AreEqual(CompactedWithBothMaps(), OffsetAnchoredSequence<int>.FromState(compacted));

        (OffsetAnchoredSequenceState<int> State, string Rule)[] refused =
        [
            (edited with { Vertices = edited.Vertices.Add(null!) }, "cannot carry a null vertex entry"),
            (edited with { Tombstones = edited.Tombstones.Add(null!) }, "cannot carry a null tombstone entry"),
            (edited with { Tombstones = [tombstone with { RemoveDots = tombstone.RemoveDots.Add(null!) }] }, "A tombstone cannot carry a null remove dot"),
            (edited with { RemovedBaseOffsets = edited.RemovedBaseOffsets.Add(null!) }, "cannot carry a null base removal entry"),
            (edited with { RemovedBaseOffsets = [removal with { RemoveDots = removal.RemoveDots.Add(null!) }] }, "A base removal cannot carry a null remove dot"),
            (compacted with { CompactedDotAnchors = compacted.CompactedDotAnchors.Add(null!) }, "cannot carry a null dot-translation entry"),
            (compacted with { CompactedBaseOffsets = compacted.CompactedBaseOffsets.Add(null!) }, "cannot carry a null base-offset translation entry")
        ];

        foreach((OffsetAnchoredSequenceState<int> state, string rule) in refused)
        {
            ArgumentException thrown = Assert.ThrowsExactly<ArgumentException>(() => OffsetAnchoredSequence<int>.FromState(state), rule);

            Assert.AreEqual("state", thrown.ParamName);
            Assert.Contains(rule, thrown.Message);
        }
    }


    /// <summary>
    /// A null in place of a required dot or anchor inside an entry is refused by the rule naming that reference,
    /// and the state that differs by the null alone restores.
    /// </summary>
    [TestMethod]
    public void FromStateRejectsANullRequiredReferenceInsideAnEntry()
    {
        OffsetAnchoredSequenceState<int> edited = Edited().ToState();
        OffsetAnchoredSequenceState<int> compacted = CompactedWithBothMaps().ToState();
        OffsetVertexEntry<int> vertex = edited.Vertices[0];
        OffsetTombstoneEntry tombstone = edited.Tombstones[0];
        OffsetTranslationEntry dotTranslation = compacted.CompactedDotAnchors[0];
        OffsetBaseAnchorEntry offsetTranslation = compacted.CompactedBaseOffsets[0];

        Assert.AreEqual(Edited(), OffsetAnchoredSequence<int>.FromState(edited));
        Assert.AreEqual(CompactedWithBothMaps(), OffsetAnchoredSequence<int>.FromState(compacted));

        (OffsetAnchoredSequenceState<int> State, string Rule)[] refused =
        [
            (edited with { Vertices = edited.Vertices.SetItem(0, vertex with { Id = null! }) }, "A vertex cannot carry a null id"),
            (edited with { Vertices = edited.Vertices.SetItem(0, vertex with { Anchor = null! }) }, "A vertex cannot carry a null anchor"),
            (edited with { Tombstones = edited.Tombstones.SetItem(0, tombstone with { Target = null! }) }, "A tombstone cannot carry a null target"),
            (compacted with { CompactedDotAnchors = compacted.CompactedDotAnchors.SetItem(0, dotTranslation with { Consumed = null! }) }, "A dot-translation entry cannot carry a null consumed dot"),
            (compacted with { CompactedDotAnchors = compacted.CompactedDotAnchors.SetItem(0, dotTranslation with { Target = null! }) }, "A dot-translation entry cannot carry a null target"),
            (compacted with { CompactedBaseOffsets = compacted.CompactedBaseOffsets.SetItem(0, offsetTranslation with { Target = null! }) }, "A base-offset translation entry cannot carry a null target")
        ];

        foreach((OffsetAnchoredSequenceState<int> state, string rule) in refused)
        {
            ArgumentException thrown = Assert.ThrowsExactly<ArgumentException>(() => OffsetAnchoredSequence<int>.FromState(state), rule);

            Assert.AreEqual("state", thrown.ParamName);
            Assert.StartsWith(rule, thrown.Message);
        }
    }


    /// <summary>
    /// §12.2: the generation-fence field cannot arrive inconsistent with the context that certifies the
    /// generation — the context must dominate the base frontier element-wise.
    /// </summary>
    [TestMethod]
    public void FromStateRejectsABaseFrontierTheContextDoesNotDominate()
    {
        OffsetAnchoredSequenceState<int> valid = CompactedWithBothMaps().ToState();

        //An axis the context has never seen.
        OffsetAnchoredSequenceState<int> foreignAxis = valid with
        {
            BaseFrontier = new VectorClockState([new ReplicaCounterEntry(R3Bytes, 1)])
        };
        Assert.ThrowsExactly<ArgumentException>(() => OffsetAnchoredSequence<int>.FromState(foreignAxis));

        //A known axis raised above the context.
        OffsetAnchoredSequenceState<int> raisedAxis = valid with
        {
            BaseFrontier = new VectorClockState([new ReplicaCounterEntry(R1Bytes, 99)])
        };
        Assert.ThrowsExactly<ArgumentException>(() => OffsetAnchoredSequence<int>.FromState(raisedAxis));
    }


    /// <summary>
    /// §5: the base generation ordinal is genesis EXACTLY when the base frontier is empty, and is never
    /// negative.
    /// </summary>
    /// <remarks>
    /// A genesis frontier paired with a non-zero generation, a non-genesis frontier paired with the genesis
    /// generation, and a negative generation are each forged and fail closed.
    /// </remarks>
    [TestMethod]
    public void FromStateRejectsABaseGenerationInconsistentWithItsFrontier()
    {
        //Edited never compacts, so its base frontier is empty and its generation is genesis.
        OffsetAnchoredSequenceState<int> genesisFrontier = Edited().ToState();
        Assert.ThrowsExactly<ArgumentException>(() => OffsetAnchoredSequence<int>.FromState(genesisFrontier with { BaseGeneration = 1 }));

        //The compacted fixture carries a non-genesis frontier and generation 1.
        OffsetAnchoredSequenceState<int> nonGenesisFrontier = CompactedWithBothMaps().ToState();
        Assert.ThrowsExactly<ArgumentException>(() => OffsetAnchoredSequence<int>.FromState(nonGenesisFrontier with { BaseGeneration = 0 }));
        Assert.ThrowsExactly<ArgumentException>(() => OffsetAnchoredSequence<int>.FromState(nonGenesisFrontier with { BaseGeneration = -1 }));
    }


    /// <summary>
    /// An edited generation: a head insert, a base-anchored insert, a live-anchored insert chained off it, a
    /// dotted base removal by R1, and a dotted live removal by R2 — every anchor kind plus both removal kinds.
    /// </summary>
    /// <remarks>
    /// Context {R1:4, R2:3}; vertices (R1,1), (R2,2), (R1,3); remove-dots (R1,4) and (R2,3), leaving (R1,2) and
    /// (R2,1) as covered, collision-free dots the fail-closed crafts can use.
    /// </remarks>
    private static OffsetAnchoredSequence<int> Edited()
    {
        OffsetAnchoredSequence<int> sequence = OffsetAnchoredSequence<int>.WithBase(BaseValues);
        (sequence, _) = sequence.InsertAtHead(40, R1);
        (sequence, OffsetAddress atBase) = sequence.InsertAfter(new OffsetAddress(OffsetAnchor.AtBase(0), 0), 50, R2);
        (sequence, OffsetAddress chained) = sequence.InsertAfter(atBase, 60, R1);
        sequence = sequence.Remove(new OffsetAddress(OffsetAnchor.AtBase(2), 0), R1);

        return sequence.Remove(chained, R2);
    }


    /// <summary>
    /// A compacted generation that carries both translation maps and the stamped identity, then a post-seal
    /// live edit: the converted vertex 50 shifts the base so CompactedBaseOffsets is non-empty, the certified
    /// tombstone 60 drops so CompactedDotAnchors is non-empty, the frontier is insert-quiescent as §17
    /// requires, and a fresh insert 70=(R2,3) lands live in the new generation AFTER the compaction — the
    /// retained live vertex the W-shape fixture references.
    /// </summary>
    /// <remarks>
    /// The compaction is base-changing, so the sealed generation is generation 1 and the post-seal base address
    /// of offset 3 carries that generation.
    /// </remarks>
    private static OffsetAnchoredSequence<int> CompactedWithBothMaps()
    {
        OffsetAnchoredSequence<int> sequence = OffsetAnchoredSequence<int>.WithBase(BaseValues);
        (sequence, _) = sequence.InsertAfter(new OffsetAddress(OffsetAnchor.AtBase(0), 0), 50, R1);
        (sequence, OffsetAddress dropped) = sequence.InsertAfter(new OffsetAddress(OffsetAnchor.AtBase(1), 0), 60, R1);
        sequence = sequence.Remove(dropped, R2);

        //The frontier certifies both inserts and the remove-dot, so the state is insert-quiescent.
        VectorClock frontier = sequence.CausalContext;
        OffsetAnchoredSequence<int> compacted = sequence.Compact(frontier, sequence.CertifiedProjection(frontier));

        //A fresh insert after the seal lands live in the new generation: 70=(R2,3).
        (compacted, _) = compacted.InsertAfter(new OffsetAddress(OffsetAnchor.AtBase(3), 1), 70, R2);

        return compacted;
    }


    /// <summary>
    /// A pending-removed generation: an uncertified-removed stable vertex converted into the base, hidden, its
    /// remove-dot keyed to the new offset, and the generation identity stamped.
    /// </summary>
    private static OffsetAnchoredSequence<int> PendingRemoved()
    {
        OffsetAnchoredSequence<int> sequence = OffsetAnchoredSequence<int>.WithBase(BaseValues);
        (sequence, OffsetAddress x) = sequence.InsertAfter(new OffsetAddress(OffsetAnchor.AtBase(0), 0), 50, R1);
        sequence = sequence.Remove(x, R2);

        //The frontier covers the insert but not R2's remove.
        VectorClock frontier = FrontierCovering(x.Anchor.LiveId!);

        return sequence.Compact(frontier, sequence.CertifiedProjection(frontier));
    }


    /// <summary>
    /// A ghost re-entered by merge after its certified drop: the vertex is live WITH its tombstone while the
    /// compacted operand's witness entry remains — the legal half of the W-shape rule.
    /// </summary>
    private static OffsetAnchoredSequence<int> GhostWitnessMerge()
    {
        OffsetAnchoredSequence<int> shared = OffsetAnchoredSequence<int>.WithBase(BaseValues);
        (OffsetAnchoredSequence<int> withX, OffsetAddress x) = shared.InsertAfter(new OffsetAddress(OffsetAnchor.AtBase(0), 0), 50, R1);
        OffsetAnchoredSequence<int> ghostHolder = withX.Remove(x, R1);

        VectorClock frontier = ghostHolder.CausalContext;
        OffsetAnchoredSequence<int> compacted = ghostHolder.Compact(frontier, ghostHolder.CertifiedProjection(frontier));

        return compacted.Merge(ghostHolder);
    }


    /// <summary>
    /// Canonically encodes a state to bytes through the deterministic JSON codec, for ordering comparisons.
    /// </summary>
    private static byte[] Encode(OffsetAnchoredSequenceState<int> state)
    {
        var buffer = new ArrayBufferWriter<byte>();
        CrdtStateJson.CreateOffsetAnchoredSequenceStateSerializer<int>(WriteInt)(state, buffer);

        return buffer.WrittenSpan.ToArray();
    }


    private static void WriteInt(Utf8JsonWriter writer, int value) => writer.WriteNumberValue(value);


    private static VectorClock FrontierCovering(params Dot[] dots)
    {
        VectorClock frontier = VectorClock.Empty;
        foreach(Dot dot in dots)
        {
            while(frontier[dot.Replica] < dot.Counter)
            {
                frontier = frontier.Increment(dot.Replica);
            }
        }

        return frontier;
    }


    private static ReplicaId Replica(byte id)
    {
        Span<byte> buffer = stackalloc byte[ReplicaId.Size];
        buffer[0] = id;

        return ReplicaId.FromSpan(buffer);
    }


    /// <summary>Builds a clock state by incrementing each replica the given number of times.</summary>
    private static VectorClockState ClockState(params (ReplicaId Replica, int Count)[] entries)
    {
        VectorClock clock = VectorClock.Empty;
        foreach((ReplicaId replica, int count) in entries)
        {
            for(int i = 0; i < count; i++)
            {
                clock = clock.Increment(replica);
            }
        }

        return clock.ToState();
    }


    /// <summary>The context every canonical fixture shares: one tick on each of R1, R2 and R3.</summary>
    private static VectorClockState CanonicalContext { get; } = ClockState((R1, 1), (R2, 1), (R3, 1));

    /// <summary>The non-genesis base frontier the canonical fixture is stamped at: one tick on R1.</summary>
    private static VectorClockState CanonicalFrontier { get; } = ClockState((R1, 1));

    /// <summary>
    /// A minimal, self-consistent, non-genesis state with every collection empty -- the shared baseline the
    /// Equals-chain and per-collection guard tests below perturb one field at a time so no other clause can
    /// also fire.
    /// </summary>
    private static OffsetAnchoredSequenceState<int> CanonicalMinimalState { get; } = new(
        BaseValues,
        CanonicalFrontier,
        1,
        [],
        CanonicalContext,
        [],
        [],
        [],
        []);


    /// <summary>
    /// The canonical state holding the given vertices and one nearest translation of the dot (R2,1) to
    /// <paramref name="target"/>.
    /// </summary>
    private static OffsetAnchoredSequence<int> WithNearestTranslation(OffsetAnchorState target, ImmutableArray<OffsetVertexEntry<int>> vertices)
    {
        return OffsetAnchoredSequence<int>.FromState(CanonicalMinimalState with
        {
            Vertices = vertices,
            CompactedDotAnchors = [new OffsetTranslationEntry(new DotState(R2Bytes, 1), target, AnchorTranslationKind.Nearest)]
        });
    }


    /// <summary>A typed null sequence, so the Equals overload under test is the IEquatable one.</summary>
    private static OffsetAnchoredSequence<int>? NullSequence() => null;


    /// <summary>
    /// A dot-translation entry whose target is a base anchor outside the base is rejected even though its
    /// dropped dot and shape are otherwise unremarkable -- pinning the range guard the loop applies to every
    /// entry's target, not only the canonical-shape check FromAnchorState already performs.
    /// </summary>
    [TestMethod]
    public void FromStateRejectsADotTranslationTargetOutsideTheBase()
    {
        OffsetAnchoredSequenceState<int> valid = CompactedWithBothMaps().ToState();
        OffsetTranslationEntry entry = valid.CompactedDotAnchors[0];

        OffsetTranslationEntry outOfRange = entry with { Target = new OffsetAnchorState(valid.Base.Length, null) };
        OffsetAnchoredSequenceState<int> state = valid with { CompactedDotAnchors = [outOfRange] };

        ArgumentException thrown = Assert.ThrowsExactly<ArgumentException>(() => OffsetAnchoredSequence<int>.FromState(state));

        Assert.AreEqual("vertices", thrown.ParamName);
    }


    /// <summary>
    /// A base anchor with an offset less than -1 is rejected outright, not laundered through
    /// OffsetAnchor.AtBase's own negative-offset guard, which throws a different exact exception type.
    /// </summary>
    [TestMethod]
    public void FromStateRejectsANegativeBaseAnchorOffset()
    {
        OffsetVertexEntry<int> malformed = new(new DotState(R1Bytes, 1), new OffsetAnchorState(-2, null), 10);
        OffsetAnchoredSequenceState<int> state = CanonicalMinimalState with { Vertices = [malformed] };

        ArgumentException thrown = Assert.ThrowsExactly<ArgumentException>(() => OffsetAnchoredSequence<int>.FromState(state));

        Assert.Contains("A base anchor offset cannot be -2.", thrown.Message);
    }


    /// <summary>
    /// Equals against a null operand takes the early-exit branch and returns false, never true.
    /// </summary>
    [TestMethod]
    public void EqualsReturnsFalseAgainstNull()
    {
        OffsetAnchoredSequence<int> sequence = OffsetAnchoredSequence<int>.FromState(CanonicalMinimalState);

        Assert.IsFalse(sequence.Equals(NullSequence()));
    }


    /// <summary>
    /// Equals detects two sequences whose base-offset-translation maps share the same previous offset but
    /// disagree on the target anchor -- the per-entry loop must actually compare targets, not just key
    /// membership.
    /// </summary>
    [TestMethod]
    public void EqualsDetectsADifferingCompactedBaseOffsetTargetUnderTheSamePreviousOffset()
    {
        OffsetAnchoredSequenceState<int> stateA = CanonicalMinimalState with
        {
            CompactedBaseOffsets = [new OffsetBaseAnchorEntry(0, new OffsetAnchorState(-1, null), AnchorTranslationKind.Nearest)]
        };
        OffsetAnchoredSequenceState<int> stateB = CanonicalMinimalState with
        {
            CompactedBaseOffsets = [new OffsetBaseAnchorEntry(0, new OffsetAnchorState(1, null), AnchorTranslationKind.Nearest)]
        };

        OffsetAnchoredSequence<int> a = OffsetAnchoredSequence<int>.FromState(stateA);
        OffsetAnchoredSequence<int> b = OffsetAnchoredSequence<int>.FromState(stateB);

        Assert.IsFalse(a.Equals(b));
    }


    /// <summary>
    /// ToState orders one tombstone's remove-dots by (Replica, Counter): merging thirty-two concurrent removes
    /// from distinct replicas must serialize them ascending, not in the backing set's own enumeration order.
    /// </summary>
    [TestMethod]
    public void ToStateOrdersTombstoneRemoveDotsByReplicaThenCounter()
    {
        OffsetAnchoredSequence<int> shared = OffsetAnchoredSequence<int>.WithBase(BaseValues);
        (OffsetAnchoredSequence<int> withInsert, OffsetAddress address) = shared.InsertAfter(new OffsetAddress(OffsetAnchor.AtBase(0), 0), 99, R1);

        //The set's enumeration order differs from process to process, so the removers are many: a short set
        //enumerates in ascending order by chance in a fraction of the runs.
        const int RemoverCount = 32;
        OffsetAnchoredSequence<int> merged = withInsert;
        for(int i = 0; i < RemoverCount; i++)
        {
            //Thirteen is coprime to thirty-two, so the removers arrive scrambled and each of 2..33 arrives once.
            byte remover = (byte)(2 + (i * 13 % RemoverCount));
            merged = merged.Merge(withInsert.Remove(address, Replica(remover)));
        }

        OffsetTombstoneEntry tombstone = merged.ToState().Tombstones[0];
        Assert.HasCount(RemoverCount, tombstone.RemoveDots);

        for(int i = 0; i < RemoverCount; i++)
        {
            Assert.AreEqual(1, tombstone.RemoveDots[i].Counter);
            Assert.AreEqual((byte)(2 + i), tombstone.RemoveDots[i].Replica[0]);
        }
    }


    /// <summary>
    /// Equals detects two sequences whose vertex sets share the same id but disagree on the vertex's value --
    /// the per-vertex loop must actually compare values, not just membership.
    /// </summary>
    [TestMethod]
    public void EqualsDetectsADifferingVertexValueUnderTheSameId()
    {
        OffsetVertexEntry<int> vertex = new(new DotState(R1Bytes, 1), new OffsetAnchorState(-1, null), 10);
        OffsetAnchoredSequenceState<int> stateA = CanonicalMinimalState with { Vertices = [vertex] };
        OffsetAnchoredSequenceState<int> stateB = CanonicalMinimalState with { Vertices = [vertex with { Value = 20 }] };

        OffsetAnchoredSequence<int> a = OffsetAnchoredSequence<int>.FromState(stateA);
        OffsetAnchoredSequence<int> b = OffsetAnchoredSequence<int>.FromState(stateB);

        Assert.IsFalse(a.Equals(b));
    }


    /// <summary>
    /// Equals detects two sequences whose tombstones share the same target but disagree on the remove-dot set
    /// -- the per-tombstone loop must actually compare set content, not just target membership.
    /// </summary>
    [TestMethod]
    public void EqualsDetectsADifferingTombstoneRemoveDotSetUnderTheSameTarget()
    {
        OffsetAnchoredSequenceState<int> stateA = CanonicalMinimalState with
        {
            Tombstones = [new OffsetTombstoneEntry(new DotState(R3Bytes, 1), [])]
        };
        OffsetAnchoredSequenceState<int> stateB = CanonicalMinimalState with
        {
            Tombstones = [new OffsetTombstoneEntry(new DotState(R3Bytes, 1), [new DotState(R2Bytes, 1)])]
        };

        OffsetAnchoredSequence<int> a = OffsetAnchoredSequence<int>.FromState(stateA);
        OffsetAnchoredSequence<int> b = OffsetAnchoredSequence<int>.FromState(stateB);

        Assert.IsFalse(a.Equals(b));
    }


    /// <summary>
    /// A vertex dot with a non-positive counter is rejected, not silently accepted as a zero-counter identity.
    /// </summary>
    [TestMethod]
    public void FromStateRejectsANonPositiveVertexCounter()
    {
        OffsetVertexEntry<int> malformed = new(new DotState(R1Bytes, 0), new OffsetAnchorState(-1, null), 10);
        OffsetAnchoredSequenceState<int> state = CanonicalMinimalState with { Vertices = [malformed] };

        ArgumentException thrown = Assert.ThrowsExactly<ArgumentException>(() => OffsetAnchoredSequence<int>.FromState(state));

        Assert.Contains("A vertex counter must be positive.", thrown.Message);
    }


    /// <summary>
    /// A removed base offset of exactly zero is within range and must round-trip, not be rejected as if it
    /// were negative.
    /// </summary>
    [TestMethod]
    public void FromStateAcceptsARemovedBaseOffsetOfZero()
    {
        OffsetAnchoredSequence<int> sequence = OffsetAnchoredSequence<int>.WithBase(BaseValues);
        sequence = sequence.Remove(new OffsetAddress(OffsetAnchor.AtBase(0), 0), R1);

        OffsetAnchoredSequence<int> back = OffsetAnchoredSequence<int>.FromState(sequence.ToState());

        Assert.AreEqual(sequence, back);
    }


    /// <summary>
    /// Equals detects a BaseFrontier difference by itself, with every other clause in the guard chain equal --
    /// pinning the OR between the base-content and base-frontier checks specifically.
    /// </summary>
    [TestMethod]
    public void EqualsDetectsABaseFrontierDifferenceAloneAmongTheCountGuards()
    {
        OffsetAnchoredSequence<int> a = OffsetAnchoredSequence<int>.FromState(CanonicalMinimalState);
        OffsetAnchoredSequence<int> b = OffsetAnchoredSequence<int>.FromState(CanonicalMinimalState with { BaseFrontier = ClockState((R2, 1)) });

        Assert.IsFalse(a.Equals(b));
    }


    /// <summary>
    /// ToState orders CompactedDotAnchors by the dropped dot's (Replica, Counter), including the counter
    /// tie-break when two dropped dots share one replica -- a single-entry map can never show a broken
    /// comparator, so this fixture carries four entries across three replicas, one replica repeated.
    /// </summary>
    [TestMethod]
    public void ToStateOrdersCompactedDotAnchorsByDroppedDotReplicaThenCounter()
    {
        OffsetAnchoredSequenceState<int> valid = CompactedWithBothMaps().ToState();
        OffsetTranslationEntry existing = valid.CompactedDotAnchors[0];

        OffsetAnchorState head = new(-1, null);
        OffsetTranslationEntry low = new(new DotState(ImmutableArray.Create(Replica(4).AsSpan()), 1), head, AnchorTranslationKind.Nearest);
        OffsetTranslationEntry highEarly = new(new DotState(ImmutableArray.Create(Replica(9).AsSpan()), 1), head, AnchorTranslationKind.Nearest);
        OffsetTranslationEntry highLate = new(new DotState(ImmutableArray.Create(Replica(9).AsSpan()), 5), head, AnchorTranslationKind.Nearest);

        OffsetAnchoredSequenceState<int> state = valid with
        {
            Context = VectorClock.FromState(valid.Context).Merge(VectorClock.FromState(ClockState((Replica(4), 1), (Replica(9), 5)))).ToState(),
            CompactedDotAnchors = [highLate, existing, low, highEarly]
        };

        OffsetAnchoredSequence<int> back = OffsetAnchoredSequence<int>.FromState(state);
        ImmutableArray<OffsetTranslationEntry> reordered = back.ToState().CompactedDotAnchors;

        Assert.HasCount(4, reordered);
        Assert.AreEqual(1, reordered[0].Consumed.Replica[0]);
        Assert.AreEqual(4, reordered[1].Consumed.Replica[0]);
        Assert.AreEqual(9, reordered[2].Consumed.Replica[0]);
        Assert.AreEqual(1, reordered[2].Consumed.Counter);
        Assert.AreEqual(9, reordered[3].Consumed.Replica[0]);
        Assert.AreEqual(5, reordered[3].Consumed.Counter);
    }


    /// <summary>
    /// A dot-translation entry whose target claims to be live but carries a base offset other than -1 is
    /// rejected even when that live id names a genuinely retained vertex -- so the "not a vertex" guard cannot
    /// mask the canonical-shape guard's removal.
    /// </summary>
    [TestMethod]
    public void FromStateRejectsATranslationTargetLiveShapeEvenWhenTheLiveIdIsARealVertex()
    {
        OffsetAnchoredSequenceState<int> valid = CompactedWithBothMaps().ToState();
        OffsetTranslationEntry entry = valid.CompactedDotAnchors[0];

        //(R2,3) is the post-seal retained live vertex per CompactedWithBothMaps's own remark, so only the
        //base-offset-must-be-negative-one guard, not the "not a vertex" guard, can reject this shape.
        //The entry is nearest, so the exact-entry rule, which also refuses a live target, does not apply.
        OffsetTranslationEntry malformed = entry with { Target = new OffsetAnchorState(0, new DotState(R2Bytes, 3)), Kind = AnchorTranslationKind.Nearest };
        OffsetAnchoredSequenceState<int> state = valid with { CompactedDotAnchors = [malformed] };

        ArgumentException thrown = Assert.ThrowsExactly<ArgumentException>(() => OffsetAnchoredSequence<int>.FromState(state));

        Assert.AreEqual("state", thrown.ParamName);
        Assert.Contains("A live anchor must carry base offset -1", thrown.Message);
    }


    /// <summary>
    /// Two nearest translations of one dot that name the same position merge to the anchor instance the merging
    /// sequence already holds.
    /// </summary>
    [TestMethod]
    public void MergeKeepsItsOwnAnchorWhenTwoNearestTranslationsTie()
    {
        OffsetAddress consumed = new(OffsetAnchor.AtLive(new Dot(R2, 1)), 0);
        OffsetAnchoredSequence<int> left = WithNearestTranslation(new OffsetAnchorState(0, null), []);
        OffsetAnchoredSequence<int> right = WithNearestTranslation(new OffsetAnchorState(0, null), []);

        OffsetAnchoredSequence<int> merged = left.Merge(right);

        Assert.AreSame(left.TranslateAnchor(consumed)!.Anchor.Anchor, merged.TranslateAnchor(consumed)!.Anchor.Anchor);
    }


    /// <summary>
    /// A live anchor orders after a base anchor, so of two nearest translations of one dot the merge keeps the
    /// live one in either operand order.
    /// </summary>
    [TestMethod]
    public void MergeKeepsALiveNearestAnchorOverABaseAnchorInEitherOrder()
    {
        OffsetAddress consumed = new(OffsetAnchor.AtLive(new Dot(R2, 1)), 0);
        OffsetAnchor live = OffsetAnchor.AtLive(new Dot(R1, 1));
        OffsetAnchoredSequence<int> onLive = WithNearestTranslation(new OffsetAnchorState(-1, new DotState(R1Bytes, 1)), [new OffsetVertexEntry<int>(new DotState(R1Bytes, 1), new OffsetAnchorState(-1, null), 10)]);
        OffsetAnchoredSequence<int> onBase = WithNearestTranslation(new OffsetAnchorState(0, null), []);

        Assert.AreEqual(live, onLive.Merge(onBase).TranslateAnchor(consumed)!.Anchor.Anchor);
        Assert.AreEqual(live, onBase.Merge(onLive).TranslateAnchor(consumed)!.Anchor.Anchor);
    }


    /// <summary>
    /// Equals detects a Context difference by itself, with every other clause in the guard chain equal --
    /// pinning the OR between the base-generation and context checks specifically.
    /// </summary>
    [TestMethod]
    public void EqualsDetectsAContextDifferenceAloneAmongTheCountGuards()
    {
        OffsetAnchoredSequence<int> a = OffsetAnchoredSequence<int>.FromState(CanonicalMinimalState);
        OffsetAnchoredSequence<int> b = OffsetAnchoredSequence<int>.FromState(CanonicalMinimalState with { Context = ClockState((R1, 1), (R2, 1)) });

        Assert.IsFalse(a.Equals(b));
    }


    /// <summary>
    /// Equals detects two sequences whose dot-translation maps share the same dropped dot but disagree on the
    /// target anchor -- the per-entry loop must actually compare targets, not just dropped-dot membership.
    /// </summary>
    [TestMethod]
    public void EqualsDetectsADifferingCompactedDotAnchorTargetUnderTheSameDroppedDot()
    {
        OffsetAnchoredSequenceState<int> stateA = CanonicalMinimalState with
        {
            CompactedDotAnchors = [new OffsetTranslationEntry(new DotState(R3Bytes, 1), new OffsetAnchorState(-1, null), AnchorTranslationKind.Nearest)]
        };
        OffsetAnchoredSequenceState<int> stateB = CanonicalMinimalState with
        {
            CompactedDotAnchors = [new OffsetTranslationEntry(new DotState(R3Bytes, 1), new OffsetAnchorState(0, null), AnchorTranslationKind.Nearest)]
        };

        OffsetAnchoredSequence<int> a = OffsetAnchoredSequence<int>.FromState(stateA);
        OffsetAnchoredSequence<int> b = OffsetAnchoredSequence<int>.FromState(stateB);

        Assert.IsFalse(a.Equals(b));
    }


    /// <summary>
    /// Equals detects two sequences whose removed base offsets share the same offset key but disagree on the
    /// remove-dot set -- the per-offset loop must actually compare set content, not just key membership.
    /// </summary>
    [TestMethod]
    public void EqualsDetectsADifferingRemovedBaseOffsetRemoveDotSetUnderTheSameOffset()
    {
        OffsetAnchoredSequenceState<int> stateA = CanonicalMinimalState with
        {
            RemovedBaseOffsets = [new OffsetBaseRemovalEntry(0, [])]
        };
        OffsetAnchoredSequenceState<int> stateB = CanonicalMinimalState with
        {
            RemovedBaseOffsets = [new OffsetBaseRemovalEntry(0, [new DotState(R2Bytes, 1)])]
        };

        OffsetAnchoredSequence<int> a = OffsetAnchoredSequence<int>.FromState(stateA);
        OffsetAnchoredSequence<int> b = OffsetAnchoredSequence<int>.FromState(stateB);

        Assert.IsFalse(a.Equals(b));
    }


    /// <summary>
    /// Two tombstone entries naming the same target dot are rejected as a duplicate, not silently overwritten.
    /// </summary>
    [TestMethod]
    public void FromStateRejectsADuplicatedTombstoneTarget()
    {
        OffsetTombstoneEntry first = new(new DotState(R3Bytes, 1), []);
        OffsetTombstoneEntry second = new(new DotState(R3Bytes, 1), [new DotState(R2Bytes, 1)]);
        OffsetAnchoredSequenceState<int> state = CanonicalMinimalState with { Tombstones = [first, second] };

        ArgumentException thrown = Assert.ThrowsExactly<ArgumentException>(() => OffsetAnchoredSequence<int>.FromState(state));

        Assert.Contains("A tombstone target appears more than once.", thrown.Message);
    }


    /// <summary>
    /// Equals detects a CompactedDotAnchors-count difference by itself, with every other clause in the guard
    /// chain equal -- pinning the OR between the removed-base-offset-count and translation-count checks
    /// specifically.
    /// </summary>
    [TestMethod]
    public void EqualsDetectsACompactedDotAnchorsCountDifferenceAloneAmongTheCountGuards()
    {
        OffsetAnchoredSequence<int> a = OffsetAnchoredSequence<int>.FromState(CanonicalMinimalState);
        OffsetAnchoredSequenceState<int> withTranslation = CanonicalMinimalState with
        {
            CompactedDotAnchors = [new OffsetTranslationEntry(new DotState(R3Bytes, 1), new OffsetAnchorState(-1, null), AnchorTranslationKind.Nearest)]
        };
        OffsetAnchoredSequence<int> b = OffsetAnchoredSequence<int>.FromState(withTranslation);

        Assert.IsFalse(a.Equals(b));
    }


    /// <summary>
    /// Equals detects a Tombstones-count difference by itself, with every other clause in the guard chain
    /// equal -- pinning the OR between the vertex-count and tombstone-count checks specifically.
    /// </summary>
    [TestMethod]
    public void EqualsDetectsATombstoneCountDifferenceAloneAmongTheCountGuards()
    {
        OffsetAnchoredSequence<int> a = OffsetAnchoredSequence<int>.FromState(CanonicalMinimalState);
        OffsetAnchoredSequenceState<int> withTombstone = CanonicalMinimalState with
        {
            Tombstones = [new OffsetTombstoneEntry(new DotState(R3Bytes, 1), [])]
        };
        OffsetAnchoredSequence<int> b = OffsetAnchoredSequence<int>.FromState(withTombstone);

        Assert.IsFalse(a.Equals(b));
    }
}
