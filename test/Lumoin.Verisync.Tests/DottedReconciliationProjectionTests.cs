using Lumoin.Base;
using Lumoin.Verisync.Core;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Diagnostics.Metrics;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// Deterministic coverage of the wire-free dotted-entry projection and reverse index: the round-trip that
/// turns a pinned <see cref="DottedVersionVectorSetState{T}"/> into a present-entry digest set with a
/// digest-to-entry lookup, the cross-replica purity that makes a shared entry project to a byte-identical
/// item, the foundational symmetric-difference law that an item differs between two projections exactly when
/// the entry's presence differs, the injectivity that distinct dots yield distinct items and a digest
/// collision fails closed, the causal-context passthrough, the construction validation surface, and the
/// pooled memory accountability that the framing scratch is rented and returned within the constructor so the
/// rental ledger balances. The value type is <see cref="string"/>, canonicalized to UTF-8 bytes; the digest
/// is SHA-256 over the pinned replica-counter-value frame; the contract is the 32-byte content-hash default.
/// </summary>
/// <remarks>
/// The accountability test observes the library's process-global rental instruments, so the class is marked
/// <see cref="DoNotParallelizeAttribute"/> to keep its measurement totals free of rentals emitted by other
/// pool-using tests running concurrently — the same isolation the other metric-observing suites use.
/// </remarks>
[TestClass]
[DoNotParallelize]
internal sealed class DottedReconciliationProjectionTests
{
    private static ReconciliationContract ContentHashContract { get; } = ReconciliationContract.ContentHashDefault;

    /// <summary>
    /// The pinned canonical value frame is UTF-8 of the string; the dot alone still distinguishes two entries
    /// sharing a value, so the value bytes may even be empty.
    /// </summary>
    private static CanonicalizeReconciliationValueDelegate<string> CanonicalizeUtf8 { get; } =
        static value => Encoding.UTF8.GetBytes(value);

    /// <summary>
    /// The production digest: SHA-256 of the frame, exactly 32 bytes, matching the content-hash contract width.
    /// </summary>
    private static ComputeDigestDelegate Sha256Digest { get; } =
        static frame => SHA256.HashData(frame.Span).AsMemory();

    private static ReplicaId R1 { get; } = Replica(1);

    private static ReplicaId R2 { get; } = Replica(2);

    private static ReplicaId R3 { get; } = Replica(3);


    [TestMethod]
    public void ProjectionRoundTripsEveryEntryAndRejectsAnUnknownItem()
    {
        //A state with several entries minted under fixed replica ids over advancing counters.
        DottedVersionVectorSetState<string> state = DottedVersionVectorSet<string>.Empty
            .Add(R1, "alpha")
            .Add(R2, "beta")
            .Add(R1, "gamma")
            .Add(R3, "delta")
            .ToState();

        DottedReconciliationProjection<string> projection = new(state, ContentHashContract, Sha256Digest, CanonicalizeUtf8, BaseMemoryPool.Shared);

        //One item per present entry, each exactly the contract width.
        Assert.AreEqual(state.Entries.Length, projection.Count);
        Assert.HasCount(projection.Count, projection.Items);
        foreach(ReadOnlyMemory<byte> item in projection.Items)
        {
            Assert.HasCount(ContentHashContract.ItemWidth, item);
        }

        //Every produced item resolves back to a present entry; the resolved entry is one of the state's own.
        HashSet<string> entryKeys = [.. state.Entries.Select(EntryKey)];
        foreach(ReadOnlyMemory<byte> item in projection.Items)
        {
            Assert.IsTrue(projection.TryResolve(item, out DottedEntry<string>? entry));
            Assert.IsNotNull(entry);
            Assert.Contains(EntryKey(entry), entryKeys);
        }

        //An unknown item — a 32-byte digest of bytes no entry frames — resolves to false and null, and a
        //default (empty) item never throws.
        ReadOnlyMemory<byte> unknown = SHA256.HashData(Encoding.UTF8.GetBytes("absent")).AsMemory();
        Assert.IsFalse(projection.TryResolve(unknown, out DottedEntry<string>? missing));
        Assert.IsNull(missing);

        Assert.IsFalse(projection.TryResolve(default, out DottedEntry<string>? empty));
        Assert.IsNull(empty);
    }


    [TestMethod]
    public void TheSameEntryProjectsToAByteIdenticalItemFromTwoIndependentStates()
    {
        //Two independently built states that both contain the SAME (replica, counter, value) entry: a single
        //add of "shared" under R1 mints the dot (R1, 1) in each, plus a disjoint extra entry per side so the
        //states are otherwise different.
        DottedVersionVectorSetState<string> left = DottedVersionVectorSet<string>.Empty
            .Add(R1, "shared")
            .Add(R2, "left-only")
            .ToState();

        DottedVersionVectorSetState<string> right = DottedVersionVectorSet<string>.Empty
            .Add(R1, "shared")
            .Add(R3, "right-only")
            .ToState();

        DottedReconciliationProjection<string> leftProjection = new(left, ContentHashContract, Sha256Digest, CanonicalizeUtf8, BaseMemoryPool.Shared);
        DottedReconciliationProjection<string> rightProjection = new(right, ContentHashContract, Sha256Digest, CanonicalizeUtf8, BaseMemoryPool.Shared);

        //Locate the item each side produced for the shared dot by resolving back to the (R1, 1, "shared") entry.
        ReadOnlyMemory<byte> leftShared = ItemFor(leftProjection, R1, 1, "shared");
        ReadOnlyMemory<byte> rightShared = ItemFor(rightProjection, R1, 1, "shared");

        //Purity: the shared entry frames identically on both sides, so the digest — and the item — is
        //byte-for-byte equal. This is the property that makes the symmetric difference meaningful.
        Assert.IsTrue(leftShared.Span.SequenceEqual(rightShared.Span));
    }


    [TestMethod]
    public void ItemSetSymmetricDifferenceMatchesEntryPresenceDifference()
    {
        //Build A and B with a known shared / leftOnly / rightOnly split, every dot distinct by construction:
        //the shared entry is the same single add under R1; A additionally adds two entries under R2, B
        //additionally adds two entries under R3. No dot is shared except the deliberate one.
        DottedVersionVectorSet<string> shared = DottedVersionVectorSet<string>.Empty.Add(R1, "shared");

        DottedVersionVectorSetState<string> stateA = shared
            .Add(R2, "a-one")
            .Add(R2, "a-two")
            .ToState();

        DottedVersionVectorSetState<string> stateB = shared
            .Add(R3, "b-one")
            .Add(R3, "b-two")
            .ToState();

        DottedReconciliationProjection<string> a = new(stateA, ContentHashContract, Sha256Digest, CanonicalizeUtf8, BaseMemoryPool.Shared);
        DottedReconciliationProjection<string> b = new(stateB, ContentHashContract, Sha256Digest, CanonicalizeUtf8, BaseMemoryPool.Shared);

        HashSet<string> itemsA = [.. a.Items.Select(HexOf)];
        HashSet<string> itemsB = [.. b.Items.Select(HexOf)];

        //The entry-presence difference, known by construction: a-one and a-two are in A only, b-one and b-two
        //are in B only, and the shared dot is in both. The presence difference is therefore the four per-side
        //entries; the shared one is in neither side of the difference.
        HashSet<string> entryKeysA = [.. stateA.Entries.Select(EntryKey)];
        HashSet<string> entryKeysB = [.. stateB.Entries.Select(EntryKey)];

        //The foundational law: an item is in Items(A) and not Items(B) exactly when its entry is present in A
        //and absent in B. Assert both inclusions over the full item-set symmetric difference.
        HashSet<string> leftOnlyItems = [.. itemsA];
        leftOnlyItems.ExceptWith(itemsB);
        HashSet<string> rightOnlyItems = [.. itemsB];
        rightOnlyItems.ExceptWith(itemsA);

        //Every left-only item resolves to an entry present in A and absent from B.
        foreach(string hex in leftOnlyItems)
        {
            ReadOnlyMemory<byte> item = FromHex(hex);
            Assert.IsTrue(a.TryResolve(item, out DottedEntry<string>? entry));
            Assert.IsNotNull(entry);
            Assert.Contains(EntryKey(entry), entryKeysA);
            Assert.DoesNotContain(EntryKey(entry), entryKeysB);
        }

        //Every right-only item resolves to an entry present in B and absent from A.
        foreach(string hex in rightOnlyItems)
        {
            ReadOnlyMemory<byte> item = FromHex(hex);
            Assert.IsTrue(b.TryResolve(item, out DottedEntry<string>? entry));
            Assert.IsNotNull(entry);
            Assert.Contains(EntryKey(entry), entryKeysB);
            Assert.DoesNotContain(EntryKey(entry), entryKeysA);
        }

        //And the difference is exactly the four per-side entries — the shared dot's item is in both item sets,
        //so it appears in neither side of the symmetric difference.
        Assert.HasCount(2, leftOnlyItems);
        Assert.HasCount(2, rightOnlyItems);

        HashSet<string> sharedItems = [.. itemsA];
        sharedItems.IntersectWith(itemsB);
        Assert.HasCount(1, sharedItems);
    }


    [TestMethod]
    public void DistinctDotsForTheSameValueProjectToDistinctItems()
    {
        //The same value added twice under R1 mints two distinct dots, (R1, 1) and (R1, 2); the counter is part
        //of the frame, so the two entries project to distinct items even though their value bytes are equal.
        DottedVersionVectorSetState<string> state = DottedVersionVectorSet<string>.Empty
            .Add(R1, "same")
            .Add(R1, "same")
            .ToState();

        DottedReconciliationProjection<string> projection = new(state, ContentHashContract, Sha256Digest, CanonicalizeUtf8, BaseMemoryPool.Shared);

        Assert.AreEqual(2, projection.Count);
        HashSet<string> distinct = [.. projection.Items.Select(HexOf)];
        Assert.HasCount(2, distinct);
    }


    [TestMethod]
    public void TwoEntriesCollidingUnderAStubDigestThrowArgumentException()
    {
        //A hand-built valid-for-projection state with two distinct dots; both honest (32-byte replica, counter
        //at least one, context dominating each dot) so only the collision can be the cause of the throw.
        var context = new VectorClockState([new ReplicaCounterEntry(Bytes(R1), 2)]);
        var state = new DottedVersionVectorSetState<string>(
            context,
            [
                new DottedEntry<string>(Bytes(R1), 1, "first"),
                new DottedEntry<string>(Bytes(R1), 2, "second")
            ]);

        //A stub digest that maps every frame to the same 32-byte constant: the second entry produces an
        //already-present item, which violates injectivity and would XOR-cancel two distinct entries silently.
        ComputeDigestDelegate collidingDigest = static _ => new byte[32];

        Assert.ThrowsExactly<ArgumentException>(() => new DottedReconciliationProjection<string>(state, ContentHashContract, collidingDigest, CanonicalizeUtf8, BaseMemoryPool.Shared));
    }


    [TestMethod]
    public void ContextPassesThroughAsTheSameInstance()
    {
        DottedVersionVectorSetState<string> state = DottedVersionVectorSet<string>.Empty
            .Add(R1, "alpha")
            .Add(R2, "beta")
            .ToState();

        DottedReconciliationProjection<string> projection = new(state, ContentHashContract, Sha256Digest, CanonicalizeUtf8, BaseMemoryPool.Shared);

        //The context is a passthrough of the same instance the state carries, not a copy.
        Assert.AreSame(state.Context, projection.Context);
        Assert.AreSame(ContentHashContract, projection.Contract);
    }


    [TestMethod]
    public void NullArgumentsAreRejected()
    {
        DottedVersionVectorSetState<string> state = DottedVersionVectorSet<string>.Empty.Add(R1, "alpha").ToState();

        Assert.ThrowsExactly<ArgumentNullException>(() => new DottedReconciliationProjection<string>(null!, ContentHashContract, Sha256Digest, CanonicalizeUtf8, BaseMemoryPool.Shared));
        Assert.ThrowsExactly<ArgumentNullException>(() => new DottedReconciliationProjection<string>(state, null!, Sha256Digest, CanonicalizeUtf8, BaseMemoryPool.Shared));
        Assert.ThrowsExactly<ArgumentNullException>(() => new DottedReconciliationProjection<string>(state, ContentHashContract, null!, CanonicalizeUtf8, BaseMemoryPool.Shared));
        Assert.ThrowsExactly<ArgumentNullException>(() => new DottedReconciliationProjection<string>(state, ContentHashContract, Sha256Digest, null!, BaseMemoryPool.Shared));
        Assert.ThrowsExactly<ArgumentNullException>(() => new DottedReconciliationProjection<string>(state, ContentHashContract, Sha256Digest, CanonicalizeUtf8, null!));
    }


    [TestMethod]
    public void AStructuralDomainContractIsRejected()
    {
        DottedVersionVectorSetState<string> state = DottedVersionVectorSet<string>.Empty.Add(R1, "alpha").ToState();

        //The dotted projection digests a variable-length frame; the structural fixed-width dotted item is out
        //of scope, so a structural contract is rejected.
        var structural = new ReconciliationContract(ReconciliationItemDomain.Structural, 32, 8, ReconciliationContract.WellKnownChecksumKeyLow, ReconciliationContract.WellKnownChecksumKeyHigh);

        Assert.ThrowsExactly<ArgumentException>(() => new DottedReconciliationProjection<string>(state, structural, Sha256Digest, CanonicalizeUtf8, BaseMemoryPool.Shared));
    }


    [TestMethod]
    public void AnEntryWithAThirtyOneByteReplicaIsRejected()
    {
        //A hand-crafted state whose single entry carries a 31-byte replica — invalid for projection because a
        //replica must be exactly ReplicaId.Size (32) bytes. The state is built directly, bypassing the DVVSet
        //FromState validation, so the projection's own guard is what must fire.
        ImmutableArray<byte> shortReplica = [.. Enumerable.Repeat((byte)0x01, ReplicaId.Size - 1)];
        var context = new VectorClockState([new ReplicaCounterEntry(shortReplica, 1)]);
        var state = new DottedVersionVectorSetState<string>(context, [new DottedEntry<string>(shortReplica, 1, "alpha")]);

        Assert.ThrowsExactly<ArgumentException>(() => new DottedReconciliationProjection<string>(state, ContentHashContract, Sha256Digest, CanonicalizeUtf8, BaseMemoryPool.Shared));
    }


    [TestMethod]
    public void AnEntryWithACounterOfZeroIsRejected()
    {
        //A hand-crafted state whose single entry has a zero counter — invalid for projection because a dot is
        //minted by advancing the context past zero, so a counter of at least one is required. Built directly
        //so the projection's own guard is what must fire.
        var context = new VectorClockState([new ReplicaCounterEntry(Bytes(R1), 1)]);
        var state = new DottedVersionVectorSetState<string>(context, [new DottedEntry<string>(Bytes(R1), 0, "alpha")]);

        Assert.ThrowsExactly<ArgumentException>(() => new DottedReconciliationProjection<string>(state, ContentHashContract, Sha256Digest, CanonicalizeUtf8, BaseMemoryPool.Shared));
    }


    [TestMethod]
    public void ADigestOfTheWrongWidthIsRejected()
    {
        DottedVersionVectorSetState<string> state = DottedVersionVectorSet<string>.Empty.Add(R1, "alpha").ToState();

        //A stub digest returning 16 bytes instead of the contract's 32 violates the contract width.
        ComputeDigestDelegate narrowDigest = static _ => new byte[16];

        Assert.ThrowsExactly<ArgumentException>(() => new DottedReconciliationProjection<string>(state, ContentHashContract, narrowDigest, CanonicalizeUtf8, BaseMemoryPool.Shared));
    }


    [TestMethod]
    public void ConstructionOverAPooledPoolLeavesNoActiveRentalsAndRentsAtLeastOnce()
    {
        //Several present entries so the framing scratch is rented at least once during construction.
        DottedVersionVectorSetState<string> state = DottedVersionVectorSet<string>.Empty
            .Add(R1, "alpha")
            .Add(R2, "beta")
            .Add(R1, "gamma")
            .Add(R3, "delta")
            .ToState();

        RentalAccountant accountant = new();
        using(accountant)
        {
            using BaseMemoryPool pool = new();

            //The projection is NOT IDisposable: every rental it takes for the framing scratch is returned
            //before the constructor returns, only the produced items escaping as owned arrays. Constructing it
            //over the pool must therefore leave the rental ledger balanced with no live rentals afterwards.
            DottedReconciliationProjection<string> projection = new(state, ContentHashContract, Sha256Digest, CanonicalizeUtf8, pool);

            Assert.AreEqual(state.Entries.Length, projection.Count);
        }

        //The framing scratch is rented and returned within the constructor, so the net active gauge balances to
        //zero, and at least one rental occurred because entries were present to frame.
        Assert.AreEqual(0L, accountant.NetActive);
        Assert.IsGreaterThan(0L, accountant.Rented);
        Assert.AreEqual(accountant.Rented, accountant.Returned);
    }


    /// <summary>
    /// A frame whose length exactly equals the header-only scratch already rented reuses that scratch: the growth
    /// guard is <c>Memory.Length &lt; frameLength</c>, so an exact-fit frame is not "too small" and must not trigger
    /// a dispose-and-re-rent.
    /// </summary>
    [TestMethod]
    public void AFrameExactlyFillingTheHeaderScratchDoesNotReRent()
    {
        //A single entry with an empty canonicalized value makes the frame exactly FrameHeaderLength (32 + 8 = 40)
        //bytes -- the same size as the constructor's initial header-only rental -- so the scratch must be reused
        //as-is rather than grown.
        //The pool hands back a memory of exactly the requested length, so an exact-fit frame is observable as the
        //absence of a second rental.
        DottedVersionVectorSetState<string> state = DottedVersionVectorSet<string>.Empty
            .Add(R1, "")
            .ToState();

        RentalAccountant accountant = new();
        using(accountant)
        {
            using BaseMemoryPool pool = new();

            DottedReconciliationProjection<string> projection = new(state, ContentHashContract, Sha256Digest, CanonicalizeUtf8, pool);

            Assert.AreEqual(1, projection.Count);
        }

        //Exactly one rental -- the constructor's initial header-only scratch -- because an exact-fit frame must
        //never trip the growth guard into a needless dispose-and-re-rent.
        Assert.AreEqual(1L, accountant.Rented);
        Assert.AreEqual(accountant.Rented, accountant.Returned);
    }


    /// <summary>A refused rent while growing the scratch propagates, and the scratch already held is returned exactly once.</summary>
    [TestMethod]
    public void ARefusedGrowthRentReturnsEveryOwnerExactlyOnce()
    {
        //The value makes the frame longer than the header-only scratch, so the second rent is the growth.
        DottedVersionVectorSetState<string> state = DottedVersionVectorSet<string>.Empty.Add(R1, "alpha").ToState();
        using DisposalCountingPool pool = new(refusedRent: 2);

        InvalidOperationException refusal = Assert.ThrowsExactly<InvalidOperationException>(
            () => new DottedReconciliationProjection<string>(state, ContentHashContract, Sha256Digest, CanonicalizeUtf8, pool));

        Assert.AreSame(pool.Refusal, refusal);
        Assert.AreSequenceEqual([1], pool.Owners.Select(owner => owner.Disposals).ToArray());
    }


    /// <summary>
    /// The frame an entry is digested over carries its counter as eight little-endian bytes, whole above 2^32, and
    /// the item stays the contract's width at every counter.
    /// </summary>
    [TestMethod]
    public void TheFrameCarriesTheWholeCounterInEightLittleEndianBytes()
    {
        const long counter = 0x0102030405060708;
        List<byte[]> frames = [];
        ComputeDigestDelegate recording = frame =>
        {
            frames.Add(frame.ToArray());

            return SHA256.HashData(frame.Span);
        };

        DottedReconciliationProjection<string> projection = new(StateAt(counter), ContentHashContract, recording, CanonicalizeUtf8, BaseMemoryPool.Shared);

        byte[] expected = [.. R1.AsSpan(), 0x08, 0x07, 0x06, 0x05, 0x04, 0x03, 0x02, 0x01, (byte)'v'];
        Assert.AreSequenceEqual(expected, Assert.ContainsSingle(frames));
        Assert.HasCount(ContentHashContract.ItemWidth, projection.Items[0]);
        Assert.IsTrue(projection.TryResolve(projection.Items[0], out DottedEntry<string>? entry));
        Assert.AreEqual(counter, entry?.Counter);

        //Counters that share their low 32 bits project to different items, and the top of the range projects.
        ReadOnlyMemory<byte> one = ItemFor(ProjectionAt(1), R1, 1, "v");
        ReadOnlyMemory<byte> alias = ItemFor(ProjectionAt((1L << 32) + 1), R1, (1L << 32) + 1, "v");
        ReadOnlyMemory<byte> last = ItemFor(ProjectionAt(long.MaxValue), R1, long.MaxValue, "v");
        Assert.IsFalse(one.Span.SequenceEqual(alias.Span));
        Assert.HasCount(ContentHashContract.ItemWidth, last);

        static DottedReconciliationProjection<string> ProjectionAt(long at)
        {
            return new DottedReconciliationProjection<string>(StateAt(at), ContentHashContract, Sha256Digest, CanonicalizeUtf8, BaseMemoryPool.Shared);
        }

        static DottedVersionVectorSetState<string> StateAt(long at)
        {
            return new DottedVersionVectorSetState<string>(new VectorClockState([new ReplicaCounterEntry(Bytes(R1), at)]), [new DottedEntry<string>(Bytes(R1), at, "v")]);
        }
    }


    /// <summary>
    /// The item computed for one entry is the item the projection produced for it, and it resolves to that entry,
    /// over values shorter and longer than the scratch held when the entry is framed.
    /// </summary>
    [TestMethod]
    public void AComputedItemEqualsTheProjectionsItemAndResolvesToItsEntry()
    {
        DottedVersionVectorSetState<string> state = DottedVersionVectorSet<string>.Empty
            .Add(R1, "")
            .Add(R1, "alpha")
            .Add(R2, new string('x', 1000))
            .Add(R3, "delta")
            .ToState();
        DottedReconciliationProjection<string> projection = new(state, ContentHashContract, Sha256Digest, CanonicalizeUtf8, BaseMemoryPool.Shared);

        Assert.HasCount(4, projection.Items);
        for(int i = 0; i < state.Entries.Length; i++)
        {
            ReadOnlyMemory<byte> item = DottedReconciliationProjection<string>.ComputeItem(state.Entries[i], ContentHashContract, Sha256Digest, CanonicalizeUtf8, BaseMemoryPool.Shared);

            Assert.AreSequenceEqual(projection.Items[i].ToArray(), item.ToArray());
            Assert.IsTrue(projection.TryResolve(item, out DottedEntry<string>? entry));
            Assert.AreSame(state.Entries[i], entry);
        }
    }


    /// <summary>A computed item is an owned copy, so reusing the digest's buffer does not change it.</summary>
    [TestMethod]
    public void AComputedItemIsNotAViewOverTheDigestBuffer()
    {
        byte[] reused = new byte[ContentHashContract.ItemWidth];
        Array.Fill(reused, (byte)0x5A);
        byte[] expected = [.. reused];

        ReadOnlyMemory<byte> item = DottedReconciliationProjection<string>.ComputeItem(Entry(1), ContentHashContract, _ => reused, CanonicalizeUtf8, BaseMemoryPool.Shared);
        Array.Clear(reused);

        Assert.AreSequenceEqual(expected, item.ToArray());
    }


    /// <summary>Every null dependency of a computed item is refused by the name of its parameter.</summary>
    [TestMethod]
    public void AComputedItemRefusesNullDependencies()
    {
        DottedEntry<string> entry = Entry(1);

        Assert.AreEqual("contract", Assert.ThrowsExactly<ArgumentNullException>(() => DottedReconciliationProjection<string>.ComputeItem(entry, null!, Sha256Digest, CanonicalizeUtf8, BaseMemoryPool.Shared)).ParamName);
        Assert.AreEqual("computeDigest", Assert.ThrowsExactly<ArgumentNullException>(() => DottedReconciliationProjection<string>.ComputeItem(entry, ContentHashContract, null!, CanonicalizeUtf8, BaseMemoryPool.Shared)).ParamName);
        Assert.AreEqual("canonicalizeValue", Assert.ThrowsExactly<ArgumentNullException>(() => DottedReconciliationProjection<string>.ComputeItem(entry, ContentHashContract, Sha256Digest, null!, BaseMemoryPool.Shared)).ParamName);
        Assert.AreEqual("pool", Assert.ThrowsExactly<ArgumentNullException>(() => DottedReconciliationProjection<string>.ComputeItem(entry, ContentHashContract, Sha256Digest, CanonicalizeUtf8, null!)).ParamName);
    }


    /// <summary>A computed item refuses a contract whose items are not digests, although the digest has the contract's width.</summary>
    [TestMethod]
    public void AComputedItemRefusesAStructuralContract()
    {
        ReconciliationContract structural = new(ReconciliationItemDomain.Structural, 32, 8, ReconciliationContract.WellKnownChecksumKeyLow, ReconciliationContract.WellKnownChecksumKeyHigh);

        ArgumentException refusal = Assert.ThrowsExactly<ArgumentException>(
            () => DottedReconciliationProjection<string>.ComputeItem(Entry(1), structural, Sha256Digest, CanonicalizeUtf8, BaseMemoryPool.Shared));

        Assert.AreEqual("contract", refusal.ParamName);
    }


    /// <summary>A computed item refuses a null entry with the exception type the constructor refuses it with.</summary>
    [TestMethod]
    public void AComputedItemRefusesANullEntry()
    {
        AssertEntryRefused(null!, "must be present");
    }


    /// <summary>A computed item refuses an entry whose replica is a default array.</summary>
    [TestMethod]
    public void AComputedItemRefusesADefaultReplica()
    {
        AssertEntryRefused(new DottedEntry<string>(default, 1, "alpha"), "must be present");
    }


    /// <summary>A computed item refuses a replica one byte shorter or longer than an identifier.</summary>
    /// <param name="length">The replica's length in bytes.</param>
    [TestMethod]
    [DataRow(ReplicaId.Size - 1)]
    [DataRow(ReplicaId.Size + 1)]
    public void AComputedItemRefusesAReplicaOfTheWrongWidth(int length)
    {
        AssertEntryRefused(new DottedEntry<string>([.. Enumerable.Repeat((byte)0x01, length)], 1, "alpha"), "must be present");
    }


    /// <summary>A computed item refuses a counter below one.</summary>
    [TestMethod]
    public void AComputedItemRefusesACounterBelowOne()
    {
        AssertEntryRefused(Entry(0), "counter must be at least one; got 0");
    }


    /// <summary>A computed item refuses a digest narrower or wider than the contract's item width.</summary>
    /// <param name="width">The digest's width in bytes.</param>
    [TestMethod]
    [DataRow(31)]
    [DataRow(33)]
    public void AComputedItemRefusesADigestOfTheWrongWidth(int width)
    {
        ArgumentException refusal = Assert.ThrowsExactly<ArgumentException>(
            () => DottedReconciliationProjection<string>.ComputeItem(Entry(1), ContentHashContract, _ => new byte[width], CanonicalizeUtf8, BaseMemoryPool.Shared));

        Assert.AreEqual("computeDigest", refusal.ParamName);
    }


    /// <summary>Every scratch rental of a computed item is returned once, after a success and after a throw before and after the scratch grew.</summary>
    [TestMethod]
    public void AComputedItemReturnsEveryRentalOnEveryPath()
    {
        using DisposalCountingPool succeeding = new(refusedRent: 0);
        _ = DottedReconciliationProjection<string>.ComputeItem(Entry(1), ContentHashContract, Sha256Digest, CanonicalizeUtf8, succeeding);
        Assert.AreSequenceEqual([1, 1], succeeding.Owners.Select(owner => owner.Disposals).ToArray());

        using DisposalCountingPool refusedEntry = new(refusedRent: 0);
        _ = Assert.ThrowsExactly<ArgumentException>(() => DottedReconciliationProjection<string>.ComputeItem(Entry(0), ContentHashContract, Sha256Digest, CanonicalizeUtf8, refusedEntry));
        Assert.AreSequenceEqual([1], refusedEntry.Owners.Select(owner => owner.Disposals).ToArray());

        using DisposalCountingPool refusedDigest = new(refusedRent: 0);
        _ = Assert.ThrowsExactly<ArgumentException>(() => DottedReconciliationProjection<string>.ComputeItem(Entry(1), ContentHashContract, _ => new byte[16], CanonicalizeUtf8, refusedDigest));
        Assert.AreSequenceEqual([1, 1], refusedDigest.Owners.Select(owner => owner.Disposals).ToArray());

        using DisposalCountingPool refusedGrowth = new(refusedRent: 2);
        InvalidOperationException refusal = Assert.ThrowsExactly<InvalidOperationException>(() => DottedReconciliationProjection<string>.ComputeItem(Entry(1), ContentHashContract, Sha256Digest, CanonicalizeUtf8, refusedGrowth));
        Assert.AreSame(refusedGrowth.Refusal, refusal);
        Assert.AreSequenceEqual([1], refusedGrowth.Owners.Select(owner => owner.Disposals).ToArray());
    }


    /// <summary>The constructor keeps one scratch across its entries and rents again only for a frame that does not fit.</summary>
    [TestMethod]
    public void TheConstructorReusesOneScratchAcrossEntries()
    {
        DottedVersionVectorSetState<string> state = DottedVersionVectorSet<string>.Empty
            .Add(R1, "longest")
            .Add(R2, "short")
            .Add(R3, "a")
            .ToState();
        using DisposalCountingPool pool = new(refusedRent: 0);

        DottedReconciliationProjection<string> projection = new(state, ContentHashContract, Sha256Digest, CanonicalizeUtf8, pool);

        //One header-sized rental and one growth for the first entry; the two shorter frames fit the grown scratch.
        Assert.AreEqual("longest", state.Entries[0].Value);
        Assert.AreEqual(3, projection.Count);
        Assert.AreSequenceEqual([1, 1], pool.Owners.Select(owner => owner.Disposals).ToArray());
    }


    /// <summary>Asserts that a computed item refuses an entry against the entry parameter with the given words.</summary>
    /// <param name="entry">The entry to refuse.</param>
    /// <param name="words">The words only the expected rule produces.</param>
    private static void AssertEntryRefused(DottedEntry<string> entry, string words)
    {
        ArgumentException refusal = Assert.ThrowsExactly<ArgumentException>(
            () => DottedReconciliationProjection<string>.ComputeItem(entry, ContentHashContract, Sha256Digest, CanonicalizeUtf8, BaseMemoryPool.Shared));

        Assert.AreEqual("entry", refusal.ParamName);
        Assert.Contains(words, refusal.Message);
    }


    /// <summary>Creates an entry of the first replica at a counter, with a value whose frame outgrows the header scratch.</summary>
    /// <param name="counter">The entry's counter.</param>
    /// <returns>The entry.</returns>
    private static DottedEntry<string> Entry(long counter)
    {
        return new DottedEntry<string>(Bytes(R1), counter, "alpha");
    }


    /// <summary>
    /// Resolves the projection's item for the given dot and value by framing the same pinned layout the
    /// projection commits to — replica(32) || counterU64LE(8) || UTF-8 value — and SHA-256-ing it, then
    /// confirming the projection produced exactly that item and resolves it back to the matching entry.
    /// </summary>
    private static ReadOnlyMemory<byte> ItemFor(DottedReconciliationProjection<string> projection, ReplicaId replica, long counter, string value)
    {
        byte[] valueBytes = Encoding.UTF8.GetBytes(value);
        byte[] frame = new byte[ReplicaId.Size + sizeof(ulong) + valueBytes.Length];
        replica.CopyTo(frame.AsSpan(0, ReplicaId.Size));
        BinaryPrimitives.WriteUInt64LittleEndian(frame.AsSpan(ReplicaId.Size, sizeof(ulong)), (ulong)counter);
        valueBytes.CopyTo(frame.AsSpan(ReplicaId.Size + sizeof(ulong)));

        ReadOnlyMemory<byte> item = SHA256.HashData(frame).AsMemory();

        Assert.IsTrue(projection.TryResolve(item, out DottedEntry<string>? entry));
        Assert.IsNotNull(entry);
        Assert.AreEqual(value, entry.Value);

        return item;
    }


    /// <summary>
    /// A content key for an entry independent of how the projection digests it: replica hex, counter, and
    /// value.
    /// </summary>
    private static string EntryKey(DottedEntry<string> entry)
    {
        return $"{Convert.ToHexString(entry.Replica.AsSpan())}:{entry.Counter}:{entry.Value}";
    }


    private static string HexOf(ReadOnlyMemory<byte> item)
    {
        return Convert.ToHexString(item.Span);
    }


    private static ReadOnlyMemory<byte> FromHex(string hex)
    {
        return Convert.FromHexString(hex);
    }


    private static ImmutableArray<byte> Bytes(ReplicaId replica)
    {
        return ImmutableArray.Create(replica.AsSpan());
    }


    private static ReplicaId Replica(byte id)
    {
        Span<byte> buffer = stackalloc byte[ReplicaId.Size];
        buffer[0] = id;

        return ReplicaId.FromSpan(buffer);
    }


    /// <summary>A pool that refuses one selected rent and counts every disposal of each owner it handed out.</summary>
    /// <param name="refusedRent">The one-based rent call number to refuse.</param>
    private sealed class DisposalCountingPool(int refusedRent): MemoryPool<byte>
    {
        private int rentCalls;


        /// <summary>The exception the refused rent threw.</summary>
        public InvalidOperationException Refusal { get; } = new("The rental cannot be made.");

        /// <summary>The owners handed out, in rent order.</summary>
        public List<CountingOwner> Owners { get; } = [];

        /// <inheritdoc/>
        public override int MaxBufferSize => int.MaxValue;


        /// <inheritdoc/>
        public override IMemoryOwner<byte> Rent(int minBufferSize = -1)
        {
            rentCalls++;
            if(rentCalls == refusedRent)
            {
                throw Refusal;
            }

            CountingOwner owner = new(minBufferSize);
            Owners.Add(owner);

            return owner;
        }


        /// <inheritdoc/>
        protected override void Dispose(bool disposing)
        {
        }
    }


    /// <summary>An owner of an exactly sized buffer that counts every call to its disposal.</summary>
    /// <param name="length">The buffer length.</param>
    private sealed class CountingOwner(int length): IMemoryOwner<byte>
    {
        private readonly byte[] buffer = new byte[length];


        /// <summary>How many times this owner has been disposed.</summary>
        public int Disposals { get; private set; }

        /// <inheritdoc/>
        public Memory<byte> Memory => buffer;


        /// <inheritdoc/>
        public void Dispose()
        {
            Disposals++;
        }
    }
}
