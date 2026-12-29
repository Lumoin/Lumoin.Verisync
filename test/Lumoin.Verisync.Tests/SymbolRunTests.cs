using Lumoin.Base;
using Lumoin.Verisync.Core;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// The runs of coded symbols a responder streams: each is as wide as its trigger asks for, and one the channel reports as
/// too large goes out in smaller frames of the same symbols.
/// </summary>
[TestClass]
internal sealed class SymbolRunTests
{
    /// <summary>The number of items only the responder holds.</summary>
    private const int DifferenceSize = 20;

    /// <summary>The initiator's items.</summary>
    private static ReadOnlyMemory<byte>[] InitiatorItems { get; } = [ReconciliationSessionProbe.SharedItem];

    /// <summary>The responder's items, a superset of the initiator's.</summary>
    private static ReadOnlyMemory<byte>[] ResponderItems { get; } =
        [ReconciliationSessionProbe.SharedItem, .. Enumerable.Range(1, DifferenceSize).Select(counter => ReconciliationSessionProbe.ItemOf(3, (byte)counter))];

    /// <summary>The test context supplying cancellation.</summary>
    public TestContext TestContext { get; set; } = null!;


    /// <summary>
    /// A run wider than one frame goes out in halved frames that leave no gap and repeat no symbol, the next run starts at
    /// the size that fitted, and the transfer after them is not made smaller.
    /// </summary>
    [TestMethod]
    public async Task ARunWiderThanAFrameGoesOutInHalvedFramesAndALaterRunKeepsTheSize()
    {
        int[] runs = [16, 30];
        AssertLastRunIsNeeded(runs);
        using ReconciliationSessionProbe initiator = CreateProbe(AntiEntropyRole.Initiator, InitiatorItems);
        using ReconciliationSessionProbe responder = CreateProbe(AntiEntropyRole.Responder, ResponderItems);
        List<ReconciliationSymbolBatch> taken = LimitSymbolFrames(responder, maxSymbols: 5);

        await ReconciliationSessionProbe.RunPairAsync(initiator, responder, runs, TestContext.CancellationToken).ConfigureAwait(false);

        AssertConverged(initiator, responder);
        int[] expectedWidths = [.. Enumerable.Repeat(4, 11), 2];
        Assert.AreSequenceEqual(expectedWidths, WidthsOf(taken));
        AssertStreamOf(ResponderItems, runs.Sum(), taken);

        //The first run is tried at 16 and at 8, and nothing after it is tried above 4.
        int[] expectedAttempts = [16, 8, .. expectedWidths];
        Assert.AreSequenceEqual(expectedAttempts, WidthsOf(responder.Sent.Select(envelope => envelope.Symbols).OfType<ReconciliationSymbolBatch>()));
        Assert.HasCount(DifferenceSize, Assert.ContainsSingle(responder.SentElements));
    }


    /// <summary>Each run of an exchange is as wide as its trigger asks for, and the exchange converges.</summary>
    [TestMethod]
    public async Task RunsOfDifferentWidthsConvergeInOneExchange()
    {
        int[] runs = [1, 2, 7, 3, 40];
        AssertLastRunIsNeeded(runs);
        using ReconciliationSessionProbe initiator = CreateProbe(AntiEntropyRole.Initiator, InitiatorItems);
        using ReconciliationSessionProbe responder = CreateProbe(AntiEntropyRole.Responder, ResponderItems);
        List<ReconciliationSymbolBatch> taken = LimitSymbolFrames(responder, maxSymbols: int.MaxValue);

        await ReconciliationSessionProbe.RunPairAsync(initiator, responder, runs, TestContext.CancellationToken).ConfigureAwait(false);

        AssertConverged(initiator, responder);
        Assert.AreSequenceEqual(runs, WidthsOf(taken));
        AssertStreamOf(ResponderItems, runs.Sum(), taken);
    }


    /// <summary>
    /// One symbol that does not fit a frame ends the exchange: the run is halved down to it, the responder reports it, and
    /// the initiator ends refused in the same words.
    /// </summary>
    [TestMethod]
    public async Task OneSymbolTooLargeForAFrameEndsBothSidesRefused()
    {
        using ReconciliationSessionProbe initiator = CreateProbe(AntiEntropyRole.Initiator, InitiatorItems);
        using ReconciliationSessionProbe responder = CreateProbe(AntiEntropyRole.Responder, ResponderItems);
        List<ReconciliationSymbolBatch> taken = LimitSymbolFrames(responder, maxSymbols: 0);

        ReconciliationTransferTooLargeException tooLarge = await Assert.ThrowsExactlyAsync<ReconciliationTransferTooLargeException>(
            () => ReconciliationSessionProbe.RunPairAsync(initiator, responder, [8], TestContext.CancellationToken)).ConfigureAwait(false);

        Assert.AreEqual(1, tooLarge.ItemCount);
        Assert.IsEmpty(taken);
        int[] expectedAttempts = [8, 4, 2, 1];
        Assert.AreSequenceEqual(expectedAttempts, WidthsOf(responder.Sent.Select(envelope => envelope.Symbols).OfType<ReconciliationSymbolBatch>()));
        Assert.AreEqual(AntiEntropySessionState.Refused, responder.Session.State);
        Assert.AreEqual(AntiEntropySessionState.Refused, initiator.Session.State);
        Assert.AreEqual(tooLarge.Message, initiator.Session.Refusal);
        Assert.IsFalse(initiator.Session.IsConverged);
    }


    /// <summary>A trigger for less than one symbol is refused where it is made, and nothing is sent for it.</summary>
    /// <param name="symbolCount">The width asked for.</param>
    [TestMethod]
    [DataRow(0)]
    [DataRow(-1)]
    [DataRow(int.MinValue)]
    public async Task ATriggerForLessThanOneSymbolIsRefused(int symbolCount)
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        using ReconciliationSessionProbe responder = CreateProbe(AntiEntropyRole.Responder, ResponderItems);
        await responder.SubmitOpeningAsync(cancellationToken).ConfigureAwait(false);

        ArgumentOutOfRangeException refused = Assert.ThrowsExactly<ArgumentOutOfRangeException>(
            () => { _ = responder.Session.TriggerBatchAsync(symbolCount, cancellationToken).AsTask(); });

        Assert.AreEqual("symbolCount", refused.ParamName);
        responder.Session.Complete();
        await responder.RunAsync(cancellationToken).ConfigureAwait(false);
        Assert.IsNotNull(Assert.ContainsSingle(responder.Sent).Offer);
    }


    /// <summary>A responder over an enumeration makes one pass for a run, however many frames the run takes.</summary>
    [TestMethod]
    public async Task ASplitRunOverAnEnumerationTakesOnePass()
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        int passes = 0;
        List<ReconciliationSymbolBatch> taken = [];
        using AntiEntropySession<string> responder = new(
            AntiEntropyRole.Responder,
            ReconciliationSessionProbe.Contract,
            (visit, _) =>
            {
                passes++;
                foreach(ReadOnlyMemory<byte> item in ResponderItems)
                {
                    visit(item.Span);
                }
            },
            symbolCapacityHint: 1,
            ReconciliationTestLimits.MaxAbsorbedSymbols,
            ReconciliationTestLimits.MaxCounterAdvance,
            ReconciliationTestLimits.MaxTransferPartEntries,
            BaseMemoryPool.Shared);
        await responder.SubmitAsync(ReconciliationEnvelope<string>.ForOffer(ReconciliationOffer.FromContract(ReconciliationSessionProbe.Contract)), cancellationToken).ConfigureAwait(false);
        await responder.TriggerBatchAsync(9, cancellationToken).ConfigureAwait(false);
        responder.Complete();

        await responder.RunAsync((envelope, _) => TakeSymbols(envelope, maxSymbols: 2, taken), null, _ => [], cancellationToken: cancellationToken).ConfigureAwait(false);

        int[] expectedWidths = [2, 2, 2, 2, 1];
        Assert.AreSequenceEqual(expectedWidths, WidthsOf(taken));
        AssertStreamOf(ResponderItems, 9, taken);
        Assert.AreEqual(1, passes);
    }


    /// <summary>Asserts that the difference is not decoded before the last run, so that a done signal cannot overtake a trigger.</summary>
    private static void AssertLastRunIsNeeded(int[] runs)
    {
        int needed = ReconciliationPacing.SymbolsToDecode(ReconciliationSessionProbe.Contract, InitiatorItems, ResponderItems);
        Assert.IsGreaterThan(runs[..^1].Sum(), needed);
        Assert.IsLessThanOrEqualTo(runs.Sum(), needed);
    }


    /// <summary>Asserts that both sides completed and hold the responder's items.</summary>
    private static void AssertConverged(ReconciliationSessionProbe initiator, ReconciliationSessionProbe responder)
    {
        Assert.AreEqual(AntiEntropySessionState.Completed, initiator.Session.State);
        Assert.AreEqual(AntiEntropySessionState.Completed, responder.Session.State);
        Assert.HasCount(DifferenceSize + 1, initiator.Held);
        Assert.AreSequenceEqual(responder.Held, initiator.Held);
    }


    /// <summary>Asserts that the frames, in order, carry the first symbols of the items' stream, each once and at its own index.</summary>
    /// <param name="items">The items the stream encodes.</param>
    /// <param name="count">The number of symbols the frames carry together.</param>
    /// <param name="frames">The frames.</param>
    private static void AssertStreamOf(ReadOnlyMemory<byte>[] items, int count, List<ReconciliationSymbolBatch> frames)
    {
        using ReconciliationEncoder encoder = new(ReconciliationSessionProbe.Contract, ReconciliationInjectivityEnforcement.None, BaseMemoryPool.Shared, ReconciliationCapacityHint.None);
        foreach(ReadOnlyMemory<byte> item in items)
        {
            encoder.Add(item.Span);
        }

        int next = 0;
        foreach(ReconciliationSymbolBatch frame in frames)
        {
            Assert.AreEqual(next, frame.StartIndex);
            foreach(ReconciliationSymbol symbol in frame.Symbols)
            {
                Assert.AreEqual(encoder.ProduceNext(), symbol, $"Symbol {next} is not the stream's.");
                next++;
            }
        }

        Assert.AreEqual(count, next);
    }


    /// <summary>Returns the number of symbols in each frame.</summary>
    private static int[] WidthsOf(IEnumerable<ReconciliationSymbolBatch> frames)
    {
        return [.. frames.Select(frame => frame.Symbols.Length)];
    }


    /// <summary>Gives a probe a channel that takes no more symbols in a frame than the given number.</summary>
    /// <param name="probe">The probe.</param>
    /// <param name="maxSymbols">The most symbols in one frame.</param>
    /// <returns>The frames of symbols the channel takes, in order.</returns>
    private static List<ReconciliationSymbolBatch> LimitSymbolFrames(ReconciliationSessionProbe probe, int maxSymbols)
    {
        List<ReconciliationSymbolBatch> taken = [];
        probe.Transport = (envelope, _) => TakeSymbols(envelope, maxSymbols, taken);

        return taken;
    }


    /// <summary>Records a frame of symbols, or reports it as too large when it holds more than the given number.</summary>
    private static ValueTask TakeSymbols(ReconciliationEnvelope<string> envelope, int maxSymbols, List<ReconciliationSymbolBatch> taken)
    {
        if(envelope.Symbols is { } symbols)
        {
            if(symbols.Symbols.Length > maxSymbols)
            {
                return ValueTask.FromException(new MessageTooLargeException(100, 64));
            }

            taken.Add(symbols);
        }

        return ValueTask.CompletedTask;
    }


    /// <summary>Creates an add-only probe over the items.</summary>
    private static ReconciliationSessionProbe CreateProbe(AntiEntropyRole role, ReadOnlyMemory<byte>[] items)
    {
        return new ReconciliationSessionProbe(role, isRemoveAware: false, items);
    }
}
