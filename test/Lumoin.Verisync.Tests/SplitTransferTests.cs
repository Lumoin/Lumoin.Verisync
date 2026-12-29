using Lumoin.Base;
using Lumoin.Verisync.Core;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// Transfers that travel in parts: the frames an exchange takes, the context folded with each part, the halving of a
/// part the channel cannot carry, and what a side wound down between two parts reports.
/// </summary>
[TestClass]
internal sealed class SplitTransferTests
{
    /// <summary>The test context supplying cancellation.</summary>
    public TestContext TestContext { get; set; } = null!;


    /// <summary>
    /// A remove-aware exchange sends the frames its part size calls for and no other, in order, reads only the entries of
    /// the part it sends, folds each whole context once and last, and leaves both ends with the same entries.
    /// </summary>
    /// <remarks>
    /// In the notation of <see cref="Describe"/>, <c>&gt;</c> marks the initiator's frames, <c>&lt;</c> the responder's,
    /// and <c>*</c> the last part of a transfer.
    /// </remarks>
    /// <param name="shape">Which transfers the difference takes.</param>
    /// <param name="maxTransferPartEntries">The most entries in one part, on both sides.</param>
    /// <param name="expected">The frames after the done signal.</param>
    [TestMethod]
    [DataRow("nothing", 1, ">completion:0 <landed")]
    [DataRow("fetch", 1, ">fetch:1 <continue >fetch:1 <continue >fetch:1* <elements:1.2 >continue <elements:3.1 >continue <elements:5.1* >completion:0 <landed")]
    [DataRow("fetch", 2, ">fetch:2 <continue >fetch:1* <elements:1.2,3.1 >continue <elements:5.1* >completion:0 <landed")]
    [DataRow("fetch", 100, ">fetch:3* <elements:1.2,3.1,5.1* >completion:0 <landed")]
    [DataRow("push", 1, ">elements:2.1 <continue >elements:2.2 <continue >elements:4.1* >completion:3 <landed")]
    [DataRow("push", 2, ">elements:2.1,2.2 <continue >elements:4.1* >completion:2 <landed")]
    [DataRow("push", 100, ">elements:2.1,2.2,4.1* >completion:1 <landed")]
    [DataRow("both", 1, ">fetch:1 <continue >fetch:1 <continue >fetch:1* <elements:1.2 >continue <elements:3.1 >continue <elements:5.1* >elements:2.1 <continue >elements:2.2 <continue >elements:4.1* >completion:3 <landed")]
    [DataRow("both", 2, ">fetch:2 <continue >fetch:1* <elements:1.2,3.1 >continue <elements:5.1* >elements:2.1,2.2 <continue >elements:4.1* >completion:2 <landed")]
    [DataRow("both", 100, ">fetch:3* <elements:1.2,3.1,5.1* >elements:2.1,2.2,4.1* >completion:1 <landed")]
    [DataRow("tombstones", 1, ">fetch:1 <continue >fetch:1 <continue >fetch:1* <elements:1.2 >drop:1.2 >continue <elements:3.1 >drop:3.1 >continue <elements:5.1* >elements:2.1 <continue >elements:2.2 <continue >elements:4.1* >completion:5 <landed")]
    [DataRow("tombstones", 2, ">fetch:2 <continue >fetch:1* <elements:1.2,3.1 >drop:1.2,3.1 >continue <elements:5.1* >elements:2.1,2.2 <continue >elements:4.1* >completion:3 <landed")]
    [DataRow("tombstones", 100, ">fetch:3* <elements:1.2,3.1,5.1* >drop:1.2,3.1 >elements:2.1,2.2,4.1* >completion:2 <landed")]
    public async Task ARemoveAwareExchangeTakesTheFramesItsPartsNeed(string shape, int maxTransferPartEntries, string expected)
    {
        (ReconciliationSessionProbe initiator, ReconciliationSessionProbe responder) = CreatePair(isRemoveAware: true, shape, maxTransferPartEntries);
        using(initiator)
        using(responder)
        {
            string frames = await RunAsync(initiator, responder).ConfigureAwait(false);

            Assert.AreEqual(expected, frames);
            AssertLanded(initiator, responder);
            Assert.AreEqual(ReconciliationSessionProbe.Text(responder.LocalContext), ReconciliationSessionProbe.Text(Assert.ContainsSingle(initiator.Merges)));
            Assert.AreEqual(ReconciliationSessionProbe.Text(initiator.LocalContext), ReconciliationSessionProbe.Text(Assert.ContainsSingle(responder.Merges)));
            Assert.AreEqual("merge", initiator.Calls[^1]);
            Assert.AreEqual("merge", responder.Calls[^1]);
        }
    }


    /// <summary>
    /// An add-only exchange takes the same frames without an order of its own: entries travel in the order they were
    /// resolved in, every fold context is empty, and nothing is merged or dropped.
    /// </summary>
    /// <param name="shape">Which transfers the difference takes.</param>
    /// <param name="maxTransferPartEntries">The most entries in one part, on both sides.</param>
    /// <param name="expected">The frames after the done signal.</param>
    [TestMethod]
    [DataRow("nothing", 1, ">completion:0 <landed")]
    [DataRow("fetch", 1, ">fetch:1 <continue >fetch:1 <continue >fetch:1* <elements:5.1 >continue <elements:1.2 >continue <elements:3.1* >completion:0 <landed")]
    [DataRow("fetch", 2, ">fetch:2 <continue >fetch:1* <elements:5.1,1.2 >continue <elements:3.1* >completion:0 <landed")]
    [DataRow("fetch", 100, ">fetch:3* <elements:5.1,1.2,3.1* >completion:0 <landed")]
    [DataRow("push", 1, ">elements:4.1 <continue >elements:2.2 <continue >elements:2.1* >completion:3 <landed")]
    [DataRow("push", 2, ">elements:4.1,2.2 <continue >elements:2.1* >completion:2 <landed")]
    [DataRow("push", 100, ">elements:4.1,2.2,2.1* >completion:1 <landed")]
    [DataRow("both", 1, ">fetch:1 <continue >fetch:1 <continue >fetch:1* <elements:5.1 >continue <elements:1.2 >continue <elements:3.1* >elements:4.1 <continue >elements:2.2 <continue >elements:2.1* >completion:3 <landed")]
    [DataRow("both", 2, ">fetch:2 <continue >fetch:1* <elements:5.1,1.2 >continue <elements:3.1* >elements:4.1,2.2 <continue >elements:2.1* >completion:2 <landed")]
    [DataRow("both", 100, ">fetch:3* <elements:5.1,1.2,3.1* >elements:4.1,2.2,2.1* >completion:1 <landed")]
    public async Task AnAddOnlyExchangeTakesTheFramesItsPartsNeed(string shape, int maxTransferPartEntries, string expected)
    {
        (ReconciliationSessionProbe initiator, ReconciliationSessionProbe responder) = CreatePair(isRemoveAware: false, shape, maxTransferPartEntries);
        using(initiator)
        using(responder)
        {
            string frames = await RunAsync(initiator, responder).ConfigureAwait(false);

            Assert.AreEqual(expected, frames);
            AssertLanded(initiator, responder);
            foreach(ReconciliationSessionProbe side in new[] { initiator, responder })
            {
                Assert.IsTrue(side.Applied.TrueForAll(part => part.FoldContext.Entries.IsEmpty), "An add-only session folds nothing.");
                Assert.IsEmpty(side.Merges);
                Assert.IsEmpty(side.Drops);
            }
        }
    }


    /// <summary>
    /// The context handed over with a part holds the peer's counter for every replica below the part's last entry, that
    /// entry's counter for its own replica, and no replica above it, on both roles and whether or not the last entry is
    /// a tombstone. The peer's whole context follows once, after the last part.
    /// </summary>
    /// <param name="role">The role of the receiving session.</param>
    [TestMethod]
    [DataRow(AntiEntropyRole.Initiator)]
    [DataRow(AntiEntropyRole.Responder)]
    public async Task APartIsFoldedWithExactlyTheContextItAccountsFor(AntiEntropyRole role)
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        bool isInitiator = role == AntiEntropyRole.Initiator;
        ReadOnlyMemory<byte>[][] parts =
        [
            [Item(1, 2)],
            [Item(3, 1)],
            [Item(3, 2), Item(5, 1), Item(5, 3)],
            [Item(5, 4)]
        ];

        //The initiator has removed the entry of the second part, so that part holds a tombstone alone.
        using ReconciliationSessionProbe receiver = new(role, isRemoveAware: true, [Item(2, 1)], isInitiator ? [Item(3, 1)] : [], 100, BaseMemoryPool.Shared)
        {
            PeerContext = ReconciliationSessionProbe.ContextOf(Item(1, 4), Item(3, 2), Item(5, 9), Item(7, 6)),
            Resolution = new ReconciliationDifferenceResolution([.. parts.SelectMany(part => part)], [])
        };
        if(isInitiator)
        {
            await receiver.SubmitDecodeAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await receiver.SubmitDoneAsync(cancellationToken).ConfigureAwait(false);
        }

        for(int i = 0; i < parts.Length; i++)
        {
            await receiver.SubmitElementsAsync(isLast: i == parts.Length - 1, cancellationToken, parts[i]).ConfigureAwait(false);
        }

        if(!isInitiator)
        {
            await receiver.SubmitCompletionAsync(parts.Length, cancellationToken).ConfigureAwait(false);
        }

        receiver.Session.Complete();
        await receiver.RunAsync(cancellationToken).ConfigureAwait(false);

        Assert.AreSequenceEqual(["1:2", "1:4 3:1", "1:4 3:2 5:3", "1:4 3:2 5:4"], receiver.Applied.Select(part => ReconciliationSessionProbe.Text(part.FoldContext)).ToArray());
        Assert.AreSequenceEqual(["1.2", isInitiator ? "" : "3.1", "3.2,5.1,5.3", "5.4"], receiver.Applied.Select(part => string.Join(',', part.Dots)).ToArray());
        Assert.AreEqual("1:4 3:2 5:9 7:6", ReconciliationSessionProbe.Text(Assert.ContainsSingle(receiver.Merges)));
        Assert.AreSequenceEqual(["apply", "apply", "apply", "apply", "merge"], receiver.Calls);
    }


    /// <summary>
    /// A part the channel cannot carry is halved until it fits, the size that fitted holds for every later part this side
    /// sends, nothing crosses twice, and the completion frame counts only the frames that crossed.
    /// </summary>
    [TestMethod]
    public async Task APartTooLargeForAFrameIsHalvedAndTheSmallerSizeIsKept()
    {
        ReadOnlyMemory<byte>[] responderItems = [.. Enumerable.Range(1, 7).Select(counter => Item(3, (byte)counter))];
        ReadOnlyMemory<byte>[] initiatorItems = [.. Enumerable.Range(1, 5).Select(counter => Item(2, (byte)counter))];
        (ReconciliationSessionProbe initiator, ReconciliationSessionProbe responder) = ReconciliationSessionProbe.CreatePair(
            isRemoveAware: true, initiatorItems, initiatorRemoved: [], responderItems, responderRemoved: [], maxTransferPartEntries: 100);
        using(initiator)
        using(responder)
        {
            initiator.Transport = RefuseLargerThan(3, _ => true);
            responder.Transport = RefuseLargerThan(3, _ => true);

            string frames = await RunAsync(initiator, responder).ConfigureAwait(false);

            Assert.AreEqual(
                ">fetch:3 <continue >fetch:3 <continue >fetch:1* <elements:3.1,3.2,3.3 >continue <elements:3.4,3.5,3.6 >continue <elements:3.7* >elements:2.1,2.2,2.3 <continue >elements:2.4,2.5* >completion:2 <landed",
                frames);
            Assert.AreSequenceEqual([7, 3, 3, 1, 3, 2], SizesOf(initiator));
            Assert.AreSequenceEqual([7, 3, 3, 1], SizesOf(responder));
            AssertSameEnds(initiator, responder);
        }
    }


    /// <summary>
    /// The dots of one answer part that do not fit one drop frame go out as more frames, each of them counted, and the
    /// size that fitted holds for the push after them.
    /// </summary>
    [TestMethod]
    public async Task ADropTooLargeForAFrameGoesOutInMoreFramesAndEachIsCounted()
    {
        ReadOnlyMemory<byte>[] responderItems = [.. Enumerable.Range(1, 5).Select(counter => Item(3, (byte)counter))];
        ReadOnlyMemory<byte>[] initiatorItems = [.. Enumerable.Range(1, 3).Select(counter => Item(2, (byte)counter))];
        (ReconciliationSessionProbe initiator, ReconciliationSessionProbe responder) = ReconciliationSessionProbe.CreatePair(
            isRemoveAware: true, initiatorItems, initiatorRemoved: responderItems, responderItems, responderRemoved: [], maxTransferPartEntries: 100);
        using(initiator)
        using(responder)
        {
            initiator.Transport = RefuseLargerThan(2, envelope => envelope.Drop is not null);

            string frames = await RunAsync(initiator, responder).ConfigureAwait(false);

            Assert.AreEqual(
                ">fetch:5* <elements:3.1,3.2,3.3,3.4,3.5* >drop:3.1,3.2 >drop:3.3,3.4 >drop:3.5 >elements:2.1,2.2 <continue >elements:2.3* >completion:5 <landed",
                frames);
            Assert.AreSequenceEqual([5, 5, 2, 2, 1, 2, 1], SizesOf(initiator));
            AssertSameEnds(initiator, responder);
        }
    }


    /// <summary>
    /// A transfer whose first part crossed and whose next entry does not fit even alone ends as one that never fitted:
    /// the peer is refused in the words this side throws.
    /// </summary>
    [TestMethod]
    public async Task AnEntryThatDoesNotFitAloneEndsAnExchangeWhosePartsHaveBegun()
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        using ReconciliationSessionProbe initiator = new(AntiEntropyRole.Initiator, isRemoveAware: true, [Item(2, 1), Item(2, 2), Item(2, 3)], [], 100, BaseMemoryPool.Shared)
        {
            Resolution = new ReconciliationDifferenceResolution([], [Item(2, 1), Item(2, 2), Item(2, 3)]),
            Transport = (envelope, _) => envelope.Elements is { } elements && elements.Entries.Any(entry => entry.Item.Span[1] == 2)
                ? ValueTask.FromException(new MessageTooLargeException(100, 64))
                : ValueTask.CompletedTask
        };
        await initiator.SubmitDecodeAsync(cancellationToken).ConfigureAwait(false);
        await initiator.SubmitContinueAsync(cancellationToken).ConfigureAwait(false);
        initiator.Session.Complete();

        ReconciliationTransferTooLargeException tooLarge = await Assert.ThrowsExactlyAsync<ReconciliationTransferTooLargeException>(() => initiator.RunAsync(cancellationToken)).ConfigureAwait(false);

        Assert.AreSequenceEqual([3, 1, 1], SizesOf(initiator));
        Assert.AreEqual(1, tooLarge.ItemCount);
        Assert.AreEqual(tooLarge.Message, Assert.ContainsSingle(initiator.Answers).Refusal);
        Assert.IsEmpty(initiator.Completions);
        Assert.AreEqual(AntiEntropySessionState.Refused, initiator.Session.State);
    }


    /// <summary>
    /// An initiator wound down anywhere between the done signal and its completion frame ends incomplete, with the parts
    /// that arrived applied and the peer's whole context folded only once its fetch was answered.
    /// </summary>
    /// <param name="subPhase">What the initiator waits for when it is wound down.</param>
    /// <param name="appliedParts">The parts applied by then.</param>
    /// <param name="merges">The whole contexts folded by then.</param>
    [TestMethod]
    [DataRow("continue of the fetch", 0, 0)]
    [DataRow("first answer part", 0, 0)]
    [DataRow("later answer part", 1, 0)]
    [DataRow("continue of the push", 2, 1)]
    public async Task AnInitiatorWoundDownWhileResolvingEndsIncomplete(string subPhase, int appliedParts, int merges)
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        using ReconciliationSessionProbe initiator = new(AntiEntropyRole.Initiator, isRemoveAware: true, [Item(2, 1), Item(2, 2)], [], 1, BaseMemoryPool.Shared)
        {
            PeerContext = ReconciliationSessionProbe.ContextOf(Item(1, 1), Item(3, 1)),
            Resolution = new ReconciliationDifferenceResolution([Item(1, 1), Item(3, 1)], [Item(2, 1), Item(2, 2)])
        };
        await initiator.SubmitDecodeAsync(cancellationToken).ConfigureAwait(false);
        if(subPhase != "continue of the fetch")
        {
            await initiator.SubmitContinueAsync(cancellationToken).ConfigureAwait(false);
        }

        if(appliedParts > 0)
        {
            await initiator.SubmitElementsAsync(isLast: false, cancellationToken, Item(1, 1)).ConfigureAwait(false);
        }

        if(appliedParts > 1)
        {
            await initiator.SubmitElementsAsync(isLast: true, cancellationToken, Item(3, 1)).ConfigureAwait(false);
        }

        initiator.Session.Complete();
        await initiator.RunAsync(cancellationToken).ConfigureAwait(false);

        Assert.AreEqual(AntiEntropySessionState.Incomplete, initiator.Session.State);
        Assert.IsFalse(initiator.Session.IsConverged);
        Assert.AreEqual(appliedParts, initiator.ElementsCalls);
        Assert.AreEqual(merges, initiator.MergeCalls);
        Assert.IsEmpty(initiator.Completions);
        Assert.HasCount(subPhase == "continue of the push" ? 1 : 0, initiator.SentElements);
    }


    /// <summary>A side that sends a remove-aware transfer ends with a fault of its own host when an item's dot is missing, malformed, given twice, or not the one its element carries.</summary>
    /// <param name="defect">What is wrong with the readers.</param>
    /// <param name="message">The words of the fault.</param>
    [TestMethod]
    [DataRow("missing", "An item dot reader must return the dot of every item its host resolved to push.")]
    [DataRow("malformed", "An item dot reader must return a dot with a 32-byte replica and a counter of at least one.")]
    [DataRow("twice", "An item dot reader must not return one dot for two items.")]
    [DataRow("disagreeing", "An element must carry the dot the item dot reader returned for its item.")]
    public async Task ADefectiveDotReaderIsAHostFault(string defect, string message)
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        DotState valid = ReconciliationSessionProbe.DotOf(Item(2, 1));
        using ReconciliationSessionProbe initiator = new(AntiEntropyRole.Initiator, isRemoveAware: true, Item(2, 1), Item(2, 2))
        {
            Resolution = new ReconciliationDifferenceResolution([], [Item(2, 1), Item(2, 2)])
        };
        switch(defect)
        {
            case "missing":
                initiator.ItemDotReader = item => item.Span[1] == 2 ? null : valid;

                break;

            case "malformed":
                initiator.ItemDotReader = item => new DotState(valid.Replica, item.Span[1] - 1);

                break;

            case "twice":
                initiator.ItemDotReader = _ => valid;

                break;

            default:
                initiator.ElementDotReader = _ => ReconciliationSessionProbe.DotOf(Item(2, 3));

                break;
        }

        await initiator.SubmitDecodeAsync(cancellationToken).ConfigureAwait(false);
        initiator.Session.Complete();
        InvalidOperationException fault = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => initiator.RunAsync(cancellationToken)).ConfigureAwait(false);

        Assert.AreEqual(message, fault.Message);
        Assert.IsEmpty(initiator.SentElements);
    }


    /// <summary>A push that fits one part is followed at once by the completion frame that counts it.</summary>
    [TestMethod]
    public async Task AOnePartPushIsFollowedByItsCompletionFrame()
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        using ReconciliationSessionProbe initiator = new(AntiEntropyRole.Initiator, isRemoveAware: false, Item(2, 1))
        {
            Resolution = new ReconciliationDifferenceResolution([], [Item(2, 1)])
        };
        await initiator.SubmitDecodeAsync(cancellationToken).ConfigureAwait(false);
        initiator.Session.Complete();

        await initiator.RunAsync(cancellationToken).ConfigureAwait(false);

        Assert.AreEqual(1, Assert.ContainsSingle(initiator.Completions).TransferCount);
        Assert.AreEqual(AntiEntropySessionState.Unanswered, initiator.Session.State);
    }


    /// <summary>A fetched item whose dot is malformed is a fault of the host before the next part is asked for.</summary>
    [TestMethod]
    public async Task AFetchWhoseItemHasAMalformedDotIsAHostFault()
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        using ReconciliationSessionProbe responder = new(AntiEntropyRole.Responder, isRemoveAware: true, Item(1, 1), Item(1, 2));
        responder.ItemDotReader = item => new DotState(ReconciliationSessionProbe.DotOf(item).Replica, 0);
        await responder.SubmitDoneAsync(cancellationToken).ConfigureAwait(false);
        await responder.SubmitFetchAsync(isLast: false, cancellationToken, Item(1, 1)).ConfigureAwait(false);
        responder.Session.Complete();

        InvalidOperationException fault = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => responder.RunAsync(cancellationToken)).ConfigureAwait(false);

        Assert.AreEqual("An item dot reader must return a dot with a 32-byte replica and a counter of at least one.", fault.Message);
        Assert.IsEmpty(responder.Sent.Where(envelope => envelope.Continue is not null));
    }


    /// <summary>An element dot reader that returns no dot, or one without a replica of the right width, is a fault of the host, and nothing of the part is applied.</summary>
    /// <param name="defect">What the reader returns.</param>
    [TestMethod]
    [DataRow("no dot")]
    [DataRow("no replica")]
    [DataRow("short replica")]
    public async Task AnElementWhoseDotIsNoDotIsAHostFault(string defect)
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        using ReconciliationSessionProbe responder = new(AntiEntropyRole.Responder, isRemoveAware: true, Item(1, 1));
        responder.ElementDotReader = _ => defect switch
        {
            "no dot" => null!,
            "no replica" => new DotState(default, 1),
            _ => new DotState([1, 2, 3], 1)
        };
        await responder.SubmitDoneAsync(cancellationToken).ConfigureAwait(false);
        await responder.SubmitElementsAsync(Item(2, 1), cancellationToken).ConfigureAwait(false);
        responder.Session.Complete();

        InvalidOperationException fault = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => responder.RunAsync(cancellationToken)).ConfigureAwait(false);

        Assert.AreEqual("An element dot reader must return a dot with a 32-byte replica.", fault.Message);
        Assert.AreEqual(0, responder.ElementsCalls);
    }

    /// <summary>
    /// Creates a pair whose difference takes the transfers of a shape. An explicit resolution names the items out of dot
    /// order, so the order they travel in is the session's.
    /// </summary>
    /// <param name="isRemoveAware">Whether the pair exchanges causal contexts and drops.</param>
    /// <param name="shape">The shape.</param>
    /// <param name="maxTransferPartEntries">The most entries in one part, on both sides.</param>
    private static (ReconciliationSessionProbe Initiator, ReconciliationSessionProbe Responder) CreatePair(bool isRemoveAware, string shape, int maxTransferPartEntries)
    {
        ReadOnlyMemory<byte>[] fetch = shape is "nothing" or "push" ? [] : [Item(5, 1), Item(1, 2), Item(3, 1)];
        ReadOnlyMemory<byte>[] push = shape is "nothing" or "fetch" ? [] : [Item(4, 1), Item(2, 2), Item(2, 1)];
        ReadOnlyMemory<byte>[] removedByInitiator = shape == "tombstones" ? [Item(3, 1), Item(1, 2)] : [];
        ReadOnlyMemory<byte>[] removedByResponder = shape == "tombstones" ? [Item(6, 1)] : [];
        (ReconciliationSessionProbe initiator, ReconciliationSessionProbe responder) = ReconciliationSessionProbe.CreatePair(
            isRemoveAware,
            [Item(1, 1), .. push, .. removedByResponder],
            removedByInitiator,
            [Item(1, 1), .. fetch],
            removedByResponder,
            maxTransferPartEntries);
        initiator.Resolution = new ReconciliationDifferenceResolution([.. fetch], [.. push], [.. removedByResponder.Select(ReconciliationSessionProbe.DotOf)]);

        return (initiator, responder);
    }


    /// <summary>Runs a pair to its end and returns the frames that crossed after the done signal, in order.</summary>
    /// <param name="initiator">The initiator, whose transport may refuse a frame.</param>
    /// <param name="responder">The responder, whose transport may refuse a frame.</param>
    private async Task<string> RunAsync(ReconciliationSessionProbe initiator, ReconciliationSessionProbe responder)
    {
        //After the done signal one side sends only what the other's last frame or its own next one calls for, so the
        //frames of both sides have one order; the lock covers the opening and the symbols, which overlap.
        Lock gate = new();
        List<string> frames = [];
        foreach((ReconciliationSessionProbe side, char direction) in new[] { (initiator, '>'), (responder, '<') })
        {
            SendReconciliationEnvelopeDelegate<string> transport = side.Transport;
            side.Transport = async (envelope, token) =>
            {
                await transport(envelope, token).ConfigureAwait(false);
                if(Describe(envelope) is { } frame)
                {
                    lock(gate)
                    {
                        frames.Add(direction + frame);
                    }
                }
            };
        }

        await ReconciliationSessionProbe.RunPairAsync(initiator, responder, TestContext.CancellationToken).ConfigureAwait(false);

        return string.Join(' ', frames);
    }


    /// <summary>Asserts that both sides landed with the same entries and read exactly the entries of the parts they sent.</summary>
    private static void AssertLanded(ReconciliationSessionProbe initiator, ReconciliationSessionProbe responder)
    {
        AssertSameEnds(initiator, responder);
        foreach(ReconciliationSessionProbe side in new[] { initiator, responder })
        {
            Assert.AreSequenceEqual(
                side.SentElements.Select(part => string.Join(',', part)).ToArray(),
                side.Reads.Select(part => string.Join(',', part.Select(ReconciliationSessionProbe.ElementOf))).ToArray(),
                $"{side.Session.Role} read other entries than it sent.");
        }
    }


    /// <summary>Asserts that both sides completed and hold the same entries, each once.</summary>
    private static void AssertSameEnds(ReconciliationSessionProbe initiator, ReconciliationSessionProbe responder)
    {
        Assert.AreEqual(AntiEntropySessionState.Completed, initiator.Session.State);
        Assert.AreEqual(AntiEntropySessionState.Completed, responder.Session.State);
        Assert.AreSequenceEqual(initiator.Held, responder.Held);
        Assert.HasCount(initiator.Held.Length, initiator.Held.Distinct());
    }


    /// <summary>Returns a transport that refuses, as a channel does, a frame of the chosen kind with more entries than the limit.</summary>
    /// <param name="limit">The most entries a frame carries.</param>
    /// <param name="isLimited">Whether the limit applies to a frame.</param>
    private static SendReconciliationEnvelopeDelegate<string> RefuseLargerThan(int limit, Predicate<ReconciliationEnvelope<string>> isLimited)
    {
        return (envelope, _) => isLimited(envelope) && SizeOf(envelope) > limit
            ? ValueTask.FromException(new MessageTooLargeException(100, 64))
            : ValueTask.CompletedTask;
    }


    /// <summary>The number of entries in each part a side tried to send, in order, the refused ones included.</summary>
    private static int[] SizesOf(ReconciliationSessionProbe side)
    {
        return [.. side.Sent.Select(SizeOf).Where(size => size > 0)];
    }


    /// <summary>The number of items, entries, or dots a part carries, zero for any other frame.</summary>
    private static int SizeOf(ReconciliationEnvelope<string> envelope)
    {
        return envelope.Fetch?.Items.Length ?? envelope.Elements?.Entries.Length ?? envelope.Drop?.Dots.Length ?? 0;
    }


    /// <summary>Writes a frame that follows the done signal, or returns null for one that does not.</summary>
    private static string? Describe(ReconciliationEnvelope<string> envelope)
    {
        return envelope switch
        {
            { Fetch: { } fetch } => $"fetch:{fetch.Items.Length}{(fetch.IsLast ? "*" : "")}",
            { Elements: { } elements } => $"elements:{string.Join(',', elements.Entries.Select(entry => ReconciliationSessionProbe.Text(ReconciliationSessionProbe.DotOf(entry.Item))))}{(elements.IsLast ? "*" : "")}",
            { Drop: { } drop } => $"drop:{string.Join(',', drop.Dots.Select(ReconciliationSessionProbe.Text))}",
            { Continue: not null } => "continue",
            { Completion: { } completion } => $"completion:{completion.TransferCount}",
            { CompletionAnswer: { } answer } => answer.IsLanded ? "landed" : "refused",
            _ => null
        };
    }


    /// <summary>Returns the item whose dot has the given replica seed and counter.</summary>
    private static ReadOnlyMemory<byte> Item(byte replica, byte counter)
    {
        return ReconciliationSessionProbe.ItemOf(replica, counter);
    }
}
