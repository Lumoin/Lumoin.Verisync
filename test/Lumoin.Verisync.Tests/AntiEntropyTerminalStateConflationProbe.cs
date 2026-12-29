using Lumoin.Base;
using Lumoin.Verisync.Core;
using System.Security.Cryptography;
using System.Text;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// Pins the convergence surface <see cref="AntiEntropySession{TElement}.IsConverged"/> against the terminal
/// state. A decode wound down while still incomplete now lands <see cref="AntiEntropySessionState.Interrupted"/>,
/// distinct from the <see cref="AntiEntropySessionState.Completed"/> a genuinely converged decode reaches, so the
/// terminal state itself separates the two — and <c>IsConverged</c> agrees with that split (<see langword="true"/>
/// only through the reconciliation path, never through a wind-down) while additionally reading pre-terminally.
/// The legacy surfaces that still conflate the two — <see cref="AntiEntropySession{TElement}.DecodedItems"/> and
/// the run's <see cref="Task.IsCompletedSuccessfully"/>, both identical across the cases — are asserted below to
/// show why the terminal-state split and <c>IsConverged</c> are the signals a host must read.
/// </summary>
[TestClass]
internal sealed class AntiEntropyTerminalStateConflationProbe
{
    private static ReconciliationContract Contract { get; } = ReconciliationContract.ContentHashDefault;

    public TestContext TestContext { get; set; } = null!;


    /// <summary>
    /// Case A (equal sets, honest convergence) leaves the initiator at <see cref="AntiEntropySessionState.Completed"/>;
    /// Case B (a real non-empty difference wound down before a single symbol is absorbed) leaves it at
    /// <see cref="AntiEntropySessionState.Interrupted"/>. Both leave an empty
    /// <see cref="AntiEntropySession{TElement}.DecodedItems"/> and a successfully-completed run — yet in Case A the
    /// sets are equal and in Case B the entire difference {gamma, delta, epsilon} was dropped by the wind-down. The
    /// terminal state now separates the two, and <see cref="AntiEntropySession{TElement}.IsConverged"/> agrees with
    /// it: <see langword="true"/> for the reconciled Case A (on both roles), <see langword="false"/> for the
    /// wound-down Case B.
    /// </summary>
    [TestMethod]
    public async Task IsConvergedSeparatesConvergedEqualSetsFromWoundDownRealDifference()
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;

        //Case A: equal sets. An honest exchange converges with an empty symmetric difference.
        ReadOnlyMemory<byte>[] equalItems = Hashes("alpha", "beta");
        using AntiEntropySession<string> convergedInitiator = new(AntiEntropyRole.Initiator, Contract, equalItems, 4, ReconciliationTestLimits.MaxAbsorbedSymbols, ReconciliationTestLimits.MaxCounterAdvance, ReconciliationTestLimits.MaxTransferPartEntries, BaseMemoryPool.Shared);
        using AntiEntropySession<string> convergedResponder = new(AntiEntropyRole.Responder, Contract, equalItems, 4, ReconciliationTestLimits.MaxAbsorbedSymbols, ReconciliationTestLimits.MaxCounterAdvance, ReconciliationTestLimits.MaxTransferPartEntries, BaseMemoryPool.Shared);

        ResolveReconciliationDifferenceDelegate resolveEmpty = (_, _) => ReconciliationDifferenceResolution.Empty;
        ReadReconciliationEntriesDelegate<string> serveNothing = _ => [];

        int batches = ReconciliationPacing.BatchesToDecode(Contract, equalItems, equalItems, batchSize: 4);
        Task convergedInitiatorRun = convergedInitiator.RunAsync(ReconciliationPacing.TriggerAfterOffer(Forward(convergedResponder), convergedResponder, batches, batchSize: 4), resolveEmpty, serveNothing, cancellationToken: cancellationToken);
        Task convergedResponderRun = convergedResponder.RunAsync(Forward(convergedInitiator), null, serveNothing, cancellationToken: cancellationToken);

        await ReconciliationPacing.EndInitiatorAsync(convergedInitiator, convergedInitiatorRun, convergedResponderRun).ConfigureAwait(false);
        convergedResponder.Complete();
        await convergedResponderRun.ConfigureAwait(false);

        AntiEntropySessionState convergedState = convergedInitiator.State;
        int convergedDecodedCount = convergedInitiator.DecodedItems.Count;
        bool convergedRanToSuccess = convergedInitiatorRun.IsCompletedSuccessfully;

        //Case B: a genuine non-empty difference. The initiator lacks {gamma, delta, epsilon}; the host winds the
        //initiator down (the doc-sanctioned Complete()) before a single symbol is absorbed. No symbols are fed,
        //so the wind-down is deterministic: AbsorbedCount stays zero, nothing decodes.
        ReadOnlyMemory<byte>[] initiatorItems = Hashes("alpha", "beta");
        ReadOnlyMemory<byte>[] responderItems = Hashes("alpha", "beta", "gamma", "delta", "epsilon");
        Assert.AreEqual(3, responderItems.Length - initiatorItems.Length, "The constructed difference must be the three real items.");

        using AntiEntropySession<string> woundInitiator = new(AntiEntropyRole.Initiator, Contract, initiatorItems, 4, ReconciliationTestLimits.MaxAbsorbedSymbols, ReconciliationTestLimits.MaxCounterAdvance, ReconciliationTestLimits.MaxTransferPartEntries, BaseMemoryPool.Shared);

        //Drive the initiator directly: it emits its own offer into the void, we hand it the matching peer offer to
        //move it to Reconciling, then wind it down with no symbols at all. The loop drains the offer before it ends.
        Task woundInitiatorRun = woundInitiator.RunAsync(Discard, resolveEmpty, serveNothing, cancellationToken: cancellationToken);
        await woundInitiator.SubmitAsync(ReconciliationEnvelope<string>.ForOffer(ReconciliationOffer.FromContract(Contract)), cancellationToken).ConfigureAwait(false);

        woundInitiator.Complete();
        await woundInitiatorRun.ConfigureAwait(false);

        AntiEntropySessionState woundState = woundInitiator.State;
        int woundDecodedCount = woundInitiator.DecodedItems.Count;
        bool woundRanToSuccess = woundInitiatorRun.IsCompletedSuccessfully;

        //The terminal state now separates the two cases, while DecodedItems and the run outcome still conflate them.
        Assert.AreEqual(AntiEntropySessionState.Completed, convergedState, "Case A must reach Completed.");
        Assert.AreEqual(AntiEntropySessionState.Interrupted, woundState, "Case B now lands Interrupted, not Completed.");
        Assert.AreNotEqual(convergedState, woundState, "The terminal State now separates the two outcomes: Completed against Interrupted.");
        Assert.AreEqual(0, convergedDecodedCount, "Case A decodes nothing (equal sets).");
        Assert.AreEqual(0, woundDecodedCount, "Case B decodes nothing (wound down before any symbol).");
        Assert.AreEqual(convergedDecodedCount, woundDecodedCount, "DecodedItems.Count conflates the two outcomes.");
        Assert.IsTrue(convergedRanToSuccess, "Case A run completed successfully.");
        Assert.IsTrue(woundRanToSuccess, "Case B run completed successfully — no fault, no negative signal.");
        Assert.AreEqual(convergedRanToSuccess, woundRanToSuccess, "The run outcome conflates the two outcomes.");

        //IsConverged is the surface that separates them: reconciliation-path only, never wind-down.
        Assert.IsTrue(convergedInitiator.IsConverged, "Case A: the initiator's decode completed and resolved, so it converged.");
        Assert.IsTrue(convergedResponder.IsConverged, "Case A: the responder received the done signal attesting the complete decode, so it converged.");
        Assert.IsFalse(woundInitiator.IsConverged, "Case B: a wound-down session with an unrecovered real difference must NOT report convergence.");
    }


    /// <summary>
    /// A large real difference paced with too few symbols and then wound down: the initiator reaches
    /// <see cref="AntiEntropySessionState.Interrupted"/> with strictly fewer decoded items than the true
    /// difference and its run completes successfully — and <see cref="AntiEntropySession{TElement}.IsConverged"/>
    /// stays <see langword="false"/>, the negative signal the wind-down previously lacked. The count bound is
    /// information-theoretic (a handful of absorbed cells cannot recover eighteen distinct items), so the
    /// assertion holds under every interleaving.
    /// </summary>
    [TestMethod]
    public async Task WoundDownAfterInsufficientSymbolsReportsNotConverged()
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;

        string[] shared = ["alpha", "beta"];
        string[] responderOnly = ["g0", "g1", "g2", "g3", "g4", "g5", "g6", "g7", "g8", "g9", "g10", "g11", "g12", "g13", "g14", "g15", "g16", "g17"];
        int trueDifference = responderOnly.Length;

        ReadOnlyMemory<byte>[] initiatorItems = Hashes(shared);
        ReadOnlyMemory<byte>[] responderItems = Hashes([.. shared, .. responderOnly]);

        //A batch size of one lets us cap the absorbed cells well below the difference size.
        using AntiEntropySession<string> initiator = new(AntiEntropyRole.Initiator, Contract, initiatorItems, 1, ReconciliationTestLimits.MaxAbsorbedSymbols, ReconciliationTestLimits.MaxCounterAdvance, ReconciliationTestLimits.MaxTransferPartEntries, BaseMemoryPool.Shared);
        using AntiEntropySession<string> responder = new(AntiEntropyRole.Responder, Contract, responderItems, 1, ReconciliationTestLimits.MaxAbsorbedSymbols, ReconciliationTestLimits.MaxCounterAdvance, ReconciliationTestLimits.MaxTransferPartEntries, BaseMemoryPool.Shared);

        ResolveReconciliationDifferenceDelegate resolveEmpty = (_, _) => ReconciliationDifferenceResolution.Empty;
        ReadReconciliationEntriesDelegate<string> serveNothing = _ => [];

        //Feed only a few symbols — far fewer than the eighteen-item difference needs — then wind the session down.
        //The responder is wound down once its triggers are queued, and its drained run has forwarded every symbol
        //before the initiator is wound down in turn.
        const int insufficientTriggers = 4;
        TaskCompletionSource triggersQueued = new(TaskCreationOptions.RunContinuationsAsynchronously);
        SendReconciliationEnvelopeDelegate<string> offerThenTrigger = ReconciliationPacing.TriggerAfterOffer(Forward(responder), responder, insufficientTriggers, batchSize: 1);
        SendReconciliationEnvelopeDelegate<string> initiatorSend = async (envelope, token) =>
        {
            await offerThenTrigger(envelope, token).ConfigureAwait(false);
            triggersQueued.TrySetResult();
        };

        Task initiatorRun = initiator.RunAsync(initiatorSend, resolveEmpty, serveNothing, cancellationToken: cancellationToken);
        Task responderRun = responder.RunAsync(Forward(initiator), null, serveNothing, cancellationToken: cancellationToken);

        await RunEnds.SignalledAsync(triggersQueued.Task, initiatorRun, cancellationToken).ConfigureAwait(false);
        responder.Complete();
        await responderRun.ConfigureAwait(false);
        initiator.Complete();
        await initiatorRun.ConfigureAwait(false);

        Assert.AreEqual(AntiEntropySessionState.Interrupted, initiator.State, "The wound-down initiator reaches Interrupted.");
        Assert.IsTrue(initiatorRun.IsCompletedSuccessfully, "The wound-down run completes successfully — no fault surfaces.");
        Assert.IsLessThan(trueDifference, initiator.DecodedItems.Count, "Fewer than the true difference decoded, and the session reports Interrupted.");
        Assert.IsFalse(initiator.IsConverged, "An incomplete decode wound down mid-stream must NOT report convergence.");
    }


    private static SendReconciliationEnvelopeDelegate<string> Forward(AntiEntropySession<string> peer)
    {
        return (envelope, cancellationToken) =>
        {
            try
            {
                return peer.SubmitAsync(envelope, cancellationToken);
            }
            catch(System.Threading.Channels.ChannelClosedException)
            {
                return ValueTask.CompletedTask;
            }
        };
    }


    private static ValueTask Discard(ReconciliationEnvelope<string> envelope, CancellationToken cancellationToken)
    {
        return ValueTask.CompletedTask;
    }


    private static ReadOnlyMemory<byte>[] Hashes(params string[] elements)
    {
        ReadOnlyMemory<byte>[] items = new ReadOnlyMemory<byte>[elements.Length];
        for(int i = 0; i < elements.Length; i++)
        {
            items[i] = SHA256.HashData(Encoding.UTF8.GetBytes(elements[i]));
        }

        return items;
    }
}
