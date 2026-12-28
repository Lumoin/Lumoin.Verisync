using Lumoin.Base;
using Lumoin.Verisync.Core;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// What a side refuses while transfers travel in parts, each rule on its own, and the refusal a responder's host tells
/// the peer at once.
/// </summary>
[TestClass]
internal sealed class SplitTransferRefusalTests
{
    /// <summary>The words a refusing host uses.</summary>
    private const string Words = "The write would exceed the tenant's quota.";

    /// <summary>The words of every continue frame that nothing waits for.</summary>
    private const string StrayContinue = "A continue frame is legal only when a part of a transfer waits for it.";

    /// <summary>The words of every fetch part that is too late.</summary>
    private const string LateFetch = "A fetch is legal only until its last part, and before the push.";

    /// <summary>The words of every push part that is too early or too late.</summary>
    private const string MisplacedPush = "A push is legal only when no fetch is unanswered, and until its last part.";

    /// <summary>The words of every answer part that is too early or too late.</summary>
    private const string MisplacedAnswer = "An answer is legal only between the last part of the fetch and the last part of the answer.";

    /// <summary>The words of every drop that is too late.</summary>
    private const string LateDrop = "A drop is legal only before the first part of the push.";

    /// <summary>The words of every completion frame that is too early.</summary>
    private const string EarlyCompletion = "A completion frame is legal only when no transfer is unfinished.";

    /// <summary>The test context supplying cancellation.</summary>
    public TestContext TestContext { get; set; } = null!;


    /// <summary>
    /// A received entry whose dot is not strictly above the one before it is refused, within a part and across two, below
    /// it or equal to it, on both roles.
    /// </summary>
    /// <param name="role">The role of the receiving session.</param>
    /// <param name="isSamePart">Whether both entries travel in one part.</param>
    /// <param name="isEqual">Whether the second entry has the first one's dot instead of a lower one.</param>
    [TestMethod]
    [DataRow(AntiEntropyRole.Initiator, true, false)]
    [DataRow(AntiEntropyRole.Initiator, true, true)]
    [DataRow(AntiEntropyRole.Initiator, false, false)]
    [DataRow(AntiEntropyRole.Initiator, false, true)]
    [DataRow(AntiEntropyRole.Responder, true, false)]
    [DataRow(AntiEntropyRole.Responder, true, true)]
    [DataRow(AntiEntropyRole.Responder, false, false)]
    [DataRow(AntiEntropyRole.Responder, false, true)]
    public async Task AnEntryNotAboveTheOneBeforeItIsOutOfOrder(AntiEntropyRole role, bool isSamePart, bool isEqual)
    {
        ReadOnlyMemory<byte> first = Item(4, 2);
        ReadOnlyMemory<byte> second = isEqual ? TwinOf(first) : Item(4, 1);
        using ReconciliationSessionProbe receiver = await CreateReceiverAsync(role, first, second).ConfigureAwait(false);
        if(isSamePart)
        {
            await receiver.SubmitElementsAsync(isLast: true, TestContext.CancellationToken, first, second).ConfigureAwait(false);
        }
        else
        {
            await receiver.SubmitElementsAsync(isLast: false, TestContext.CancellationToken, first).ConfigureAwait(false);
            await receiver.SubmitElementsAsync(isLast: true, TestContext.CancellationToken, second).ConfigureAwait(false);
        }

        await AssertRefusedAsync(receiver, PeerProtocolViolation.TransferOutOfOrder, "A transfer's entries must ascend strictly by dot.", isSamePart ? [] : ["apply"]).ConfigureAwait(false);
    }


    /// <summary>
    /// A pushed entry whose dot is covered by the context this side sent is refused, because an honest initiator resolves
    /// it to a removal of its own. The refusal covers the whole part.
    /// </summary>
    [TestMethod]
    public async Task APushCoveredByTheSentContextIsRefused()
    {
        using ReconciliationSessionProbe responder = CreateResponder([Item(1, 1)], removed: [Item(3, 2)]);
        await responder.SubmitDoneAsync(TestContext.CancellationToken).ConfigureAwait(false);
        await responder.SubmitElementsAsync(isLast: true, TestContext.CancellationToken, Item(2, 1), Item(3, 2)).ConfigureAwait(false);

        await AssertRefusedAsync(responder, PeerProtocolViolation.PushCoveredByContext, "A push carries an entry whose dot is covered by the context this side sent.").ConfigureAwait(false);
    }


    /// <summary>A fetch of an item a remove-aware responder does not hold is refused before anything is read or sent.</summary>
    [TestMethod]
    public async Task AFetchOfAnUnheldItemIsRefused()
    {
        using ReconciliationSessionProbe responder = CreateResponder([Item(1, 1), Item(1, 2)]);
        await responder.SubmitDoneAsync(TestContext.CancellationToken).ConfigureAwait(false);
        await responder.SubmitFetchAsync(isLast: true, TestContext.CancellationToken, Item(1, 1), Item(3, 1)).ConfigureAwait(false);

        await AssertRefusedAsync(responder, PeerProtocolViolation.FetchNamesUnheldItem, "A fetch names an item this side does not hold.").ConfigureAwait(false);
        Assert.IsEmpty(responder.Reads);
    }


    /// <summary>
    /// An add-only responder learns that it does not hold a fetched item only from its entries reader, and refuses the
    /// peer for it. The fetch names fewer items than are held, and nothing of the answer is sent.
    /// </summary>
    [TestMethod]
    public async Task AFetchOfAnItemAnAddOnlyReaderDoesNotHoldIsRefused()
    {
        using ReconciliationSessionProbe responder = new(AntiEntropyRole.Responder, isRemoveAware: false, Item(1, 1), Item(1, 2), Item(1, 3));
        await responder.SubmitDoneAsync(TestContext.CancellationToken).ConfigureAwait(false);
        await responder.SubmitFetchAsync(isLast: true, TestContext.CancellationToken, Item(1, 1), Item(4, 1)).ConfigureAwait(false);

        await AssertRefusedAsync(responder, PeerProtocolViolation.FetchNamesUnheldItem, "A fetch names an item this side does not hold.").ConfigureAwait(false);
        Assert.HasCount(1, responder.Reads);
        Assert.IsEmpty(responder.SentElements);
    }


    /// <summary>An initiator that cannot read an item its own host resolved to push is at fault itself, in either mode.</summary>
    /// <param name="isRemoveAware">Whether the initiator is remove-aware.</param>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ANullPlaceInAPushIsAHostFault(bool isRemoveAware)
    {
        using ReconciliationSessionProbe initiator = CreateInitiator(isRemoveAware, fetch: [], push: [Item(2, 1)]);
        initiator.EntriesReader = _ => [null];
        await initiator.SubmitDecodeAsync(TestContext.CancellationToken).ConfigureAwait(false);

        await AssertNullPlaceIsAHostFaultAsync(initiator).ConfigureAwait(false);
    }


    /// <summary>
    /// A remove-aware responder that cannot read an item its item dot reader gave a dot for is at fault itself, because
    /// its two readers disagree about one snapshot.
    /// </summary>
    [TestMethod]
    public async Task ANullPlaceForAnItemWithADotIsAHostFault()
    {
        using ReconciliationSessionProbe responder = CreateResponder([Item(1, 1)]);
        responder.EntriesReader = _ => [null];
        await responder.SubmitDoneAsync(TestContext.CancellationToken).ConfigureAwait(false);
        await responder.SubmitFetchAsync(isLast: true, TestContext.CancellationToken, Item(1, 1)).ConfigureAwait(false);

        await AssertNullPlaceIsAHostFaultAsync(responder).ConfigureAwait(false);
    }


    /// <summary>
    /// A fetch that names more distinct items than the session was built with is refused, in one part and over two. The
    /// item dot reader answers for every item, so the count alone gives the surplus away.
    /// </summary>
    /// <param name="isRemoveAware">Whether the responder is remove-aware.</param>
    /// <param name="isSamePart">Whether the items travel in one part.</param>
    [TestMethod]
    [DataRow(false, true)]
    [DataRow(false, false)]
    [DataRow(true, true)]
    [DataRow(true, false)]
    public async Task AFetchOfMoreItemsThanAreHeldIsRefused(bool isRemoveAware, bool isSamePart)
    {
        using ReconciliationSessionProbe responder = new(AntiEntropyRole.Responder, isRemoveAware, Item(1, 1), Item(1, 2));
        responder.ItemDotReader = item => ReconciliationSessionProbe.DotOf(item);
        await responder.SubmitDoneAsync(TestContext.CancellationToken).ConfigureAwait(false);
        if(isSamePart)
        {
            await responder.SubmitFetchAsync(isLast: true, TestContext.CancellationToken, Item(1, 1), Item(1, 2), Item(1, 3)).ConfigureAwait(false);
        }
        else
        {
            await responder.SubmitFetchAsync(isLast: false, TestContext.CancellationToken, Item(1, 1), Item(1, 2)).ConfigureAwait(false);
            await responder.SubmitFetchAsync(isLast: true, TestContext.CancellationToken, Item(1, 3)).ConfigureAwait(false);
        }

        await AssertRefusedAsync(responder, PeerProtocolViolation.FetchNamesUnheldItem, "A fetch names more items than this side holds.").ConfigureAwait(false);
        Assert.IsEmpty(responder.Reads);
    }


    /// <summary>A responder over an enumeration holds a fetch to the number of items its pass visited, and serves one that names them all.</summary>
    /// <param name="fetched">The number of items fetched, of the two the snapshot holds.</param>
    [TestMethod]
    [DataRow(2)]
    [DataRow(3)]
    public async Task AFetchIsHeldToTheItemsAnEnumerationVisited(int fetched)
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        ReadOnlyMemory<byte>[] items = [Item(1, 1), Item(1, 2)];
        List<ReconciliationEnvelope<string>> sent = [];
        using AntiEntropySession<string> responder = new(
            AntiEntropyRole.Responder,
            ReconciliationSessionProbe.Contract,
            (visit, _) =>
            {
                foreach(ReadOnlyMemory<byte> item in items)
                {
                    visit(item.Span);
                }
            },
            ReconciliationSessionProbe.BatchSize,
            ReconciliationTestLimits.MaxAbsorbedSymbols,
            ReconciliationTestLimits.MaxCounterAdvance,
            ReconciliationTestLimits.MaxTransferPartEntries,
            BaseMemoryPool.Shared);
        await responder.SubmitAsync(ReconciliationEnvelope<string>.ForOffer(ReconciliationOffer.FromContract(ReconciliationSessionProbe.Contract)), cancellationToken).ConfigureAwait(false);
        await responder.TriggerBatchAsync(ReconciliationSessionProbe.BatchSize, cancellationToken).ConfigureAwait(false);
        await responder.TriggerBatchAsync(ReconciliationSessionProbe.BatchSize, cancellationToken).ConfigureAwait(false);
        await responder.SubmitAsync(ReconciliationEnvelope<string>.ForDone(new ReconciliationDone(1)), cancellationToken).ConfigureAwait(false);
        await responder.SubmitAsync(
            ReconciliationEnvelope<string>.ForFetch(new ReconciliationFetch([.. Enumerable.Range(1, fetched).Select(counter => Item(1, (byte)counter))], isLast: true)),
            cancellationToken).ConfigureAwait(false);
        responder.Complete();
        Task run = responder.RunAsync(
            (envelope, _) =>
            {
                sent.Add(envelope);

                return ValueTask.CompletedTask;
            },
            null,
            requested => [.. requested.Select(ReconciliationSessionProbe.EntryOf)],
            cancellationToken: cancellationToken);

        if(fetched == items.Length)
        {
            await run.ConfigureAwait(false);
            Assert.ContainsSingle(sent.Where(envelope => envelope.Elements is not null));

            return;
        }

        PeerProtocolException refusal = await Assert.ThrowsExactlyAsync<PeerProtocolException>(() => run).ConfigureAwait(false);
        Assert.AreEqual(PeerProtocolViolation.FetchNamesUnheldItem, refusal.Violation);
        Assert.IsEmpty(sent.Where(envelope => envelope.Elements is not null));
    }


    /// <summary>A fetch of an item whose width is not the contract's is refused as one this side does not hold.</summary>
    [TestMethod]
    public async Task AFetchOfAnItemOfAnotherWidthIsRefused()
    {
        using ReconciliationSessionProbe responder = new(AntiEntropyRole.Responder, isRemoveAware: false, Item(1, 1));
        await responder.SubmitDoneAsync(TestContext.CancellationToken).ConfigureAwait(false);
        await responder.SubmitFetchAsync(Item(1, 1)[..4], TestContext.CancellationToken).ConfigureAwait(false);

        await AssertRefusedAsync(responder, PeerProtocolViolation.FetchNamesUnheldItem, "A fetch names an item of a width the contract does not have.").ConfigureAwait(false);
        Assert.IsEmpty(responder.Reads);
    }


    /// <summary>A fetch that names one item in two of its parts is refused, though it names no more than this side holds.</summary>
    /// <param name="isRemoveAware">Whether the responder is remove-aware.</param>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AFetchOfOneItemInTwoPartsIsRefused(bool isRemoveAware)
    {
        using ReconciliationSessionProbe responder = new(AntiEntropyRole.Responder, isRemoveAware, Item(1, 1), Item(1, 2), Item(1, 3));
        await responder.SubmitDoneAsync(TestContext.CancellationToken).ConfigureAwait(false);
        await responder.SubmitFetchAsync(isLast: false, TestContext.CancellationToken, Item(1, 1)).ConfigureAwait(false);
        await responder.SubmitFetchAsync(isLast: true, TestContext.CancellationToken, Item(1, 2), Item(1, 1)).ConfigureAwait(false);

        await AssertRefusedAsync(responder, PeerProtocolViolation.FetchNamesItemTwice, "A fetch names an item that an earlier part of it named.").ConfigureAwait(false);
        Assert.IsEmpty(responder.Reads);
    }


    /// <summary>
    /// An entry whose dot the peer's own context does not cover is refused on both roles: a counter above the peer's, one
    /// below one, and a replica the peer has never heard of.
    /// </summary>
    /// <param name="role">The role of the receiving session.</param>
    /// <param name="replica">The seed of the dot's replica; the peer's context has replica four at counter two.</param>
    /// <param name="counter">The dot's counter.</param>
    [TestMethod]
    [DataRow(AntiEntropyRole.Initiator, 4, 3)]
    [DataRow(AntiEntropyRole.Initiator, 4, 0)]
    [DataRow(AntiEntropyRole.Initiator, 6, 1)]
    [DataRow(AntiEntropyRole.Responder, 4, 3)]
    [DataRow(AntiEntropyRole.Responder, 4, 0)]
    [DataRow(AntiEntropyRole.Responder, 6, 1)]
    public async Task AnEntryOutsideThePeersContextIsRefused(AntiEntropyRole role, int replica, int counter)
    {
        ReadOnlyMemory<byte> outside = Item((byte)replica, (byte)counter);
        using ReconciliationSessionProbe receiver = await CreateReceiverAsync(role, Item(3, 1), outside).ConfigureAwait(false);
        await receiver.SubmitElementsAsync(isLast: true, TestContext.CancellationToken, Item(3, 1), outside).ConfigureAwait(false);

        await AssertRefusedAsync(receiver, PeerProtocolViolation.ElementDotOutsideContext, "A transfer carries an entry whose dot the peer's own causal context does not cover.").ConfigureAwait(false);
    }


    /// <summary>
    /// An answer part that names an item outside the outstanding ones, or whose last flag disagrees with what is still
    /// outstanding, is refused.
    /// </summary>
    /// <param name="isRemoveAware">Whether the initiator is remove-aware.</param>
    /// <param name="defect">What is wrong with the answer to a fetch of two items.</param>
    [TestMethod]
    [DataRow(false, "never fetched")]
    [DataRow(false, "already answered")]
    [DataRow(false, "last while one is outstanding")]
    [DataRow(false, "not last when none is")]
    [DataRow(true, "never fetched")]
    [DataRow(true, "last while one is outstanding")]
    [DataRow(true, "not last when none is")]
    public async Task AnAnswerPartThatDisagreesWithTheFetchIsRefused(bool isRemoveAware, string defect)
    {
        const string Outstanding = "A fetch answer carries an item that is not outstanding.";
        const string LastPart = "A fetch answer's last part must be the one that answers the last outstanding item.";
        using ReconciliationSessionProbe initiator = CreateInitiator(isRemoveAware, fetch: [Item(3, 1), Item(4, 1)], push: []);
        await initiator.SubmitDecodeAsync(TestContext.CancellationToken).ConfigureAwait(false);
        (string message, string[] calls) = defect switch
        {
            "never fetched" => (Outstanding, Array.Empty<string>()),
            "already answered" => (Outstanding, ["apply"]),
            _ => (LastPart, [])
        };
        switch(defect)
        {
            case "never fetched":
                await initiator.SubmitElementsAsync(isLast: false, TestContext.CancellationToken, Item(4, 2)).ConfigureAwait(false);

                break;

            case "already answered":
                await initiator.SubmitElementsAsync(isLast: false, TestContext.CancellationToken, Item(3, 1)).ConfigureAwait(false);
                await initiator.SubmitElementsAsync(isLast: false, TestContext.CancellationToken, Item(3, 1)).ConfigureAwait(false);

                break;

            case "last while one is outstanding":
                await initiator.SubmitElementsAsync(isLast: true, TestContext.CancellationToken, Item(3, 1)).ConfigureAwait(false);

                break;

            default:
                await initiator.SubmitElementsAsync(isLast: false, TestContext.CancellationToken, Item(3, 1), Item(4, 1)).ConfigureAwait(false);

                break;
        }

        await AssertRefusedAsync(initiator, PeerProtocolViolation.FetchAnswerMismatch, message, calls).ConfigureAwait(false);
    }


    /// <summary>A frame a responder does not accept at the point its transfers have reached is out of turn and reaches no hook.</summary>
    /// <param name="reached">Where the transfers stand.</param>
    /// <param name="frame">The frame that comes then.</param>
    /// <param name="message">The words of the fault.</param>
    [TestMethod]
    [DataRow("nothing", "continue", StrayContinue)]
    [DataRow("fetch begun", "continue", StrayContinue)]
    [DataRow("answer whole", "continue", StrayContinue)]
    [DataRow("push begun", "continue", StrayContinue)]
    [DataRow("push whole", "continue", StrayContinue)]
    [DataRow("answer begun", "fetch", LateFetch)]
    [DataRow("answer whole", "fetch", LateFetch)]
    [DataRow("push begun", "fetch", LateFetch)]
    [DataRow("push whole", "fetch", LateFetch)]
    [DataRow("fetch begun", "push", MisplacedPush)]
    [DataRow("answer begun", "push", MisplacedPush)]
    [DataRow("push whole", "push", MisplacedPush)]
    [DataRow("push begun after an answer", "drop", LateDrop)]
    [DataRow("push whole after an answer", "drop", LateDrop)]
    [DataRow("fetch begun", "completion", EarlyCompletion)]
    [DataRow("answer begun", "completion", EarlyCompletion)]
    [DataRow("push begun", "completion", EarlyCompletion)]
    public async Task AFrameAResponderDoesNotWaitForIsOutOfTurn(string reached, string frame, string message)
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        using ReconciliationSessionProbe responder = CreateResponder([Item(1, 1), Item(1, 2), Item(1, 3)], maxTransferPartEntries: 1);
        await responder.SubmitDoneAsync(cancellationToken).ConfigureAwait(false);
        if(reached == "fetch begun")
        {
            await responder.SubmitFetchAsync(isLast: false, cancellationToken, Item(1, 1)).ConfigureAwait(false);
        }

        if(reached == "answer begun")
        {
            await responder.SubmitFetchAsync(isLast: true, cancellationToken, Item(1, 1), Item(1, 2)).ConfigureAwait(false);
        }

        if(reached == "answer whole" || reached.EndsWith("after an answer", StringComparison.Ordinal))
        {
            await responder.SubmitFetchAsync(isLast: true, cancellationToken, Item(1, 1)).ConfigureAwait(false);
        }

        int pushed = 0;
        if(reached.StartsWith("push", StringComparison.Ordinal))
        {
            await responder.SubmitElementsAsync(isLast: reached.StartsWith("push whole", StringComparison.Ordinal), cancellationToken, Item(3, 1)).ConfigureAwait(false);
            pushed++;
        }

        Task late = frame switch
        {
            "continue" => responder.SubmitContinueAsync(cancellationToken).AsTask(),
            "fetch" => responder.SubmitFetchAsync(isLast: true, cancellationToken, Item(1, 3)).AsTask(),
            "push" => responder.SubmitElementsAsync(isLast: true, cancellationToken, Item(4, 1)).AsTask(),
            "drop" => responder.SubmitDropAsync(cancellationToken).AsTask(),
            _ => responder.SubmitCompletionAsync(pushed, cancellationToken).AsTask()
        };
        await late.ConfigureAwait(false);

        await AssertRefusedAsync(responder, PeerProtocolViolation.OutOfTurn, message, pushed == 0 ? [] : ["apply"]).ConfigureAwait(false);
        Assert.HasCount(reached.StartsWith("answer", StringComparison.Ordinal) || reached.EndsWith("after an answer", StringComparison.Ordinal) ? 1 : 0, responder.SentElements);
    }


    /// <summary>A frame an initiator does not accept at the point its transfers have reached is out of turn and reaches no hook.</summary>
    /// <param name="reached">Where the transfers stand.</param>
    /// <param name="frame">The frame that comes then.</param>
    /// <param name="message">The words of the fault.</param>
    [TestMethod]
    [DataRow("symbols", "continue", StrayContinue)]
    [DataRow("fetch whole", "continue", StrayContinue)]
    [DataRow("answer begun", "continue", StrayContinue)]
    [DataRow("push whole", "continue", StrayContinue)]
    [DataRow("fetch begun", "answer", MisplacedAnswer)]
    [DataRow("push begun", "answer", MisplacedAnswer)]
    public async Task AFrameAnInitiatorDoesNotWaitForIsOutOfTurn(string reached, string frame, string message)
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        using ReconciliationSessionProbe initiator = CreateInitiator(isRemoveAware: true, fetch: [Item(3, 1), Item(4, 1)], push: [Item(2, 1), Item(2, 2)], maxTransferPartEntries: 1);
        string[] steps = ["symbols", "fetch begun", "fetch whole", "answer begun", "push begun", "push whole"];
        int step = Array.IndexOf(steps, reached);
        if(step == 0)
        {
            await initiator.SubmitOpeningAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await initiator.SubmitDecodeAsync(cancellationToken).ConfigureAwait(false);
        }

        if(step >= 2)
        {
            await initiator.SubmitContinueAsync(cancellationToken).ConfigureAwait(false);
        }

        if(step >= 3)
        {
            await initiator.SubmitElementsAsync(isLast: false, cancellationToken, Item(3, 1)).ConfigureAwait(false);
        }

        if(step >= 4)
        {
            await initiator.SubmitElementsAsync(isLast: true, cancellationToken, Item(4, 1)).ConfigureAwait(false);
        }

        if(step >= 5)
        {
            await initiator.SubmitContinueAsync(cancellationToken).ConfigureAwait(false);
        }

        if(frame == "continue")
        {
            await initiator.SubmitContinueAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await initiator.SubmitElementsAsync(isLast: false, cancellationToken, Item(3, 1)).ConfigureAwait(false);
        }

        string[] calls = step switch
        {
            < 3 => [],
            3 => ["apply"],
            _ => ["apply", "apply", "merge"]
        };
        await AssertRefusedAsync(initiator, PeerProtocolViolation.OutOfTurn, message, calls).ConfigureAwait(false);
    }


    /// <summary>
    /// A drop may name only what was shown already: the dot of an entry in a later answer part is refused, whether the
    /// part was planned smaller or came out smaller because the channel could not carry it.
    /// </summary>
    /// <param name="isHalved">Whether the channel's limit rather than the session's makes the parts.</param>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ADropOfAnEntryNotShownYetIsRefused(bool isHalved)
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        using ReconciliationSessionProbe responder = CreateResponder([Item(1, 1), Item(1, 2)], maxTransferPartEntries: isHalved ? 2 : 1);
        responder.Transport = (envelope, _) => envelope.Elements?.Entries.Length > 1 ? ValueTask.FromException(new MessageTooLargeException(100, 64)) : ValueTask.CompletedTask;
        await responder.SubmitDoneAsync(cancellationToken).ConfigureAwait(false);
        await responder.SubmitFetchAsync(isLast: true, cancellationToken, Item(1, 1), Item(1, 2)).ConfigureAwait(false);
        await responder.SubmitDropAsync(cancellationToken).ConfigureAwait(false);
        await responder.SubmitAsync(ReconciliationEnvelope<string>.ForDrop(new ReconciliationDrop([ReconciliationSessionProbe.DotOf(Item(1, 2))])), cancellationToken).ConfigureAwait(false);

        await AssertRefusedAsync(responder, PeerProtocolViolation.DropNamesUnservedEntry, "A drop names a dot of no entry that was served in this exchange.", ["drop"]).ConfigureAwait(false);
    }


    /// <summary>A completion frame is held to the number of push parts and drops together, one below it and one above.</summary>
    /// <param name="claimed">The count the frame carries; two push parts and one drop were applied.</param>
    [TestMethod]
    [DataRow(2)]
    [DataRow(4)]
    public async Task ACompletionFrameCountsEveryPartAndEveryDrop(int claimed)
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        using ReconciliationSessionProbe responder = CreateResponder([Item(1, 1)]);
        await responder.SubmitDoneAsync(cancellationToken).ConfigureAwait(false);
        await responder.SubmitFetchAsync(Item(1, 1), cancellationToken).ConfigureAwait(false);
        await responder.SubmitDropAsync(cancellationToken).ConfigureAwait(false);
        await responder.SubmitElementsAsync(isLast: false, cancellationToken, Item(3, 1)).ConfigureAwait(false);
        await responder.SubmitElementsAsync(isLast: true, cancellationToken, Item(4, 1)).ConfigureAwait(false);
        await responder.SubmitCompletionAsync(claimed, cancellationToken).ConfigureAwait(false);

        await AssertRefusedAsync(
            responder,
            PeerProtocolViolation.TransferCountMismatch,
            "A completion frame's transfer count does not match the applied transfer count; the exchange is incomplete or the frame is not authentic.",
            ["drop", "apply", "apply"]).ConfigureAwait(false);
    }


    /// <summary>
    /// A responder whose host refuses from a hook answers with the words at once, ends refused, and ignores whichever
    /// frame of the exchange arrives after it.
    /// </summary>
    /// <param name="hook">The refusing hook.</param>
    /// <param name="late">The frame that arrives after the refusal.</param>
    [TestMethod]
    [DataRow("apply", "fetch")]
    [DataRow("apply", "elements")]
    [DataRow("apply", "drop")]
    [DataRow("apply", "continue")]
    [DataRow("apply", "completion")]
    [DataRow("drop", "fetch")]
    [DataRow("drop", "elements")]
    [DataRow("drop", "drop")]
    [DataRow("drop", "continue")]
    [DataRow("drop", "completion")]
    [DataRow("merge", "fetch")]
    [DataRow("merge", "elements")]
    [DataRow("merge", "drop")]
    [DataRow("merge", "continue")]
    [DataRow("merge", "completion")]
    public async Task ARefusingHostIsAnsweredForAtOnceAndLaterFramesAreIgnored(string hook, string late)
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        ReconciliationRefusedException refusal = new(Words);
        using ReconciliationSessionProbe responder = CreateResponder([Item(1, 1), Item(1, 2)]);
        responder.ElementsFault = hook == "apply" ? refusal : null;
        responder.DropsFault = hook == "drop" ? refusal : null;
        responder.MergeFault = hook == "merge" ? refusal : null;
        List<AntiEntropySessionState> statesAtAnswer = [];
        responder.Transport = (envelope, _) =>
        {
            if(envelope.CompletionAnswer is not null)
            {
                statesAtAnswer.Add(responder.Session.State);
            }

            return ValueTask.CompletedTask;
        };

        Task run = responder.RunAsync(cancellationToken);
        await responder.SubmitDoneAsync(cancellationToken).ConfigureAwait(false);
        await responder.SubmitFetchAsync(Item(1, 1), cancellationToken).ConfigureAwait(false);
        Task refused = hook switch
        {
            "apply" => responder.SubmitElementsAsync(isLast: false, cancellationToken, Item(3, 1)).AsTask(),
            "drop" => responder.SubmitDropAsync(cancellationToken).AsTask(),
            _ => responder.SubmitCompletionAsync(0, cancellationToken).AsTask()
        };
        await refused.ConfigureAwait(false);

        //The wait ends when the late frame has been handled, and nothing but that frame follows the refused one.
        ReconciliationEnvelope<string> envelope = late switch
        {
            "fetch" => ReconciliationEnvelope<string>.ForFetch(new ReconciliationFetch([Item(1, 2)], isLast: true)),
            "elements" => ReconciliationEnvelope<string>.ForElements(new ReconciliationElements<string>([ReconciliationSessionProbe.EntryOf(Item(4, 1))], isLast: true)),
            "drop" => ReconciliationEnvelope<string>.ForDrop(new ReconciliationDrop([ReconciliationSessionProbe.Dot])),
            "continue" => ReconciliationEnvelope<string>.ForContinue(new ReconciliationContinue()),
            _ => ReconciliationEnvelope<string>.ForCompletion(new ReconciliationCompletion(1))
        };
        await responder.Session.SubmitAndWaitAsync(envelope, cancellationToken).ConfigureAwait(false);
        responder.Session.Complete();
        await run.ConfigureAwait(false);

        Assert.AreSequenceEqual([hook], responder.Calls);
        Assert.AreEqual(Words, Assert.ContainsSingle(responder.Answers).Refusal);
        Assert.IsNotNull(responder.Sent[^1].CompletionAnswer, "Nothing may follow the refusal.");
        Assert.AreSequenceEqual([AntiEntropySessionState.Refused], statesAtAnswer);
        Assert.AreEqual(AntiEntropySessionState.Refused, responder.Session.State);
        Assert.AreEqual(Words, responder.Session.Refusal);
        Assert.IsFalse(responder.Session.IsConverged);
    }


    /// <summary>A refusal of the first of several push parts reaches the initiator before it sends the next one.</summary>
    /// <param name="isRemoveAware">Whether the pair is remove-aware.</param>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ARefusedPartStopsTheInitiatorBeforeTheNextOne(bool isRemoveAware)
    {
        (ReconciliationSessionProbe initiator, ReconciliationSessionProbe responder) = ReconciliationSessionProbe.CreatePair(
            isRemoveAware, [Item(2, 1), Item(2, 2), Item(2, 3)], initiatorRemoved: [], [Item(1, 1)], responderRemoved: [], maxTransferPartEntries: 1);
        using(initiator)
        using(responder)
        {
            responder.ElementsFault = new ReconciliationRefusedException(Words);

            await ReconciliationSessionProbe.RunPairAsync(initiator, responder, TestContext.CancellationToken).ConfigureAwait(false);

            Assert.HasCount(1, initiator.SentElements);
            Assert.IsEmpty(initiator.Completions);
            Assert.AreEqual(1, responder.ElementsCalls);
            Assert.AreEqual(AntiEntropySessionState.Refused, initiator.Session.State);
            Assert.AreEqual(Words, initiator.Session.Refusal);
            Assert.AreEqual(AntiEntropySessionState.Refused, responder.Session.State);
        }
    }


    /// <summary>
    /// The refusal of an initiator that could not send one of its frames may cross this side's own refusal. It is
    /// ignored, and this side stays refused in its own host's words.
    /// </summary>
    [TestMethod]
    public async Task ARefusalThatCrossesThisSidesOwnIsIgnored()
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        using ReconciliationSessionProbe responder = CreateResponder([Item(1, 1)]);
        responder.ElementsFault = new ReconciliationRefusedException(Words);
        await responder.SubmitDoneAsync(cancellationToken).ConfigureAwait(false);
        await responder.SubmitElementsAsync(isLast: false, cancellationToken, Item(3, 1)).ConfigureAwait(false);
        await responder.SubmitAnswerAsync(ReconciliationCompletionAnswer.Refused("The initiator's own words."), cancellationToken).ConfigureAwait(false);
        responder.Session.Complete();

        await responder.RunAsync(cancellationToken).ConfigureAwait(false);

        Assert.AreEqual(AntiEntropySessionState.Refused, responder.Session.State);
        Assert.AreEqual(Words, responder.Session.Refusal);
        Assert.AreEqual(Words, Assert.ContainsSingle(responder.Answers).Refusal);
        Assert.AreSequenceEqual(["apply"], responder.Calls);
    }


    /// <summary>A landed answer is not one of the frames that can cross this side's refusal, because no initiator sends it.</summary>
    [TestMethod]
    public async Task ALandedAnswerAfterARefusalIsStillOutOfTurn()
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        using ReconciliationSessionProbe responder = CreateResponder([Item(1, 1)]);
        responder.ElementsFault = new ReconciliationRefusedException(Words);
        await responder.SubmitDoneAsync(cancellationToken).ConfigureAwait(false);
        await responder.SubmitElementsAsync(isLast: false, cancellationToken, Item(3, 1)).ConfigureAwait(false);
        await responder.SubmitAnswerAsync(ReconciliationCompletionAnswer.Landed, cancellationToken).ConfigureAwait(false);

        await AssertRefusedAsync(responder, PeerProtocolViolation.OutOfTurn, "Only an initiator receives the landed answer to the completion frame.", ["apply"]).ConfigureAwait(false);
        Assert.AreEqual(Words, responder.Session.Refusal);
    }


    /// <summary>A frame of the opening or the symbol stream stays out of turn after this side's own refusal.</summary>
    [TestMethod]
    public async Task AnOfferAfterARefusalIsStillOutOfTurn()
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        using ReconciliationSessionProbe responder = CreateResponder([Item(1, 1)]);
        responder.ElementsFault = new ReconciliationRefusedException(Words);
        await responder.SubmitDoneAsync(cancellationToken).ConfigureAwait(false);
        await responder.SubmitElementsAsync(Item(3, 1), cancellationToken).ConfigureAwait(false);
        await responder.SubmitAsync(ReconciliationEnvelope<string>.ForOffer(ReconciliationOffer.FromContract(ReconciliationSessionProbe.Contract)), cancellationToken).ConfigureAwait(false);

        await AssertRefusedAsync(responder, PeerProtocolViolation.OutOfTurn, "An offer is legal only while pinning the contract.", ["apply"]).ConfigureAwait(false);
    }


    /// <summary>
    /// Winds the session down, runs it over the submitted frames, and asserts that the last one ended it with the
    /// violation and that no hook was called beyond the ones the earlier frames account for.
    /// </summary>
    /// <param name="probe">The session's probe.</param>
    /// <param name="violation">The expected violation.</param>
    /// <param name="message">The expected words.</param>
    /// <param name="calls">The hooks the frames before the refused one call.</param>
    private async Task AssertRefusedAsync(ReconciliationSessionProbe probe, PeerProtocolViolation violation, string message, params string[] calls)
    {
        probe.Session.Complete();

        PeerProtocolException refusal = await Assert.ThrowsExactlyAsync<PeerProtocolException>(() => probe.RunAsync(TestContext.CancellationToken)).ConfigureAwait(false);

        Assert.AreEqual(violation, refusal.Violation);
        Assert.AreEqual(message, refusal.Message);
        Assert.AreSequenceEqual(calls, probe.Calls);
        Assert.IsFalse(probe.Session.IsConverged);
    }


    /// <summary>Winds the session down, runs it, and asserts that a null place from its entries reader ended it as this host's defect with no entry sent.</summary>
    /// <param name="probe">The session's probe.</param>
    private async Task AssertNullPlaceIsAHostFaultAsync(ReconciliationSessionProbe probe)
    {
        probe.Session.Complete();

        InvalidOperationException fault = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => probe.RunAsync(TestContext.CancellationToken)).ConfigureAwait(false);

        Assert.AreEqual("An entries reader must return an entry for every item this side is known to hold.", fault.Message);
        Assert.HasCount(1, probe.Reads);
        Assert.IsEmpty(probe.SentElements);
    }


    /// <summary>
    /// Creates a remove-aware session that waits for entries: an initiator that has fetched the given items, or a
    /// responder that takes them as a push.
    /// </summary>
    /// <param name="role">The session's role.</param>
    /// <param name="incoming">The items of the transfer to come.</param>
    private async Task<ReconciliationSessionProbe> CreateReceiverAsync(AntiEntropyRole role, params ReadOnlyMemory<byte>[] incoming)
    {
        if(role == AntiEntropyRole.Initiator)
        {
            ReconciliationSessionProbe initiator = CreateInitiator(isRemoveAware: true, incoming, push: []);
            await initiator.SubmitDecodeAsync(TestContext.CancellationToken).ConfigureAwait(false);

            return initiator;
        }

        ReconciliationSessionProbe responder = CreateResponder([Item(1, 1)]);
        await responder.SubmitDoneAsync(TestContext.CancellationToken).ConfigureAwait(false);

        return responder;
    }


    /// <summary>Creates an initiator with the given transfers to make.</summary>
    /// <param name="isRemoveAware">Whether the initiator is remove-aware.</param>
    /// <param name="fetch">The items to fetch.</param>
    /// <param name="push">The items to push, which it holds.</param>
    /// <param name="maxTransferPartEntries">The most entries in one part.</param>
    private static ReconciliationSessionProbe CreateInitiator(bool isRemoveAware, ReadOnlyMemory<byte>[] fetch, ReadOnlyMemory<byte>[] push, int maxTransferPartEntries = 100)
    {
        return new ReconciliationSessionProbe(AntiEntropyRole.Initiator, isRemoveAware, [Item(1, 1), .. push], [], maxTransferPartEntries, BaseMemoryPool.Shared)
        {
            PeerContext = PeerContext,
            Resolution = new ReconciliationDifferenceResolution([.. fetch], [.. push])
        };
    }


    /// <summary>Creates a remove-aware responder.</summary>
    /// <param name="items">The items it holds.</param>
    /// <param name="removed">The items it has observed and removed.</param>
    /// <param name="maxTransferPartEntries">The most entries in one part.</param>
    private static ReconciliationSessionProbe CreateResponder(ReadOnlyMemory<byte>[] items, ReadOnlyMemory<byte>[]? removed = null, int maxTransferPartEntries = 100)
    {
        return new ReconciliationSessionProbe(AntiEntropyRole.Responder, isRemoveAware: true, items, removed ?? [], maxTransferPartEntries, BaseMemoryPool.Shared)
        {
            PeerContext = PeerContext
        };
    }


    /// <summary>The peer's context: every dot a test here takes for valid is covered by it.</summary>
    private static VectorClockState PeerContext { get; } = ReconciliationSessionProbe.ContextOf(Item(1, 3), Item(2, 2), Item(3, 2), Item(4, 2));


    /// <summary>Returns another item with the same dot.</summary>
    private static ReadOnlyMemory<byte> TwinOf(ReadOnlyMemory<byte> item)
    {
        byte[] twin = item.ToArray();
        twin[^1]++;

        return twin;
    }


    /// <summary>Returns the item whose dot has the given replica seed and counter.</summary>
    private static ReadOnlyMemory<byte> Item(byte replica, byte counter)
    {
        return ReconciliationSessionProbe.ItemOf(replica, counter);
    }
}
