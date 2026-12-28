using Lumoin.Verisync.Core;
using System.Collections.Immutable;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// In-memory coverage of the answered completion: an initiator converges only on the serving end's landed answer,
/// a refusing host's words reach both ends, an unanswered initiator says so, and an answer out of turn is a
/// protocol violation.
/// </summary>
[TestClass]
internal sealed class AnsweredCompletionTests
{
    /// <summary>The words a refusing host uses.</summary>
    private const string Words = "The write would exceed the tenant's quota.";

    /// <summary>The test context supplying cancellation.</summary>
    public TestContext TestContext { get; set; } = null!;


    /// <summary>An initiator completes and converges on the landed answer, and its loop then returns by itself.</summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ALandedAnswerCompletesAndConvergesTheInitiator(bool isRemoveAware)
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        using ReconciliationSessionProbe initiator = new(AntiEntropyRole.Initiator, isRemoveAware, ReconciliationSessionProbe.SharedItem);
        TaskCompletionSource<bool> convergedAtCompletionFrame = new(TaskCreationOptions.RunContinuationsAsynchronously);
        initiator.Transport = (envelope, _) =>
        {
            if(envelope.Completion is not null)
            {
                convergedAtCompletionFrame.SetResult(initiator.Session.IsConverged);
            }

            return ValueTask.CompletedTask;
        };

        Task run = initiator.RunAsync(cancellationToken);
        await initiator.SubmitDecodeAsync(cancellationToken).ConfigureAwait(false);

        Assert.IsFalse(await RunEnds.SignalledAsync(convergedAtCompletionFrame.Task, run, cancellationToken).ConfigureAwait(false), "Sending the completion frame must not converge the initiator.");
        Assert.IsFalse(initiator.Session.IsConverged, "An initiator without an answer must not be converged.");

        await initiator.SubmitAnswerAsync(ReconciliationCompletionAnswer.Landed, cancellationToken).ConfigureAwait(false);
        initiator.Session.Complete();
        await run.ConfigureAwait(false);

        Assert.AreEqual(AntiEntropySessionState.Completed, initiator.Session.State);
        Assert.IsTrue(initiator.Session.IsConverged);
        Assert.IsNull(initiator.Session.Refusal);
        Assert.HasCount(1, initiator.Completions);
    }


    /// <summary>
    /// An initiator that has sent its completion frame is completing and not converged. A second offer faults the
    /// loop without changing the state, so the state read afterwards is the one the completion frame left.
    /// </summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AnInitiatorStaysCompletingUntilTheAnswerArrives(bool isRemoveAware)
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        using ReconciliationSessionProbe initiator = new(AntiEntropyRole.Initiator, isRemoveAware, ReconciliationSessionProbe.SharedItem);

        Task run = initiator.RunAsync(cancellationToken);
        await initiator.SubmitDecodeAsync(cancellationToken).ConfigureAwait(false);
        await initiator.SubmitAsync(ReconciliationEnvelope<string>.ForOffer(ReconciliationOffer.FromContract(ReconciliationSessionProbe.Contract)), cancellationToken).ConfigureAwait(false);
        initiator.Session.Complete();

        PeerProtocolException exception = await Assert.ThrowsExactlyAsync<PeerProtocolException>(() => run).ConfigureAwait(false);
        Assert.AreEqual(PeerProtocolViolation.OutOfTurn, exception.Violation);
        Assert.HasCount(1, initiator.Completions);
        Assert.AreEqual(AntiEntropySessionState.Completing, initiator.Session.State);
        Assert.IsFalse(initiator.Session.IsConverged);
    }


    /// <summary>A full pair ends completed and converged on both sides with one landed answer on the wire.</summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AnAcceptedExchangeCompletesBothSides(bool isRemoveAware)
    {
        (ReconciliationSessionProbe initiator, ReconciliationSessionProbe responder) = ReconciliationSessionProbe.CreatePair(isRemoveAware);
        using(initiator)
        using(responder)
        {
            await ReconciliationSessionProbe.RunPairAsync(initiator, responder, TestContext.CancellationToken).ConfigureAwait(false);

            Assert.AreEqual(AntiEntropySessionState.Completed, initiator.Session.State);
            Assert.IsTrue(initiator.Session.IsConverged);
            Assert.AreEqual(AntiEntropySessionState.Completed, responder.Session.State);
            Assert.IsTrue(responder.Session.IsConverged);
            Assert.HasCount(1, responder.Answers);
            Assert.IsTrue(responder.Answers[0].IsLanded);
            Assert.AreEqual(1, responder.ElementsCalls);
            Assert.AreEqual(isRemoveAware ? 1 : 0, responder.DropsCalls);
            Assert.AreEqual(isRemoveAware ? 1 : 0, responder.MergeCalls);
        }
    }


    /// <summary>A refused push ends both sides refused with the host's words, and nothing later reaches a hook.</summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ARefusedPushEndsBothSidesRefused(bool isRemoveAware)
    {
        (ReconciliationSessionProbe initiator, ReconciliationSessionProbe responder) = ReconciliationSessionProbe.CreatePair(isRemoveAware);
        using(initiator)
        using(responder)
        {
            responder.ElementsFault = new ReconciliationRefusedException(Words);

            await ReconciliationSessionProbe.RunPairAsync(initiator, responder, TestContext.CancellationToken).ConfigureAwait(false);

            AssertRefusedOnBothSides(initiator, responder);
            Assert.AreEqual(1, responder.ElementsCalls);
            Assert.AreEqual(isRemoveAware ? 1 : 0, responder.DropsCalls, "The drop belongs to the answer, so it precedes the push.");
            Assert.AreEqual(0, responder.MergeCalls, "A refusing side must not fold the whole context.");
        }
    }


    /// <summary>A refused drop ends both sides refused before the push reaches a hook.</summary>
    [TestMethod]
    public async Task ARefusedDropEndsBothSidesRefused()
    {
        (ReconciliationSessionProbe initiator, ReconciliationSessionProbe responder) = ReconciliationSessionProbe.CreatePair(isRemoveAware: true);
        using(initiator)
        using(responder)
        {
            responder.DropsFault = new ReconciliationRefusedException(Words);

            await ReconciliationSessionProbe.RunPairAsync(initiator, responder, TestContext.CancellationToken).ConfigureAwait(false);

            AssertRefusedOnBothSides(initiator, responder);
            Assert.AreEqual(0, responder.ElementsCalls, "A push after a refusal must not reach the host.");
            Assert.AreEqual(1, responder.DropsCalls);
            Assert.AreEqual(0, responder.MergeCalls, "A refusing side must fold nothing.");
        }
    }


    /// <summary>A terminal merge refused at the completion frame ends both sides refused.</summary>
    [TestMethod]
    public async Task ARefusedTerminalMergeEndsBothSidesRefused()
    {
        (ReconciliationSessionProbe initiator, ReconciliationSessionProbe responder) = ReconciliationSessionProbe.CreatePair(isRemoveAware: true);
        using(initiator)
        using(responder)
        {
            responder.MergeFault = new ReconciliationRefusedException(Words);

            await ReconciliationSessionProbe.RunPairAsync(initiator, responder, TestContext.CancellationToken).ConfigureAwait(false);

            AssertRefusedOnBothSides(initiator, responder);
            Assert.AreEqual(1, responder.ElementsCalls);
            Assert.AreEqual(1, responder.DropsCalls);
            Assert.AreEqual(1, responder.MergeCalls);
        }
    }


    /// <summary>Words longer than an answer carries are cut to its maximum, and a cut never splits a surrogate pair.</summary>
    [TestMethod]
    [DataRow(512, "", 512, DisplayName = "Words at the maximum are kept whole.")]
    [DataRow(512, "tail", 512, DisplayName = "Longer words are cut to the maximum.")]
    [DataRow(511, "\U0001F600tail", 511, DisplayName = "A pair across the cut is left out whole.")]
    [DataRow(510, "\U0001F600tail", 512, DisplayName = "A pair that ends at the maximum is kept.")]
    public async Task RefusalWordsAreCutToTheMaximum(int prefixLength, string rest, int expectedLength)
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        string words = new string('w', prefixLength) + rest;
        using ReconciliationSessionProbe responder = new(AntiEntropyRole.Responder, isRemoveAware: false, ReconciliationSessionProbe.SharedItem)
        {
            ElementsFault = new ReconciliationRefusedException(words)
        };

        Task run = responder.RunAsync(cancellationToken);
        await responder.SubmitDoneAsync(cancellationToken).ConfigureAwait(false);
        await responder.SubmitElementsAsync(ReconciliationSessionProbe.InitiatorItem, cancellationToken).ConfigureAwait(false);
        await responder.SubmitCompletionAsync(1, cancellationToken).ConfigureAwait(false);
        responder.Session.Complete();
        await run.ConfigureAwait(false);

        string expected = words[..expectedLength];
        Assert.AreEqual(expected, responder.Session.Refusal);
        Assert.HasCount(1, responder.Answers);
        Assert.AreEqual(expected, responder.Answers[0].Refusal);
    }


    /// <summary>An initiator wound down before its completion frame is answered ends unanswered, having folded.</summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AnInitiatorWoundDownWithoutAnAnswerEndsUnanswered(bool isRemoveAware)
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        using ReconciliationSessionProbe initiator = new(AntiEntropyRole.Initiator, isRemoveAware, ReconciliationSessionProbe.SharedItem);

        Task run = initiator.RunAsync(cancellationToken);
        await initiator.SubmitDecodeAsync(cancellationToken).ConfigureAwait(false);
        initiator.Session.Complete();
        await run.ConfigureAwait(false);

        Assert.HasCount(1, initiator.Completions);
        Assert.AreEqual(AntiEntropySessionState.Unanswered, initiator.Session.State);
        Assert.IsFalse(initiator.Session.IsConverged);
        Assert.IsNull(initiator.Session.Refusal);
        Assert.AreEqual(isRemoveAware ? 1 : 0, initiator.MergeCalls);
    }


    /// <summary>An initiator wound down with its fetch outstanding ends incomplete, having folded nothing.</summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AnInitiatorWoundDownBeforeItsCompletionFrameEndsIncomplete(bool isRemoveAware)
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        using ReconciliationSessionProbe initiator = CreateFetchingInitiator(isRemoveAware);

        Task run = initiator.RunAsync(cancellationToken);
        await initiator.SubmitDecodeAsync(cancellationToken).ConfigureAwait(false);
        initiator.Session.Complete();
        await run.ConfigureAwait(false);

        Assert.IsEmpty(initiator.Completions);
        Assert.AreEqual(AntiEntropySessionState.Incomplete, initiator.Session.State);
        Assert.IsFalse(initiator.Session.IsConverged);
        Assert.AreEqual(0, initiator.ElementsCalls);
        Assert.AreEqual(0, initiator.MergeCalls);
    }


    /// <summary>
    /// A responder wound down before the completion frame ends refused when its host refused a transfer and
    /// incomplete otherwise, and it is converged in neither case.
    /// </summary>
    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task AResolvingResponderWoundDownReportsWhetherItRefused(bool isRemoveAware, bool isRefusing)
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        using ReconciliationSessionProbe responder = new(AntiEntropyRole.Responder, isRemoveAware, ReconciliationSessionProbe.SharedItem)
        {
            ElementsFault = isRefusing ? new ReconciliationRefusedException(Words) : null
        };

        Task run = responder.RunAsync(cancellationToken);
        await responder.SubmitDoneAsync(cancellationToken).ConfigureAwait(false);
        await responder.SubmitElementsAsync(ReconciliationSessionProbe.InitiatorItem, cancellationToken).ConfigureAwait(false);
        responder.Session.Complete();
        await run.ConfigureAwait(false);

        Assert.AreEqual(isRefusing ? AntiEntropySessionState.Refused : AntiEntropySessionState.Incomplete, responder.Session.State);
        Assert.IsFalse(responder.Session.IsConverged, "A responder that saw no completion frame reported convergence.");
        Assert.AreEqual(isRefusing ? Words : null, responder.Session.Refusal);
        Assert.HasCount(isRefusing ? 1 : 0, responder.Answers, "A refusal is told at once, and a wind-down answers nothing.");
        Assert.AreEqual(0, responder.MergeCalls);
    }


    /// <summary>
    /// An initiator whose fetch does not fit a frame and whose refusal cannot be sent leaves the responder with a
    /// done signal alone. The responder converges on the completion frame and on nothing before it, so its host
    /// closing the input ends it incomplete.
    /// </summary>
    /// <param name="isCompleting">Whether the completion frame arrives, which is the accepted case.</param>
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task AResponderConvergesOnTheCompletionFrameAndNotOnTheDoneSignal(bool isCompleting)
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        using ReconciliationSessionProbe responder = new(AntiEntropyRole.Responder, isRemoveAware: true, ReconciliationSessionProbe.SharedItem);

        Task run = responder.RunAsync(cancellationToken);
        await responder.SubmitDoneAsync(cancellationToken).ConfigureAwait(false);
        if(isCompleting)
        {
            await responder.SubmitCompletionAsync(0, cancellationToken).ConfigureAwait(false);
        }

        responder.Session.Complete();
        await run.ConfigureAwait(false);

        Assert.AreEqual(isCompleting ? AntiEntropySessionState.Completed : AntiEntropySessionState.Incomplete, responder.Session.State);
        Assert.AreEqual(isCompleting, responder.Session.IsConverged);
        Assert.IsNull(responder.Session.Refusal);
        Assert.HasCount(isCompleting ? 1 : 0, responder.Answers);
        Assert.AreEqual(isCompleting ? 1 : 0, responder.MergeCalls);
    }


    /// <summary>
    /// A responder takes its terminal state before it sends the answer, and a wind-down after that keeps it.
    /// </summary>
    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task ATerminalStateEarnedByTheFrameSurvivesTheWindDown(bool isRemoveAware, bool isRefusing)
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        AntiEntropySessionState expected = isRefusing ? AntiEntropySessionState.Refused : AntiEntropySessionState.Completed;
        TaskCompletionSource<AntiEntropySessionState> stateAtAnswer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ReconciliationSessionProbe responder = new(AntiEntropyRole.Responder, isRemoveAware, ReconciliationSessionProbe.SharedItem)
        {
            ElementsFault = isRefusing ? new ReconciliationRefusedException(Words) : null
        };
        responder.Transport = (envelope, _) =>
        {
            if(envelope.CompletionAnswer is not null)
            {
                stateAtAnswer.SetResult(responder.Session.State);
            }

            return ValueTask.CompletedTask;
        };

        Task run = responder.RunAsync(cancellationToken);
        await responder.SubmitDoneAsync(cancellationToken).ConfigureAwait(false);
        await responder.SubmitElementsAsync(ReconciliationSessionProbe.InitiatorItem, cancellationToken).ConfigureAwait(false);
        await responder.SubmitCompletionAsync(1, cancellationToken).ConfigureAwait(false);

        Assert.AreEqual(expected, await RunEnds.SignalledAsync(stateAtAnswer.Task, run, cancellationToken).ConfigureAwait(false));

        responder.Session.Complete();
        await run.ConfigureAwait(false);

        Assert.AreEqual(expected, responder.Session.State);
        Assert.AreEqual(!isRefusing, responder.Session.IsConverged);
    }


    /// <summary>A responder whose answer cannot be sent faults with the transport's exception at its terminal state.</summary>
    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task AFaultingAnswerSendLeavesTheTerminalStateStanding(bool isRemoveAware, bool isRefusing)
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        IOException fault = new("The peer hung up.");
        using ReconciliationSessionProbe responder = new(AntiEntropyRole.Responder, isRemoveAware, ReconciliationSessionProbe.SharedItem)
        {
            ElementsFault = isRefusing ? new ReconciliationRefusedException(Words) : null,
            Transport = (envelope, _) => envelope.CompletionAnswer is null ? ValueTask.CompletedTask : ValueTask.FromException(fault)
        };

        Task run = responder.RunAsync(cancellationToken);
        await responder.SubmitDoneAsync(cancellationToken).ConfigureAwait(false);
        await responder.SubmitElementsAsync(ReconciliationSessionProbe.InitiatorItem, cancellationToken).ConfigureAwait(false);
        await responder.SubmitCompletionAsync(1, cancellationToken).ConfigureAwait(false);
        responder.Session.Complete();

        IOException thrown = await Assert.ThrowsExactlyAsync<IOException>(() => run).ConfigureAwait(false);
        Assert.AreSame(fault, thrown);
        Assert.AreEqual(isRefusing ? AntiEntropySessionState.Refused : AntiEntropySessionState.Completed, responder.Session.State);
        Assert.AreEqual(!isRefusing, responder.Session.IsConverged);
    }


    /// <summary>An answer to a resolving responder is out of turn.</summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AnAnswerToAResponderIsOutOfTurn(bool isRemoveAware)
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        using ReconciliationSessionProbe responder = new(AntiEntropyRole.Responder, isRemoveAware, ReconciliationSessionProbe.SharedItem);

        Task run = responder.RunAsync(cancellationToken);
        await responder.SubmitDoneAsync(cancellationToken).ConfigureAwait(false);
        await responder.SubmitAnswerAsync(ReconciliationCompletionAnswer.Landed, cancellationToken).ConfigureAwait(false);
        responder.Session.Complete();

        PeerProtocolException exception = await Assert.ThrowsExactlyAsync<PeerProtocolException>(() => run).ConfigureAwait(false);
        Assert.AreEqual(PeerProtocolViolation.OutOfTurn, exception.Violation);
        Assert.AreEqual(AntiEntropySessionState.Resolving, responder.Session.State);
    }


    /// <summary>An answer to an initiator that has sent no completion frame is out of turn and converges nothing.</summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AnAnswerBeforeTheCompletionFrameIsOutOfTurn(bool isRemoveAware)
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        using ReconciliationSessionProbe initiator = CreateFetchingInitiator(isRemoveAware);

        Task run = initiator.RunAsync(cancellationToken);
        await initiator.SubmitDecodeAsync(cancellationToken).ConfigureAwait(false);
        await initiator.SubmitAnswerAsync(ReconciliationCompletionAnswer.Landed, cancellationToken).ConfigureAwait(false);
        initiator.Session.Complete();

        PeerProtocolException exception = await Assert.ThrowsExactlyAsync<PeerProtocolException>(() => run).ConfigureAwait(false);
        Assert.AreEqual(PeerProtocolViolation.OutOfTurn, exception.Violation);
        Assert.AreEqual(AntiEntropySessionState.Resolving, initiator.Session.State);
        Assert.IsFalse(initiator.Session.IsConverged);
        Assert.IsEmpty(initiator.Completions);
    }


    /// <summary>The first answer decides the outcome: the run ends on it, so a second one already queued is never read.</summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ASecondAnswerDoesNotChangeTheOutcome(bool isRefusedFirst)
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        ReconciliationCompletionAnswer refused = ReconciliationCompletionAnswer.Refused(Words);
        using ReconciliationSessionProbe initiator = new(AntiEntropyRole.Initiator, isRemoveAware: true, ReconciliationSessionProbe.SharedItem);

        //The run closes the queue when it ends on the first answer, so both answers are queued before it starts.
        await initiator.SubmitDecodeAsync(cancellationToken).ConfigureAwait(false);
        await initiator.SubmitAnswerAsync(isRefusedFirst ? refused : ReconciliationCompletionAnswer.Landed, cancellationToken).ConfigureAwait(false);
        await initiator.SubmitAnswerAsync(isRefusedFirst ? ReconciliationCompletionAnswer.Landed : refused, cancellationToken).ConfigureAwait(false);
        initiator.Session.Complete();
        await initiator.RunAsync(cancellationToken).ConfigureAwait(false);

        Assert.AreEqual(isRefusedFirst ? AntiEntropySessionState.Refused : AntiEntropySessionState.Completed, initiator.Session.State);
        Assert.AreEqual(!isRefusedFirst, initiator.Session.IsConverged);
        Assert.AreEqual(isRefusedFirst ? Words : null, initiator.Session.Refusal);
    }


    /// <summary>A second elements frame to a completing initiator is out of turn and causes no second completion frame.</summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ASecondElementsFrameWhileCompletingIsOutOfTurn(bool isRemoveAware)
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        using ReconciliationSessionProbe initiator = CreateFetchingInitiator(isRemoveAware);

        Task run = initiator.RunAsync(cancellationToken);
        await initiator.SubmitDecodeAsync(cancellationToken).ConfigureAwait(false);
        await initiator.SubmitElementsAsync(ReconciliationSessionProbe.ResponderItem, cancellationToken).ConfigureAwait(false);
        await initiator.SubmitElementsAsync(ReconciliationSessionProbe.ResponderItem, cancellationToken).ConfigureAwait(false);
        initiator.Session.Complete();

        PeerProtocolException exception = await Assert.ThrowsExactlyAsync<PeerProtocolException>(() => run).ConfigureAwait(false);
        Assert.AreEqual(PeerProtocolViolation.OutOfTurn, exception.Violation);
        Assert.AreEqual(1, initiator.ElementsCalls);
        Assert.HasCount(1, initiator.Completions);
        Assert.AreEqual(AntiEntropySessionState.Completing, initiator.Session.State);
    }


    /// <summary>A refusal thrown by an initiator's own elements hook propagates unchanged, and no completion frame is sent.</summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ARefusalByAnInitiatorsElementsHookPropagates(bool isRemoveAware)
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        ReconciliationRefusedException refusal = new(Words);
        using ReconciliationSessionProbe initiator = CreateFetchingInitiator(isRemoveAware);
        initiator.ElementsFault = refusal;

        Task run = initiator.RunAsync(cancellationToken);
        await initiator.SubmitDecodeAsync(cancellationToken).ConfigureAwait(false);
        await initiator.SubmitElementsAsync(ReconciliationSessionProbe.ResponderItem, cancellationToken).ConfigureAwait(false);
        initiator.Session.Complete();

        ReconciliationRefusedException thrown = await Assert.ThrowsExactlyAsync<ReconciliationRefusedException>(() => run).ConfigureAwait(false);
        AssertInitiatorRefusalPropagated(refusal, thrown, initiator);
    }


    /// <summary>A refusal thrown by an initiator's own drop or merge hook propagates unchanged, and no completion frame is sent.</summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ARefusalByAnInitiatorsDropOrMergeHookPropagates(bool isDropHook)
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        ReconciliationRefusedException refusal = new(Words);
        using ReconciliationSessionProbe initiator = new(AntiEntropyRole.Initiator, isRemoveAware: true, ReconciliationSessionProbe.SharedItem);
        if(isDropHook)
        {
            initiator.Resolution = new ReconciliationDifferenceResolution([], [], [ReconciliationSessionProbe.Dot]);
            initiator.DropsFault = refusal;
        }
        else
        {
            initiator.MergeFault = refusal;
        }

        Task run = initiator.RunAsync(cancellationToken);
        await initiator.SubmitDecodeAsync(cancellationToken).ConfigureAwait(false);
        initiator.Session.Complete();

        ReconciliationRefusedException thrown = await Assert.ThrowsExactlyAsync<ReconciliationRefusedException>(() => run).ConfigureAwait(false);
        AssertInitiatorRefusalPropagated(refusal, thrown, initiator);
        Assert.AreEqual(isDropHook ? 1 : 0, initiator.DropsCalls);
        Assert.AreEqual(isDropHook ? 0 : 1, initiator.MergeCalls);
    }


    /// <summary>A peer context that is no valid clock is a malformed context, carrying the clock's own rejection.</summary>
    [TestMethod]
    [DataRow(AntiEntropyRole.Initiator)]
    [DataRow(AntiEntropyRole.Responder)]
    public async Task ANegativeContextCounterIsAMalformedContext(AntiEntropyRole role)
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        VectorClockState malformed = new([new ReplicaCounterEntry(ReconciliationSessionProbe.Dot.Replica, -1)]);
        using ReconciliationSessionProbe session = new(role, isRemoveAware: true, ReconciliationSessionProbe.SharedItem);

        Task run = session.RunAsync(cancellationToken);
        await session.SubmitAsync(ReconciliationEnvelope<string>.ForOffer(ReconciliationOffer.FromContract(ReconciliationSessionProbe.Contract)), cancellationToken).ConfigureAwait(false);
        await session.SubmitAsync(ReconciliationEnvelope<string>.ForContext(new ReconciliationContext(malformed)), cancellationToken).ConfigureAwait(false);
        session.Session.Complete();

        PeerProtocolException exception = await Assert.ThrowsExactlyAsync<PeerProtocolException>(() => run).ConfigureAwait(false);
        Assert.AreEqual(PeerProtocolViolation.MalformedContext, exception.Violation);
        Assert.IsInstanceOfType<ArgumentException>(exception.InnerException);
    }


    /// <summary>A peer context that names one replica twice is a malformed context.</summary>
    [TestMethod]
    [DataRow(AntiEntropyRole.Initiator)]
    [DataRow(AntiEntropyRole.Responder)]
    public async Task AContextNamingAReplicaTwiceIsAMalformedContext(AntiEntropyRole role)
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        ReplicaCounterEntry entry = new(ReconciliationSessionProbe.Dot.Replica, 1);
        VectorClockState malformed = new([entry, entry]);
        using ReconciliationSessionProbe session = new(role, isRemoveAware: true, ReconciliationSessionProbe.SharedItem);

        Task run = session.RunAsync(cancellationToken);
        await session.SubmitAsync(ReconciliationEnvelope<string>.ForOffer(ReconciliationOffer.FromContract(ReconciliationSessionProbe.Contract)), cancellationToken).ConfigureAwait(false);
        await session.SubmitAsync(ReconciliationEnvelope<string>.ForContext(new ReconciliationContext(malformed)), cancellationToken).ConfigureAwait(false);
        session.Session.Complete();

        PeerProtocolException exception = await Assert.ThrowsExactlyAsync<PeerProtocolException>(() => run).ConfigureAwait(false);
        Assert.AreEqual(PeerProtocolViolation.MalformedContext, exception.Violation);
        Assert.IsInstanceOfType<ArgumentException>(exception.InnerException);
    }


    /// <summary>A fetch answer that misses, adds or swaps an item is refused before the elements or merge hook runs.</summary>
    [TestMethod]
    [DataRow(false, "missing")]
    [DataRow(false, "extra")]
    [DataRow(false, "substituted")]
    [DataRow(true, "missing")]
    [DataRow(true, "extra")]
    [DataRow(true, "substituted")]
    public async Task AFetchAnswerNotCoveringExactlyTheFetchedItemsIsRefused(bool isRemoveAware, string defect)
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        ReadOnlyMemory<byte> first = ReconciliationSessionProbe.InitiatorItem;
        ReadOnlyMemory<byte> second = ReconciliationSessionProbe.ResponderItem;
        (ReadOnlyMemory<byte>[] fetched, ReadOnlyMemory<byte>[] answered) = defect switch
        {
            "missing" => (new[] { first, second }, new[] { first }),
            "extra" => (new[] { first }, new[] { first, second }),
            _ => (new[] { first }, new[] { second })
        };
        using ReconciliationSessionProbe initiator = new(AntiEntropyRole.Initiator, isRemoveAware, ReconciliationSessionProbe.SharedItem);
        initiator.Resolution = new ReconciliationDifferenceResolution([.. fetched], [], isRemoveAware ? [ReconciliationSessionProbe.Dot] : []);

        Task run = initiator.RunAsync(cancellationToken);
        await initiator.SubmitDecodeAsync(cancellationToken).ConfigureAwait(false);
        await initiator.SubmitElementsAsync(isLast: true, cancellationToken, answered).ConfigureAwait(false);
        initiator.Session.Complete();

        PeerProtocolException exception = await Assert.ThrowsExactlyAsync<PeerProtocolException>(() => run).ConfigureAwait(false);
        Assert.AreEqual(PeerProtocolViolation.FetchAnswerMismatch, exception.Violation);
        Assert.AreEqual(0, initiator.ElementsCalls);
        Assert.AreEqual(isRemoveAware ? 1 : 0, initiator.DropsCalls, "The local drops belong to the decode, so they precede the answer.");
        Assert.AreEqual(0, initiator.MergeCalls);
        Assert.IsEmpty(initiator.Completions);
    }


    /// <summary>A fetch answer that carries every fetched item, in another order than they were fetched in, is applied and completes the exchange.</summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AFetchAnswerCoveringTheFetchedItemsCompletes(bool isRemoveAware)
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        ReadOnlyMemory<byte> first = ReconciliationSessionProbe.ResponderItem;
        ReadOnlyMemory<byte> second = ReconciliationSessionProbe.InitiatorItem;
        using ReconciliationSessionProbe initiator = new(AntiEntropyRole.Initiator, isRemoveAware, ReconciliationSessionProbe.SharedItem);
        initiator.Resolution = new ReconciliationDifferenceResolution([first, second], []);

        Task run = initiator.RunAsync(cancellationToken);
        await initiator.SubmitDecodeAsync(cancellationToken).ConfigureAwait(false);
        await initiator.SubmitElementsAsync(isLast: true, cancellationToken, second, first).ConfigureAwait(false);
        await initiator.SubmitAnswerAsync(ReconciliationCompletionAnswer.Landed, cancellationToken).ConfigureAwait(false);
        initiator.Session.Complete();
        await run.ConfigureAwait(false);

        Assert.AreEqual(AntiEntropySessionState.Completed, initiator.Session.State);
        Assert.AreEqual(1, initiator.ElementsCalls);
    }


    /// <summary>A batch whose symbols do not have the contract's widths is a malformed symbol, and nothing is decoded from it.</summary>
    [TestMethod]
    [DataRow(1, 0)]
    [DataRow(-1, 0)]
    [DataRow(0, -1)]
    public async Task ASymbolOfAWrongWidthRefusesTheWholeBatch(int sumDelta, int checksumDelta)
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        ReconciliationContract contract = ReconciliationSessionProbe.Contract;
        using ReconciliationSessionProbe initiator = new(AntiEntropyRole.Initiator, isRemoveAware: false, ReconciliationSessionProbe.SharedItem);
        ReconciliationSymbol malformed = new(new byte[contract.ItemWidth + sumDelta], new byte[contract.ChecksumWidth + checksumDelta]);

        Task run = initiator.RunAsync(cancellationToken);
        await initiator.SubmitOpeningAsync(cancellationToken).ConfigureAwait(false);
        await initiator.SubmitAsync(ReconciliationEnvelope<string>.ForSymbols(new ReconciliationSymbolBatch(0, [malformed])), cancellationToken).ConfigureAwait(false);
        initiator.Session.Complete();

        PeerProtocolException exception = await Assert.ThrowsExactlyAsync<PeerProtocolException>(() => run).ConfigureAwait(false);
        Assert.AreEqual(PeerProtocolViolation.MalformedSymbol, exception.Violation);
        Assert.IsEmpty(initiator.Sent.Where(envelope => envelope.Done is not null).ToArray());
    }


    /// <summary>A refused answer carries words within its length limits, and a landed one carries none.</summary>
    [TestMethod]
    public void AnAnswerHoldsWordsExactlyWhenItIsRefused()
    {
        string longest = new('w', ReconciliationCompletionAnswer.MaxRefusalLength);

        Assert.IsTrue(ReconciliationCompletionAnswer.Landed.IsLanded);
        Assert.IsNull(ReconciliationCompletionAnswer.Landed.Refusal);
        Assert.IsFalse(ReconciliationCompletionAnswer.Refused(longest).IsLanded);
        Assert.AreEqual(longest, ReconciliationCompletionAnswer.Refused(longest).Refusal);
        Assert.AreEqual(ReconciliationCompletionAnswer.Refused(Words), ReconciliationCompletionAnswer.Refused(Words));
        Assert.ThrowsExactly<ArgumentNullException>(() => ReconciliationCompletionAnswer.Refused(null!));
        Assert.ThrowsExactly<ArgumentException>(() => ReconciliationCompletionAnswer.Refused(""));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => ReconciliationCompletionAnswer.Refused(longest + "w"));
    }


    /// <summary>A refusal always has words an answer can carry.</summary>
    [TestMethod]
    public void ARefusalAlwaysHasWords()
    {
        IOException inner = new("The store is full.");

        Assert.IsFalse(string.IsNullOrEmpty(new ReconciliationRefusedException().Message));
        Assert.AreEqual(Words, new ReconciliationRefusedException(Words).Message);
        Assert.AreSame(inner, new ReconciliationRefusedException(Words, inner).InnerException);
        Assert.ThrowsExactly<ArgumentNullException>(() => new ReconciliationRefusedException(null!));
        Assert.ThrowsExactly<ArgumentException>(() => new ReconciliationRefusedException(""));
        Assert.ThrowsExactly<ArgumentException>(() => new ReconciliationRefusedException("", inner));
    }


    /// <summary>A protocol exception reports the violation it was given and none by default.</summary>
    [TestMethod]
    public void AProtocolExceptionNamesItsViolation()
    {
        IOException inner = new("The clock is negative.");
        PeerProtocolException exception = new(PeerProtocolViolation.MalformedContext, "The context is malformed.", inner);

        Assert.AreEqual(PeerProtocolViolation.MalformedContext, exception.Violation);
        Assert.AreEqual("The context is malformed.", exception.Message);
        Assert.AreSame(inner, exception.InnerException);
        Assert.AreEqual(PeerProtocolViolation.SymbolGap, new PeerProtocolException(PeerProtocolViolation.SymbolGap, "A gap.").Violation);
        Assert.AreEqual(PeerProtocolViolation.Unspecified, new PeerProtocolException().Violation);
        Assert.AreEqual(PeerProtocolViolation.Unspecified, new PeerProtocolException("A gap.").Violation);
        Assert.AreEqual(PeerProtocolViolation.Unspecified, new PeerProtocolException("A gap.", inner).Violation);
    }


    /// <summary>Asserts that both sides ended refused with the host's words and that one refused answer crossed.</summary>
    private static void AssertRefusedOnBothSides(ReconciliationSessionProbe initiator, ReconciliationSessionProbe responder)
    {
        foreach(ReconciliationSessionProbe side in new[] { initiator, responder })
        {
            Assert.AreEqual(AntiEntropySessionState.Refused, side.Session.State, side.Session.Role.ToString());
            Assert.IsFalse(side.Session.IsConverged, side.Session.Role.ToString());
            Assert.AreEqual(Words, side.Session.Refusal, side.Session.Role.ToString());
        }

        Assert.HasCount(1, responder.Answers);
        Assert.IsFalse(responder.Answers[0].IsLanded);
        Assert.AreEqual(Words, responder.Answers[0].Refusal);
    }


    /// <summary>Asserts that an initiator's own refusal surfaced as thrown and left no completion frame or recorded refusal.</summary>
    private static void AssertInitiatorRefusalPropagated(ReconciliationRefusedException expected, ReconciliationRefusedException thrown, ReconciliationSessionProbe initiator)
    {
        Assert.AreSame(expected, thrown);
        Assert.IsEmpty(initiator.Completions);
        Assert.IsNull(initiator.Session.Refusal);
        Assert.IsFalse(initiator.Session.IsConverged);
    }


    /// <summary>Creates an initiator that fetches one item and so waits for an elements frame after its decode.</summary>
    private static ReconciliationSessionProbe CreateFetchingInitiator(bool isRemoveAware)
    {
        return new ReconciliationSessionProbe(AntiEntropyRole.Initiator, isRemoveAware, ReconciliationSessionProbe.SharedItem)
        {
            Resolution = new ReconciliationDifferenceResolution([ReconciliationSessionProbe.ResponderItem], [])
        };
    }
}
