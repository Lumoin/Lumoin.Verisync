using Lumoin.Verisync.Core;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// The proposal key's unit suite, which also covers <see cref="ProposerLane"/> because the key's whole
/// order rests on the lane's. The key is Appendix A's tiebreaking approach: priority first, then the
/// proposer identity, so the order is total whenever the identities are distinct. The lane exists because
/// a key must identify at most one value inside an instance, and two concurrent callers on one replica
/// would otherwise attach one key to two values.
/// </summary>
[TestClass]
internal sealed class ProposalKeyTests
{
    /// <summary>
    /// Identities are built from fixed bytes rather than generated, so A sorts below B by ReplicaId's
    /// lexicographic byte order and the direction of every tie-break is a property of the test rather than of
    /// the run.
    /// </summary>
    private static ReplicaId ReplicaA { get; } = Replica(1);
    private static ReplicaId ReplicaB { get; } = Replica(2);


    [TestMethod]
    public void TheFixedReplicasSortInTheDirectionTheseTestsAssume()
    {
        Assert.IsTrue(ReplicaA < ReplicaB);
    }


    [TestMethod]
    public void ANegativeLaneThrowsAtConstruction()
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => _ = new ProposerLane(ReplicaA, ProposerEpoch.First, -1));
    }


    [TestMethod]
    public void ANegativeLaneThrowsThroughAWithExpression()
    {
        //The validating accessor is what makes the copy path as safe as the constructor; without it a
        //restamped lane could carry a value the constructor would have refused.
        ProposerLane lane = ProposerLane.For(ReplicaA);

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => _ = lane with { Lane = -1 });
    }


    [TestMethod]
    public void ForIsLaneZero()
    {
        ProposerLane lane = ProposerLane.For(ReplicaA);

        Assert.AreEqual(ReplicaA, lane.Replica);
        Assert.AreEqual(0, lane.Lane);
        Assert.AreEqual(new ProposerLane(ReplicaA, ProposerEpoch.First, 0), lane);
    }


    [TestMethod]
    public void ForAnEpochIsLaneZeroOfThatEpoch()
    {
        ProposerEpoch epoch = new(5UL);
        ProposerLane lane = ProposerLane.For(ReplicaA, epoch);

        Assert.AreEqual(new ProposerLane(ReplicaA, epoch, 0), lane);
        Assert.AreEqual(epoch, lane.Epoch);
        Assert.AreEqual(ProposerEpoch.First, ProposerLane.For(ReplicaA).Epoch);
        Assert.AreEqual(ProposerLane.For(ReplicaA), ProposerLane.For(ReplicaA, ProposerEpoch.First));
        Assert.AreNotEqual(ProposerLane.For(ReplicaA), lane);
        Assert.AreEqual(lane, ProposerLane.For(ReplicaA) with { Epoch = epoch });
    }


    /// <summary>
    /// The epoch orders between the replica and the lane: a higher replica outranks any epoch, and a higher epoch
    /// outranks any lane.
    /// </summary>
    [TestMethod]
    public void TheEpochOrdersAfterTheReplicaAndBeforeTheLane()
    {
        ProposerLane[] ascending =
        [
            new(ReplicaA, ProposerEpoch.First, 0),
            new(ReplicaA, ProposerEpoch.First, 99),
            new(ReplicaA, new ProposerEpoch(1UL), 0),
            new(ReplicaA, new ProposerEpoch(ulong.MaxValue), 0),
            new(ReplicaB, ProposerEpoch.First, 0)
        ];

        for(int i = 0; i < ascending.Length; i++)
        {
            for(int j = i + 1; j < ascending.Length; j++)
            {
                Assert.IsLessThan(0, ascending[i].CompareTo(ascending[j]));
                Assert.IsGreaterThan(0, ascending[j].CompareTo(ascending[i]));
                Assert.AreNotEqual(ascending[i], ascending[j]);
            }
        }
    }


    /// <summary>
    /// Two keys that differ in the owner's epoch alone are distinct and ordered, which is what keeps the proposal
    /// of a register rebuilt after a restart from sharing a key with the one it replaced.
    /// </summary>
    [TestMethod]
    public void AnEpochDifferenceAloneOrdersTwoKeysOfOneLane()
    {
        ProposalKey first = new(ProposalPriority.Reserved, ProposerLane.For(ReplicaA));
        ProposalKey later = new(ProposalPriority.Reserved, ProposerLane.For(ReplicaA, new ProposerEpoch(1UL)));

        Assert.AreNotEqual(first, later);
        Assert.IsTrue(first < later);
        Assert.IsTrue(later > first);
    }


    [TestMethod]
    public void TheDefaultLaneIsLaneZeroOfTheAllZeroReplica()
    {
        //The zero value is degenerate rather than invalid, and it has to be legal because no accessor can
        //defend a default.
        ProposerLane lane = default;

        Assert.AreEqual(0, lane.Lane);
        Assert.AreEqual(ProposerEpoch.First, lane.Epoch);
        Assert.AreEqual(Replica(0), lane.Replica);
    }


    [TestMethod]
    public void LaneOrderingIsReplicaThenLane()
    {
        ProposerLane lowReplicaHighLane = new(ReplicaA, ProposerEpoch.First, 99);
        ProposerLane highReplicaLowLane = new(ReplicaB, ProposerEpoch.First, 0);

        //The replica dominates: a high lane on the lower replica still sorts below lane zero of the higher.
        Assert.IsTrue(lowReplicaHighLane < highReplicaLowLane);
        Assert.IsTrue(highReplicaLowLane > lowReplicaHighLane);
        Assert.IsLessThan(0, lowReplicaHighLane.CompareTo(highReplicaLowLane));
    }


    [TestMethod]
    public void TwoLanesOfOneReplicaAreOrderedAndDistinct()
    {
        ProposerLane first = new(ReplicaA, ProposerEpoch.First, 0);
        ProposerLane second = new(ReplicaA, ProposerEpoch.First, 1);

        Assert.AreNotEqual(first, second);
        Assert.IsTrue(first < second);
        Assert.IsTrue(first <= second);
        Assert.IsTrue(second >= first);
        Assert.IsFalse(second < first);
        Assert.AreEqual(0, first.CompareTo(first));
    }


    [TestMethod]
    public void PriorityDominatesOwner()
    {
        ProposalKey lowPriorityHighOwner = new(new ProposalPriority(10), ProposerLane.For(ReplicaB));
        ProposalKey highPriorityLowOwner = new(new ProposalPriority(20), ProposerLane.For(ReplicaA));

        Assert.IsTrue(lowPriorityHighOwner < highPriorityLowOwner);
        Assert.IsTrue(highPriorityLowOwner > lowPriorityHighOwner);
    }


    [TestMethod]
    public void OwnerBreaksAPriorityTie()
    {
        ProposalKey byA = new(new ProposalPriority(10), ProposerLane.For(ReplicaA));
        ProposalKey byB = new(new ProposalPriority(10), ProposerLane.For(ReplicaB));

        Assert.AreNotEqual(byA, byB);
        Assert.IsTrue(byA < byB);
        Assert.IsLessThan(0, byA.CompareTo(byB));
        Assert.IsGreaterThan(0, byB.CompareTo(byA));
    }


    [TestMethod]
    public void ALaneDifferenceAloneOrdersTwoKeysOfOneReplica()
    {
        //This is the reason the reserved priority is granted to a lane rather than to a replica: two lanes of
        //one replica are distinct proposer identities and the order over them must be total.
        ProposalKey laneZero = new(ProposalPriority.Reserved, new ProposerLane(ReplicaA, ProposerEpoch.First, 0));
        ProposalKey laneOne = new(ProposalPriority.Reserved, new ProposerLane(ReplicaA, ProposerEpoch.First, 1));

        Assert.AreNotEqual(laneZero, laneOne);
        Assert.IsTrue(laneZero < laneOne);
    }


    [TestMethod]
    public void TheOrderIsTotalOverDistinctKeys()
    {
        ProposalKey[] keys =
        [
            new(ProposalPriority.None, ProposerLane.For(ReplicaA)),
            new(ProposalPriority.Lowest, ProposerLane.For(ReplicaA)),
            new(ProposalPriority.Lowest, ProposerLane.For(ReplicaB)),
            new(new ProposalPriority(7), new ProposerLane(ReplicaA, ProposerEpoch.First, 1)),
            new(new ProposalPriority(7), new ProposerLane(ReplicaB, ProposerEpoch.First, 0)),
            new(ProposalPriority.Reserved, ProposerLane.For(ReplicaA)),
            new(ProposalPriority.Reserved, ProposerLane.For(ReplicaB))
        ];

        //The array is written in ascending order, so every earlier key must compare strictly below every
        //later one and the relation must be antisymmetric on each pair.
        for(int i = 0; i < keys.Length; i++)
        {
            for(int j = i + 1; j < keys.Length; j++)
            {
                Assert.IsLessThan(0, keys[i].CompareTo(keys[j]));
                Assert.IsGreaterThan(0, keys[j].CompareTo(keys[i]));
                Assert.IsTrue(keys[i] < keys[j]);
                Assert.IsTrue(keys[j] > keys[i]);
                Assert.AreNotEqual(keys[i], keys[j]);
            }

            Assert.AreEqual(0, keys[i].CompareTo(keys[i]));
            Assert.IsTrue(keys[i] <= keys[i]);
            Assert.IsTrue(keys[i] >= keys[i]);
        }
    }


    [TestMethod]
    public void WithPriorityReplacesThePriorityAndKeepsTheOwner()
    {
        ProposalKey key = new(ProposalPriority.Reserved, new ProposerLane(ReplicaA, ProposerEpoch.First, 3));

        ProposalKey restamped = key.WithPriority(ProposalPriority.Lowest);

        Assert.AreEqual(ProposalPriority.Lowest, restamped.Priority);
        Assert.AreEqual(key.Owner, restamped.Owner);
    }


    /// <summary>
    /// Pins that <c>operator &gt;</c> is strict: a key must never compare greater than an equal key, even though
    /// <see cref="ProposalKey.CompareTo"/> returns zero for the tie.
    /// </summary>
    [TestMethod]
    public void AKeyIsNotGreaterThanAnEqualKey()
    {
        ProposalKey key = new(new ProposalPriority(10), ProposerLane.For(ReplicaA));
        ProposalKey same = new(new ProposalPriority(10), ProposerLane.For(ReplicaA));

        Assert.AreEqual(0, key.CompareTo(same));
        Assert.IsFalse(key > same);
    }


    /// <summary>
    /// Two proposer lanes with the same replica and the same lane number compare as equal under
    /// <see cref="ProposerLane.CompareTo(ProposerLane)"/>, so neither strict relational operator (<c>&lt;</c>
    /// or <c>&gt;</c>) may report either side as ordered before or after the other, and both inclusive
    /// operators (<c>&lt;=</c> and <c>&gt;=</c>) must report true. Each assertion pins exactly one operator
    /// at the equality boundary.
    /// </summary>
    [TestMethod]
    public void EqualLanesSatisfyEveryOperatorAtTheComparisonBoundary()
    {
        ProposerLane first = new(ReplicaA, ProposerEpoch.First, 3);
        ProposerLane second = new(ReplicaA, ProposerEpoch.First, 3);

        Assert.AreEqual(0, first.CompareTo(second));
        Assert.IsFalse(first < second);
        Assert.IsTrue(first <= second);
        Assert.IsFalse(first > second);
        Assert.IsTrue(first >= second);
    }


    private static ReplicaId Replica(byte id)
    {
        Span<byte> buffer = stackalloc byte[ReplicaId.Size];
        buffer[0] = id;

        return ReplicaId.FromSpan(buffer);
    }
}
