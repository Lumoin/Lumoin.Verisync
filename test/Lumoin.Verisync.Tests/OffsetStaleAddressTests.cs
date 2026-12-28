using Lumoin.Verisync.Core;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// What a kept live address does once compaction has consumed its element. Every member that takes an address
/// tells the cases apart: an element converted into the base, an element dropped with its certified remove, an
/// insert that has not arrived, and a dot that is no element at all.
/// </summary>
[TestClass]
internal sealed class OffsetStaleAddressTests
{
    private static ReplicaId R1 { get; } = Replica(1);
    private static ReplicaId R2 { get; } = Replica(2);
    private static ReplicaId R3 { get; } = Replica(3);


    /// <summary>
    /// A remove by the live address of an element compaction converted hides its base element, and the removal
    /// replicates by merge to a member that applied the same compaction.
    /// </summary>
    [TestMethod]
    public void RemoveByTheLiveAddressOfAConvertedElementRemovesItsBaseElementAndReplicates()
    {
        (OffsetAnchoredSequence<string> compacted, OffsetAddress x) = Converted();
        OffsetAnchoredSequence<string> second = compacted;

        OffsetAnchoredSequence<string> removed = compacted.Remove(x, R2);

        AssertValues(["a", "c"], removed);
        Assert.AreEqual(compacted.CausalContext.Increment(R2), removed.CausalContext);
        Assert.IsEmpty(removed.ToState().Tombstones);

        OffsetAnchoredSequence<string> converged = second.Merge(removed);
        AssertValues(["a", "c"], converged);
        Assert.AreEqual(removed.Merge(second), converged);

        //The remove by the live address is the remove by the base address, so a repeat through either changes
        //nothing.
        Assert.AreEqual(compacted.Remove(new OffsetAddress(OffsetAnchor.AtBase(1), 1), R2), removed);
        Assert.AreSame(removed, removed.Remove(x, R1));
        Assert.AreSame(removed, removed.Remove(new OffsetAddress(OffsetAnchor.AtBase(1), 1), R1));
    }


    /// <summary>
    /// The live address stays exact across a second base-changing compaction, whose shift the record composes.
    /// </summary>
    [TestMethod]
    public void RemoveByAConvertedLiveAddressFollowsTheElementThroughALaterCompaction()
    {
        (OffsetAnchoredSequence<string> compacted, OffsetAddress x) = Converted();
        (OffsetAnchoredSequence<string> edited, _) = compacted.InsertAtHead("h", R1);
        OffsetAnchoredSequence<string> twice = Compact(edited);
        AssertValues(["h", "a", "x", "c"], twice);

        Assert.AreEqual(Translated.Exact(new OffsetAddress(OffsetAnchor.AtBase(2), 2)), twice.TranslateAnchor(x));
        AssertValues(["h", "a", "c"], twice.Remove(x, R2));
    }


    /// <summary>
    /// A remove by the live address of an element compaction dropped changes nothing: the same instance is
    /// returned, so the causal context does not advance.
    /// </summary>
    [TestMethod]
    public void RemoveByTheLiveAddressOfADroppedElementChangesNothing()
    {
        (OffsetAnchoredSequence<string> compacted, OffsetAddress x) = Dropped();

        Assert.AreSame(compacted, compacted.Remove(x, R2));
        AssertValues(["a", "c"], compacted);
    }


    /// <summary>
    /// A remove by the live address of an insert that has not arrived is recorded, advances the clock, and binds
    /// when the insert arrives.
    /// </summary>
    [TestMethod]
    public void RemoveOfAnInsertThatHasNotArrivedBindsWhenItArrives()
    {
        (OffsetAnchoredSequence<string> without, OffsetAddress a) = OffsetAnchoredSequence<string>.Empty.InsertAtHead("a", R1);
        (OffsetAnchoredSequence<string> with, OffsetAddress x) = without.InsertAfter(a, "x", R1);

        OffsetAnchoredSequence<string> removed = without.Remove(x, R2);

        AssertValues(["a"], removed);
        Assert.AreEqual(1, removed.CausalContext[R2]);
        AssertValues(["a"], removed.Merge(with));
        AssertValues(["a"], with.Merge(removed));
        AssertValues(["a", "x"], with);
    }


    /// <summary>
    /// A dot the causal context covers without a vertex or a record is no element, so a remove of it is refused.
    /// The remove-dot of an earlier remove is such a dot, and the next counter on its axis is not.
    /// </summary>
    [TestMethod]
    public void RemoveOfACoveredDotThatIsNoElementIsRefused()
    {
        (OffsetAnchoredSequence<string> sequence, OffsetAddress a) = OffsetAnchoredSequence<string>.Empty.InsertAtHead("a", R1);
        sequence = sequence.Remove(a, R2);

        ArgumentException thrown = Assert.ThrowsExactly<ArgumentException>(() => sequence.Remove(Live(R2, 1), R1));

        Assert.AreEqual("anchor", thrown.ParamName);
        Assert.Contains("could never bind", thrown.Message);
        Assert.HasCount(2, sequence.Remove(Live(R2, 2), R1).ToState().Tombstones);
    }


    /// <summary>
    /// An insert after the live address of a converted element lands immediately after its base element.
    /// </summary>
    [TestMethod]
    public void InsertAfterTheLiveAddressOfAConvertedElementLandsAfterItsBaseElement()
    {
        (OffsetAnchoredSequence<string> compacted, OffsetAddress x) = Converted();

        (OffsetAnchoredSequence<string> byLive, _) = compacted.InsertAfter(x, "n", R2);
        (OffsetAnchoredSequence<string> byBase, _) = compacted.InsertAfter(new OffsetAddress(OffsetAnchor.AtBase(1), 1), "n", R2);

        AssertValues(["a", "x", "n", "c"], byLive);
        Assert.AreEqual(byBase, byLive);
    }


    /// <summary>
    /// An insert after an address with no element here is refused, and each refusal says which case occurred:
    /// dropped, not arrived, or no element at all.
    /// </summary>
    [TestMethod]
    public void InsertAfterAnAddressWithoutAnElementSaysWhichCaseOccurred()
    {
        (OffsetAnchoredSequence<string> compacted, OffsetAddress x) = Dropped();

        ArgumentException dropped = Assert.ThrowsExactly<ArgumentException>(() => compacted.InsertAfter(x, "n", R2));
        ArgumentException unseen = Assert.ThrowsExactly<ArgumentException>(() => compacted.InsertAfter(Live(R3, 1), "n", R2));
        ArgumentException covered = Assert.ThrowsExactly<ArgumentException>(() => compacted.InsertAfter(Live(R2, 1), "n", R2));

        Assert.AreEqual("after", dropped.ParamName);
        Assert.Contains("TranslateAnchor", dropped.Message);
        Assert.Contains("has not observed", unseen.Message);
        Assert.Contains("causal context covers it", covered.Message);
    }


    /// <summary>
    /// The nearest position of a dropped element serves an insertion once the caller translates.
    /// </summary>
    [TestMethod]
    public void InsertAfterTheTranslationOfADroppedElementLandsAtTheNearestPosition()
    {
        (OffsetAnchoredSequence<string> compacted, OffsetAddress x) = Dropped();
        AnchorTranslation<OffsetAddress> translation = compacted.TranslateAnchor(x)!;

        (OffsetAnchoredSequence<string> inserted, _) = compacted.InsertAfter(translation.Anchor, "n", R2);

        Assert.IsFalse(translation.IsExact);
        AssertValues(["a", "n", "c"], inserted);
    }


    /// <summary>
    /// Translation answers exact for a converted element and nearest for a dropped one, and null for a dot it has
    /// neither as a vertex nor as a record.
    /// </summary>
    [TestMethod]
    public void TranslationSaysWhetherTheElementOrItsNearestPositionIsNamed()
    {
        (OffsetAnchoredSequence<string> converted, OffsetAddress x) = Converted();
        (OffsetAnchoredSequence<string> dropped, OffsetAddress gone) = Dropped();

        Assert.AreEqual(Translated.Exact(new OffsetAddress(OffsetAnchor.AtBase(1), 1)), converted.TranslateAnchor(x));
        Assert.AreEqual(Translated.Nearest(new OffsetAddress(OffsetAnchor.AtBase(0), 1)), dropped.TranslateAnchor(gone));
        Assert.IsNull(dropped.TranslateAnchor(Live(R3, 1)));
    }


    /// <summary>
    /// A base address of the previous generation answers with the kind its entry records. Compaction keeps every
    /// base slot, so the entries it writes are exact and shift; a nearest one reaches a sequence through its
    /// state, and a remove through it leaves the neighbour in place.
    /// </summary>
    [TestMethod]
    public void TranslationOfAPreviousBaseAddressAnswersWithTheRecordedKind()
    {
        (OffsetAnchoredSequence<string> compacted, _) = Converted();
        (OffsetAnchoredSequence<string> edited, _) = compacted.InsertAtHead("h", R1);
        OffsetAnchoredSequence<string> twice = Compact(edited);
        OffsetAddress previous = new(OffsetAnchor.AtBase(1), 1);
        OffsetAnchoredSequenceState<string> state = twice.ToState();
        OffsetAnchoredSequence<string> nearest = OffsetAnchoredSequence<string>.FromState(state with
        {
            CompactedBaseOffsets = [.. state.CompactedBaseOffsets.Select(entry => entry.PreviousOffset == 1 ? entry with { Kind = AnchorTranslationKind.Nearest } : entry)]
        });

        Assert.AreEqual(Translated.Exact(new OffsetAddress(OffsetAnchor.AtBase(2), 2)), twice.TranslateAnchor(previous));
        AssertValues(["h", "a", "c"], twice.Remove(twice.TranslateAnchor(previous)!, R2));
        Assert.AreEqual(Translated.Nearest(new OffsetAddress(OffsetAnchor.AtBase(2), 2)), nearest.TranslateAnchor(previous));
        Assert.AreSame(nearest, nearest.Remove(nearest.TranslateAnchor(previous)!, R2));
    }


    /// <summary>
    /// A nearest translation stays nearest through a later compaction that shifts the neighbour it names.
    /// </summary>
    [TestMethod]
    public void ANearestTranslationStaysNearestThroughALaterCompaction()
    {
        (OffsetAnchoredSequence<string> dropped, OffsetAddress gone) = Dropped();
        (OffsetAnchoredSequence<string> edited, _) = dropped.InsertAtHead("h", R1);

        OffsetAnchoredSequence<string> twice = Compact(edited);

        AssertValues(["h", "a", "c"], twice);
        Assert.AreEqual(Translated.Nearest(new OffsetAddress(OffsetAnchor.AtBase(1), 2)), twice.TranslateAnchor(gone));
        Assert.AreSame(twice, twice.Remove(gone, R2));
    }


    /// <summary>
    /// Translate-then-remove of an element that was removed and dropped leaves the neighbour the translation
    /// names in place, while the same call on a converted element removes it.
    /// </summary>
    [TestMethod]
    public void TranslateThenRemoveOfADroppedElementLeavesTheNeighbourInPlace()
    {
        (OffsetAnchoredSequence<string> dropped, OffsetAddress gone) = Dropped();
        (OffsetAnchoredSequence<string> converted, OffsetAddress x) = Converted();

        Assert.AreSame(dropped, dropped.Remove(dropped.TranslateAnchor(gone)!, R2));
        AssertValues(["a", "c"], dropped);
        AssertValues(["a", "c"], converted.Remove(converted.TranslateAnchor(x)!, R2));
        Assert.ThrowsExactly<ArgumentNullException>(() => dropped.Remove((AnchorTranslation<OffsetAddress>)null!, R2));
    }


    /// <summary>
    /// The converted schedule through the container: insert, seal, apply on the second member, then remove by the
    /// live address kept from before the seal. The element disappears on the remover, and the second member
    /// converges by merge.
    /// </summary>
    [TestMethod]
    public void AContainerRemovesASealedElementByTheAddressKeptFromBeforeTheSeal()
    {
        (CheckpointedSequence<OffsetAnchoredSequence<string>, string, OffsetAddress> withA, OffsetAddress a) = Sealable().InsertAtHead("a", R1);
        (CheckpointedSequence<OffsetAnchoredSequence<string>, string, OffsetAddress> withX, OffsetAddress x) = withA.InsertAfter(a, "x", R1);
        (CheckpointedSequence<OffsetAnchoredSequence<string>, string, OffsetAddress> sealer, CheckpointedSequence<OffsetAnchoredSequence<string>, string, OffsetAddress> applier) = SealAndApply(withX);

        CheckpointedSequence<OffsetAnchoredSequence<string>, string, OffsetAddress> removed = sealer.Remove(x, R2);

        string[] expected = ["a"];
        Assert.AreSequenceEqual(expected, removed.Values.ToArray());
        Assert.AreSequenceEqual(expected, applier.Merge(removed).Values.ToArray());
        Assert.AreEqual(removed.Merge(applier).Live, applier.Merge(removed).Live);

        //The translated form is the same remove, and an insert by the kept address lands after the element.
        Assert.AreEqual(removed.Live, sealer.Remove(sealer.TranslateAnchor(x)!, R2).Live);
        string[] inserted = ["a", "x", "n"];
        Assert.AreSequenceEqual(inserted, sealer.InsertAfter(x, "n", R2).Sequence.Values.ToArray());
    }


    /// <summary>
    /// The dropped schedule through the container: the remove by the kept address, and by its nearest
    /// translation, leaves the values and the causal context as they were.
    /// </summary>
    [TestMethod]
    public void AContainerRemoveOfASealedAwayElementChangesNothing()
    {
        (CheckpointedSequence<OffsetAnchoredSequence<string>, string, OffsetAddress> withA, OffsetAddress a) = Sealable().InsertAtHead("a", R1);
        (CheckpointedSequence<OffsetAnchoredSequence<string>, string, OffsetAddress> withX, OffsetAddress x) = withA.InsertAfter(a, "x", R1);
        (CheckpointedSequence<OffsetAnchoredSequence<string>, string, OffsetAddress> sealer, _) = SealAndApply(withX.Remove(x, R2));

        CheckpointedSequence<OffsetAnchoredSequence<string>, string, OffsetAddress> byAddress = sealer.Remove(x, R1);
        AnchorTranslation<OffsetAddress> translation = sealer.TranslateAnchor(x)!;

        Assert.AreSame(sealer.Live, byAddress.Live);
        Assert.IsFalse(translation.IsExact);
        Assert.AreSame(sealer, sealer.Remove(translation, R1));
        string[] expected = ["a"];
        Assert.AreSequenceEqual(expected, sealer.Values.ToArray());
        Assert.ThrowsExactly<ArgumentException>(() => sealer.InsertAfter(x, "n", R2));
    }


    /// <summary>
    /// The not-arrived schedule through the container: the remove binds when the merge brings the insert.
    /// </summary>
    [TestMethod]
    public void AContainerRemoveOfAnInsertThatHasNotArrivedBindsOnMerge()
    {
        (CheckpointedSequence<OffsetAnchoredSequence<string>, string, OffsetAddress> withA, OffsetAddress a) = Sealable().InsertAtHead("a", R1);
        (CheckpointedSequence<OffsetAnchoredSequence<string>, string, OffsetAddress> withX, OffsetAddress x) = withA.InsertAfter(a, "x", R1);

        CheckpointedSequence<OffsetAnchoredSequence<string>, string, OffsetAddress> merged = withA.Remove(x, R2).Merge(withX);

        string[] expected = ["a"];
        Assert.AreSequenceEqual(expected, merged.Values.ToArray());
    }


    /// <summary>A default base array marks an absent snapshot and is refused; an empty one is a base.</summary>
    [TestMethod]
    public void WithBaseRefusesADefaultArray()
    {
        ArgumentException thrown = Assert.ThrowsExactly<ArgumentException>(() => OffsetAnchoredSequence<string>.WithBase(default));

        Assert.AreEqual("baseSnapshot", thrown.ParamName);
        Assert.IsEmpty(OffsetAnchoredSequence<string>.WithBase([]).Values);
    }


    /// <summary>
    /// A frontier covering every held insert is still refused when it names events this member has not observed;
    /// the frontier at the member's own context compacts.
    /// </summary>
    [TestMethod]
    public void CompactRefusesAFrontierTheContextDoesNotDominate()
    {
        (OffsetAnchoredSequence<string> sequence, _) = OffsetAnchoredSequence<string>.Empty.InsertAtHead("a", R1);
        VectorClock own = sequence.CausalContext;
        VectorClock ahead = own.Increment(R2);

        InvalidOperationException thrown = Assert.ThrowsExactly<InvalidOperationException>(() => sequence.Compact(ahead, sequence.CertifiedProjection(ahead)));

        Assert.Contains("does not dominate the frontier", thrown.Message);
        Assert.AreEqual(1, sequence.Compact(own, sequence.CertifiedProjection(own)).ToState().BaseGeneration);
    }


    /// <summary>
    /// The generation ordinal throws at its bound instead of wrapping to a negative one, and the generation below
    /// the bound still compacts.
    /// </summary>
    [TestMethod]
    public void ABaseChangingCompactionAtTheLargestGenerationThrows()
    {
        (OffsetAnchoredSequence<string> compacted, _) = Converted();
        OffsetAnchoredSequenceState<string> state = compacted.ToState();
        (OffsetAnchoredSequence<string> atBound, _) = OffsetAnchoredSequence<string>.FromState(state with { BaseGeneration = int.MaxValue }).InsertAtHead("h", R1);
        (OffsetAnchoredSequence<string> below, _) = OffsetAnchoredSequence<string>.FromState(state with { BaseGeneration = int.MaxValue - 1 }).InsertAtHead("h", R1);

        Assert.ThrowsExactly<OverflowException>(() => Compact(atBound));
        Assert.AreEqual(int.MaxValue, Compact(below).ToState().BaseGeneration);
    }


    /// <summary>
    /// Operands that resolve one converted dot to different elements, or that disagree on whether it was
    /// converted, are refused in both orders; operands that agree merge.
    /// </summary>
    [TestMethod]
    public void MergeRefusesContradictoryCompactionRecords()
    {
        (OffsetAnchoredSequence<string> compacted, _) = Converted();
        OffsetAnchoredSequenceState<string> state = compacted.ToState();
        ImmutableArray<OffsetTranslationEntry> entries = state.CompactedDotAnchors;
        OffsetAnchoredSequence<string> swapped = OffsetAnchoredSequence<string>.FromState(state with
        {
            CompactedDotAnchors = [entries[0], entries[1] with { Target = entries[2].Target }, entries[2] with { Target = entries[1].Target }]
        });
        OffsetAnchoredSequence<string> dropped = OffsetAnchoredSequence<string>.FromState(state with
        {
            CompactedDotAnchors = [entries[0], entries[1] with { Kind = AnchorTranslationKind.Nearest }, entries[2]]
        });

        foreach(OffsetAnchoredSequence<string> forged in new[] { swapped, dropped })
        {
            Assert.Contains("contradict each other", Assert.ThrowsExactly<InvalidOperationException>(() => compacted.Merge(forged)).Message);
            Assert.Contains("contradict each other", Assert.ThrowsExactly<InvalidOperationException>(() => forged.Merge(compacted)).Message);
        }

        Assert.AreEqual(compacted, compacted.Merge(OffsetAnchoredSequence<string>.FromState(state)));
    }


    /// <summary>
    /// An operand that resolves a dot of its own exactly to the base element the other operand resolves another
    /// dot to is refused in both orders, because a remove by either dot would remove the element of the other. The
    /// same record naming the nearest position merges.
    /// </summary>
    [TestMethod]
    public void MergeRefusesTwoDotsThatResolveExactlyToOneBaseElement()
    {
        (OffsetAnchoredSequence<string> compacted, _) = Converted();
        OffsetAnchoredSequenceState<string> state = compacted.ToState();
        Dot foreign = new(R3, 1);
        OffsetTranslationEntry entry = state.CompactedDotAnchors[1] with { Consumed = StateOf(foreign) };
        OffsetAnchoredSequenceState<string> forgedState = state with
        {
            Context = compacted.CausalContext.Increment(R3).ToState(),
            CompactedDotAnchors = [entry]
        };
        OffsetAnchoredSequence<string> forged = OffsetAnchoredSequence<string>.FromState(forgedState);

        Assert.Contains("two elements resolve exactly to the base offset 1", Assert.ThrowsExactly<InvalidOperationException>(() => compacted.Merge(forged)).Message);
        Assert.Contains("two elements resolve exactly to the base offset 1", Assert.ThrowsExactly<InvalidOperationException>(() => forged.Merge(compacted)).Message);

        OffsetAnchoredSequence<string> nearest = OffsetAnchoredSequence<string>.FromState(forgedState with
        {
            CompactedDotAnchors = [entry with { Kind = AnchorTranslationKind.Nearest }]
        });

        Assert.HasCount(4, RestorableMerge.Check(compacted.Merge(nearest)).ToState().CompactedDotAnchors);
        Assert.AreEqual(compacted.Merge(nearest), RestorableMerge.Check(nearest.Merge(compacted)));
    }


    /// <summary>
    /// Two previous base offsets that resolve exactly to one base element are refused in both orders on the map of
    /// base offsets too, and an entry naming the nearest position merges.
    /// </summary>
    [TestMethod]
    public void MergeRefusesTwoPreviousOffsetsThatResolveExactlyToOneBaseElement()
    {
        (OffsetAnchoredSequence<string> compacted, _) = Converted();
        OffsetAnchoredSequenceState<string> state = compacted.ToState();
        OffsetAnchoredSequence<string> With(int previousOffset, AnchorTranslationKind kind) => OffsetAnchoredSequence<string>.FromState(state with
        {
            CompactedBaseOffsets = [new OffsetBaseAnchorEntry(previousOffset, new OffsetAnchorState(1, null), kind)]
        });
        OffsetAnchoredSequence<string> first = With(0, AnchorTranslationKind.Exact);
        OffsetAnchoredSequence<string> second = With(1, AnchorTranslationKind.Exact);
        OffsetAnchoredSequence<string> nearest = With(1, AnchorTranslationKind.Nearest);

        Assert.Contains("two elements resolve exactly to the base offset 1", Assert.ThrowsExactly<InvalidOperationException>(() => first.Merge(second)).Message);
        Assert.Contains("two elements resolve exactly to the base offset 1", Assert.ThrowsExactly<InvalidOperationException>(() => second.Merge(first)).Message);
        Assert.HasCount(2, RestorableMerge.Check(first.Merge(nearest)).ToState().CompactedBaseOffsets);
    }


    /// <summary>
    /// One replica that edits two diverged copies mints one dot for two events. The merge refuses a dot that hides
    /// two elements, on one removal axis or across the two, and one that hides an element and is an insert. The
    /// same two edits by two replicas merge.
    /// </summary>
    /// <param name="first">The event of the first copy.</param>
    /// <param name="second">The event of the second copy.</param>
    [TestMethod]
    [DataRow("remove x", "remove y")]
    [DataRow("remove b0", "remove b1")]
    [DataRow("remove x", "remove b0")]
    [DataRow("remove x", "insert")]
    [DataRow("remove b0", "insert")]
    public void MergeRefusesOneDotThatNamesTwoEvents(string first, string second)
    {
        OffsetAnchoredSequence<string> shared = OffsetAnchoredSequence<string>.WithBase(["b0", "b1"]);
        (shared, OffsetAddress x) = shared.InsertAtHead("x", R1);
        (shared, OffsetAddress y) = shared.InsertAtHead("y", R2);
        OffsetAnchoredSequence<string> Edit(string edit, ReplicaId replica) => edit switch
        {
            "remove x" => shared.Remove(x, replica),
            "remove y" => shared.Remove(y, replica),
            "remove b0" => shared.Remove(new OffsetAddress(OffsetAnchor.AtBase(0), 0), replica),
            "remove b1" => shared.Remove(new OffsetAddress(OffsetAnchor.AtBase(1), 0), replica),
            _ => shared.InsertAtHead("n", replica).Result
        };
        OffsetAnchoredSequence<string> one = Edit(first, R2);
        OffsetAnchoredSequence<string> two = Edit(second, R2);
        Assert.AreEqual(one.CausalContext, two.CausalContext, "The two edits did not mint one dot.");

        Assert.Contains("one dot as two events", Assert.ThrowsExactly<InvalidOperationException>(() => one.Merge(two)).Message);
        Assert.Contains("one dot as two events", Assert.ThrowsExactly<InvalidOperationException>(() => two.Merge(one)).Message);

        OffsetAnchoredSequence<string> elsewhere = Edit(second, R3);

        Assert.AreEqual(RestorableMerge.Check(one.Merge(elsewhere)), RestorableMerge.Check(elsewhere.Merge(one)));
    }


    /// <summary>
    /// A replica has seen every dot it minted, so a live address on its own axis above its context names nothing
    /// it can have been given. Its remove would hide one of its own later inserts and is refused, while the same
    /// remove by another replica names an insert that has not arrived there and is recorded.
    /// </summary>
    /// <param name="counter">A counter above the context: the remove's own dot, or the insert after it.</param>
    [TestMethod]
    [DataRow(2L)]
    [DataRow(3L)]
    public void RemoveOfADotTheRemoverHasNotMintedIsRefused(long counter)
    {
        (OffsetAnchoredSequence<string> sequence, _) = OffsetAnchoredSequence<string>.Empty.InsertAtHead("a", R2);

        ArgumentException thrown = Assert.ThrowsExactly<ArgumentException>(() => sequence.Remove(Live(R2, counter), R2));

        Assert.AreEqual("anchor", thrown.ParamName);
        Assert.Contains("on the removing replica's own axis", thrown.Message);

        OffsetAnchoredSequence<string> recorded = sequence.Remove(Live(R2, counter), R1);

        Assert.HasCount(1, recorded.ToState().Tombstones);
        Assert.AreEqual(1, recorded.CausalContext[R1]);
    }


    /// <summary>
    /// An operand holding a vertex, or a tombstone, for a dot the other operand converted into the shared base is
    /// refused in both orders: the element would show twice, or its remove would hide nothing.
    /// </summary>
    /// <param name="tombstoned">Whether the forged operand holds a tombstone rather than a vertex.</param>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void MergeRefusesAVertexOrATombstoneForAConvertedElement(bool tombstoned)
    {
        (OffsetAnchoredSequence<string> compacted, _) = Converted();
        OffsetAnchoredSequenceState<string> state = compacted.ToState();
        OffsetTranslationEntry converted = state.CompactedDotAnchors[1];
        OffsetAnchoredSequence<string> forged = OffsetAnchoredSequence<string>.FromState(state with
        {
            CompactedDotAnchors = [state.CompactedDotAnchors[0], state.CompactedDotAnchors[2]],
            Vertices = tombstoned ? [] : [new OffsetVertexEntry<string>(converted.Consumed, new OffsetAnchorState(-1, null), "x")],
            Tombstones = tombstoned ? [new OffsetTombstoneEntry(converted.Consumed, [])] : []
        });

        Assert.Contains("converted into the base", Assert.ThrowsExactly<InvalidOperationException>(() => compacted.Merge(forged)).Message);
        Assert.Contains("converted into the base", Assert.ThrowsExactly<InvalidOperationException>(() => forged.Merge(compacted)).Message);
    }


    /// <summary>
    /// Two nearest anchors for one dropped dot keep the later position in either operand order.
    /// </summary>
    [TestMethod]
    public void MergeKeepsTheLaterNearestPositionInEitherOrder()
    {
        (OffsetAnchoredSequence<string> later, OffsetAddress x) = Dropped();
        OffsetAnchoredSequenceState<string> state = later.ToState();
        OffsetAnchoredSequence<string> earlier = OffsetAnchoredSequence<string>.FromState(state with
        {
            CompactedDotAnchors = [state.CompactedDotAnchors[0], state.CompactedDotAnchors[1] with { Target = new OffsetAnchorState(-1, null) }, state.CompactedDotAnchors[2]]
        });
        Assert.AreEqual(Translated.Nearest(new OffsetAddress(OffsetAnchor.Head, 0)), earlier.TranslateAnchor(x));

        AnchorTranslation<OffsetAddress> expected = Translated.Nearest(new OffsetAddress(OffsetAnchor.AtBase(0), 1));

        Assert.AreEqual(expected, later.Merge(earlier).TranslateAnchor(x));
        Assert.AreEqual(expected, earlier.Merge(later).TranslateAnchor(x));
        Assert.AreEqual(later.Merge(earlier), earlier.Merge(later));
    }


    /// <summary>
    /// Two sequences that differ only in the kind of one entry, on either map, are unequal and hash apart.
    /// </summary>
    [TestMethod]
    public void EqualityAndHashDistinguishTheKindOnBothMaps()
    {
        (OffsetAnchoredSequence<string> compacted, _) = Converted();
        (OffsetAnchoredSequence<string> edited, _) = compacted.InsertAtHead("h", R1);
        OffsetAnchoredSequence<string> twice = Compact(edited);
        OffsetAnchoredSequenceState<string> state = twice.ToState();
        OffsetAnchoredSequence<string> dotKind = OffsetAnchoredSequence<string>.FromState(state with
        {
            CompactedDotAnchors = state.CompactedDotAnchors.SetItem(0, state.CompactedDotAnchors[0] with { Kind = AnchorTranslationKind.Nearest })
        });
        OffsetAnchoredSequence<string> offsetKind = OffsetAnchoredSequence<string>.FromState(state with
        {
            CompactedBaseOffsets = state.CompactedBaseOffsets.SetItem(0, state.CompactedBaseOffsets[0] with { Kind = AnchorTranslationKind.Nearest })
        });

        Assert.AreEqual(twice, OffsetAnchoredSequence<string>.FromState(state));
        Assert.AreNotEqual(twice, dotKind);
        Assert.AreNotEqual(twice, offsetKind);
        Assert.AreNotEqual(twice.GetHashCode(), dotKind.GetHashCode());
        Assert.AreNotEqual(twice.GetHashCode(), offsetKind.GetHashCode());
    }


    /// <summary>
    /// The base <c>[a, x, c]</c> of generation one with every element converted, and the live address of x kept
    /// from before the compaction.
    /// </summary>
    private static (OffsetAnchoredSequence<string> Compacted, OffsetAddress X) Converted()
    {
        (OffsetAnchoredSequence<string> sequence, OffsetAddress x) = Edited();

        return (Compact(sequence), x);
    }


    /// <summary>
    /// The base <c>[a, c]</c> of generation one whose compaction dropped x with its certified remove, and the live
    /// address of x kept from before the compaction.
    /// </summary>
    private static (OffsetAnchoredSequence<string> Compacted, OffsetAddress X) Dropped()
    {
        (OffsetAnchoredSequence<string> sequence, OffsetAddress x) = Edited();

        return (Compact(sequence.Remove(x, R2)), x);
    }


    private static (OffsetAnchoredSequence<string> Sequence, OffsetAddress X) Edited()
    {
        (OffsetAnchoredSequence<string> sequence, OffsetAddress a) = OffsetAnchoredSequence<string>.Empty.InsertAtHead("a", R1);
        (sequence, OffsetAddress x) = sequence.InsertAfter(a, "x", R1);
        (sequence, _) = sequence.InsertAfter(x, "c", R1);

        return (sequence, x);
    }


    private static OffsetAnchoredSequence<string> Compact(OffsetAnchoredSequence<string> sequence)
    {
        VectorClock frontier = sequence.CausalContext;

        return sequence.Compact(frontier, sequence.CertifiedProjection(frontier));
    }


    /// <summary>Seals a container at its own context and applies the commitment on a second member of the same state.</summary>
    private static (CheckpointedSequence<OffsetAnchoredSequence<string>, string, OffsetAddress> Sealer, CheckpointedSequence<OffsetAnchoredSequence<string>, string, OffsetAddress> Applier) SealAndApply(CheckpointedSequence<OffsetAnchoredSequence<string>, string, OffsetAddress> state)
    {
        Ballot ballot = new(1, R1);
        (CheckpointedSequence<OffsetAnchoredSequence<string>, string, OffsetAddress> sealer, _, ChangeOutcome<CheckpointCommitment> outcome, bool wasSealed) =
            state.Seal(CasPaxosRegister<CheckpointCommitment>.WithAcceptors(3), ballot, state.CausalContext!);
        Assert.IsTrue(wasSealed);

        return (sealer, state.ApplyCommittedSeal(outcome.Value!, ballot));
    }


    private static CheckpointedSequence<OffsetAnchoredSequence<string>, string, OffsetAddress> Sealable()
    {
        return CheckpointedSequence<OffsetAnchoredSequence<string>, string, OffsetAddress>.Create(WellKnownSequenceStrategies.CreateOffset<string>(), Canonicalize, static bytes => SHA256.HashData(bytes.Span));
    }


    private static ReadOnlyMemory<byte> Canonicalize(ImmutableArray<SequenceCheckpointEntry<string>> entries)
    {
        var builder = new StringBuilder();
        foreach(SequenceCheckpointEntry<string> entry in entries)
        {
            builder.Append(Convert.ToHexStringLower(entry.Dot.Replica.AsSpan())).Append(':').Append(entry.Dot.Counter).Append(':').Append(entry.Value).Append('\u001F');
        }

        return Encoding.UTF8.GetBytes(builder.ToString());
    }


    private static void AssertValues(string[] expected, OffsetAnchoredSequence<string> sequence)
    {
        Assert.AreSequenceEqual(expected, sequence.Values.ToArray());
    }


    private static OffsetAddress Live(ReplicaId replica, long counter) => new(OffsetAnchor.AtLive(new Dot(replica, counter)), 0);


    private static DotState StateOf(Dot dot) => new(ImmutableArray.Create(dot.Replica.AsSpan()), dot.Counter);


    private static ReplicaId Replica(byte id)
    {
        Span<byte> buffer = stackalloc byte[ReplicaId.Size];
        buffer[0] = id;

        return ReplicaId.FromSpan(buffer);
    }
}
