using Lumoin.Verisync.Core;
using System.Threading.Channels;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// The task of <see cref="AntiEntropySession{TElement}.SubmitAndWaitAsync"/> completes when the run has handled the
/// envelope and faults in every case where it never will, so a host that counts unfinished tasks counts outstanding
/// frames and never waits for one that is gone.
/// </summary>
[TestClass]
internal sealed class AntiEntropySessionAwaitedSubmitTests
{
    /// <summary>A fetch of the item a responder here holds.</summary>
    private static ReconciliationEnvelope<string> Fetch { get; } = ReconciliationEnvelope<string>.ForFetch(new ReconciliationFetch([ReconciliationSessionProbe.SharedItem], isLast: true));

    /// <summary>The offer that matches every probed session's contract.</summary>
    private static ReconciliationEnvelope<string> Offer { get; } = ReconciliationEnvelope<string>.ForOffer(ReconciliationOffer.FromContract(ReconciliationSessionProbe.Contract));

    /// <summary>The test context supplying cancellation.</summary>
    public TestContext TestContext { get; set; } = null!;


    /// <summary>The wait is unfinished while the envelope's handler is parked in a send and completes once the send returns.</summary>
    [TestMethod]
    public async Task TheWaitEndsWhenTheHandlerReturnsAndNotBefore()
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        TaskCompletionSource parked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ReconciliationSessionProbe responder = CreateResponder();
        responder.Transport = async (envelope, token) =>
        {
            if(envelope.Elements is not null)
            {
                parked.SetResult();
                await gate.Task.WaitAsync(token).ConfigureAwait(false);
            }
        };
        await responder.SubmitDoneAsync(cancellationToken).ConfigureAwait(false);

        Task run = responder.RunAsync(cancellationToken);
        Task wait = responder.Session.SubmitAndWaitAsync(Fetch, cancellationToken).AsTask();
        await RunEnds.SignalledAsync(parked.Task, wait, cancellationToken).ConfigureAwait(false);
        Assert.IsFalse(wait.IsCompleted, "The handler is parked, so the envelope has not been worked off.");

        gate.SetResult();
        await wait.ConfigureAwait(false);

        responder.Session.Complete();
        await run.ConfigureAwait(false);
    }


    /// <summary>A transfer that is ignored because of a standing refusal was handled, so its wait completes.</summary>
    [TestMethod]
    public async Task TheWaitOnATransferIgnoredAfterARefusalCompletes()
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        using ReconciliationSessionProbe responder = CreateResponder();
        responder.ElementsFault = new ReconciliationRefusedException("The host is full.");
        await responder.SubmitDoneAsync(cancellationToken).ConfigureAwait(false);
        await responder.SubmitElementsAsync(ReconciliationSessionProbe.InitiatorItem, cancellationToken).ConfigureAwait(false);
        ReconciliationElements<string> ignored = new([new ReconciliationElementEntry<string>(ReconciliationSessionProbe.ResponderItem, "pushed")], isLast: true);
        Task wait = responder.Session.SubmitAndWaitAsync(ReconciliationEnvelope<string>.ForElements(ignored), cancellationToken).AsTask();
        await responder.SubmitCompletionAsync(2, cancellationToken).ConfigureAwait(false);
        responder.Session.Complete();

        await responder.RunAsync(cancellationToken).ConfigureAwait(false);
        await wait.ConfigureAwait(false);

        Assert.AreEqual(1, responder.ElementsCalls, "The second transfer must be ignored for this test to reach its case.");
        Assert.AreEqual(AntiEntropySessionState.Refused, responder.Session.State);
    }


    /// <summary>A null envelope and one without a payload are refused by the call itself rather than through its task.</summary>
    [TestMethod]
    public void AnInvalidEnvelopeIsRefusedSynchronously()
    {
        using ReconciliationSessionProbe responder = CreateResponder();
        ReconciliationEnvelope<string> empty = new(null, null, null, null, null, null, null, null, null, null);

        ArgumentNullException missing = Assert.ThrowsExactly<ArgumentNullException>(() => { _ = responder.Session.SubmitAndWaitAsync(null!, TestContext.CancellationToken).AsTask(); });
        ArgumentException payloadless = Assert.ThrowsExactly<ArgumentException>(() => { _ = responder.Session.SubmitAndWaitAsync(empty, TestContext.CancellationToken).AsTask(); });

        Assert.AreEqual("envelope", missing.ParamName);
        Assert.AreEqual("envelope", payloadless.ParamName);
    }


    /// <summary>A session that accepts no further work faults the wait at once, after a wind-down, after its run, and after its disposal.</summary>
    /// <param name="ending">What ended the session's intake.</param>
    [TestMethod]
    [DataRow("completed")]
    [DataRow("run ended")]
    [DataRow("disposed")]
    public async Task ASubmissionToAClosedSessionFaults(string ending)
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        using ReconciliationSessionProbe initiator = new(AntiEntropyRole.Initiator, isRemoveAware: false, ReconciliationSessionProbe.SharedItem);
        if(ending == "completed")
        {
            initiator.Session.Complete();
        }
        else if(ending == "disposed")
        {
            initiator.Session.Dispose();
        }
        else
        {
            await initiator.SubmitDecodeAsync(cancellationToken).ConfigureAwait(false);
            await initiator.SubmitAnswerAsync(ReconciliationCompletionAnswer.Landed, cancellationToken).ConfigureAwait(false);
            await initiator.RunAsync(cancellationToken).ConfigureAwait(false);
        }

        _ = await Assert.ThrowsExactlyAsync<ChannelClosedException>(
            () => initiator.Session.SubmitAndWaitAsync(Offer, cancellationToken).AsTask()).ConfigureAwait(false);
    }


    /// <summary>After a wind-down the call returns a task that has already faulted, so nothing waits on a queue that takes no more.</summary>
    [TestMethod]
    public void ASessionThatTakesNoMoreWorkRefusesBeforeTheCallReturns()
    {
        using ReconciliationSessionProbe responder = CreateResponder();
        responder.Session.Complete();

        Task wait = RunEnds.Settled(responder.Session.SubmitAndWaitAsync(Offer, TestContext.CancellationToken).AsTask());

        Assert.IsInstanceOfType<ChannelClosedException>(wait.Exception?.InnerException);
    }

    /// <summary>The wait on the envelope whose handling ends the session faults with the exception the run throws as its cause.</summary>
    [TestMethod]
    public async Task TheWaitOnAnEnvelopeWhoseHandlingThrowsCarriesTheCause()
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        using ReconciliationSessionProbe responder = CreateResponder();
        await responder.SubmitDoneAsync(cancellationToken).ConfigureAwait(false);
        Task wait = responder.Session.SubmitAndWaitAsync(Offer, cancellationToken).AsTask();
        responder.Session.Complete();

        PeerProtocolException cause = await Assert.ThrowsExactlyAsync<PeerProtocolException>(() => responder.RunAsync(cancellationToken)).ConfigureAwait(false);
        ChannelClosedException fault = await Assert.ThrowsExactlyAsync<ChannelClosedException>(() => wait).ConfigureAwait(false);

        Assert.AreEqual(PeerProtocolViolation.OutOfTurn, cause.Violation);
        Assert.AreSame(cause, fault.InnerException);
    }


    /// <summary>
    /// Every wait still queued when the run ends faults without a cause, whether the run returned on its answer,
    /// threw on an earlier envelope, could not send its opening, or was cancelled.
    /// </summary>
    /// <param name="ending">How the run ends.</param>
    [TestMethod]
    [DataRow("returned")]
    [DataRow("threw")]
    [DataRow("send fault")]
    [DataRow("cancelled")]
    public async Task EveryWaitStillQueuedWhenTheRunEndsFaults(string ending)
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        using ReconciliationSessionProbe initiator = new(AntiEntropyRole.Initiator, isRemoveAware: false, ReconciliationSessionProbe.SharedItem);
        if(ending == "returned")
        {
            await initiator.SubmitDecodeAsync(cancellationToken).ConfigureAwait(false);
            await initiator.SubmitAnswerAsync(ReconciliationCompletionAnswer.Landed, cancellationToken).ConfigureAwait(false);
        }
        else if(ending == "threw")
        {
            await initiator.SubmitCompletionAsync(0, cancellationToken).ConfigureAwait(false);
        }
        else if(ending == "send fault")
        {
            initiator.Transport = (_, _) => ValueTask.FromException(new IOException("The connection is gone."));
        }

        Task[] waits =
        [
            initiator.Session.SubmitAndWaitAsync(Offer, cancellationToken).AsTask(),
            initiator.Session.SubmitAndWaitAsync(Offer, cancellationToken).AsTask()
        ];

        //The completed queue ends a run that handles the frame it had to fault on.
        initiator.Session.Complete();
        Task run = initiator.RunAsync(ending == "cancelled" ? new CancellationToken(canceled: true) : cancellationToken);
        await run.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        TaskStatus expected = ending switch
        {
            "returned" => TaskStatus.RanToCompletion,
            "cancelled" => TaskStatus.Canceled,
            _ => TaskStatus.Faulted
        };
        Assert.AreEqual(expected, run.Status);
        foreach(Task wait in waits)
        {
            ChannelClosedException fault = await Assert.ThrowsExactlyAsync<ChannelClosedException>(() => wait).ConfigureAwait(false);
            Assert.IsNull(fault.InnerException);
        }
    }


    /// <summary>Disposing a session that never ran faults the waits on its queue and closes its intake.</summary>
    [TestMethod]
    public async Task DisposingASessionThatNeverRanFaultsItsWaits()
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        using ReconciliationSessionProbe responder = CreateResponder();
        Task wait = responder.Session.SubmitAndWaitAsync(Offer, cancellationToken).AsTask();
        Assert.IsFalse(wait.IsCompleted);

        responder.Session.Dispose();

        ChannelClosedException fault = await Assert.ThrowsExactlyAsync<ChannelClosedException>(() => wait).ConfigureAwait(false);
        Assert.IsNull(fault.InnerException);
        _ = await Assert.ThrowsExactlyAsync<ChannelClosedException>(
            async () => await responder.SubmitAsync(Offer, cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
    }


    /// <summary>A cancelled wait ends cancelled and its queued envelope is still handled: the run serves the fetch it carries.</summary>
    [TestMethod]
    public async Task ACancelledWaitDoesNotCancelTheHandling()
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        using CancellationTokenSource waitSource = new();
        using ReconciliationSessionProbe responder = CreateResponder();
        await responder.SubmitDoneAsync(cancellationToken).ConfigureAwait(false);
        Task wait = responder.Session.SubmitAndWaitAsync(Fetch, waitSource.Token).AsTask();

        await waitSource.CancelAsync().ConfigureAwait(false);
        OperationCanceledException cancelled = await Assert.ThrowsAsync<OperationCanceledException>(() => wait.WaitAsync(cancellationToken)).ConfigureAwait(false);
        Assert.AreEqual(waitSource.Token, cancelled.CancellationToken);
        Assert.IsTrue(wait.IsCanceled);

        responder.Session.Complete();
        await responder.RunAsync(cancellationToken).ConfigureAwait(false);

        Assert.HasCount(1, responder.Sent.Where(envelope => envelope.Elements is not null));
    }


    /// <summary>A token that is signalled before the call cancels the enqueue, so the envelope is never handled.</summary>
    [TestMethod]
    public async Task ATokenSignalledBeforeTheCallCancelsTheEnqueue()
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        using ReconciliationSessionProbe responder = CreateResponder();
        await responder.SubmitDoneAsync(cancellationToken).ConfigureAwait(false);

        _ = await Assert.ThrowsAsync<OperationCanceledException>(
            () => responder.Session.SubmitAndWaitAsync(Fetch, new CancellationToken(canceled: true)).AsTask()).ConfigureAwait(false);
        responder.Session.Complete();
        await responder.RunAsync(cancellationToken).ConfigureAwait(false);

        Assert.IsEmpty(responder.Sent.Where(envelope => envelope.Elements is not null));
    }


    /// <summary>
    /// A host continuation that blocks its thread until the session has handled another envelope does not stall the
    /// loop, because the continuation never runs on it.
    /// </summary>
    [TestMethod]
    public async Task ABlockingContinuationDoesNotStallTheLoop()
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        using ReconciliationSessionProbe responder = CreateResponder();

        //The first wait and its continuation are in place before the run starts, so the loop is what completes them.
        Task first = responder.Session.SubmitAndWaitAsync(Offer, cancellationToken).AsTask();
        Task continuation = first.ContinueWith(
            _ => responder.Session.SubmitAndWaitAsync(ReconciliationEnvelope<string>.ForDone(new ReconciliationDone(1)), cancellationToken).AsTask().Wait(cancellationToken),
            cancellationToken,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        Task run = responder.RunAsync(cancellationToken);

        await continuation.ConfigureAwait(false);
        responder.Session.Complete();
        await run.ConfigureAwait(false);

        Assert.AreEqual(AntiEntropySessionState.Incomplete, responder.Session.State);
    }


    /// <summary>Creates an add-only responder that holds one item.</summary>
    /// <returns>The probe.</returns>
    private static ReconciliationSessionProbe CreateResponder()
    {
        return new ReconciliationSessionProbe(AntiEntropyRole.Responder, isRemoveAware: false, ReconciliationSessionProbe.SharedItem);
    }
}
