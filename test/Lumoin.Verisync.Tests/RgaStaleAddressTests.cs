using Lumoin.Verisync.Core;
using System.Collections.Immutable;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// What a kept identity does once an RGA compaction has dropped its element, against an insert that has not
/// arrived and a dot that is no element at all.
/// </summary>
[TestClass]
internal sealed class RgaStaleAddressTests
{
    private static ReplicaId R1 { get; } = Replica(1);
    private static ReplicaId R2 { get; } = Replica(2);
    private static ReplicaId R3 { get; } = Replica(3);


    /// <summary>
    /// A remove of a dropped identity changes nothing, clock included, and so does the remove of its nearest
    /// translation, which names a neighbour that stays.
    /// </summary>
    [TestMethod]
    public void RemoveOfADroppedElementChangesNothingAndLeavesTheNeighbour()
    {
        (Rga<string> compacted, Dot a, Dot x) = Dropped();
        AnchorTranslation<Dot> translation = compacted.TranslateAnchor(x)!;

        Assert.AreEqual(Translated.Nearest(a), translation);
        Assert.AreSame(compacted, compacted.Remove(x, R1));
        Assert.AreSame(compacted, compacted.Remove(translation, R1));
        string[] expected = ["a"];
        Assert.AreSequenceEqual(expected, compacted.Values.ToArray());

        //An exact translation names the element, so the same call removes it.
        Assert.IsEmpty(compacted.Remove(compacted.TranslateAnchor(a)!, R1).Values);
        Assert.ThrowsExactly<ArgumentNullException>(() => compacted.Remove((AnchorTranslation<Dot>)null!, R1));
    }


    /// <summary>
    /// A remove of an insert that has not arrived is recorded and binds on arrival, while a dot the context covers
    /// that is no element is refused.
    /// </summary>
    [TestMethod]
    public void RemoveTellsAnInsertThatHasNotArrivedFromADotThatIsNoElement()
    {
        (Rga<string> without, Dot a) = Rga<string>.Empty.InsertAtHead("a", R1);
        (Rga<string> with, Dot x) = without.InsertAfter(a, "x", R1);

        Rga<string> removed = without.Remove(x, R2);
        ArgumentException thrown = Assert.ThrowsExactly<ArgumentException>(() => removed.Remove(new Dot(R2, 1), R1));

        string[] expected = ["a"];
        Assert.AreEqual(1, removed.CausalContext[R2]);
        Assert.AreSequenceEqual(expected, removed.Merge(with).Values.ToArray());
        Assert.AreEqual("id", thrown.ParamName);
        Assert.Contains("could never bind", thrown.Message);
        Assert.AreEqual(1, removed.Remove(new Dot(R2, 2), R1).CausalContext[R1] - removed.CausalContext[R1]);
    }


    /// <summary>An insert after an identity with no element here is refused with the case that occurred.</summary>
    [TestMethod]
    public void InsertAfterAnIdentityWithoutAnElementSaysWhichCaseOccurred()
    {
        (Rga<string> compacted, Dot a, Dot x) = Dropped();

        ArgumentException dropped = Assert.ThrowsExactly<ArgumentException>(() => compacted.InsertAfter(x, "n", R2));
        ArgumentException unseen = Assert.ThrowsExactly<ArgumentException>(() => compacted.InsertAfter(new Dot(R3, 1), "n", R2));
        ArgumentException covered = Assert.ThrowsExactly<ArgumentException>(() => compacted.InsertAfter(new Dot(R2, 1), "n", R2));

        Assert.Contains("TranslateAnchor", dropped.Message);
        Assert.Contains("has not observed", unseen.Message);
        Assert.Contains("causal context covers it", covered.Message);

        string[] expected = ["a", "n"];
        Assert.AreSequenceEqual(expected, compacted.InsertAfter(a, "n", R2).Result.Values.ToArray());
    }


    /// <summary>A frontier this member has not observed is refused; its own context compacts.</summary>
    [TestMethod]
    public void CompactRefusesAFrontierTheContextDoesNotDominate()
    {
        (Rga<string> sequence, _) = Rga<string>.Empty.InsertAtHead("a", R1);
        VectorClock own = sequence.CausalContext;
        VectorClock ahead = own.Increment(R2);

        InvalidOperationException thrown = Assert.ThrowsExactly<InvalidOperationException>(() => sequence.Compact(ahead, sequence.CertifiedProjection(ahead)));

        Assert.Contains("does not dominate the frontier", thrown.Message);
        Assert.AreEqual(sequence, sequence.Compact(own, sequence.CertifiedProjection(own)));
    }


    /// <summary>
    /// A singleton translation needs a positive, covered dropped dot named once; the span shape carries the same
    /// rules.
    /// </summary>
    [TestMethod]
    public void FromRunStateRefusesASingletonTranslationNoCompactionWrites()
    {
        VectorClockState context = new([new ReplicaCounterEntry(Bytes(R1), 3)]);
        RgaRunEntry<string> run = new(DotStateOf(R1, 1), null, ["a"]);
        RgaTranslationEntry valid = new(DotStateOf(R1, 3), DotStateOf(R1, 1));

        Rga<string> loaded = Rga<string>.FromRunState(State([valid]), maxSpanDots: 0);
        ArgumentException zero = Assert.ThrowsExactly<ArgumentException>(() => Rga<string>.FromRunState(State([valid with { Dropped = DotStateOf(R1, 0) }]), maxSpanDots: 0));
        ArgumentException uncovered = Assert.ThrowsExactly<ArgumentException>(() => Rga<string>.FromRunState(State([valid with { Dropped = DotStateOf(R1, 4) }]), maxSpanDots: 0));
        ArgumentException twice = Assert.ThrowsExactly<ArgumentException>(() => Rga<string>.FromRunState(State([valid, valid]), maxSpanDots: 0));

        Assert.AreEqual(Translated.Nearest(new Dot(R1, 1)), loaded.TranslateAnchor(new Dot(R1, 3)));
        Assert.Contains("must be positive", zero.Message);
        Assert.Contains("not covered by the context", uncovered.Message);
        Assert.Contains("more than one translation", twice.Message);

        RgaRunState<string> State(ImmutableArray<RgaTranslationEntry> translations)
        {
            return new RgaRunState<string>(context, [run], [], [], translations, []);
        }
    }


    /// <summary>The compacted array <c>[a]</c> whose compaction dropped x with its certified remove.</summary>
    private static (Rga<string> Compacted, Dot A, Dot X) Dropped()
    {
        (Rga<string> sequence, Dot a) = Rga<string>.Empty.InsertAtHead("a", R1);
        (sequence, Dot x) = sequence.InsertAfter(a, "x", R1);
        sequence = sequence.Remove(x, R2);
        VectorClock frontier = sequence.CausalContext;

        return (sequence.Compact(frontier, sequence.CertifiedProjection(frontier)), a, x);
    }


    private static ImmutableArray<byte> Bytes(ReplicaId replica) => ImmutableArray.Create(replica.AsSpan());


    private static DotState DotStateOf(ReplicaId replica, int counter) => new(Bytes(replica), counter);


    private static ReplicaId Replica(byte id)
    {
        Span<byte> buffer = stackalloc byte[ReplicaId.Size];
        buffer[0] = id;

        return ReplicaId.FromSpan(buffer);
    }
}
