using Lumoin.Base;
using Lumoin.Verisync.Core;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// Paces a reconciliation by count instead of by time: a mirror decoder tells how many symbols two snapshots take,
/// so a test queues exactly that many and waits on the session's own completion.
/// </summary>
internal static class ReconciliationPacing
{
    /// <summary>Returns the number of symbols after which the difference of the two snapshots decodes.</summary>
    public static int SymbolsToDecode(ReconciliationContract contract, IReadOnlyList<ReadOnlyMemory<byte>> initiatorItems, IReadOnlyList<ReadOnlyMemory<byte>> responderItems)
    {
        using ReconciliationEncoder local = CreateEncoder(contract, initiatorItems);
        using ReconciliationEncoder remote = CreateEncoder(contract, responderItems);
        using ReconciliationDecoder mirror = new(contract, ReconciliationTestLimits.MaxAbsorbedSymbols, BaseMemoryPool.Shared, ReconciliationCapacityHint.None);
        while(!mirror.IsComplete)
        {
            mirror.Absorb(local.ProduceNext().Combine(remote.ProduceNext()));
        }

        return mirror.AbsorbedCount;
    }


    /// <summary>Returns the number of batches after which the difference of the two snapshots decodes.</summary>
    public static int BatchesToDecode(ReconciliationContract contract, IReadOnlyList<ReadOnlyMemory<byte>> initiatorItems, IReadOnlyList<ReadOnlyMemory<byte>> responderItems, int batchSize)
    {
        return (SymbolsToDecode(contract, initiatorItems, responderItems) + batchSize - 1) / batchSize;
    }


    /// <summary>
    /// Wraps an initiator's send delegate so the responder's batches, each of the given size, are queued directly behind
    /// the offer they depend on. The responder streams each of them, because no done signal can precede the last one
    /// that is needed.
    /// </summary>
    public static SendReconciliationEnvelopeDelegate<TElement> TriggerAfterOffer<TElement>(SendReconciliationEnvelopeDelegate<TElement> send, AntiEntropySession<TElement> responder, int batches, int batchSize)
    {
        return async (envelope, cancellationToken) =>
        {
            await send(envelope, cancellationToken).ConfigureAwait(false);
            if(envelope.Offer is not null)
            {
                await TriggerAsync(responder, batches, batchSize, cancellationToken).ConfigureAwait(false);
            }
        };
    }


    /// <summary>Queues a fixed number of triggers on a responder, each for a batch of the given size.</summary>
    public static async Task TriggerAsync<TElement>(AntiEntropySession<TElement> responder, int batches, int batchSize, CancellationToken cancellationToken)
    {
        for(int batch = 0; batch < batches; batch++)
        {
            await responder.TriggerBatchAsync(batchSize, cancellationToken).ConfigureAwait(false);
        }
    }


    /// <summary>Submits to an initiator, one symbol per batch, exactly the peer symbols its decode takes.</summary>
    public static async Task SubmitSymbolsToDecodeAsync<TElement>(AntiEntropySession<TElement> initiator, ReconciliationContract contract, IReadOnlyList<ReadOnlyMemory<byte>> initiatorItems, IReadOnlyList<ReadOnlyMemory<byte>> peerItems, CancellationToken cancellationToken)
    {
        int symbols = SymbolsToDecode(contract, initiatorItems, peerItems);
        using ReconciliationEncoder remote = CreateEncoder(contract, peerItems);
        for(int index = 0; index < symbols; index++)
        {
            await initiator.SubmitAsync(ReconciliationEnvelope<TElement>.ForSymbols(new ReconciliationSymbolBatch(index, [remote.ProduceNext()])), cancellationToken).ConfigureAwait(false);
        }
    }


    /// <summary>
    /// Awaits an initiator's run beside its responder's. A responder that ends first sends nothing more, so the
    /// initiator is then wound down and its run ends too.
    /// </summary>
    public static async Task EndInitiatorAsync<TElement>(AntiEntropySession<TElement> initiator, Task initiatorRun, Task responderRun)
    {
        if(await Task.WhenAny(initiatorRun, responderRun).ConfigureAwait(false) == responderRun)
        {
            initiator.Complete();
        }

        await initiatorRun.ConfigureAwait(false);
    }


    /// <summary>Creates an encoder over the items.</summary>
    private static ReconciliationEncoder CreateEncoder(ReconciliationContract contract, IReadOnlyList<ReadOnlyMemory<byte>> items)
    {
        ReconciliationEncoder encoder = new(contract, ReconciliationInjectivityEnforcement.None, BaseMemoryPool.Shared, ReconciliationCapacityHint.None);
        foreach(ReadOnlyMemory<byte> item in items)
        {
            encoder.Add(item.Span);
        }

        return encoder;
    }
}
