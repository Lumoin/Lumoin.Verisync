using Lumoin.Base;
using Lumoin.Verisync.Core;
using System.Buffers;
using System.Collections.Immutable;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// The limit on how far a peer's counters may advance a session's local clock: a context at the limit is
/// folded, one past it ends the session before any hook sees it with everything it rented released, and the replica
/// keeps writing.
/// </summary>
/// <remarks>
/// The refusals read the process-wide rental ledger, so the class runs alone.
/// </remarks>
[TestClass]
[DoNotParallelize]
internal sealed class CounterAdvanceLimitTests
{
    /// <summary>The batch size of every session here.</summary>
    private const int BatchSize = 4;

    /// <summary>The largest counter of the local context.</summary>
    private const long LocalCounter = 10;

    /// <summary>The limit of the refusing sessions.</summary>
    private const long Limit = 100;

    /// <summary>The contract of every session here.</summary>
    private static ReconciliationContract Contract { get; } = ReconciliationContract.ContentHashDefault;

    /// <summary>The local replica.</summary>
    private static ReplicaId R1 { get; } = Replica(1);

    /// <summary>The peer's replica.</summary>
    private static ReplicaId R2 { get; } = Replica(2);

    /// <summary>The replica a peer's context names, which the local context does not know.</summary>
    private static ReplicaId R3 { get; } = Replica(3);

    /// <summary>The test context supplying cancellation.</summary>
    public TestContext TestContext { get; set; } = null!;


    /// <summary>
    /// Both roles, over both kinds of snapshot, fold a context at the limit and refuse one past it. The refusal
    /// reaches no hook, leaves no rental, and leaves the replica as it was and able to write.
    /// </summary>
    /// <param name="role">The role of the session under test.</param>
    /// <param name="isSnapshot">Whether the session is built over an enumeration.</param>
    [TestMethod]
    [DataRow(AntiEntropyRole.Initiator, false)]
    [DataRow(AntiEntropyRole.Initiator, true)]
    [DataRow(AntiEntropyRole.Responder, false)]
    [DataRow(AntiEntropyRole.Responder, true)]
    public async Task AContextAtTheLimitIsFoldedAndOnePastItIsRefused(AntiEntropyRole role, bool isSnapshot)
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        RemoveAwareReconciliationHost accepting = new(LocalSet());
        RemoveAwareReconciliationHost refusing = new(LocalSet());
        IReadOnlyList<ReconciliationEnvelope<DottedEntry<string>>> inside = CreateExchange(role, accepting, LocalCounter + Limit);
        IReadOnlyList<ReconciliationEnvelope<DottedEntry<string>>> outside = CreateExchange(role, refusing, LocalCounter + Limit + 1);

        using RentalAccountant accountant = new();
        using BaseMemoryPool pool = new();
        using(AntiEntropySession<DottedEntry<string>> session = CreateSession(role, accepting, isSnapshot, Limit, pool))
        {
            await RunAsync(session, accepting, inside, cancellationToken).ConfigureAwait(false);

            Assert.AreEqual(LocalCounter + Limit, accepting.Current.Context[R3]);
            Assert.AreEqual(LocalCounter + Limit + 1, accepting.Current.Context.IncrementPastAll(R1)[R1]);
        }

        Assert.AreEqual(0L, accountant.NetActive);
        using AntiEntropySession<DottedEntry<string>> refused = CreateSession(role, refusing, isSnapshot, Limit, pool);
        Assert.IsGreaterThan(0L, accountant.NetActive);
        PeerProtocolException refusal = await Assert.ThrowsExactlyAsync<PeerProtocolException>(() => RunAsync(refused, refusing, outside, cancellationToken)).ConfigureAwait(false);

        Assert.AreEqual(PeerProtocolViolation.CounterAdvanceExceeded, refusal.Violation);
        Assert.AreEqual("The peer's clock advances the largest counter by 101, above the maximum of 100.", refusal.Message);
        Assert.AreEqual(0L, accountant.NetActive);
        Assert.IsFalse(refused.IsConverged);
        Assert.AreEqual(LocalSet(), refusing.Current);
        Assert.AreEqual(LocalCounter + 1, refusing.Current.Add(R1, "after").Context[R1]);
    }


    /// <summary>A peer's context at the largest 32-bit counter is folded and every local write after it still succeeds.</summary>
    [TestMethod]
    public async Task APeerContextAtTheLargest32BitCounterDoesNotBlockALaterWrite()
    {
        RemoveAwareReconciliationHost host = new(LocalSet());
        using AntiEntropySession<DottedEntry<string>> session = CreateSession(AntiEntropyRole.Responder, host, isSnapshot: false, 1L << 40, BaseMemoryPool.Shared);

        //The context names the local replica as well, the entry an add advances.
        VectorClockState peer = new([new ReplicaCounterEntry(Bytes(R1), int.MaxValue), new ReplicaCounterEntry(Bytes(R3), int.MaxValue)]);
        await RunAsync(session, host, CreateExchange(AntiEntropyRole.Responder, host, peer), TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(int.MaxValue, host.Current.Context[R1]);
        Assert.AreEqual(int.MaxValue + 1L, host.Current.Add(R1, "after").Context[R1]);
        Assert.AreEqual(int.MaxValue + 1L, host.Current.Context.IncrementPastAll(R2)[R2]);
    }


    /// <summary>A limit the divergence just fits costs an honest exchange nothing: the same frames cross in the same order and both sides reach the merge.</summary>
    /// <param name="isSnapshot">Whether the sessions are built over enumerations.</param>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ATightLimitCostsAnHonestExchangeNoFrames(bool isSnapshot)
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;

        //The right side removed the shared entry, added its own, and is three past the left side's largest counter.
        DottedVersionVectorSet<string> ancestor = LocalSet();
        DottedVersionVectorSet<string> left = ancestor.Add(R1, "a").Add(R1, "b").Add(R1, "c");
        DottedVersionVectorSet<string> ahead = DottedVersionVectorSet<string>.FromState(new DottedVersionVectorSetState<string>(
            ancestor.Context.Merge(ClockOf(R2, LocalCounter + 6)).ToState(),
            [new DottedEntry<string>(Bytes(R2), LocalCounter + 6, "y")]));

        (string[] Frames, DottedVersionVectorSet<string> Left, DottedVersionVectorSet<string> Right) roomy = await RunHonestExchangeAsync(left, ahead, isSnapshot, long.MaxValue, cancellationToken).ConfigureAwait(false);
        (string[] Frames, DottedVersionVectorSet<string> Left, DottedVersionVectorSet<string> Right) tight = await RunHonestExchangeAsync(left, ahead, isSnapshot, 3, cancellationToken).ConfigureAwait(false);

        Assert.AreSequenceEqual(roomy.Frames, tight.Frames);
        Assert.AreEqual(left.Merge(ahead), tight.Left);
        Assert.AreEqual(left.Merge(ahead), tight.Right);
        Assert.ContainsSingle(tight.Frames.Where(frame => frame == "initiator context"));
        Assert.ContainsSingle(tight.Frames.Where(frame => frame == "responder context"));

        //One below the divergence the same exchange is refused, so the limit above was the tightest one.
        PeerProtocolException refusal = await Assert.ThrowsExactlyAsync<PeerProtocolException>(
            () => RunHonestExchangeAsync(left, ahead, isSnapshot, 2, cancellationToken)).ConfigureAwait(false);
        Assert.AreEqual(PeerProtocolViolation.CounterAdvanceExceeded, refusal.Violation);
    }


    /// <summary>Runs an exchange between two honest hosts and returns the frames by sender with both converged sets.</summary>
    private static async Task<(string[] Frames, DottedVersionVectorSet<string> Left, DottedVersionVectorSet<string> Right)> RunHonestExchangeAsync(
        DottedVersionVectorSet<string> left,
        DottedVersionVectorSet<string> right,
        bool isSnapshot,
        long maxCounterAdvance,
        CancellationToken cancellationToken)
    {
        RemoveAwareReconciliationHost initiatorHost = new(left);
        RemoveAwareReconciliationHost responderHost = new(right);
        using AntiEntropySession<DottedEntry<string>> initiator = CreateSession(AntiEntropyRole.Initiator, initiatorHost, isSnapshot, maxCounterAdvance, BaseMemoryPool.Shared);
        using AntiEntropySession<DottedEntry<string>> responder = CreateSession(AntiEntropyRole.Responder, responderHost, isSnapshot, maxCounterAdvance, BaseMemoryPool.Shared);
        List<string> initiatorFrames = [];
        List<string> responderFrames = [];
        SendReconciliationEnvelopeDelegate<DottedEntry<string>> toResponder = (envelope, token) =>
        {
            initiatorFrames.Add($"initiator {Describe(envelope)}");

            return responder.SubmitAsync(envelope, token);
        };
        SendReconciliationEnvelopeDelegate<DottedEntry<string>> toInitiator = (envelope, token) =>
        {
            responderFrames.Add($"responder {Describe(envelope)}");

            return initiator.SubmitAsync(envelope, token);
        };

        int batches = ReconciliationPacing.BatchesToDecode(Contract, initiatorHost.Items, responderHost.Items, BatchSize);
        Task initiatorRun = initiator.RunAsync(
            ReconciliationPacing.TriggerAfterOffer(toResponder, responder, batches, BatchSize),
            initiatorHost.ResolveDifference,
            initiatorHost.ReadEntries,
            initiatorHost.ReadItemDot,
            RemoveAwareReconciliationHost.ReadDot,
            initiatorHost.ApplyElements,
            initiatorHost.ApplyDrops,
            initiatorHost.MergeContext,
            cancellationToken);
        Task responderRun = responder.RunAsync(
            toInitiator,
            null,
            responderHost.ReadEntries,
            responderHost.ReadItemDot,
            RemoveAwareReconciliationHost.ReadDot,
            responderHost.ApplyElements,
            responderHost.ApplyDrops,
            responderHost.MergeContext,
            cancellationToken);

        //A refusal on one side leaves the other waiting, so both are wound down before either is read.
        await Task.WhenAny(initiatorRun, responderRun).ConfigureAwait(false);
        if(!responderRun.IsCompleted)
        {
            await initiatorRun.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        initiator.Complete();
        responder.Complete();
        await Task.WhenAll(initiatorRun, responderRun).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        //The initiator is the side refused here, and its responder may fail on the closed queue because of it.
        await initiatorRun.ConfigureAwait(false);
        await responderRun.ConfigureAwait(false);

        return ([.. initiatorFrames, .. responderFrames], initiatorHost.Current, responderHost.Current);
    }


    /// <summary>Names a frame by its payload.</summary>
    private static string Describe(ReconciliationEnvelope<DottedEntry<string>> envelope)
    {
        return envelope switch
        {
            { Offer: not null } => "offer",
            { Context: not null } => "context",
            { Symbols: { } symbols } => $"symbols {symbols.StartIndex}",
            { Done: { } done } => $"done {done.AbsorbedCount}",
            { Fetch: { } fetch } => $"fetch {fetch.Items.Length}",
            { Elements: { } elements } => $"elements {elements.Entries.Length}",
            { Drop: { } drop } => $"drop {drop.Dots.Length}",
            { Completion: { } completion } => $"completion {completion.TransferCount}",
            { CompletionAnswer: not null } => "answer",
            _ => "other"
        };
    }


    /// <summary>Submits the frames, winds the session down, and runs it over the host's hooks.</summary>
    private static async Task RunAsync(
        AntiEntropySession<DottedEntry<string>> session,
        RemoveAwareReconciliationHost host,
        IReadOnlyList<ReconciliationEnvelope<DottedEntry<string>>> frames,
        CancellationToken cancellationToken)
    {
        foreach(ReconciliationEnvelope<DottedEntry<string>> frame in frames)
        {
            await session.SubmitAsync(frame, cancellationToken).ConfigureAwait(false);
        }

        session.Complete();
        await session.RunAsync((_, _) => ValueTask.CompletedTask, host.ResolveDifference, host.ReadEntries, host.ReadItemDot, RemoveAwareReconciliationHost.ReadDot, host.ApplyElements, host.ApplyDrops, host.MergeContext, cancellationToken).ConfigureAwait(false);
    }


    /// <summary>Builds the exchange of a peer that holds the host's own items and claims a counter for an unknown replica.</summary>
    private static List<ReconciliationEnvelope<DottedEntry<string>>> CreateExchange(AntiEntropyRole role, RemoveAwareReconciliationHost host, long claimed)
    {
        return CreateExchange(role, host, ClockOf(R3, claimed).ToState());
    }


    /// <summary>Builds the exchange of a peer that holds the host's own items, up to the frame that makes the session fold its context.</summary>
    private static List<ReconciliationEnvelope<DottedEntry<string>>> CreateExchange(AntiEntropyRole role, RemoveAwareReconciliationHost host, VectorClockState peerContext)
    {
        List<ReconciliationEnvelope<DottedEntry<string>>> frames = CreateOpening(peerContext);
        if(role == AntiEntropyRole.Responder)
        {
            frames.Add(ReconciliationEnvelope<DottedEntry<string>>.ForDone(new ReconciliationDone(1)));
            frames.Add(ReconciliationEnvelope<DottedEntry<string>>.ForCompletion(new ReconciliationCompletion(0)));

            return frames;
        }

        using ReconciliationEncoder encoder = new(Contract, ReconciliationInjectivityEnforcement.None, BaseMemoryPool.Shared, ReconciliationCapacityHint.None);
        foreach(ReadOnlyMemory<byte> item in host.Items)
        {
            encoder.Add(item.Span);
        }

        frames.Add(ReconciliationEnvelope<DottedEntry<string>>.ForSymbols(new ReconciliationSymbolBatch(0, [encoder.ProduceNext()])));

        return frames;
    }


    /// <summary>Builds a matching offer and a causal context.</summary>
    private static List<ReconciliationEnvelope<DottedEntry<string>>> CreateOpening(VectorClockState peerContext)
    {
        return
        [
            ReconciliationEnvelope<DottedEntry<string>>.ForOffer(ReconciliationOffer.FromContract(Contract)),
            ReconciliationEnvelope<DottedEntry<string>>.ForContext(new ReconciliationContext(peerContext))
        ];
    }


    /// <summary>Creates a session over the host's items, either as a list or as an enumeration of them.</summary>
    private static AntiEntropySession<DottedEntry<string>> CreateSession(AntiEntropyRole role, RemoveAwareReconciliationHost host, bool isSnapshot, long maxCounterAdvance, MemoryPool<byte> pool)
    {
        ReadOnlyMemory<byte>[] items = host.Items;
        if(!isSnapshot)
        {
            return new AntiEntropySession<DottedEntry<string>>(role, Contract, items, BatchSize, ReconciliationTestLimits.MaxAbsorbedSymbols, maxCounterAdvance, ReconciliationTestLimits.MaxTransferPartEntries, pool, host.LocalContext);
        }

        EnumerateReconciliationItemsDelegate enumerate = (visit, _) =>
        {
            foreach(ReadOnlyMemory<byte> item in items)
            {
                visit(item.Span);
            }
        };

        return new AntiEntropySession<DottedEntry<string>>(role, Contract, enumerate, BatchSize, ReconciliationTestLimits.MaxAbsorbedSymbols, maxCounterAdvance, ReconciliationTestLimits.MaxTransferPartEntries, pool, host.LocalContext);
    }


    /// <summary>The local set: one entry under the local replica's latest dot.</summary>
    private static DottedVersionVectorSet<string> LocalSet()
    {
        return DottedVersionVectorSet<string>.FromState(new DottedVersionVectorSetState<string>(
            ClockOf(R1, LocalCounter).ToState(),
            [new DottedEntry<string>(Bytes(R1), LocalCounter, "local")]));
    }


    /// <summary>A clock with one entry.</summary>
    private static VectorClock ClockOf(ReplicaId replica, long counter)
    {
        return VectorClock.FromState(new VectorClockState([new ReplicaCounterEntry(Bytes(replica), counter)]));
    }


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
