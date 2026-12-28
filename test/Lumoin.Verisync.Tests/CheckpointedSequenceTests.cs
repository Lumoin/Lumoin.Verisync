using Lumoin.Verisync.Core;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;

namespace Lumoin.Verisync.Tests;

[TestClass]
internal sealed class CheckpointedSequenceTests
{
    private static ReplicaId R1 { get; } = Replica(1);
    private static ReplicaId R2 { get; } = Replica(2);


    [TestMethod]
    public void CreateGivesEmptyLiveAndNoCheckpoint()
    {
        CheckpointedSequence<Rga<string>, string, Dot> sequence = NewSequence();

        Assert.IsEmpty(sequence.Values);
        Assert.IsEmpty(sequence.Checkpoint);
        Assert.IsNull(sequence.CheckpointBallot);
        Assert.AreEqual(WellKnownSequenceStrategies.RgaV3, sequence.StrategyId);
    }


    [TestMethod]
    public void CreateRejectsNullArguments()
    {
        SequenceCrdtContext<Rga<string>, string, Dot> context = WellKnownSequenceStrategies.CreateRga<string>();

        Assert.ThrowsExactly<ArgumentNullException>(() => CheckpointedSequence<Rga<string>, string, Dot>.Create(null!, Canonicalize, Sha256));
        Assert.ThrowsExactly<ArgumentNullException>(() => CheckpointedSequence<Rga<string>, string, Dot>.Create(context, null!, Sha256));
        Assert.ThrowsExactly<ArgumentNullException>(() => CheckpointedSequence<Rga<string>, string, Dot>.Create(context, Canonicalize, null!));
    }


    [TestMethod]
    public void TheRgaStrategyIdentifierIsPinned()
    {
        //The identifier is part of the replication contract: changing it is a protocol break, so it is
        //pinned literally here, not referenced through the constant it must equal.
        Assert.AreEqual("verisync.sequence.rga.v3", WellKnownSequenceStrategies.CreateRga<string>().StrategyId);
    }


    /// <summary>The run-length strategy's identifier is pinned literally, as the other two are.</summary>
    [TestMethod]
    public void TheCompactableRgaStrategyIdentifierIsPinned()
    {
        Assert.AreEqual("verisync.sequence.rga-rle.v3", WellKnownSequenceStrategies.CreateRgaRle<string>().StrategyId);
    }


    [TestMethod]
    public void TheOffsetStrategyIdentifierIsPinned()
    {
        //Published identifiers never change meaning, so a change of semantics or state shape is a new one.
        Assert.AreEqual("verisync.sequence.offset.v3", WellKnownSequenceStrategies.CreateOffset<string>().StrategyId);
    }


    [TestMethod]
    public void EditsAccumulateInLive()
    {
        (CheckpointedSequence<Rga<string>, string, Dot> withA, Dot idA) = NewSequence().InsertAtHead("A", R1);
        (CheckpointedSequence<Rga<string>, string, Dot> withB, _) = withA.InsertAfter(idA, "B", R1);

        string[] expected = ["A", "B"];
        Assert.AreSequenceEqual(expected, withB.Values.ToArray());
        Assert.IsEmpty(withB.Checkpoint);
    }


    [TestMethod]
    public void RemoveDeletesFromLive()
    {
        (CheckpointedSequence<Rga<string>, string, Dot> withA, Dot idA) = NewSequence().InsertAtHead("A", R1);

        CheckpointedSequence<Rga<string>, string, Dot> removed = withA.Remove(idA, R1);

        Assert.IsEmpty(removed.Values);
    }


    [TestMethod]
    public void CausalContextIsTheLiveClockForRgaAndNullWithoutTheDelegate()
    {
        //The rga strategy wires the causal-context accessor, so the container advertises the live sequence's
        //clock; after one head insert on R1 the clock reads one on R1's axis.
        (CheckpointedSequence<Rga<string>, string, Dot> withA, _) = NewSequence().InsertAtHead("A", R1);
        Assert.IsNotNull(withA.CausalContext);
        Assert.AreEqual(1, withA.CausalContext![R1]);

        //The offset strategy advertises a live causal context too, and its dotted removes tick it through the
        //container wiring: one insert plus one remove reads two on R1's axis.
        CheckpointedSequence<OffsetAnchoredSequence<string>, string, OffsetAddress> offset =
            CheckpointedSequence<OffsetAnchoredSequence<string>, string, OffsetAddress>.Create(
                WellKnownSequenceStrategies.CreateOffset<string>(), Canonicalize, Sha256);
        (CheckpointedSequence<OffsetAnchoredSequence<string>, string, OffsetAddress> withOffsetA, OffsetAddress offsetAnchor) = offset.InsertAtHead("A", R1);
        Assert.IsNotNull(withOffsetA.CausalContext);
        Assert.AreEqual(1, withOffsetA.CausalContext![R1]);
        CheckpointedSequence<OffsetAnchoredSequence<string>, string, OffsetAddress> offsetRemoved = withOffsetA.Remove(offsetAnchor, R1);
        Assert.AreEqual(2, offsetRemoved.CausalContext![R1]);

        //A context built without the delegate advertises none.
        SequenceCrdtContext<OffsetAnchoredSequence<string>, string, OffsetAddress> wired = WellKnownSequenceStrategies.CreateOffset<string>();
        CheckpointedSequence<OffsetAnchoredSequence<string>, string, OffsetAddress> bare =
            CheckpointedSequence<OffsetAnchoredSequence<string>, string, OffsetAddress>.Create(new SequenceCrdtContext<OffsetAnchoredSequence<string>, string, OffsetAddress>
            {
                StrategyId = wired.StrategyId,
                Empty = wired.Empty,
                InsertAtHead = wired.InsertAtHead,
                InsertAfter = wired.InsertAfter,
                Remove = wired.Remove,
                Merge = wired.Merge,
                Values = wired.Values
            }, Canonicalize, Sha256);
        Assert.IsNull(bare.CausalContext);
    }


    /// <summary>
    /// A sealed checkpoint's content stays in the compactable strategy's live sequence; edits after the seal
    /// accumulate live while the recorded checkpoint holds the sealed dotted content.
    /// </summary>
    [TestMethod]
    public void EditsAfterCheckpointStayInLive()
    {
        (CheckpointedSequence<Rga<string>, string, Dot> withA, Dot idA) = Sealable().InsertAtHead("A", R1);
        (CheckpointedSequence<Rga<string>, string, Dot> withB, Dot idB) = withA.InsertAfter(idA, "B", R1);
        CasPaxosRegister<CheckpointCommitment> register = CasPaxosRegister<CheckpointCommitment>.WithAcceptors(3);
        (CheckpointedSequence<Rga<string>, string, Dot> afterSeal, _, _, _) = withB.Seal(register, new Ballot(1, R1), withB.CausalContext!);

        (CheckpointedSequence<Rga<string>, string, Dot> edited, _) = afterSeal.InsertAfter(idB, "C", R1);

        string[] liveExpected = ["A", "B", "C"];
        string[] checkpointExpected = ["A", "B"];
        Assert.AreSequenceEqual(liveExpected, edited.Values.ToArray());
        Assert.AreSequenceEqual(checkpointExpected, CheckpointValues(edited.Checkpoint));
    }


    [TestMethod]
    public void MergeConvergesLiveAcrossReplicas()
    {
        (CheckpointedSequence<Rga<string>, string, Dot> a, _) = NewSequence().InsertAtHead("A", R1);
        (CheckpointedSequence<Rga<string>, string, Dot> b, _) = NewSequence().InsertAtHead("B", R2);

        CheckpointedSequence<Rga<string>, string, Dot> merged = a.Merge(b);

        Assert.HasCount(2, merged.Values);
        Assert.Contains("A", merged.Values);
        Assert.Contains("B", merged.Values);
    }


    /// <summary>
    /// Two seals on an ascending frontier chain leave the later checkpoint recorded at the higher ballot;
    /// merging the earlier container with the later one keeps that later checkpoint.
    /// </summary>
    [TestMethod]
    public void MergeKeepsLaterCheckpoint()
    {
        CasPaxosRegister<CheckpointCommitment> register = CasPaxosRegister<CheckpointCommitment>.WithAcceptors(3);
        (CheckpointedSequence<Rga<string>, string, Dot> withA, Dot idA) = Sealable().InsertAtHead("A", R1);
        (CheckpointedSequence<Rga<string>, string, Dot> earlier, CasPaxosRegister<CheckpointCommitment> register1, _, _) = withA.Seal(register, new Ballot(1, R1), withA.CausalContext!);
        (CheckpointedSequence<Rga<string>, string, Dot> withB, _) = earlier.InsertAfter(idA, "B", R1);
        (CheckpointedSequence<Rga<string>, string, Dot> later, _, _, _) = withB.Seal(register1, new Ballot(2, R1), withB.CausalContext!);

        CheckpointedSequence<Rga<string>, string, Dot> merged = earlier.Merge(later);

        Assert.AreEqual(new Ballot(2, R1), merged.CheckpointBallot);
        string[] expected = ["A", "B"];
        Assert.AreSequenceEqual(expected, CheckpointValues(merged.Checkpoint));
        Assert.AreEqual(later.Commitment, merged.Commitment);
    }


    [TestMethod]
    public void MergingDifferentStrategiesFailsClosed()
    {
        //The strategy is part of the replication contract: replicas running different strategies do not
        //degrade, they silently diverge, so the mismatch must throw rather than merge.
        SequenceCrdtContext<Rga<string>, string, Dot> variant = WellKnownSequenceStrategies.CreateRga<string>();
        CheckpointedSequence<Rga<string>, string, Dot> standard = NewSequence();
        CheckpointedSequence<Rga<string>, string, Dot> renamed = CheckpointedSequence<Rga<string>, string, Dot>.Create(new SequenceCrdtContext<Rga<string>, string, Dot>
        {
            StrategyId = "verisync.sequence.rga.v3-experimental",
            Empty = variant.Empty,
            InsertAtHead = variant.InsertAtHead,
            InsertAfter = variant.InsertAfter,
            Remove = variant.Remove,
            Merge = variant.Merge,
            Values = variant.Values
        }, Canonicalize, Sha256);

        Assert.ThrowsExactly<InvalidOperationException>(() => standard.Merge(renamed));
    }


    [TestMethod]
    public void MergeRejectsNull()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() => NewSequence().Merge(null!));
    }


    [TestMethod]
    public void SealRejectsNullRegister()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() => Sealable().Seal(null!, new Ballot(1, R1), VectorClock.Empty));
    }


    /// <summary>
    /// The container's probe checks exist independently of the strategy guard: RGA's Compact never
    /// imposes an insert-quiescence precondition, so with a hand-built context whose probe constantly
    /// reports one unstable insert, any quiescence throw below can only come from the container itself —
    /// both from Seal and from ApplyCommittedSeal with an honestly-built commitment whose dominance,
    /// chain, and digest checks all pass.
    /// </summary>
    [TestMethod]
    public void TheContainerRefusesToSealWhenTheProbeReportsInstability()
    {
        SequenceCrdtContext<Rga<string>, string, Dot> wired = WellKnownSequenceStrategies.CreateRgaRle<string>();
        var probed = new SequenceCrdtContext<Rga<string>, string, Dot>
        {
            StrategyId = wired.StrategyId,
            Empty = wired.Empty,
            InsertAtHead = wired.InsertAtHead,
            InsertAfter = wired.InsertAfter,
            Remove = wired.Remove,
            Merge = wired.Merge,
            Values = wired.Values,
            Compact = wired.Compact,
            TranslateAnchor = wired.TranslateAnchor,
            CausalContext = wired.CausalContext,
            CertifyProjection = wired.CertifyProjection,
            UnstableInserts = static (_, _) => [new Dot(R1, 99)]
        };
        (CheckpointedSequence<Rga<string>, string, Dot> withA, _) =
            CheckpointedSequence<Rga<string>, string, Dot>.Create(probed, Canonicalize, Sha256).InsertAtHead("A", R1);
        VectorClock frontier = withA.CausalContext!;
        CasPaxosRegister<CheckpointCommitment> register = CasPaxosRegister<CheckpointCommitment>.WithAcceptors(3);

        Assert.ThrowsExactly<InvalidOperationException>(() => withA.Seal(register, new Ballot(1, R1), frontier));

        //The probe-refused Seal ran no consensus round, so the register is untouched: a probe-less context
        //over the same delegates seals it at the same frontier as the register's first commitment.
        var probeless = new SequenceCrdtContext<Rga<string>, string, Dot>
        {
            StrategyId = wired.StrategyId,
            Empty = wired.Empty,
            InsertAtHead = wired.InsertAtHead,
            InsertAfter = wired.InsertAfter,
            Remove = wired.Remove,
            Merge = wired.Merge,
            Values = wired.Values,
            Compact = wired.Compact,
            TranslateAnchor = wired.TranslateAnchor,
            CausalContext = wired.CausalContext,
            CertifyProjection = wired.CertifyProjection
        };
        (CheckpointedSequence<Rga<string>, string, Dot> probelessA, _) =
            CheckpointedSequence<Rga<string>, string, Dot>.Create(probeless, Canonicalize, Sha256).InsertAtHead("A", R1);
        (_, _, ChangeOutcome<CheckpointCommitment> probelessOutcome, bool probelessSealed) =
            probelessA.Seal(register, new Ballot(1, R1), frontier);
        Assert.IsTrue(probelessSealed);
        Assert.AreEqual(frontier, probelessOutcome.Value!.Frontier);

        var committed = new CheckpointCommitment(frontier, Sha256(Canonicalize(withA.Live.CertifiedProjection(frontier))));
        Assert.ThrowsExactly<InvalidOperationException>(() => withA.ApplyCommittedSeal(committed, new Ballot(1, R1)));
    }


    /// <summary>
    /// The digest check runs before the probe in ApplyCommittedSeal: with the probe wired to throw a
    /// marker exception and a mismatched digest, the digest-first order surfaces the digest's
    /// InvalidOperationException; a probe-first implementation would surface NotSupportedException.
    /// </summary>
    /// <remarks>
    /// The ordering is pinned by exception type alone.
    /// </remarks>
    [TestMethod]
    public void TheDigestCheckPrecedesTheProbeInApplyCommittedSeal()
    {
        SequenceCrdtContext<Rga<string>, string, Dot> wired = WellKnownSequenceStrategies.CreateRgaRle<string>();
        var probed = new SequenceCrdtContext<Rga<string>, string, Dot>
        {
            StrategyId = wired.StrategyId,
            Empty = wired.Empty,
            InsertAtHead = wired.InsertAtHead,
            InsertAfter = wired.InsertAfter,
            Remove = wired.Remove,
            Merge = wired.Merge,
            Values = wired.Values,
            Compact = wired.Compact,
            TranslateAnchor = wired.TranslateAnchor,
            CausalContext = wired.CausalContext,
            CertifyProjection = wired.CertifyProjection,
            UnstableInserts = static (_, _) => throw new NotSupportedException()
        };
        (CheckpointedSequence<Rga<string>, string, Dot> withA, _) =
            CheckpointedSequence<Rga<string>, string, Dot>.Create(probed, Canonicalize, Sha256).InsertAtHead("A", R1);
        VectorClock frontier = withA.CausalContext!;

        ReadOnlyMemory<byte> mismatched = new byte[] { 1, 2, 3 };
        var committed = new CheckpointCommitment(frontier, mismatched);

        Assert.ThrowsExactly<InvalidOperationException>(() => withA.ApplyCommittedSeal(committed, new Ballot(1, R1)));
    }


    /// <summary>
    /// A sealer asked to seal a frontier above its own causal context refuses before it certifies anything, so
    /// no proposal reaches the register.
    /// </summary>
    [TestMethod]
    public void SealRefusesAFrontierTheSealerHasNotObserved()
    {
        SequenceCrdtContext<Rga<string>, string, Dot> wired = WellKnownSequenceStrategies.CreateRgaRle<string>();
        int certified = 0;
        var counting = new SequenceCrdtContext<Rga<string>, string, Dot>
        {
            StrategyId = wired.StrategyId,
            Empty = wired.Empty,
            InsertAtHead = wired.InsertAtHead,
            InsertAfter = wired.InsertAfter,
            Remove = wired.Remove,
            Merge = wired.Merge,
            Values = wired.Values,
            Compact = wired.Compact,
            TranslateAnchor = wired.TranslateAnchor,
            CausalContext = wired.CausalContext,
            CertifyProjection = (sequence, frontier) =>
            {
                certified++;

                return wired.CertifyProjection!(sequence, frontier);
            }
        };
        (CheckpointedSequence<Rga<string>, string, Dot> withA, _) =
            CheckpointedSequence<Rga<string>, string, Dot>.Create(counting, Canonicalize, Sha256).InsertAtHead("A", R1);
        CasPaxosRegister<CheckpointCommitment> register = CasPaxosRegister<CheckpointCommitment>.WithAcceptors(3);

        Assert.ThrowsExactly<InvalidOperationException>(() => withA.Seal(register, new Ballot(1, R1), withA.CausalContext!.Increment(R2)));
        Assert.ThrowsExactly<InvalidOperationException>(() => withA.Seal(register, new Ballot(1, R1), VectorClock.Empty.Increment(R2)));
        Assert.AreEqual(0, certified);
    }


    /// <summary>A frontier equal to or below the sealer's causal context seals.</summary>
    [TestMethod]
    public void SealAcceptsAFrontierAtOrBelowTheSealersContext()
    {
        (CheckpointedSequence<Rga<string>, string, Dot> withA, Dot idA) = Sealable().InsertAtHead("A", R1);
        (CheckpointedSequence<Rga<string>, string, Dot> withB, _) = withA.InsertAfter(idA, "B", R1);

        (_, _, _, bool equalSealed) = withB.Seal(CasPaxosRegister<CheckpointCommitment>.WithAcceptors(3), new Ballot(1, R1), withB.CausalContext!);
        (_, _, _, bool belowSealed) = withB.Seal(CasPaxosRegister<CheckpointCommitment>.WithAcceptors(3), new Ballot(1, R1), withA.CausalContext!);

        Assert.IsTrue(equalSealed);
        Assert.IsTrue(belowSealed);
    }


    /// <summary>
    /// A strategy that certifies and compacts but exposes no causal context cannot be sealed or apply a seal,
    /// because the container cannot tell whether the member has observed the frontier. The same strategy with the
    /// context wired does both.
    /// </summary>
    [TestMethod]
    public void SealingRequiresTheStrategyToExposeItsCausalContext()
    {
        SequenceCrdtContext<Rga<string>, string, Dot> wired = WellKnownSequenceStrategies.CreateRgaRle<string>();
        SequenceCrdtContext<Rga<string>, string, Dot> With(SequenceCausalContextDelegate<Rga<string>>? causalContext) => new()
        {
            StrategyId = wired.StrategyId,
            Empty = wired.Empty,
            InsertAtHead = wired.InsertAtHead,
            InsertAfter = wired.InsertAfter,
            Remove = wired.Remove,
            Merge = wired.Merge,
            Values = wired.Values,
            Compact = wired.Compact,
            CausalContext = causalContext,
            CertifyProjection = wired.CertifyProjection
        };
        (CheckpointedSequence<Rga<string>, string, Dot> blind, _) = CheckpointedSequence<Rga<string>, string, Dot>.Create(With(null), Canonicalize, Sha256).InsertAtHead("A", R1);
        (CheckpointedSequence<Rga<string>, string, Dot> sighted, _) = CheckpointedSequence<Rga<string>, string, Dot>.Create(With(wired.CausalContext), Canonicalize, Sha256).InsertAtHead("A", R1);
        VectorClock frontier = sighted.CausalContext!;
        CasPaxosRegister<CheckpointCommitment> register = CasPaxosRegister<CheckpointCommitment>.WithAcceptors(3);

        (_, _, ChangeOutcome<CheckpointCommitment> outcome, bool wasSealed) = sighted.Seal(register, new Ballot(1, R1), frontier);
        InvalidOperationException sealing = Assert.ThrowsExactly<InvalidOperationException>(() => blind.Seal(register, new Ballot(1, R1), frontier));
        InvalidOperationException applying = Assert.ThrowsExactly<InvalidOperationException>(() => blind.ApplyCommittedSeal(outcome.Value!, new Ballot(1, R1)));

        Assert.IsTrue(wasSealed);
        Assert.IsNotNull(sighted.ApplyCommittedSeal(outcome.Value!, new Ballot(1, R1)).Commitment);
        Assert.Contains("exposes no causal context", sealing.Message);
        Assert.Contains("exposes no causal context", applying.Message);
    }


    /// <summary>
    /// The zero ballot names no round, so a commitment cannot have been learned at it; the first ballot can.
    /// </summary>
    [TestMethod]
    public void ApplyCommittedSealRefusesTheZeroBallot()
    {
        (CheckpointedSequence<Rga<string>, string, Dot> withA, _) = Sealable().InsertAtHead("A", R1);
        (_, _, ChangeOutcome<CheckpointCommitment> outcome, _) = withA.Seal(CasPaxosRegister<CheckpointCommitment>.WithAcceptors(3), new Ballot(1, R1), withA.CausalContext!);

        ArgumentException thrown = Assert.ThrowsExactly<ArgumentException>(() => withA.ApplyCommittedSeal(outcome.Value!, default));

        Assert.AreEqual("ballot", thrown.ParamName);
        Assert.AreEqual(new Ballot(1, R1), withA.ApplyCommittedSeal(outcome.Value!, new Ballot(1, R1)).CheckpointBallot);
    }


    /// <summary>
    /// A commitment above the recorded one is refused at a ballot that does not rise, and applied at one that
    /// does. A repeat of the recorded commitment at an earlier ballot leaves the higher ballot standing, so a
    /// merge still prefers this container's checkpoint.
    /// </summary>
    [TestMethod]
    public void ApplyCommittedSealKeepsTheBallotAlignedWithTheChain()
    {
        CasPaxosRegister<CheckpointCommitment> register = CasPaxosRegister<CheckpointCommitment>.WithAcceptors(3);
        (CheckpointedSequence<Rga<string>, string, Dot> withA, Dot idA) = Sealable().InsertAtHead("A", R1);
        (CheckpointedSequence<Rga<string>, string, Dot> first, CasPaxosRegister<CheckpointCommitment> next, ChangeOutcome<CheckpointCommitment> firstOutcome, _) = withA.Seal(register, new Ballot(2, R1), withA.CausalContext!);
        (CheckpointedSequence<Rga<string>, string, Dot> withB, _) = first.InsertAfter(idA, "B", R1);
        (_, _, ChangeOutcome<CheckpointCommitment> secondOutcome, bool secondSealed) = withB.Seal(next, new Ballot(3, R1), withB.CausalContext!);
        Assert.IsTrue(secondSealed);

        InvalidOperationException thrown = Assert.ThrowsExactly<InvalidOperationException>(() => withB.ApplyCommittedSeal(secondOutcome.Value!, new Ballot(2, R1)));

        Assert.Contains("the pair is misaligned", thrown.Message);
        Assert.AreEqual(new Ballot(3, R1), withB.ApplyCommittedSeal(secondOutcome.Value!, new Ballot(3, R1)).CheckpointBallot);
        Assert.AreEqual(new Ballot(2, R1), first.ApplyCommittedSeal(firstOutcome.Value!, new Ballot(1, R1)).CheckpointBallot);
        Assert.AreEqual(new Ballot(4, R1), first.ApplyCommittedSeal(firstOutcome.Value!, new Ballot(4, R1)).CheckpointBallot);
    }


    /// <summary>
    /// A register that never held the document's commitments chooses a later seal at any ballot. A seal whose
    /// ballot does not rise above the recorded one, or whose frontier is behind it, leaves the container
    /// unchanged, and one that extends the chain is recorded.
    /// </summary>
    [TestMethod]
    public void SealOverAnotherRegisterRecordsOnlyWhatExtendsTheChain()
    {
        (CheckpointedSequence<Rga<string>, string, Dot> withA, Dot idA) = Sealable().InsertAtHead("A", R1);
        (CheckpointedSequence<Rga<string>, string, Dot> withB, _) = withA.InsertAfter(idA, "B", R1);
        VectorClock recordedAt = withB.CausalContext!;
        (CheckpointedSequence<Rga<string>, string, Dot> recorded, _, _, bool wasSealed) = withB.Seal(Fresh(), new Ballot(5, R1), recordedAt);
        Assert.IsTrue(wasSealed);
        (CheckpointedSequence<Rga<string>, string, Dot> later, _) = recorded.InsertAfter(idA, "C", R1);
        VectorClock ahead = later.CausalContext!;

        foreach((int round, VectorClock frontier) in new[] { (2, ahead), (5, ahead), (6, withA.CausalContext!) })
        {
            (CheckpointedSequence<Rga<string>, string, Dot> refused, _, ChangeOutcome<CheckpointCommitment> outcome, bool isSealed) = later.Seal(Fresh(), new Ballot(round, R1), frontier);

            Assert.IsTrue(outcome.IsChosen);
            Assert.AreEqual(frontier, outcome.Value!.Frontier, "Another commitment was chosen, so the chain rule was not what refused the seal.");
            Assert.IsFalse(isSealed);
            Assert.AreSame(later, refused);
        }

        (CheckpointedSequence<Rga<string>, string, Dot> extended, _, _, bool extends) = later.Seal(Fresh(), new Ballot(6, R1), ahead);

        Assert.IsTrue(extends);
        Assert.AreEqual(new Ballot(6, R1), extended.CheckpointBallot);
        Assert.AreEqual(ahead, extended.Commitment!.Frontier);

        (CheckpointedSequence<Rga<string>, string, Dot> repeated, _, _, bool repeats) = later.Seal(Fresh(), new Ballot(2, R1), recordedAt);

        Assert.IsTrue(repeats);
        Assert.AreEqual(new Ballot(5, R1), repeated.CheckpointBallot, "A repeat learned at an earlier ballot lowered the recorded one.");

        static CasPaxosRegister<CheckpointCommitment> Fresh() => CasPaxosRegister<CheckpointCommitment>.WithAcceptors(3);
    }


    /// <summary>
    /// A strategy that wires no translation states that its anchors survive unchanged, so the container answers
    /// each anchor exactly with itself.
    /// </summary>
    [TestMethod]
    public void TranslateAnchorIsTheExactIdentityForAStrategyWithoutTranslation()
    {
        (CheckpointedSequence<Rga<string>, string, Dot> withA, Dot idA) = NewSequence().InsertAtHead("A", R1);

        Assert.AreEqual(Translated.Exact(idA), withA.TranslateAnchor(idA));
        Assert.IsEmpty(withA.Remove(withA.TranslateAnchor(idA)!, R1).Values);
        Assert.ThrowsExactly<ArgumentNullException>(() => withA.TranslateAnchor(null!));
        Assert.ThrowsExactly<ArgumentNullException>(() => withA.Remove((AnchorTranslation<Dot>)null!, R1));
    }


    /// <summary>
    /// The container refuses a null anchor under its own parameter name, also over a strategy whose translation
    /// names the parameter differently.
    /// </summary>
    [TestMethod]
    public void TranslateAnchorNamesItsOwnParameterWhenTheAnchorIsNull()
    {
        CheckpointedSequence<OffsetAnchoredSequence<string>, string, OffsetAddress> offset =
            CheckpointedSequence<OffsetAnchoredSequence<string>, string, OffsetAddress>.Create(
                WellKnownSequenceStrategies.CreateOffset<string>(), Canonicalize, Sha256);

        ArgumentNullException thrown = Assert.ThrowsExactly<ArgumentNullException>(() => offset.TranslateAnchor(null!));

        Assert.AreEqual("anchor", thrown.ParamName);
    }


    /// <summary>
    /// Two containers with identical live content, checkpoint, and commitment but different checkpoint
    /// ballots are never equal.
    /// </summary>
    [TestMethod]
    public void EqualsRequiresMatchingCheckpointBallot()
    {
        (CheckpointedSequence<Rga<string>, string, Dot> withA, _) = Sealable().InsertAtHead("a", R1);
        CasPaxosRegister<CheckpointCommitment> register = CasPaxosRegister<CheckpointCommitment>.WithAcceptors(3);
        (_, _, ChangeOutcome<CheckpointCommitment> outcome, bool wasSealed) =
            withA.Seal(register, new Ballot(1, R1), withA.CausalContext!);
        Assert.IsTrue(wasSealed);

        CheckpointedSequence<Rga<string>, string, Dot> appliedAtBallot1 = withA.ApplyCommittedSeal(outcome.Value!, new Ballot(1, R1));
        CheckpointedSequence<Rga<string>, string, Dot> appliedAtBallot2 = withA.ApplyCommittedSeal(outcome.Value!, new Ballot(2, R1));

        Assert.IsFalse(appliedAtBallot1.Equals(appliedAtBallot2));
    }


    /// <summary>Returns a typed null so the strongly typed Equals overload is chosen over Equals(object).</summary>
    private static CheckpointedSequence<Rga<string>, string, Dot>? NullSequence() => null;


    /// <summary>
    /// Equals against a null other is always false, never a coincidental true.
    /// </summary>
    [TestMethod]
    public void EqualsReturnsFalseForNull()
    {
        CheckpointedSequence<Rga<string>, string, Dot> sequence = NewSequence();

        Assert.IsFalse(sequence.Equals(NullSequence()));
    }


    /// <summary>
    /// Seal's own ArgumentNullException.ThrowIfNull(stabilityFrontier) guard fires, and reports its own
    /// parameter name, independently of what a wired CertifyProjection delegate would do with a null frontier.
    /// </summary>
    [TestMethod]
    public void SealRejectsNullFrontierEvenWhenTheStrategyDelegateIgnoresIt()
    {
        SequenceCrdtContext<Rga<string>, string, Dot> wired = WellKnownSequenceStrategies.CreateRga<string>();
        var permissive = new SequenceCrdtContext<Rga<string>, string, Dot>
        {
            StrategyId = wired.StrategyId,
            Empty = wired.Empty,
            InsertAtHead = wired.InsertAtHead,
            InsertAfter = wired.InsertAfter,
            Remove = wired.Remove,
            Merge = wired.Merge,
            Values = wired.Values,
            Compact = static (sequence, _, _) => sequence,
            CertifyProjection = static (_, _) => ImmutableArray<SequenceCheckpointEntry<string>>.Empty
        };
        (CheckpointedSequence<Rga<string>, string, Dot> withA, _) =
            CheckpointedSequence<Rga<string>, string, Dot>.Create(permissive, Canonicalize, Sha256).InsertAtHead("A", R1);
        CasPaxosRegister<CheckpointCommitment> register = CasPaxosRegister<CheckpointCommitment>.WithAcceptors(3);

        ArgumentNullException thrown = Assert.ThrowsExactly<ArgumentNullException>(() => withA.Seal(register, new Ballot(1, R1), null!));

        Assert.AreEqual("stabilityFrontier", thrown.ParamName);
    }


    /// <summary>
    /// Two otherwise-identical containers under different strategy identifiers are never equal: the strategy
    /// is part of the replication contract, not incidental state.
    /// </summary>
    [TestMethod]
    public void EqualsRequiresMatchingStrategyId()
    {
        SequenceCrdtContext<Rga<string>, string, Dot> variant = WellKnownSequenceStrategies.CreateRga<string>();
        CheckpointedSequence<Rga<string>, string, Dot> standard = NewSequence();
        CheckpointedSequence<Rga<string>, string, Dot> renamed = CheckpointedSequence<Rga<string>, string, Dot>.Create(new SequenceCrdtContext<Rga<string>, string, Dot>
        {
            StrategyId = "verisync.sequence.rga.v3-equals-probe",
            Empty = variant.Empty,
            InsertAtHead = variant.InsertAtHead,
            InsertAfter = variant.InsertAfter,
            Remove = variant.Remove,
            Merge = variant.Merge,
            Values = variant.Values
        }, Canonicalize, Sha256);

        Assert.IsFalse(standard.Equals(renamed));
    }


    /// <summary>Pins that two distinct SequenceCheckpointEntry instances with different dots and values are not equal.</summary>
    [TestMethod]
    public void SequenceCheckpointEntryEqualsReturnsFalseForDifferentContentAtADifferentReference()
    {
        var first = new SequenceCheckpointEntry<string>(new DotState(ImmutableArray.Create<byte>(1), 1), "A");
        var second = new SequenceCheckpointEntry<string>(new DotState(ImmutableArray.Create<byte>(2), 2), "B");

        Assert.IsFalse(first.Equals(second));
    }


    /// <summary>Pins that the dot's counter feeds the hash code.</summary>
    [TestMethod]
    public void SequenceCheckpointEntryHashCodeReflectsTheDotCounter()
    {
        var first = new SequenceCheckpointEntry<string>(new DotState(ImmutableArray.Create<byte>(7), 1), "A");
        var second = new SequenceCheckpointEntry<string>(new DotState(ImmutableArray.Create<byte>(7), 2), "A");

        Assert.AreNotEqual(first.GetHashCode(), second.GetHashCode());
    }


    /// <summary>
    /// A strategy that certifies no projection cannot apply a committed seal either: the plain non-compacting
    /// RGA strategy throws, just as Seal does.
    /// </summary>
    [TestMethod]
    public void ApplyCommittedSealRequiresACertifyingStrategy()
    {
        CheckpointedSequence<Rga<string>, string, Dot> plainRga =
            CheckpointedSequence<Rga<string>, string, Dot>.Create(WellKnownSequenceStrategies.CreateRga<string>(), Canonicalize, Sha256);
        var committed = new CheckpointCommitment(VectorClock.Empty, new byte[] { 1 });

        Assert.ThrowsExactly<InvalidOperationException>(() => plainRga.ApplyCommittedSeal(committed, new Ballot(1, R1)));
    }


    /// <summary>
    /// Sealing is refused under a strategy that lacks either one of the two delegates and wires everything else
    /// sealing needs.
    /// </summary>
    /// <param name="missing">The delegate the strategy does not wire.</param>
    [TestMethod]
    [DataRow(nameof(SequenceCrdtContext<,,>.CertifyProjection))]
    [DataRow(nameof(SequenceCrdtContext<,,>.Compact))]
    public void SealRefusesAStrategyWithoutCertifyOrWithoutCompact(string missing)
    {
        (CheckpointedSequence<Rga<string>, string, Dot> withA, _) =
            CheckpointedSequence<Rga<string>, string, Dot>.Create(StrategyWithout(missing), Canonicalize, Sha256).InsertAtHead("A", R1);
        CasPaxosRegister<CheckpointCommitment> register = CasPaxosRegister<CheckpointCommitment>.WithAcceptors(3);

        Assert.ThrowsExactly<InvalidOperationException>(() => withA.Seal(register, new Ballot(1, R1), VectorClock.Empty));
    }


    /// <summary>
    /// A member whose causal context does not dominate the committed frontier must refuse to apply, even when
    /// a permissive CertifyProjection delegate would otherwise let its digest coincide -- the dominance guard
    /// is the only thing standing between a lagging member and a silent, wrong apply.
    /// </summary>
    [TestMethod]
    public void ApplyCommittedSealRefusesAMemberThatHasNotCaughtUp()
    {
        SequenceCrdtContext<Rga<string>, string, Dot> wired = WellKnownSequenceStrategies.CreateRgaRle<string>();
        var permissive = new SequenceCrdtContext<Rga<string>, string, Dot>
        {
            StrategyId = wired.StrategyId,
            Empty = wired.Empty,
            InsertAtHead = wired.InsertAtHead,
            InsertAfter = wired.InsertAfter,
            Remove = wired.Remove,
            Merge = wired.Merge,
            Values = wired.Values,
            Compact = static (sequence, _, _) => sequence,
            CausalContext = wired.CausalContext,
            CertifyProjection = static (_, _) => ImmutableArray<SequenceCheckpointEntry<string>>.Empty
        };
        (CheckpointedSequence<Rga<string>, string, Dot> lagging, _) =
            CheckpointedSequence<Rga<string>, string, Dot>.Create(permissive, Canonicalize, Sha256).InsertAtHead("b", R2);
        ReadOnlyMemory<byte> emptyDigest = Sha256(Canonicalize(ImmutableArray<SequenceCheckpointEntry<string>>.Empty));
        var committed = new CheckpointCommitment(VectorClock.Empty.Increment(R1), emptyDigest);

        Assert.ThrowsExactly<InvalidOperationException>(() => lagging.ApplyCommittedSeal(committed, new Ballot(1, R1)));
    }


    /// <summary>
    /// Applying a committed seal whose digest matches is refused under a strategy that lacks either one of the two
    /// delegates and wires everything else applying needs.
    /// </summary>
    /// <param name="missing">The delegate the strategy does not wire.</param>
    [TestMethod]
    [DataRow(nameof(SequenceCrdtContext<,,>.CertifyProjection))]
    [DataRow(nameof(SequenceCrdtContext<,,>.Compact))]
    public void ApplyCommittedSealRefusesAStrategyWithoutCertifyOrWithoutCompact(string missing)
    {
        (CheckpointedSequence<Rga<string>, string, Dot> withA, _) =
            CheckpointedSequence<Rga<string>, string, Dot>.Create(StrategyWithout(missing), Canonicalize, Sha256).InsertAtHead("A", R1);
        var committed = new CheckpointCommitment(VectorClock.Empty, Sha256(Canonicalize(withA.Live.CertifiedProjection(VectorClock.Empty))));

        Assert.ThrowsExactly<InvalidOperationException>(() => withA.ApplyCommittedSeal(committed, new Ballot(1, R1)));
    }


    /// <summary>
    /// Two containers with different live content are never equal, even though neither reference is null and
    /// neither is the other's own instance.
    /// </summary>
    [TestMethod]
    public void EqualsIsFalseForDifferentLiveContent()
    {
        (CheckpointedSequence<Rga<string>, string, Dot> withA, _) = NewSequence().InsertAtHead("A", R1);
        (CheckpointedSequence<Rga<string>, string, Dot> withB, _) = NewSequence().InsertAtHead("B", R2);

        Assert.IsFalse(withA.Equals(withB));
    }


    /// <summary>Pins that a matching counter and value are not enough when the replica bytes differ: both dot conjuncts are required.</summary>
    [TestMethod]
    public void SequenceCheckpointEntryEqualsRequiresTheReplicaBytesToMatchWhenTheCounterAndValueAgree()
    {
        var first = new SequenceCheckpointEntry<string>(new DotState(ImmutableArray.Create<byte>(4), 9), "same");
        var second = new SequenceCheckpointEntry<string>(new DotState(ImmutableArray.Create<byte>(5), 9), "same");

        Assert.IsFalse(first.Equals(second));
    }


    /// <summary>
    /// Adopt validates each of its non-live arguments independently, the same shape as Create's own null
    /// checks.
    /// </summary>
    [TestMethod]
    public void AdoptRejectsNullArguments()
    {
        SequenceCrdtContext<Rga<string>, string, Dot> context = WellKnownSequenceStrategies.CreateRga<string>();

        Assert.ThrowsExactly<ArgumentNullException>(() => CheckpointedSequence<Rga<string>, string, Dot>.Adopt(null!, Canonicalize, Sha256, context.Empty));
        Assert.ThrowsExactly<ArgumentNullException>(() => CheckpointedSequence<Rga<string>, string, Dot>.Adopt(context, null!, Sha256, context.Empty));
        Assert.ThrowsExactly<ArgumentNullException>(() => CheckpointedSequence<Rga<string>, string, Dot>.Adopt(context, Canonicalize, null!, context.Empty));
    }


    /// <summary>
    /// A proposal at a frontier behind the already-committed one must be refused even when its digest happens
    /// to coincide with the recorded digest -- only an equal frontier makes a digest match idempotent.
    /// </summary>
    [TestMethod]
    public void ABehindProposalWithACoincidentallyMatchingDigestIsRefused()
    {
        SequenceCrdtContext<Rga<string>, string, Dot> wired = WellKnownSequenceStrategies.CreateRgaRle<string>();
        var constantDigestContext = new SequenceCrdtContext<Rga<string>, string, Dot>
        {
            StrategyId = wired.StrategyId,
            Empty = wired.Empty,
            InsertAtHead = wired.InsertAtHead,
            InsertAfter = wired.InsertAfter,
            Remove = wired.Remove,
            Merge = wired.Merge,
            Values = wired.Values,
            Compact = static (sequence, _, _) => sequence,
            CausalContext = wired.CausalContext,
            //Ignores the frontier it is passed and always certifies over the sequence's own full causal
            //context, so two seals on the same live state propose byte-identical digests no matter which
            //frontier each names -- isolating the frontier-order check from the digest check.
            CertifyProjection = static (sequence, _) => sequence.CertifiedProjection(sequence.CausalContext)
        };
        (CheckpointedSequence<Rga<string>, string, Dot> withA, _) =
            CheckpointedSequence<Rga<string>, string, Dot>.Create(constantDigestContext, Canonicalize, Sha256).InsertAtHead("A", R1);
        VectorClock ahead = withA.CausalContext!;
        CasPaxosRegister<CheckpointCommitment> register = CasPaxosRegister<CheckpointCommitment>.WithAcceptors(3);

        (_, CasPaxosRegister<CheckpointCommitment> registerAfterFirst, _, bool firstSealed) =
            withA.Seal(register, new Ballot(1, R1), ahead);
        Assert.IsTrue(firstSealed);

        (_, _, ChangeOutcome<CheckpointCommitment> secondOutcome, bool secondSealed) =
            withA.Seal(registerAfterFirst, new Ballot(2, R1), VectorClock.Empty);

        Assert.IsFalse(secondSealed);
        Assert.AreEqual(ahead, secondOutcome.Value!.Frontier);
    }


    /// <summary>
    /// A reseal at an equal frontier with a matching digest exposes its local proposal instance as the chosen commitment.
    /// </summary>
    [TestMethod]
    public void AResealWithMatchingFrontierAndDigestExposesTheLocalCommitmentInstance()
    {
        (CheckpointedSequence<Rga<string>, string, Dot> withA, _) = Sealable().InsertAtHead("A", R1);
        VectorClock frontier = withA.CausalContext!;
        CasPaxosRegister<CheckpointCommitment> register = CasPaxosRegister<CheckpointCommitment>.WithAcceptors(3);
        var firstSeal = withA.Seal(register, new Ballot(1, R1), frontier);
        Assert.IsTrue(firstSeal.Sealed);
        Assert.IsNotNull(firstSeal.Outcome.Value);

        var reseal = firstSeal.Sequence.Seal(firstSeal.Register, new Ballot(2, R1), frontier);

        Assert.IsTrue(reseal.Sealed);
        Assert.IsNotNull(reseal.Sequence.Commitment);
        Assert.AreEqual(firstSeal.Outcome.Value, reseal.Sequence.Commitment);
        Assert.AreNotSame(firstSeal.Outcome.Value, reseal.Sequence.Commitment);
        Assert.AreSame(reseal.Sequence.Commitment, reseal.Outcome.Value);
    }

    /// <summary>
    /// Two containers whose checkpoint content is byte-identical (both empty) but whose recorded commitment
    /// differs -- same digest, different frontier -- must not compare equal: an equal checkpoint does not
    /// stand in for an equal commitment.
    /// </summary>
    [TestMethod]
    public void EqualsRequiresMatchingCommitmentNotOnlyCheckpoint()
    {
        CasPaxosRegister<CheckpointCommitment> registerA = CasPaxosRegister<CheckpointCommitment>.WithAcceptors(3);
        (CheckpointedSequence<Rga<string>, string, Dot> sealedA, _, _, bool aSealed) =
            Sealable().Seal(registerA, new Ballot(1, R1), VectorClock.Empty);
        Assert.IsTrue(aSealed);

        CasPaxosRegister<CheckpointCommitment> registerB = CasPaxosRegister<CheckpointCommitment>.WithAcceptors(3);
        (CheckpointedSequence<Rga<string>, string, Dot> withA, Dot idA) = Sealable().InsertAtHead("A", R1);
        CheckpointedSequence<Rga<string>, string, Dot> removed = withA.Remove(idA, R1);
        (CheckpointedSequence<Rga<string>, string, Dot> sealedB, _, _, bool bSealed) =
            removed.Seal(registerB, new Ballot(1, R1), removed.CausalContext!);
        Assert.IsTrue(bSealed);

        Assert.IsEmpty(sealedA.Checkpoint);
        Assert.IsEmpty(sealedB.Checkpoint);
        Assert.AreNotEqual(sealedA.Commitment, sealedB.Commitment);
        Assert.IsFalse(sealedA.Equals(sealedB));
    }


    /// <summary>Pins that equal values with a different dot are not equal: the dot conjuncts must also hold.</summary>
    [TestMethod]
    public void SequenceCheckpointEntryEqualsRequiresTheDotToMatchWhenValuesAreEqual()
    {
        var first = new SequenceCheckpointEntry<string>(new DotState(ImmutableArray.Create<byte>(3), 7), "left");
        var second = new SequenceCheckpointEntry<string>(new DotState(ImmutableArray.Create<byte>(9), 7), "left");

        Assert.IsFalse(first.Equals(second));
    }


    /// <summary>Pins that the value feeds the hash code.</summary>
    [TestMethod]
    public void SequenceCheckpointEntryHashCodeReflectsTheValue()
    {
        var first = new SequenceCheckpointEntry<string>(new DotState(ImmutableArray.Create<byte>(7), 5), "A");
        var second = new SequenceCheckpointEntry<string>(new DotState(ImmutableArray.Create<byte>(7), 5), "B");

        Assert.AreNotEqual(first.GetHashCode(), second.GetHashCode());
    }


    /// <summary>Pins that the replica bytes feed the hash code, following this repository's AreNotEqual hash-discrimination convention.</summary>
    [TestMethod]
    public void SequenceCheckpointEntryHashCodeReflectsTheReplicaBytes()
    {
        var first = new SequenceCheckpointEntry<string>(new DotState(ImmutableArray.Create<byte>(1), 3), "A");
        var second = new SequenceCheckpointEntry<string>(new DotState(ImmutableArray.Create<byte>(2), 3), "A");

        Assert.AreNotEqual(first.GetHashCode(), second.GetHashCode());
    }


    /// <summary>
    /// UnstableInserts null-checks its frontier through the container's own guard, before consulting the
    /// strategy: a seamless strategy (no wired probe) still throws on a null frontier rather than returning
    /// its null slot.
    /// </summary>
    [TestMethod]
    public void UnstableInsertsRejectsNullFrontierOnASeamlessStrategy()
    {
        CheckpointedSequence<Rga<string>, string, Dot> seamless = NewSequence();

        Assert.ThrowsExactly<ArgumentNullException>(() => seamless.UnstableInserts(null!));
    }


    /// <summary>
    /// Two containers that record different commitments at one ballot are refused in both operand orders, whether
    /// the commitments differ in the frontier or in the digest alone.
    /// </summary>
    /// <remarks>
    /// Each conflicting operand differs from the one the accepted merge takes by one part of its commitment. The
    /// live sequences of all of them merge, so only the commitment rule refuses.
    /// </remarks>
    [TestMethod]
    public void MergeRefusesDifferentCommitmentsAtOneBallot()
    {
        Ballot tie = new(5, R1);
        (CheckpointedSequence<Rga<string>, string, Dot> withA, Dot idA) = Sealable().InsertAtHead("a", R1);
        (CheckpointedSequence<Rga<string>, string, Dot> withB, _) = withA.InsertAfter(idA, "b", R1);
        VectorClock frontier = withA.CausalContext!;
        CheckpointedSequence<Rga<string>, string, Dot> recorded = SealAt(withB, frontier);
        CheckpointedSequence<Rga<string>, string, Dot> same = SealAt(withA, frontier);

        CheckpointedSequence<Rga<string>, string, Dot> otherFrontier = SealAt(withB, withB.CausalContext!);

        //The other encoder gives the same content another digest at the same frontier.
        CheckpointedSequence<Rga<string>, string, Dot> otherEncoder = CheckpointedSequence<Rga<string>, string, Dot>.Adopt(
            WellKnownSequenceStrategies.CreateRgaRle<string>(), static entries => (byte[])[1, .. Canonicalize(entries).Span], Sha256, withB.Live);
        CheckpointedSequence<Rga<string>, string, Dot> otherDigest = SealAt(otherEncoder, frontier);

        Assert.AreEqual(recorded.Commitment, same.Commitment);
        Assert.AreEqual(recorded.Commitment!.Frontier, otherDigest.Commitment!.Frontier);
        CheckpointedSequence<Rga<string>, string, Dot> accepted = recorded.Merge(same);
        Assert.AreEqual(tie, accepted.CheckpointBallot);
        Assert.AreEqual(accepted, same.Merge(recorded));

        foreach(CheckpointedSequence<Rga<string>, string, Dot> conflicting in new[] { otherFrontier, otherDigest })
        {
            Assert.AreEqual(recorded.CheckpointBallot, conflicting.CheckpointBallot);
            Assert.AreNotEqual(recorded.Commitment, conflicting.Commitment);
            _ = recorded.Live.Merge(conflicting.Live);

            Assert.Contains("different commitments at one ballot", Assert.ThrowsExactly<InvalidOperationException>(() => recorded.Merge(conflicting)).Message);
            Assert.Contains("different commitments at one ballot", Assert.ThrowsExactly<InvalidOperationException>(() => conflicting.Merge(recorded)).Message);
        }

        CheckpointedSequence<Rga<string>, string, Dot> SealAt(CheckpointedSequence<Rga<string>, string, Dot> sequence, VectorClock at)
        {
            (CheckpointedSequence<Rga<string>, string, Dot> container, _, _, bool isSealed) = sequence.Seal(CasPaxosRegister<CheckpointCommitment>.WithAcceptors(3), tie, at);
            Assert.IsTrue(isSealed);

            return container;
        }
    }


    /// <summary>
    /// A container recorded at a higher ballot merges when its frontier dominates or equals the one recorded at the
    /// lower ballot, and is refused in both operand orders when its frontier is behind or concurrent to it.
    /// </summary>
    /// <remarks>
    /// Every higher operand is sealed over one live sequence at one ballot, so they differ only in the frontier.
    /// Their live sequences all merge with the lower operand's, so only the chain rule refuses.
    /// </remarks>
    [TestMethod]
    public void MergeRefusesAHigherBallotWhoseFrontierLeavesTheChain()
    {
        (CheckpointedSequence<Rga<string>, string, Dot> withA, Dot idA) = Sealable().InsertAtHead("a", R1);
        (CheckpointedSequence<Rga<string>, string, Dot> withB, _) = withA.InsertAfter(idA, "b", R1);
        (CheckpointedSequence<Rga<string>, string, Dot> withC, _) = withB.InsertAfter(idA, "c", R2);
        VectorClock recordedAt = withB.CausalContext!;
        VectorClock above = withC.CausalContext!;
        VectorClock behind = withA.CausalContext!;
        VectorClock concurrent = behind.Merge(VectorClock.FromState(new VectorClockState([new ReplicaCounterEntry([.. R2.AsSpan()], above[R2])])));
        Assert.AreEqual(Causality.After, above.Compare(recordedAt));
        Assert.AreEqual(Causality.Before, behind.Compare(recordedAt));
        Assert.AreEqual(Causality.Concurrent, concurrent.Compare(recordedAt));
        CheckpointedSequence<Rga<string>, string, Dot> lower = SealAt(withB, new Ballot(5, R1), recordedAt);

        foreach(VectorClock frontier in new[] { above, recordedAt })
        {
            CheckpointedSequence<Rga<string>, string, Dot> higher = SealAt(withC, new Ballot(6, R1), frontier);
            CheckpointedSequence<Rga<string>, string, Dot> merged = lower.Merge(higher);

            Assert.AreEqual(merged, higher.Merge(lower));
            Assert.AreEqual(higher.CheckpointBallot, merged.CheckpointBallot);
            Assert.AreEqual(higher.Commitment, merged.Commitment);
            Assert.AreSequenceEqual(higher.Checkpoint.ToArray(), merged.Checkpoint.ToArray());
            Assert.HasCount(3, RestorableMerge.Check(merged.Live).Values);
        }

        foreach(VectorClock frontier in new[] { behind, concurrent })
        {
            CheckpointedSequence<Rga<string>, string, Dot> higher = SealAt(withC, new Ballot(6, R1), frontier);
            _ = lower.Live.Merge(higher.Live);

            Assert.Contains("form a chain", Assert.ThrowsExactly<InvalidOperationException>(() => lower.Merge(higher)).Message);
            Assert.Contains("form a chain", Assert.ThrowsExactly<InvalidOperationException>(() => higher.Merge(lower)).Message);
        }

        static CheckpointedSequence<Rga<string>, string, Dot> SealAt(CheckpointedSequence<Rga<string>, string, Dot> sequence, Ballot ballot, VectorClock at)
        {
            (CheckpointedSequence<Rga<string>, string, Dot> container, _, _, bool isSealed) = sequence.Seal(CasPaxosRegister<CheckpointCommitment>.WithAcceptors(3), ballot, at);
            Assert.IsTrue(isSealed);

            return container;
        }
    }


    /// <summary>
    /// The chain rule is checked before the live sequences merge, so a refused container never reaches the
    /// strategy, and an accepted one does.
    /// </summary>
    [TestMethod]
    public void MergeChecksTheChainBeforeTheLiveSequences()
    {
        SequenceCrdtContext<Rga<string>, string, Dot> wired = WellKnownSequenceStrategies.CreateRgaRle<string>();
        int merges = 0;
        var counting = new SequenceCrdtContext<Rga<string>, string, Dot>
        {
            StrategyId = wired.StrategyId,
            Empty = wired.Empty,
            InsertAtHead = wired.InsertAtHead,
            InsertAfter = wired.InsertAfter,
            Remove = wired.Remove,
            Merge = (left, right) =>
            {
                merges++;

                return wired.Merge(left, right);
            },
            Values = wired.Values,
            Compact = wired.Compact,
            CausalContext = wired.CausalContext,
            CertifyProjection = wired.CertifyProjection
        };
        (CheckpointedSequence<Rga<string>, string, Dot> withA, _) =
            CheckpointedSequence<Rga<string>, string, Dot>.Create(counting, Canonicalize, Sha256).InsertAtHead("a", R1);
        (CheckpointedSequence<Rga<string>, string, Dot> low, _, _, _) = withA.Seal(CasPaxosRegister<CheckpointCommitment>.WithAcceptors(3), new Ballot(5, R1), withA.CausalContext!);
        (CheckpointedSequence<Rga<string>, string, Dot> behind, _, _, _) = withA.Seal(CasPaxosRegister<CheckpointCommitment>.WithAcceptors(3), new Ballot(6, R1), VectorClock.Empty);
        (CheckpointedSequence<Rga<string>, string, Dot> level, _, _, _) = withA.Seal(CasPaxosRegister<CheckpointCommitment>.WithAcceptors(3), new Ballot(6, R1), withA.CausalContext!);

        Assert.ThrowsExactly<InvalidOperationException>(() => low.Merge(behind));
        Assert.AreEqual(0, merges);

        _ = low.Merge(level);
        Assert.AreEqual(1, merges);
    }


    /// <summary>
    /// A sealer and a member that applied its commitment at the same ballot merge to one container in both operand
    /// orders after further edits on each side, and the merged live sequence restores to itself.
    /// </summary>
    [TestMethod]
    public void MergeAcceptsOneCommitmentAtOneBallot()
    {
        Ballot ballot = new(5, R1);
        (CheckpointedSequence<Rga<string>, string, Dot> withA, Dot idA) = Sealable().InsertAtHead("a", R1);
        (CheckpointedSequence<Rga<string>, string, Dot> sealer, _, ChangeOutcome<CheckpointCommitment> outcome, bool isSealed) =
            withA.Seal(CasPaxosRegister<CheckpointCommitment>.WithAcceptors(3), ballot, withA.CausalContext!);
        Assert.IsTrue(isSealed);
        (CheckpointedSequence<Rga<string>, string, Dot> one, _) = sealer.InsertAfter(idA, "b", R1);
        (CheckpointedSequence<Rga<string>, string, Dot> two, _) = withA.ApplyCommittedSeal(outcome.Value!, ballot).InsertAfter(idA, "c", R2);

        CheckpointedSequence<Rga<string>, string, Dot> merged = one.Merge(two);

        Assert.AreEqual(merged, two.Merge(one));
        Assert.AreEqual(ballot, merged.CheckpointBallot);
        Assert.AreEqual(outcome.Value, merged.Commitment);
        string[] expected = ["a"];
        Assert.AreSequenceEqual(expected, CheckpointValues(merged.Checkpoint));
        Assert.HasCount(3, RestorableMerge.Check(merged.Live).Values);
    }


    /// <summary>
    /// Merging the later container with the earlier one -- this call's own checkpoint outranks the argument's --
    /// keeps this container's own checkpoint content, not the argument's: the branch is not always the "other"
    /// arm.
    /// </summary>
    [TestMethod]
    public void MergeKeepsThisCheckpointWhenItsBallotIsHigher()
    {
        CasPaxosRegister<CheckpointCommitment> register = CasPaxosRegister<CheckpointCommitment>.WithAcceptors(3);
        (CheckpointedSequence<Rga<string>, string, Dot> withA, Dot idA) = Sealable().InsertAtHead("A", R1);
        (CheckpointedSequence<Rga<string>, string, Dot> earlier, CasPaxosRegister<CheckpointCommitment> register1, _, _) =
            withA.Seal(register, new Ballot(1, R1), withA.CausalContext!);
        (CheckpointedSequence<Rga<string>, string, Dot> withB, _) = earlier.InsertAfter(idA, "B", R1);
        (CheckpointedSequence<Rga<string>, string, Dot> later, _, _, _) =
            withB.Seal(register1, new Ballot(2, R1), withB.CausalContext!);

        CheckpointedSequence<Rga<string>, string, Dot> merged = later.Merge(earlier);

        Assert.AreEqual(later.CheckpointBallot, merged.CheckpointBallot);
        Assert.AreEqual(later.Commitment, merged.Commitment);
        string[] expected = ["A", "B"];
        Assert.AreSequenceEqual(expected, CheckpointValues(merged.Checkpoint));
    }


    /// <summary>Pins that comparing a checkpoint entry against a null other is never equal, even though the strongly-typed overload accepts null.</summary>
    [TestMethod]
    public void SequenceCheckpointEntryEqualsReturnsFalseForNull()
    {
        var entry = new SequenceCheckpointEntry<string>(new DotState(ImmutableArray.Create<byte>(1), 1), "A");

        Assert.IsFalse(entry.Equals(NullEntry()));
    }


    /// <summary>Returns a typed null so the strongly typed Equals overload is chosen over Equals(object).</summary>
    private static SequenceCheckpointEntry<string>? NullEntry() => null;


    private static CheckpointedSequence<Rga<string>, string, Dot> NewSequence()
    {
        return CheckpointedSequence<Rga<string>, string, Dot>.Create(WellKnownSequenceStrategies.CreateRga<string>(), Canonicalize, Sha256);
    }


    private static CheckpointedSequence<Rga<string>, string, Dot> Sealable()
    {
        return CheckpointedSequence<Rga<string>, string, Dot>.Create(WellKnownSequenceStrategies.CreateRgaRle<string>(), Canonicalize, Sha256);
    }


    /// <summary>Builds the sealable strategy without one delegate that sealing needs.</summary>
    /// <param name="missing">The name of the delegate to leave out.</param>
    /// <returns>The strategy.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="missing"/> names neither delegate.</exception>
    private static SequenceCrdtContext<Rga<string>, string, Dot> StrategyWithout(string missing)
    {
        SequenceCrdtContext<Rga<string>, string, Dot> wired = WellKnownSequenceStrategies.CreateRgaRle<string>();
        if(missing is not (nameof(wired.CertifyProjection) or nameof(wired.Compact)))
        {
            throw new ArgumentOutOfRangeException(nameof(missing), missing, "The name is of neither delegate.");
        }

        return new SequenceCrdtContext<Rga<string>, string, Dot>
        {
            StrategyId = wired.StrategyId,
            Empty = wired.Empty,
            InsertAtHead = wired.InsertAtHead,
            InsertAfter = wired.InsertAfter,
            Remove = wired.Remove,
            Merge = wired.Merge,
            Values = wired.Values,
            CausalContext = wired.CausalContext,
            Compact = missing == nameof(wired.Compact) ? null : wired.Compact,
            CertifyProjection = missing == nameof(wired.CertifyProjection) ? null : wired.CertifyProjection
        };
    }


    private static string[] CheckpointValues(ImmutableArray<SequenceCheckpointEntry<string>> checkpoint)
    {
        var values = new string[checkpoint.Length];
        for(int i = 0; i < checkpoint.Length; i++)
        {
            values[i] = checkpoint[i].Value;
        }

        return values;
    }


    /// <summary>
    /// Encodes each dotted entry deterministically as dot replica hex, counter, and value, so equal checkpoints
    /// produce equal canonical bytes on every replica.
    /// </summary>
    private static ReadOnlyMemory<byte> Canonicalize(ImmutableArray<SequenceCheckpointEntry<string>> entries)
    {
        var builder = new StringBuilder();
        foreach(SequenceCheckpointEntry<string> entry in entries)
        {
            builder.Append(Convert.ToHexStringLower(entry.Dot.Replica.AsSpan()));
            builder.Append(':');
            builder.Append(entry.Dot.Counter);
            builder.Append(':');
            builder.Append(entry.Value);
            builder.Append('\u001F');
        }

        return Encoding.UTF8.GetBytes(builder.ToString());
    }


    private static ReadOnlyMemory<byte> Sha256(ReadOnlyMemory<byte> canonicalBytes) => SHA256.HashData(canonicalBytes.Span);


    private static ReplicaId Replica(byte id)
    {
        Span<byte> buffer = stackalloc byte[ReplicaId.Size];
        buffer[0] = id;

        return ReplicaId.FromSpan(buffer);
    }
}
