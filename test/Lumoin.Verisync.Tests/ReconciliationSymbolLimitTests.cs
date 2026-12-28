using Lumoin.Base;
using Lumoin.Verisync.Core;
using System.Buffers;
using System.Buffers.Binary;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// The limit on absorbed symbols: a stream that decodes within it completes at no extra cost, and one that does
/// not ends the session with everything it rented released.
/// </summary>
[TestClass]
internal sealed class ReconciliationSymbolLimitTests
{
    /// <summary>The batch size of every session here.</summary>
    private const int BatchSize = 4;

    /// <summary>The items only the responder holds.</summary>
    private const int DifferenceSize = 24;

    /// <summary>The initiator's snapshot.</summary>
    private static ReadOnlyMemory<byte>[] InitiatorItems { get; } = CreateItems(count: 10);

    /// <summary>The responder's snapshot, a superset of the initiator's.</summary>
    private static ReadOnlyMemory<byte>[] ResponderItems { get; } = CreateItems(count: 10 + DifferenceSize);

    /// <summary>The symbols the difference takes, which the limits below stand against.</summary>
    private static int SymbolsNeeded { get; } = ReconciliationPacing.SymbolsToDecode(ReconciliationSessionProbe.Contract, InitiatorItems, ResponderItems);

    /// <summary>The test context supplying cancellation.</summary>
    public TestContext TestContext { get; set; } = null!;


    /// <summary>A decoder absorbs up to its limit, refuses the next symbol, and is unchanged by the refusal.</summary>
    [TestMethod]
    public void ADecoderRefusesTheSymbolPastItsLimit()
    {
        const int limit = 3;
        using ReconciliationEncoder encoder = CreateEncoder(ResponderItems);
        using ReconciliationDecoder decoder = new(ReconciliationSessionProbe.Contract, limit, BaseMemoryPool.Shared, ReconciliationCapacityHint.None);
        for(int absorbed = 0; absorbed < limit; absorbed++)
        {
            decoder.Absorb(encoder.ProduceNext());
        }

        Assert.AreEqual(limit, decoder.AbsorbedCount);
        ReconciliationSymbol next = encoder.ProduceNext();
        InvalidOperationException refused = Assert.ThrowsExactly<InvalidOperationException>(() => decoder.Absorb(next));
        Assert.AreEqual("The decoder has absorbed its maximum of 3 symbols.", refused.Message);
        Assert.AreEqual(limit, decoder.AbsorbedCount);
    }


    /// <summary>A decoder's limit is at least one.</summary>
    [TestMethod]
    public void ADecoderRequiresALimitOfAtLeastOne()
    {
        ArgumentOutOfRangeException refused = Assert.ThrowsExactly<ArgumentOutOfRangeException>(
            () => new ReconciliationDecoder(ReconciliationSessionProbe.Contract, 0, BaseMemoryPool.Shared, ReconciliationCapacityHint.None));
        Assert.AreEqual("maxAbsorbedSymbols", refused.ParamName);

        using ReconciliationDecoder smallest = new(ReconciliationSessionProbe.Contract, 1, BaseMemoryPool.Shared, ReconciliationCapacityHint.None);
        Assert.AreEqual(1, smallest.MaxAbsorbedSymbols);
    }


    /// <summary>
    /// A difference that takes exactly the limit decodes although its last batch reaches past it, and with a limit
    /// one lower the same stream is refused.
    /// </summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ADifferenceDecodesAtTheLimitAndNotOneBelowIt(bool isSnapshot)
    {
        Assert.AreNotEqual(0, SymbolsNeeded % BatchSize, "The last batch has to reach past the limit for this to pin anything.");
        CancellationToken cancellationToken = TestContext.CancellationToken;

        using AntiEntropySession<string> sufficient = CreateSession(AntiEntropyRole.Initiator, InitiatorItems, isSnapshot, SymbolsNeeded, BaseMemoryPool.Shared);
        await RunInitiatorOnStreamAsync(sufficient, cancellationToken).ConfigureAwait(false);
        Assert.HasCount(DifferenceSize, sufficient.DecodedItems);
        Assert.AreEqual(AntiEntropySessionState.Unanswered, sufficient.State);

        using AntiEntropySession<string> insufficient = CreateSession(AntiEntropyRole.Initiator, InitiatorItems, isSnapshot, SymbolsNeeded - 1, BaseMemoryPool.Shared);
        PeerProtocolException refused = await Assert.ThrowsExactlyAsync<PeerProtocolException>(
            () => RunInitiatorOnStreamAsync(insufficient, cancellationToken)).ConfigureAwait(false);
        Assert.AreEqual(PeerProtocolViolation.SymbolLimitExceeded, refused.Violation);
        Assert.AreEqual($"The peer's symbol stream passed the maximum of {SymbolsNeeded - 1} symbols without the difference decoding.", refused.Message);
        Assert.IsFalse(insufficient.IsConverged);
        Assert.ThrowsExactly<ObjectDisposedException>(() => insufficient.DecodedItems);
    }


    /// <summary>A session that passes its limit has returned every rental by the time its run faults, before the host disposes it.</summary>
    [TestMethod]
    [DoNotParallelize]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ASessionPastItsLimitHoldsNoRentals(bool isSnapshot)
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        using RentalAccountant accountant = new();
        using BaseMemoryPool pool = new();
        using AntiEntropySession<string> initiator = CreateSession(AntiEntropyRole.Initiator, InitiatorItems, isSnapshot, SymbolsNeeded - 1, pool);
        Assert.IsGreaterThan(0L, accountant.NetActive);

        //The stream's scratch encoder rents from the same ledger, so its frames are built first and it is gone.
        long beforeStream = accountant.NetActive;
        IReadOnlyList<ReconciliationEnvelope<string>> stream = CreateStream();
        Assert.AreEqual(beforeStream, accountant.NetActive);

        PeerProtocolException refused = await Assert.ThrowsExactlyAsync<PeerProtocolException>(
            () => RunInitiatorAsync(initiator, stream, cancellationToken)).ConfigureAwait(false);

        Assert.AreEqual(PeerProtocolViolation.SymbolLimitExceeded, refused.Violation);
        Assert.AreEqual(0L, accountant.NetActive);
    }


    /// <summary>A batch that arrives when the limit's symbols are all absorbed is refused for passing the limit.</summary>
    [TestMethod]
    public async Task ABatchAfterTheLimitWasReachedIsRefused()
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        using AntiEntropySession<string> initiator = CreateSession(AntiEntropyRole.Initiator, InitiatorItems, isSnapshot: true, maxAbsorbedSymbols: 1, BaseMemoryPool.Shared);
        using ReconciliationEncoder encoder = CreateEncoder(ResponderItems);
        ReconciliationEnvelope<string>[] frames =
        [
            ReconciliationEnvelope<string>.ForOffer(ReconciliationOffer.FromContract(ReconciliationSessionProbe.Contract)),
            ReconciliationEnvelope<string>.ForSymbols(new ReconciliationSymbolBatch(0, [encoder.ProduceNext()])),
            ReconciliationEnvelope<string>.ForSymbols(new ReconciliationSymbolBatch(1, [encoder.ProduceNext()]))
        ];

        PeerProtocolException refused = await Assert.ThrowsExactlyAsync<PeerProtocolException>(
            () => RunInitiatorAsync(initiator, frames, cancellationToken)).ConfigureAwait(false);

        Assert.AreEqual(PeerProtocolViolation.SymbolLimitExceeded, refused.Violation);
    }

    /// <summary>A limit the difference just fits costs an honest exchange nothing: the same frames cross in the same order.</summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ATightLimitCostsAnHonestExchangeNoFrames(bool isSnapshot)
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;

        (string[] Initiator, string[] Responder) roomy = await RunHonestExchangeAsync(isSnapshot, ReconciliationTestLimits.MaxAbsorbedSymbols, cancellationToken).ConfigureAwait(false);
        (string[] Initiator, string[] Responder) tight = await RunHonestExchangeAsync(isSnapshot, SymbolsNeeded, cancellationToken).ConfigureAwait(false);

        string[] expectedInitiator = ["offer", $"done {SymbolsNeeded}", "completion"];
        Assert.AreSequenceEqual(expectedInitiator, tight.Initiator);
        Assert.AreSequenceEqual(roomy.Initiator, tight.Initiator);
        Assert.HasCount((SymbolsNeeded + BatchSize - 1) / BatchSize, tight.Responder.Where(frame => frame == "symbols"));
        Assert.AreSequenceEqual(roomy.Responder, tight.Responder);
    }


    /// <summary>Runs an exchange between two honest sessions and returns the frames each side sent.</summary>
    private static async Task<(string[] Initiator, string[] Responder)> RunHonestExchangeAsync(bool isSnapshot, int maxAbsorbedSymbols, CancellationToken cancellationToken)
    {
        using AntiEntropySession<string> initiator = CreateSession(AntiEntropyRole.Initiator, InitiatorItems, isSnapshot, maxAbsorbedSymbols, BaseMemoryPool.Shared);
        using AntiEntropySession<string> responder = CreateSession(AntiEntropyRole.Responder, ResponderItems, isSnapshot, maxAbsorbedSymbols, BaseMemoryPool.Shared);
        List<string> initiatorFrames = [];
        List<string> responderFrames = [];
        SendReconciliationEnvelopeDelegate<string> toResponder = (envelope, token) =>
        {
            initiatorFrames.Add(Describe(envelope));

            return responder.SubmitAsync(envelope, token);
        };
        SendReconciliationEnvelopeDelegate<string> toInitiator = (envelope, token) =>
        {
            responderFrames.Add(Describe(envelope));

            return initiator.SubmitAsync(envelope, token);
        };

        int batches = ReconciliationPacing.BatchesToDecode(ReconciliationSessionProbe.Contract, InitiatorItems, ResponderItems, BatchSize);
        Task initiatorRun = initiator.RunAsync(ReconciliationPacing.TriggerAfterOffer(toResponder, responder, batches, BatchSize), (_, _) => ReconciliationDifferenceResolution.Empty, _ => [], cancellationToken: cancellationToken);
        Task responderRun = responder.RunAsync(toInitiator, null, _ => [], cancellationToken: cancellationToken);
        await ReconciliationPacing.EndInitiatorAsync(initiator, initiatorRun, responderRun).ConfigureAwait(false);
        responder.Complete();
        await responderRun.ConfigureAwait(false);

        Assert.AreEqual(AntiEntropySessionState.Completed, initiator.State);
        Assert.AreEqual(AntiEntropySessionState.Completed, responder.State);

        return ([.. initiatorFrames], [.. responderFrames]);
    }


    /// <summary>Names a frame, with the count a done signal carries.</summary>
    private static string Describe(ReconciliationEnvelope<string> envelope)
    {
        return envelope switch
        {
            { Offer: not null } => "offer",
            { Symbols: not null } => "symbols",
            { Done: { } done } => $"done {done.AbsorbedCount}",
            { Completion: not null } => "completion",
            { CompletionAnswer: not null } => "answer",
            _ => "other"
        };
    }


    /// <summary>Runs an initiator over the peer's opening and every batch the difference takes, then winds it down.</summary>
    private static Task RunInitiatorOnStreamAsync(AntiEntropySession<string> initiator, CancellationToken cancellationToken)
    {
        return RunInitiatorAsync(initiator, CreateStream(), cancellationToken);
    }


    /// <summary>Runs an initiator over the given frames, then winds it down.</summary>
    private static async Task RunInitiatorAsync(AntiEntropySession<string> initiator, IReadOnlyList<ReconciliationEnvelope<string>> frames, CancellationToken cancellationToken)
    {
        foreach(ReconciliationEnvelope<string> frame in frames)
        {
            await initiator.SubmitAsync(frame, cancellationToken).ConfigureAwait(false);
        }

        initiator.Complete();
        await initiator.RunAsync((_, _) => ValueTask.CompletedTask, (_, _) => ReconciliationDifferenceResolution.Empty, _ => [], cancellationToken: cancellationToken).ConfigureAwait(false);
    }


    /// <summary>Builds the responder's offer and the batches the difference takes.</summary>
    private static List<ReconciliationEnvelope<string>> CreateStream()
    {
        using ReconciliationEncoder encoder = CreateEncoder(ResponderItems);
        List<ReconciliationEnvelope<string>> frames = [ReconciliationEnvelope<string>.ForOffer(ReconciliationOffer.FromContract(ReconciliationSessionProbe.Contract))];
        for(int start = 0; start < SymbolsNeeded; start += BatchSize)
        {
            ReconciliationSymbol[] symbols = new ReconciliationSymbol[BatchSize];
            for(int index = 0; index < BatchSize; index++)
            {
                symbols[index] = encoder.ProduceNext();
            }

            frames.Add(ReconciliationEnvelope<string>.ForSymbols(new ReconciliationSymbolBatch(start, [.. symbols])));
        }

        return frames;
    }


    /// <summary>Creates a session over the items, either as a list or as an enumeration of them.</summary>
    private static AntiEntropySession<string> CreateSession(AntiEntropyRole role, ReadOnlyMemory<byte>[] items, bool isSnapshot, int maxAbsorbedSymbols, MemoryPool<byte> pool)
    {
        if(!isSnapshot)
        {
            return new AntiEntropySession<string>(role, ReconciliationSessionProbe.Contract, items, BatchSize, maxAbsorbedSymbols, ReconciliationTestLimits.MaxCounterAdvance, ReconciliationTestLimits.MaxTransferPartEntries, pool);
        }

        EnumerateReconciliationItemsDelegate enumerate = (visit, _) =>
        {
            foreach(ReadOnlyMemory<byte> item in items)
            {
                visit(item.Span);
            }
        };

        return new AntiEntropySession<string>(role, ReconciliationSessionProbe.Contract, enumerate, BatchSize, maxAbsorbedSymbols, ReconciliationTestLimits.MaxCounterAdvance, ReconciliationTestLimits.MaxTransferPartEntries, pool);
    }


    /// <summary>Creates an encoder over the items.</summary>
    private static ReconciliationEncoder CreateEncoder(ReadOnlyMemory<byte>[] items)
    {
        ReconciliationEncoder encoder = new(ReconciliationSessionProbe.Contract, ReconciliationInjectivityEnforcement.None, BaseMemoryPool.Shared, ReconciliationCapacityHint.None);
        foreach(ReadOnlyMemory<byte> item in items)
        {
            encoder.Add(item.Span);
        }

        return encoder;
    }


    /// <summary>Creates the items numbered from one.</summary>
    private static ReadOnlyMemory<byte>[] CreateItems(int count)
    {
        ReadOnlyMemory<byte>[] items = new ReadOnlyMemory<byte>[count];
        for(int index = 0; index < count; index++)
        {
            byte[] item = new byte[8];
            BinaryPrimitives.WriteInt64BigEndian(item, index + 1);
            items[index] = item;
        }

        return items;
    }
}
