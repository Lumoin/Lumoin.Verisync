using Lumoin.Base;
using Lumoin.Verisync.Core;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// The buffer an initiator folds each symbol in: one rental for the whole exchange, returned with the session's other
/// rentals however the exchange ends.
/// </summary>
[TestClass]
[DoNotParallelize]
internal sealed class SymbolScratchMemoryTests
{
    /// <summary>The test context supplying cancellation.</summary>
    public TestContext TestContext { get; set; } = null!;


    /// <summary>
    /// The session holds one rental more once it has absorbed symbols, and none once it is disposed. The symbols reveal no
    /// item and fit the reserved cells, so nothing else is rented after construction.
    /// </summary>
    /// <param name="ending">What ends the exchange.</param>
    /// <param name="expected">The state the initiator ends in.</param>
    [TestMethod]
    [DataRow("landed", AntiEntropySessionState.Completed)]
    [DataRow("cut", AntiEntropySessionState.Interrupted)]
    [DataRow("refused", AntiEntropySessionState.Refused)]
    [DataRow("fault", AntiEntropySessionState.Reconciling)]
    public async Task TheScratchBufferIsReturnedHoweverTheExchangeEnds(string ending, AntiEntropySessionState expected)
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        bool isDecoding = ending is "landed" or "refused";
        using RentalAccountant accountant = new();
        using BaseMemoryPool pool = new();
        using(ReconciliationSessionProbe initiator = new(AntiEntropyRole.Initiator, isRemoveAware: false, [ReconciliationSessionProbe.SharedItem], [], ReconciliationTestLimits.MaxTransferPartEntries, pool))
        {
            long baseline = accountant.NetActive;
            if(isDecoding)
            {
                await initiator.SubmitDecodeAsync(cancellationToken).ConfigureAwait(false);
                await initiator.SubmitAnswerAsync(ending == "landed" ? ReconciliationCompletionAnswer.Landed : ReconciliationCompletionAnswer.Refused("The host is full."), cancellationToken).ConfigureAwait(false);
            }
            else
            {
                //A sum whose checksum does not match reveals no item, so two such symbols leave the decode open.
                ReconciliationSymbol mixed = new(ReconciliationSessionProbe.ResponderItem, new byte[8]);
                await initiator.SubmitOpeningAsync(cancellationToken).ConfigureAwait(false);
                await initiator.SubmitAsync(ReconciliationEnvelope<string>.ForSymbols(new ReconciliationSymbolBatch(0, [mixed, mixed])), cancellationToken).ConfigureAwait(false);
                if(ending == "fault")
                {
                    await initiator.SubmitAsync(ReconciliationEnvelope<string>.ForSymbols(new ReconciliationSymbolBatch(3, [mixed])), cancellationToken).ConfigureAwait(false);
                }
            }

            Assert.AreEqual(baseline, accountant.NetActive);
            initiator.Session.Complete();
            Task run = initiator.RunAsync(cancellationToken);
            await run.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

            Assert.AreEqual(ending == "fault", run.IsFaulted);
            Assert.AreEqual(expected, initiator.Session.State);
            Assert.AreEqual(baseline + 1, accountant.NetActive);
        }

        Assert.AreEqual(0L, accountant.NetActive);
    }
}
