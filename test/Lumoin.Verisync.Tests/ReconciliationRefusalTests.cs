using Lumoin.Verisync.Core;
using System.Globalization;
using System.Text;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// The refusals a session itself sends: a serving end answers an offer of another contract, and either side answers
/// for a transfer its channel cannot carry, before it reports its own failure.
/// </summary>
[TestClass]
internal sealed class ReconciliationRefusalTests
{
    /// <summary>The words a peer refuses with here.</summary>
    private const string Words = "The peer cannot go on.";

    /// <summary>The words a serving end answers a mismatched offer with.</summary>
    private const string MismatchWords = "The offer does not match the serving end's reconciliation contract.";

    /// <summary>A contract that differs from the probe's in one checksum key.</summary>
    private static ReconciliationContract OtherContract { get; } =
        new(ReconciliationItemDomain.Structural, 8, 8, ReconciliationContract.WellKnownChecksumKeyLow, ReconciliationContract.WellKnownChecksumKeyHigh ^ 1UL);

    /// <summary>The test context supplying cancellation.</summary>
    public TestContext TestContext { get; set; } = null!;


    /// <summary>A refusal of a transfer made without the channel's refusal is refused by the name of that argument.</summary>
    [TestMethod]
    public void ATransferRefusalRejectsAMissingChannelRefusal()
    {
        ArgumentNullException refused = Assert.ThrowsExactly<ArgumentNullException>(() => new ReconciliationTransferTooLargeException(3, null!));

        Assert.AreEqual("tooLarge", refused.ParamName);
    }


    /// <summary>A responder answers a mismatched offer with words and then faults; the matching offer is answered with nothing.</summary>
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task AResponderRefusesAMismatchedOfferBeforeItFaults(bool isMatching)
    {
        using ReconciliationSessionProbe responder = new(AntiEntropyRole.Responder, isRemoveAware: false, ReconciliationSessionProbe.SharedItem);

        Task run = responder.RunAsync(TestContext.CancellationToken);
        await responder.SubmitAsync(Offer(isMatching ? ReconciliationSessionProbe.Contract : OtherContract), TestContext.CancellationToken).ConfigureAwait(false);
        responder.Session.Complete();

        if(isMatching)
        {
            await run.ConfigureAwait(false);
            Assert.IsEmpty(responder.Answers);
            Assert.AreEqual(AntiEntropySessionState.Interrupted, responder.Session.State);

            return;
        }

        PeerProtocolException mismatch = await Assert.ThrowsExactlyAsync<PeerProtocolException>(() => run).ConfigureAwait(false);
        Assert.AreEqual(PeerProtocolViolation.ContractMismatch, mismatch.Violation);
        Assert.HasCount(1, responder.Answers);
        Assert.AreEqual(MismatchWords, responder.Answers[0].Refusal);
        Assert.AreEqual(MismatchWords, responder.Session.Refusal);
        Assert.AreEqual(AntiEntropySessionState.Refused, responder.Session.State);
    }


    /// <summary>A responder refuses an offer of another symbol format as it refuses an offer of another key.</summary>
    [TestMethod]
    public async Task AResponderRefusesAnOfferOfAnotherSymbolFormat()
    {
        ReconciliationContract contract = ReconciliationSessionProbe.Contract;
        byte[] otherFormat = Encoding.ASCII.GetBytes("verisync-keyck-" + (ReconciliationContract.SymbolFormat + 1).ToString(CultureInfo.InvariantCulture));
        byte[] keyCheck = new byte[8];
        ReconciliationChecksum.Write(ReconciliationChecksum.Compute(contract.ChecksumKeyLow, contract.ChecksumKeyHigh, otherFormat), keyCheck);
        ReconciliationOffer offer = new(contract.ItemDomain, contract.ItemWidth, contract.ChecksumWidth, keyCheck);

        using ReconciliationSessionProbe responder = new(AntiEntropyRole.Responder, isRemoveAware: false, ReconciliationSessionProbe.SharedItem);

        Task run = responder.RunAsync(TestContext.CancellationToken);
        await responder.SubmitAsync(ReconciliationEnvelope<string>.ForOffer(offer), TestContext.CancellationToken).ConfigureAwait(false);
        responder.Session.Complete();

        PeerProtocolException mismatch = await Assert.ThrowsExactlyAsync<PeerProtocolException>(() => run).ConfigureAwait(false);
        Assert.AreEqual(PeerProtocolViolation.ContractMismatch, mismatch.Violation);
        Assert.HasCount(1, responder.Answers);
        Assert.AreEqual(MismatchWords, responder.Answers[0].Refusal);
        Assert.AreEqual(AntiEntropySessionState.Refused, responder.Session.State);
    }


    /// <summary>An initiator owes the serving end no words: it faults on the mismatch and sends nothing more.</summary>
    [TestMethod]
    public async Task AnInitiatorFaultsOnAMismatchedOfferWithoutAnswering()
    {
        using ReconciliationSessionProbe initiator = new(AntiEntropyRole.Initiator, isRemoveAware: false, ReconciliationSessionProbe.SharedItem);

        Task run = initiator.RunAsync(TestContext.CancellationToken);
        await initiator.SubmitAsync(Offer(OtherContract), TestContext.CancellationToken).ConfigureAwait(false);
        initiator.Session.Complete();

        PeerProtocolException mismatch = await Assert.ThrowsExactlyAsync<PeerProtocolException>(() => run).ConfigureAwait(false);
        Assert.AreEqual(PeerProtocolViolation.ContractMismatch, mismatch.Violation);
        Assert.HasCount(1, initiator.Sent);
        Assert.IsNotNull(initiator.Sent[0].Offer);
    }


    /// <summary>A refusal that cannot be sent does not replace the reason the exchange ended.</summary>
    [TestMethod]
    public async Task ARefusalThatCannotBeSentLeavesTheMismatchReported()
    {
        using ReconciliationSessionProbe responder = new(AntiEntropyRole.Responder, isRemoveAware: false, ReconciliationSessionProbe.SharedItem)
        {
            Transport = (envelope, _) => envelope.CompletionAnswer is null ? ValueTask.CompletedTask : ValueTask.FromException(new IOException("The peer hung up."))
        };

        Task run = responder.RunAsync(TestContext.CancellationToken);
        await responder.SubmitAsync(Offer(OtherContract), TestContext.CancellationToken).ConfigureAwait(false);
        responder.Session.Complete();

        PeerProtocolException mismatch = await Assert.ThrowsExactlyAsync<PeerProtocolException>(() => run).ConfigureAwait(false);
        Assert.AreEqual(PeerProtocolViolation.ContractMismatch, mismatch.Violation);
        Assert.HasCount(1, responder.Answers);
        Assert.AreEqual(AntiEntropySessionState.Refused, responder.Session.State);
    }


    /// <summary>A refusal received while the symbols still stream ends either role refused, with the peer's words and no convergence.</summary>
    [TestMethod]
    [DataRow(AntiEntropyRole.Initiator)]
    [DataRow(AntiEntropyRole.Responder)]
    public async Task ARefusalWhileReconcilingEndsEitherRole(AntiEntropyRole role)
    {
        using ReconciliationSessionProbe probe = new(role, isRemoveAware: false, ReconciliationSessionProbe.SharedItem);

        Task run = probe.RunAsync(TestContext.CancellationToken);
        await probe.SubmitOpeningAsync(TestContext.CancellationToken).ConfigureAwait(false);
        await probe.SubmitAnswerAsync(ReconciliationCompletionAnswer.Refused(Words), TestContext.CancellationToken).ConfigureAwait(false);
        probe.Session.Complete();
        await run.ConfigureAwait(false);

        Assert.AreEqual(AntiEntropySessionState.Refused, probe.Session.State);
        Assert.AreEqual(Words, probe.Session.Refusal);
        Assert.IsFalse(probe.Session.IsConverged);
    }


    /// <summary>
    /// A responder that has the initiator's done signal and no completion frame has not converged, and ends refused
    /// when the initiator refuses to go on.
    /// </summary>
    [TestMethod]
    public async Task ARefusalAfterTheDoneSignalEndsTheResponderRefused()
    {
        using ReconciliationSessionProbe responder = new(AntiEntropyRole.Responder, isRemoveAware: false, ReconciliationSessionProbe.SharedItem);

        Task run = responder.RunAsync(TestContext.CancellationToken);
        await responder.SubmitDoneAsync(TestContext.CancellationToken).ConfigureAwait(false);
        await responder.SubmitAnswerAsync(ReconciliationCompletionAnswer.Refused(Words), TestContext.CancellationToken).ConfigureAwait(false);
        responder.Session.Complete();
        await run.ConfigureAwait(false);

        Assert.AreEqual(AntiEntropySessionState.Refused, responder.Session.State);
        Assert.IsFalse(responder.Session.IsConverged);
        Assert.IsEmpty(responder.Answers);
    }


    /// <summary>A refusal that arrives once the exchange has landed is out of turn and changes nothing.</summary>
    [TestMethod]
    public async Task ARefusalAfterTheExchangeHasEndedIsOutOfTurn()
    {
        using ReconciliationSessionProbe responder = new(AntiEntropyRole.Responder, isRemoveAware: false, ReconciliationSessionProbe.SharedItem);

        Task run = responder.RunAsync(TestContext.CancellationToken);
        await responder.SubmitDoneAsync(TestContext.CancellationToken).ConfigureAwait(false);
        await responder.SubmitCompletionAsync(0, TestContext.CancellationToken).ConfigureAwait(false);
        await responder.SubmitAnswerAsync(ReconciliationCompletionAnswer.Refused(Words), TestContext.CancellationToken).ConfigureAwait(false);
        responder.Session.Complete();

        PeerProtocolException late = await Assert.ThrowsExactlyAsync<PeerProtocolException>(() => run).ConfigureAwait(false);
        Assert.AreEqual(PeerProtocolViolation.OutOfTurn, late.Violation);
        Assert.AreEqual("A refusal is not legal after the exchange has ended.", late.Message);
        Assert.AreEqual(AntiEntropySessionState.Completed, responder.Session.State);
        Assert.IsTrue(responder.Session.IsConverged);
        Assert.IsNull(responder.Session.Refusal);
    }


    /// <summary>
    /// A transfer of which the channel cannot carry even one entry is refused to the peer in the words this side
    /// reports, which name the item count, the size, and the limit.
    /// </summary>
    [TestMethod]
    [DataRow("fetch")]
    [DataRow("push")]
    [DataRow("answer")]
    [DataRow("drop")]
    public async Task ATransferTooLargeForAFrameIsRefusedToThePeer(string transfer)
    {
        const int length = 100;
        const int maxFrameLength = 64;
        CancellationToken cancellationToken = TestContext.CancellationToken;
        AntiEntropyRole role = transfer == "answer" ? AntiEntropyRole.Responder : AntiEntropyRole.Initiator;

        //The initiator's context covers the shared item, so an answer that carries it is answered with a drop.
        using ReconciliationSessionProbe probe = new(role, isRemoveAware: true, ReconciliationSessionProbe.SharedItem, ReconciliationSessionProbe.ResponderItem)
        {
            Resolution = transfer == "push"
                ? new ReconciliationDifferenceResolution([], [ReconciliationSessionProbe.SharedItem, ReconciliationSessionProbe.ResponderItem])
                : new ReconciliationDifferenceResolution([ReconciliationSessionProbe.SharedItem, ReconciliationSessionProbe.ResponderItem], []),
            Transport = (envelope, _) => IsTransfer(envelope, transfer) ? ValueTask.FromException(new MessageTooLargeException(length, maxFrameLength)) : ValueTask.CompletedTask
        };

        Task run = probe.RunAsync(cancellationToken);
        if(role == AntiEntropyRole.Responder)
        {
            await probe.SubmitDoneAsync(cancellationToken).ConfigureAwait(false);
            await probe.SubmitFetchAsync(isLast: true, cancellationToken, ReconciliationSessionProbe.SharedItem, ReconciliationSessionProbe.ResponderItem).ConfigureAwait(false);
        }
        else
        {
            await probe.SubmitDecodeAsync(cancellationToken).ConfigureAwait(false);
        }

        if(transfer == "drop")
        {
            await probe.SubmitElementsAsync(isLast: true, cancellationToken, ReconciliationSessionProbe.SharedItem, ReconciliationSessionProbe.ResponderItem).ConfigureAwait(false);
        }

        probe.Session.Complete();

        ReconciliationTransferTooLargeException tooLarge = await Assert.ThrowsExactlyAsync<ReconciliationTransferTooLargeException>(() => run).ConfigureAwait(false);
        Assert.AreEqual(1, tooLarge.ItemCount);
        Assert.AreEqual(length, tooLarge.Length);
        Assert.AreEqual(maxFrameLength, tooLarge.MaxFrameLength);
        Assert.AreEqual("A transfer of 1 items needs one frame of at least 100 bytes, above the sending host's maximum frame length of 64; that host can raise the limit.", tooLarge.Message);
        Assert.IsInstanceOfType<MessageTooLargeException>(tooLarge.InnerException);
        Assert.HasCount(1, probe.Answers);
        Assert.AreEqual(tooLarge.Message, probe.Answers[0].Refusal);
        Assert.IsEmpty(probe.Completions);
        Assert.AreEqual(AntiEntropySessionState.Refused, probe.Session.State);
        Assert.IsFalse(probe.Session.IsConverged);
    }


    /// <summary>
    /// Every other frame of an open exchange takes the same path: the peer is refused in the words this side
    /// reports, and a frame that carries no items is not described by a count. A run of symbols takes it once it is
    /// halved to one symbol.
    /// </summary>
    [TestMethod]
    [DataRow("offer", 0)]
    [DataRow("context", 1)]
    [DataRow("symbols", 1)]
    [DataRow("done", 0)]
    [DataRow("completion", 0)]
    public async Task AFrameTooLargeForTheChannelIsRefusedToThePeer(string frame, int itemCount)
    {
        const int length = 100;
        const int maxFrameLength = 64;
        CancellationToken cancellationToken = TestContext.CancellationToken;
        AntiEntropyRole role = frame == "symbols" ? AntiEntropyRole.Responder : AntiEntropyRole.Initiator;
        using ReconciliationSessionProbe probe = new(role, isRemoveAware: true, ReconciliationSessionProbe.SharedItem)
        {
            Transport = (envelope, _) => IsFrame(envelope, frame) ? ValueTask.FromException(new MessageTooLargeException(length, maxFrameLength)) : ValueTask.CompletedTask
        };

        //The peer's frames are queued before the run, because a run that ends at its own opening accepts none after.
        if(role == AntiEntropyRole.Responder)
        {
            await probe.SubmitOpeningAsync(cancellationToken).ConfigureAwait(false);
            await probe.Session.TriggerBatchAsync(ReconciliationSessionProbe.BatchSize, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await probe.SubmitDecodeAsync(cancellationToken).ConfigureAwait(false);
        }

        probe.Session.Complete();

        ReconciliationTransferTooLargeException tooLarge = await Assert.ThrowsExactlyAsync<ReconciliationTransferTooLargeException>(() => probe.RunAsync(cancellationToken)).ConfigureAwait(false);
        string subject = itemCount == 0 ? "A protocol message" : $"A transfer of {itemCount} items";
        Assert.AreEqual(itemCount, tooLarge.ItemCount);
        Assert.AreEqual(length, tooLarge.Length);
        Assert.AreEqual(maxFrameLength, tooLarge.MaxFrameLength);
        Assert.AreEqual($"{subject} needs one frame of at least 100 bytes, above the sending host's maximum frame length of 64; that host can raise the limit.", tooLarge.Message);
        Assert.IsInstanceOfType<MessageTooLargeException>(tooLarge.InnerException);
        Assert.IsTrue(IsFrame(probe.Sent[^2], frame), "The refusal has to follow the frame that did not fit.");
        Assert.HasCount(1, probe.Answers);
        Assert.AreEqual(tooLarge.Message, probe.Sent[^1].CompletionAnswer?.Refusal);
        Assert.AreEqual(AntiEntropySessionState.Refused, probe.Session.State);
        Assert.IsFalse(probe.Session.IsConverged);
    }


    /// <summary>
    /// A landed answer that does not fit is reported and never told as a refusal: the exchange has landed, so the
    /// responder stays completed.
    /// </summary>
    [TestMethod]
    public async Task ALandedAnswerTooLargeForTheChannelIsNotTurnedIntoARefusal()
    {
        using ReconciliationSessionProbe responder = new(AntiEntropyRole.Responder, isRemoveAware: true, ReconciliationSessionProbe.SharedItem)
        {
            Transport = (envelope, _) => envelope.CompletionAnswer is not null ? ValueTask.FromException(new MessageTooLargeException(100, 64)) : ValueTask.CompletedTask
        };

        Task run = responder.RunAsync(TestContext.CancellationToken);
        await responder.SubmitDoneAsync(TestContext.CancellationToken).ConfigureAwait(false);
        await responder.SubmitCompletionAsync(0, TestContext.CancellationToken).ConfigureAwait(false);
        responder.Session.Complete();

        ReconciliationTransferTooLargeException tooLarge = await Assert.ThrowsExactlyAsync<ReconciliationTransferTooLargeException>(() => run).ConfigureAwait(false);
        Assert.AreEqual(0, tooLarge.ItemCount);
        Assert.HasCount(1, responder.Answers);
        Assert.IsNull(responder.Answers[0].Refusal);
        Assert.AreEqual(AntiEntropySessionState.Completed, responder.Session.State);
        Assert.IsNull(responder.Session.Refusal);
    }


    /// <summary>
    /// A host's refusal whose words do not fit a frame is told again in the words this side reports, so the peer
    /// still ends refused; the words the session records stay the host's.
    /// </summary>
    [TestMethod]
    public async Task ARefusalTooLargeForTheChannelIsToldInShorterWords()
    {
        using ReconciliationSessionProbe responder = new(AntiEntropyRole.Responder, isRemoveAware: true, ReconciliationSessionProbe.SharedItem)
        {
            MergeFault = new ReconciliationRefusedException(Words),
            Transport = (envelope, _) => envelope.CompletionAnswer?.Refusal == Words ? ValueTask.FromException(new MessageTooLargeException(100, 64)) : ValueTask.CompletedTask
        };

        Task run = responder.RunAsync(TestContext.CancellationToken);
        await responder.SubmitDoneAsync(TestContext.CancellationToken).ConfigureAwait(false);
        await responder.SubmitCompletionAsync(0, TestContext.CancellationToken).ConfigureAwait(false);
        responder.Session.Complete();

        ReconciliationTransferTooLargeException tooLarge = await Assert.ThrowsExactlyAsync<ReconciliationTransferTooLargeException>(() => run).ConfigureAwait(false);
        Assert.HasCount(2, responder.Answers);
        Assert.AreEqual(Words, responder.Answers[0].Refusal);
        Assert.AreEqual(tooLarge.Message, responder.Answers[1].Refusal);
        Assert.AreEqual(AntiEntropySessionState.Refused, responder.Session.State);
        Assert.AreEqual(Words, responder.Session.Refusal);
    }


    /// <summary>Whether the envelope is the frame the test makes too large.</summary>
    private static bool IsFrame(ReconciliationEnvelope<string> envelope, string frame)
    {
        return frame switch
        {
            "offer" => envelope.Offer is not null,
            "context" => envelope.Context is not null,
            "symbols" => envelope.Symbols is not null,
            "done" => envelope.Done is not null,
            _ => envelope.Completion is not null
        };
    }


    /// <summary>Whether the frame is the transfer the test makes too large.</summary>
    private static bool IsTransfer(ReconciliationEnvelope<string> envelope, string transfer)
    {
        return transfer switch
        {
            "fetch" => envelope.Fetch is not null,
            "drop" => envelope.Drop is not null,
            _ => envelope.Elements is not null
        };
    }


    /// <summary>Wraps a contract's offer.</summary>
    private static ReconciliationEnvelope<string> Offer(ReconciliationContract contract)
    {
        return ReconciliationEnvelope<string>.ForOffer(ReconciliationOffer.FromContract(contract));
    }
}
