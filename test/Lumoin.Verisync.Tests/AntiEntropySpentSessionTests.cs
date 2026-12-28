using Lumoin.Verisync.Core;
using System.Threading.Channels;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// A session whose run has ended accepts no further work, whichever way it ended, while the same submission is
/// accepted before the run.
/// </summary>
[TestClass]
internal sealed class AntiEntropySpentSessionTests
{
    /// <summary>The test context supplying cancellation.</summary>
    public TestContext TestContext { get; set; } = null!;


    /// <summary>An initiator refuses a frame after a converged run, a refused one, one that faulted on the peer, one whose opening could not be sent, and a cancelled one.</summary>
    [TestMethod]
    [DataRow("converged")]
    [DataRow("refused")]
    [DataRow("peer fault")]
    [DataRow("send fault")]
    [DataRow("cancelled")]
    public async Task AnInitiatorRefusesFramesOnceItsRunHasEnded(string ending)
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        using ReconciliationSessionProbe initiator = new(AntiEntropyRole.Initiator, isRemoveAware: false, ReconciliationSessionProbe.SharedItem);
        if(ending == "send fault")
        {
            initiator.Transport = (_, _) => ValueTask.FromException(new IOException("The connection is gone."));
        }

        //The submissions before the run are the accepted twins of the one refused after it.
        if(ending == "refused")
        {
            await initiator.SubmitAnswerAsync(ReconciliationCompletionAnswer.Refused("The host cannot go on."), cancellationToken).ConfigureAwait(false);
        }
        else if(ending == "peer fault")
        {
            await initiator.SubmitCompletionAsync(0, cancellationToken).ConfigureAwait(false);

            //Only a run that handled the completion frame reaches this refusal, and it then ends without a fault.
            await initiator.SubmitAnswerAsync(ReconciliationCompletionAnswer.Refused("The host cannot go on."), cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await initiator.SubmitDecodeAsync(cancellationToken).ConfigureAwait(false);
            await initiator.SubmitAnswerAsync(ReconciliationCompletionAnswer.Landed, cancellationToken).ConfigureAwait(false);
        }

        Task run = initiator.RunAsync(ending == "cancelled" ? new CancellationToken(canceled: true) : cancellationToken);
        await run.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        Type? expected = ending switch
        {
            "peer fault" => typeof(PeerProtocolException),
            "send fault" => typeof(IOException),
            _ => null
        };
        Assert.AreEqual(expected, run.Exception?.InnerException?.GetType());
        Assert.AreEqual(ending == "cancelled", run.IsCanceled);
        Assert.AreEqual(ending == "converged", initiator.Session.State == AntiEntropySessionState.Completed);

        _ = await Assert.ThrowsExactlyAsync<ChannelClosedException>(
            async () => await initiator.SubmitAnswerAsync(ReconciliationCompletionAnswer.Landed, cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
    }


    /// <summary>A responder refuses a batch trigger, as it refuses a frame, once its run has faulted.</summary>
    [TestMethod]
    public async Task AResponderRefusesTriggersOnceItsRunHasEnded()
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        using ReconciliationSessionProbe responder = new(AntiEntropyRole.Responder, isRemoveAware: false, ReconciliationSessionProbe.SharedItem);
        await responder.SubmitOpeningAsync(cancellationToken).ConfigureAwait(false);
        await responder.Session.TriggerBatchAsync(ReconciliationSessionProbe.BatchSize, cancellationToken).ConfigureAwait(false);
        await responder.SubmitOpeningAsync(cancellationToken).ConfigureAwait(false);

        //Only a run that passed the repeated opening serves this batch, and it then ends on the failed send instead.
        await responder.Session.TriggerBatchAsync(ReconciliationSessionProbe.BatchSize, cancellationToken).ConfigureAwait(false);
        responder.Transport = (_, _) => responder.Sent.Count(envelope => envelope.Symbols is not null) > 1
            ? ValueTask.FromException(new IOException("The connection is gone."))
            : ValueTask.CompletedTask;

        PeerProtocolException repeated = await Assert.ThrowsExactlyAsync<PeerProtocolException>(() => responder.RunAsync(cancellationToken)).ConfigureAwait(false);
        Assert.AreEqual(PeerProtocolViolation.OutOfTurn, repeated.Violation);
        Assert.HasCount(1, responder.Sent.Where(envelope => envelope.Symbols is not null), "The trigger accepted before the run had to be served.");

        _ = await Assert.ThrowsExactlyAsync<ChannelClosedException>(
            async () => await responder.Session.TriggerBatchAsync(ReconciliationSessionProbe.BatchSize, cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
        _ = await Assert.ThrowsExactlyAsync<ChannelClosedException>(
            async () => await responder.SubmitCompletionAsync(0, cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
    }


    /// <summary>
    /// A second call to <see cref="AntiEntropySession{TElement}.RunAsync"/> is refused without ending the run that
    /// is under way: the session still accepts work and converges.
    /// </summary>
    [TestMethod]
    public async Task ARefusedSecondRunLeavesTheFirstAcceptingWork()
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        using ReconciliationSessionProbe initiator = new(AntiEntropyRole.Initiator, isRemoveAware: false, ReconciliationSessionProbe.SharedItem);

        Task run = initiator.RunAsync(cancellationToken);
        Task refused = initiator.RunAsync(cancellationToken);

        //The refusal precedes the first await of the call, so an accepted second run is still going here.
        Assert.IsTrue(refused.IsCompleted, "The session accepted a second run.");
        InvalidOperationException second = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => refused).ConfigureAwait(false);
        Assert.AreEqual("RunAsync may only be called once per session.", second.Message);

        await initiator.SubmitDecodeAsync(cancellationToken).ConfigureAwait(false);
        await initiator.SubmitAnswerAsync(ReconciliationCompletionAnswer.Landed, cancellationToken).ConfigureAwait(false);
        await run.ConfigureAwait(false);

        Assert.AreEqual(AntiEntropySessionState.Completed, initiator.Session.State);
    }
}
