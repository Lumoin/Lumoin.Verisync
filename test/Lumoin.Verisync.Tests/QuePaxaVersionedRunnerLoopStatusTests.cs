using Lumoin.Verisync.Core;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// What a host learns of the end of the loop of a <see cref="QuePaxaVersionedRunner{TValue}"/>: each value of its
/// status and the failure beside it, the one call of the <see cref="ObserveLoopEndDelegate"/> and what already holds
/// inside it, and how the calls the end leaves open are completed.
/// </summary>
[TestClass]
internal sealed class QuePaxaVersionedRunnerLoopStatusTests
{
    private static ReplicaId First { get; } = Replica(1);

    private static ReplicaId Second { get; } = Replica(2);

    private static ReplicaId Third { get; } = Replica(3);

    private static QuePaxaConfiguration Configuration { get; } = QuePaxaConfiguration.CreateGenesis(Membership.Of(First, Second, Third));

    public TestContext TestContext { get; set; } = null!;


    /// <summary>A runner nobody has started reads as not started.</summary>
    [TestMethod]
    public void AFreshRunnerReadsNotStarted()
    {
        QuePaxaVersionedRunner<string> runner = new(Host());

        AssertStatus(LoopState.NotStarted, runner);
    }


    /// <summary>A loop that waits for its store reads as running, and its host is told of no end.</summary>
    [TestMethod]
    public async Task ALoopParkedInItsWriteReadsRunning()
    {
        QuePaxaVersionedRunner<string> runner = new(Host());
        HeldStore store = new();
        LoopEndLog log = new();
        Task<bool> learn = Learn(runner, 5UL);
        Task run = runner.RunAsync(store.PersistAsync, log.Observe, TestContext.CancellationToken);

        //The queued learn is dispatched on the starting thread, so the store holds its write when the call returns.
        Assert.IsTrue(store.IsEntered);
        AssertStatus(LoopState.Running, runner);
        Assert.IsEmpty(log.Statuses);

        store.Release();
        RunEnds.Complete(runner, TestContext.CancellationToken);
        await run.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        Assert.IsTrue(await learn.ConfigureAwait(false));
    }


    /// <summary>A loop that drained its completed queue reads as completed, on every read.</summary>
    [TestMethod]
    public async Task ADrainedLoopReadsCompleted()
    {
        QuePaxaVersionedRunner<string> runner = new(Host());
        runner.Complete();
        await RunEnds.Settled(runner.RunAsync(EphemeralPersistence.VersionedNode<string>(), LoopEnds.Ignored, TestContext.CancellationToken)).ConfigureAwait(false);

        LoopStatus ended = runner.LoopStatus;

        AssertStatus(LoopState.Completed, runner);
        Assert.AreSame(ended, runner.LoopStatus);
    }


    /// <summary>A loop its own token ended while it was parked reads as cancelled and carries no failure.</summary>
    [TestMethod]
    public async Task ALoopEndedByItsTokenReadsCancelled()
    {
        QuePaxaVersionedRunner<string> runner = new(Host());
        HeldStore store = new();
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        _ = Learn(runner, 5UL);
        Task run = runner.RunAsync(store.PersistAsync, LoopEnds.Ignored, stop.Token);
        Assert.IsTrue(store.IsEntered);

        await stop.CancelAsync().ConfigureAwait(false);
        _ = await Assert.ThrowsAsync<OperationCanceledException>(() => run.WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);

        AssertStatus(LoopState.Cancelled, runner);
    }


    /// <summary>
    /// A failed write reads as faulted with the store's own exception, which the task of the run carries too, and the
    /// call queued behind the failed one faults with it as the inner exception.
    /// </summary>
    [TestMethod]
    public async Task AFailedWriteReadsFaultedWithTheStoresOwnException()
    {
        QuePaxaVersionedRunner<string> runner = new(Host());
        IOException failure = new("The durable store is unavailable.");
        _ = Learn(runner, 5UL);
        Task<bool> queued = Learn(runner, 6UL);
        Task run = RunEnds.Settled(runner.RunAsync((_, _) => throw failure, LoopEnds.Ignored, TestContext.CancellationToken));

        Assert.AreEqual(LoopState.Faulted, runner.LoopStatus.State);
        Assert.AreSame(failure, runner.LoopStatus.Failure);
        Assert.AreSame(failure, await Assert.ThrowsExactlyAsync<IOException>(() => run).ConfigureAwait(false));

        await AssertFaultedByTheEndAsync(runner, queued).ConfigureAwait(false);
    }


    /// <summary>
    /// A cancellation the store raises for its own reasons is a failure of the loop and not a stop, because the
    /// runner's token is not signalled, so the open call faults and is not cancelled.
    /// </summary>
    [TestMethod]
    public async Task ACancellationOfTheStoresOwnReadsFaulted()
    {
        QuePaxaVersionedRunner<string> runner = new(Host());
        OperationCanceledException failure = new("The store gave up on its own.");
        Task<bool> open = Learn(runner, 5UL);

        Assert.AreSame(failure, await Assert.ThrowsExactlyAsync<OperationCanceledException>(
            () => RunEnds.Settled(runner.RunAsync((_, _) => throw failure, LoopEnds.Ignored, TestContext.CancellationToken))).ConfigureAwait(false));

        Assert.AreEqual(LoopState.Faulted, runner.LoopStatus.State);
        Assert.AreSame(failure, runner.LoopStatus.Failure);
        await AssertFaultedByTheEndAsync(runner, open).ConfigureAwait(false);
    }


    /// <summary>
    /// A null delegate on the call that owns the run reads as faulted with the exception that call throws, which names
    /// the delegate, and the queued call faults with that status.
    /// </summary>
    /// <param name="missing">The delegate that is null, by the name of its parameter.</param>
    [TestMethod]
    [DataRow("persistNode")]
    [DataRow("observeLoopEnd")]
    public async Task ANullDelegateReadsFaultedWithTheRefusal(string missing)
    {
        PersistVersionedNodeDelegate<string>? persistNode = missing == "persistNode" ? null : EphemeralPersistence.VersionedNode<string>();
        ObserveLoopEndDelegate? observeLoopEnd = missing == "observeLoopEnd" ? null : LoopEnds.Ignored;
        QuePaxaVersionedRunner<string> runner = new(Host());
        Task<bool> queued = Learn(runner, 5UL);

        ArgumentNullException refused = await Assert.ThrowsExactlyAsync<ArgumentNullException>(
            () => RunEnds.Settled(runner.RunAsync(persistNode!, observeLoopEnd!, TestContext.CancellationToken))).ConfigureAwait(false);

        Assert.AreEqual(missing, refused.ParamName);
        Assert.AreEqual(LoopState.Faulted, runner.LoopStatus.State);
        Assert.AreSame(refused, runner.LoopStatus.Failure);
        await AssertFaultedByTheEndAsync(runner, queued).ConfigureAwait(false);
    }


    /// <summary>
    /// A runner refused a node another runner owns reads as faulted with the refusal and faults its queued call with it,
    /// and the owner still reads as running and is told of no end.
    /// </summary>
    [TestMethod]
    public async Task ARefusedClaimReadsFaultedAndLeavesTheOwnerRunning()
    {
        QuePaxaVersionedNode<string> host = Host();
        QuePaxaVersionedRunner<string> owner = new(host);
        QuePaxaVersionedRunner<string> intruder = new(host);
        LoopEndLog ownerLog = new();
        Task run = owner.RunAsync(EphemeralPersistence.VersionedNode<string>(), ownerLog.Observe, TestContext.CancellationToken);
        Task<bool> queued = Learn(intruder, 5UL);

        InvalidOperationException refused = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => RunEnds.Settled(intruder.RunAsync(EphemeralPersistence.VersionedNode<string>(), LoopEnds.Ignored, TestContext.CancellationToken))).ConfigureAwait(false);

        Assert.AreEqual(LoopState.Faulted, intruder.LoopStatus.State);
        Assert.AreSame(refused, intruder.LoopStatus.Failure);
        await AssertFaultedByTheEndAsync(intruder, queued).ConfigureAwait(false);
        AssertStatus(LoopState.Running, owner);
        Assert.IsEmpty(ownerLog.Statuses);

        RunEnds.Complete(owner, TestContext.CancellationToken);
        await run.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
    }


    /// <summary>
    /// A second call on a running runner throws, leaves the status as it was and does not call its delegate, with and
    /// without a store.
    /// </summary>
    [TestMethod]
    public async Task ASecondCallOnARunningRunnerLeavesTheStatus()
    {
        QuePaxaVersionedRunner<string> runner = new(Host());
        Task run = runner.RunAsync(EphemeralPersistence.VersionedNode<string>(), LoopEnds.Ignored, TestContext.CancellationToken);
        LoopStatus running = runner.LoopStatus;

        await AssertSecondCallsAreRefusedAsync(runner).ConfigureAwait(false);

        AssertStatus(LoopState.Running, runner);
        Assert.AreSame(running, runner.LoopStatus);

        RunEnds.Complete(runner, TestContext.CancellationToken);
        await run.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
    }


    /// <summary>
    /// A second call on an ended runner throws, leaves the ended status and does not call its delegate, with and without
    /// a store.
    /// </summary>
    [TestMethod]
    public async Task ASecondCallOnAnEndedRunnerLeavesTheStatus()
    {
        QuePaxaVersionedNode<string> host = Host();
        QuePaxaVersionedRunner<string> runner = new(host);
        _ = Learn(runner, 5UL);
        _ = await EndAsync(host, runner, LoopEnd.Faulted, LoopEnds.Ignored).ConfigureAwait(false);
        LoopStatus ended = runner.LoopStatus;

        await AssertSecondCallsAreRefusedAsync(runner).ConfigureAwait(false);

        Assert.AreEqual(LoopState.Faulted, ended.State);
        Assert.AreSame(ended, runner.LoopStatus);
    }


    /// <summary>After every kind of end a fresh runner over the same node runs, and the ended one keeps its status.</summary>
    /// <param name="end">How the first loop ends.</param>
    [TestMethod]
    [DataRow(LoopEnd.Completed)]
    [DataRow(LoopEnd.Cancelled)]
    [DataRow(LoopEnd.Faulted)]
    public async Task AFreshRunnerRunsAfterAnEndAndTheEndedOneKeepsItsStatus(LoopEnd end)
    {
        QuePaxaVersionedNode<string> host = Host();
        QuePaxaVersionedRunner<string> ended = new(host);
        _ = Learn(ended, 5UL);
        _ = await EndAsync(host, ended, end, LoopEnds.Ignored).ConfigureAwait(false);
        LoopStatus status = ended.LoopStatus;

        QuePaxaVersionedRunner<string> fresh = new(host);
        Task run = fresh.RunAsync(EphemeralPersistence.VersionedNode<string>(), LoopEnds.Ignored, TestContext.CancellationToken);

        AssertStatus(LoopState.Running, fresh);
        Assert.AreEqual(StateAfter(end), status.State);
        Assert.AreSame(status, ended.LoopStatus);

        RunEnds.Complete(fresh, TestContext.CancellationToken);
        await run.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
    }


    /// <summary>
    /// Every end calls the delegate exactly once, with the instance the status already reads then, and with the node
    /// free unless another runner owns it. The call that ran the loop throws the failure of that status.
    /// </summary>
    /// <param name="end">How the run ends.</param>
    [TestMethod]
    [DataRow(LoopEnd.Completed)]
    [DataRow(LoopEnd.Cancelled)]
    [DataRow(LoopEnd.Faulted)]
    [DataRow(LoopEnd.NullDelegate)]
    [DataRow(LoopEnd.RefusedClaim)]
    public async Task AnEndCallsTheDelegateOnceWithThePublishedStatus(LoopEnd end)
    {
        QuePaxaVersionedNode<string> host = Host();
        QuePaxaVersionedRunner<string> runner = new(host);
        LoopEndLog log = new();
        LoopStatus? readInside = null;
        LoopState? furtherInside = null;
        _ = Learn(runner, 5UL);

        Outcome outcome = await EndAsync(host, runner, end, status =>
        {
            log.Observe(status);
            readInside = runner.LoopStatus;
            furtherInside = StateOfAFurtherRun(host);
        }).ConfigureAwait(false);

        Assert.HasCount(1, log.Statuses);
        LoopStatus given = log.Statuses[0];
        Assert.AreEqual(StateAfter(end), given.State);
        Assert.AreSame(given, readInside);
        Assert.AreSame(given, runner.LoopStatus);
        Assert.AreEqual(end == LoopEnd.RefusedClaim ? LoopState.Faulted : LoopState.Completed, furtherInside);
        Assert.AreSame(end == LoopEnd.Cancelled ? outcome.Cause : given.Failure, outcome.Thrown);
    }


    /// <summary>
    /// Inside the delegate the calls the end leaves open are not completed yet and a fresh runner over the node runs.
    /// After the end those calls carry the published status, or the cancellation of the runner's token.
    /// </summary>
    /// <param name="end">How the loop ends.</param>
    [TestMethod]
    [DataRow(LoopEnd.Cancelled)]
    [DataRow(LoopEnd.Faulted)]
    public async Task AnOpenCallIsCompletedOnlyAfterTheDelegateHasReturned(LoopEnd end)
    {
        QuePaxaVersionedNode<string> host = Host();
        QuePaxaVersionedRunner<string> runner = new(host);
        QuePaxaVersionedRunner<string> fresh = new(host);
        Task<bool> inFlight = Learn(runner, 5UL);
        Task<bool> queued = Learn(runner, 6UL);
        Task<bool>? late = null;
        Task? freshRun = null;
        LoopStatus? freshInside = null;
        bool isAnyCompletedInside = true;

        Outcome outcome = await EndAsync(host, runner, end, _ =>
        {
            //The end closes the queue before it completes any call, and a closed queue refuses a call at once. The task a
            //caller holds may complete a moment after the loop has completed the call, so it alone would not show the order.
            late = Learn(runner, 7UL);
            isAnyCompletedInside = inFlight.IsCompleted || queued.IsCompleted || late.IsCompleted;
            freshRun = fresh.RunAsync(EphemeralPersistence.VersionedNode<string>(), LoopEnds.Ignored, TestContext.CancellationToken);
            freshInside = fresh.LoopStatus;
        }).ConfigureAwait(false);

        Assert.IsFalse(isAnyCompletedInside, "A call was completed before the delegate returned.");
        Assert.AreEqual(LoopState.Running, freshInside?.State);
        await AssertAbandonedAsync(runner, inFlight, outcome).ConfigureAwait(false);
        await AssertAbandonedAsync(runner, queued, outcome).ConfigureAwait(false);
        await AssertAbandonedAsync(runner, late!, outcome).ConfigureAwait(false);

        RunEnds.Complete(fresh, TestContext.CancellationToken);
        await freshRun!.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
    }


    /// <summary>
    /// The call the loop was serving when it ended is completed by the end and not left open: its source is complete
    /// when the run is over, with the published status or the cancellation of the runner's token.
    /// </summary>
    /// <param name="end">How the loop ends.</param>
    [TestMethod]
    [DataRow(LoopEnd.Cancelled)]
    [DataRow(LoopEnd.Faulted)]
    public async Task TheCallInFlightIsCompleteWhenTheRunIsOver(LoopEnd end)
    {
        QuePaxaVersionedNode<string> host = Host();
        QuePaxaVersionedRunner<string> runner = new(host);

#pragma warning disable RS0030 // Only an uncancellable call hands back the loop's own source, whose completion is readable without waiting on a continuation.
        Task<bool> inFlight = runner.LearnAsync(Record(5UL, Third), LearnDurability.Durable, CancellationToken.None).AsTask();
#pragma warning restore RS0030

        Outcome outcome = await EndAsync(host, runner, end, LoopEnds.Ignored).ConfigureAwait(false);

        Assert.IsTrue(inFlight.IsCompleted, "The call in flight was left open by the end of the run.");
        await AssertAbandonedAsync(runner, inFlight, outcome).ConfigureAwait(false);
    }


    /// <summary>
    /// A fresh runner that takes the node inside the delegate, and stays running, still owns the node when the ended run
    /// is over.
    /// </summary>
    /// <param name="end">How the first loop ends.</param>
    [TestMethod]
    [DataRow(LoopEnd.Completed)]
    [DataRow(LoopEnd.Cancelled)]
    [DataRow(LoopEnd.Faulted)]
    public async Task AFreshRunnerStartedDuringAnEndKeepsTheNode(LoopEnd end)
    {
        QuePaxaVersionedNode<string> host = Host();
        QuePaxaVersionedRunner<string> ended = new(host);
        QuePaxaVersionedRunner<string> fresh = new(host);
        Task? freshRun = null;
        _ = Learn(ended, 5UL);

        _ = await EndAsync(host, ended, end, _ =>
            freshRun = fresh.RunAsync(EphemeralPersistence.VersionedNode<string>(), LoopEnds.Ignored, TestContext.CancellationToken)).ConfigureAwait(false);

        Assert.AreEqual(StateAfter(end), ended.LoopStatus.State);
        AssertStatus(LoopState.Running, fresh);
        Assert.AreEqual(LoopState.Faulted, StateOfAFurtherRun(host), "The fresh runner no longer owns the node.");
        AssertStatus(LoopState.Running, fresh);

        RunEnds.Complete(fresh, TestContext.CancellationToken);
        await freshRun!.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
        AssertStatus(LoopState.Completed, fresh);
    }


    /// <summary>
    /// A delegate that throws changes neither the status nor what completes the open calls. The run reports its exception
    /// behind the one the loop ended on, or alone when the loop completed.
    /// </summary>
    /// <param name="end">How the run ends.</param>
    [TestMethod]
    [DataRow(LoopEnd.Completed)]
    [DataRow(LoopEnd.Cancelled)]
    [DataRow(LoopEnd.Faulted)]
    [DataRow(LoopEnd.NullDelegate)]
    [DataRow(LoopEnd.RefusedClaim)]
    public async Task ADelegateThatThrowsIsReportedBesideTheEnd(LoopEnd end)
    {
        QuePaxaVersionedNode<string> host = Host();
        QuePaxaVersionedRunner<string> runner = new(host);
        LoopEndLog log = new();
        NotSupportedException observerFailure = new("The host could not handle the end.");
        Task<bool> first = Learn(runner, 5UL);
        Task<bool> second = Learn(runner, 6UL);

        Outcome outcome = await EndAsync(host, runner, end, status =>
        {
            log.Observe(status);

            throw observerFailure;
        }).ConfigureAwait(false);

        Assert.HasCount(1, log.Statuses);
        Assert.AreSame(log.Statuses[0], runner.LoopStatus);
        Assert.AreEqual(StateAfter(end), runner.LoopStatus.State);
        if(end == LoopEnd.Completed)
        {
            Assert.AreSame(observerFailure, outcome.Thrown);
            Assert.IsTrue(await first.ConfigureAwait(false));
            Assert.IsTrue(await second.ConfigureAwait(false));

            return;
        }

        AggregateException both = Assert.IsExactInstanceOfType<AggregateException>(outcome.Thrown);
        Assert.HasCount(2, both.InnerExceptions);
        Assert.AreSame(end == LoopEnd.Cancelled ? outcome.Cause : runner.LoopStatus.Failure, both.InnerExceptions[0]);
        Assert.AreSame(observerFailure, both.InnerExceptions[1]);
        await AssertAbandonedAsync(runner, first, outcome).ConfigureAwait(false);
        await AssertAbandonedAsync(runner, second, outcome).ConfigureAwait(false);
    }


    /// <summary>
    /// A runner started with a delegate missing over a node another runner owns ends on its missing delegate and never
    /// releases the claim it does not hold: the owner still runs, and the node refuses one more runner.
    /// </summary>
    /// <param name="missing">The delegate that is null, by the name of its parameter.</param>
    [TestMethod]
    [DataRow("persistNode")]
    [DataRow("observeLoopEnd")]
    public async Task AStartWithoutADelegateLeavesTheClaimOfAnotherRunner(string missing)
    {
        PersistVersionedNodeDelegate<string>? persistNode = missing == "persistNode" ? null : EphemeralPersistence.VersionedNode<string>();
        ObserveLoopEndDelegate? observeLoopEnd = missing == "observeLoopEnd" ? null : LoopEnds.Ignored;
        QuePaxaVersionedNode<string> host = Host();
        QuePaxaVersionedRunner<string> owner = new(host);
        QuePaxaVersionedRunner<string> misused = new(host);
        QuePaxaVersionedRunner<string> further = new(host);
        Task ownerRun = owner.RunAsync(EphemeralPersistence.VersionedNode<string>(), LoopEnds.Ignored, TestContext.CancellationToken);

        ArgumentNullException refused = await Assert.ThrowsExactlyAsync<ArgumentNullException>(
            () => RunEnds.Settled(misused.RunAsync(persistNode!, observeLoopEnd!, TestContext.CancellationToken))).ConfigureAwait(false);

        Assert.AreEqual(missing, refused.ParamName);
        Assert.AreEqual(LoopState.Faulted, misused.LoopStatus.State);
        Assert.AreSame(refused, misused.LoopStatus.Failure);
        AssertStatus(LoopState.Running, owner);

        //The queue of the further runner is completed first, so its run is over at once even where the node admits it.
        further.Complete();
        _ = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => RunEnds.Settled(further.RunAsync(EphemeralPersistence.VersionedNode<string>(), LoopEnds.Ignored, TestContext.CancellationToken))).ConfigureAwait(false);
        AssertStatus(LoopState.Running, owner);

        RunEnds.Complete(owner, TestContext.CancellationToken);
        await ownerRun.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
        AssertStatus(LoopState.Completed, owner);
    }


    /// <summary>
    /// A cancellation the delegate throws for its own reasons is reported as any other exception of it. After a failure it
    /// stands behind the failure and the task of the run faults. After a drained queue it is thrown itself and the task
    /// ends cancelled, and the status stays completed.
    /// </summary>
    /// <param name="end">How the loop ends.</param>
    [TestMethod]
    [DataRow(LoopEnd.Completed)]
    [DataRow(LoopEnd.Faulted)]
    public async Task ACancellationTheDelegateThrowsIsReportedBesideTheEnd(LoopEnd end)
    {
        QuePaxaVersionedNode<string> host = Host();
        QuePaxaVersionedRunner<string> runner = new(host);
        OperationCanceledException observerFailure = new("The host gave up on its own.");
        Task<bool> call = Learn(runner, 5UL);

        Outcome outcome = await EndAsync(host, runner, end, _ => throw observerFailure).ConfigureAwait(false);

        Assert.AreEqual(StateAfter(end), runner.LoopStatus.State);
        Assert.AreEqual(end == LoopEnd.Completed, outcome.IsCancelled);
        if(end == LoopEnd.Completed)
        {
            Assert.AreSame(observerFailure, outcome.Thrown);
            Assert.IsNull(runner.LoopStatus.Failure);
            Assert.IsTrue(await call.ConfigureAwait(false));

            return;
        }

        AggregateException both = Assert.IsExactInstanceOfType<AggregateException>(outcome.Thrown);
        Assert.HasCount(2, both.InnerExceptions);
        Assert.AreSame(outcome.Cause, both.InnerExceptions[0]);
        Assert.AreSame(observerFailure, both.InnerExceptions[1]);
        Assert.AreSame(outcome.Cause, runner.LoopStatus.Failure);
        await AssertFaultedByTheEndAsync(runner, call).ConfigureAwait(false);
    }


    /// <summary>
    /// A runner's token that the delegate signals after the loop has failed does not turn the failure into a stop: the
    /// open call faults with the published status and is not cancelled, and the run throws the loop's own failure.
    /// </summary>
    [TestMethod]
    public async Task ATokenSignalledDuringAFaultedEndDoesNotCancelTheOpenCall()
    {
        QuePaxaVersionedRunner<string> runner = new(Host());
        IOException failure = new("The durable store is unavailable.");
        LoopEndLog log = new();
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        Task<bool> open = Learn(runner, 5UL);

        IOException thrown = await Assert.ThrowsExactlyAsync<IOException>(() => RunEnds.Settled(runner.RunAsync(
            (_, _) => throw failure,
            status =>
            {
                log.Observe(status);
                CancelHere(stop);
            },
            stop.Token))).ConfigureAwait(false);

        Assert.AreSame(failure, thrown);
        Assert.IsTrue(stop.IsCancellationRequested);
        Assert.HasCount(1, log.Statuses);
        Assert.AreEqual(LoopState.Faulted, log.Statuses[0].State);
        Assert.AreSame(failure, log.Statuses[0].Failure);
        Assert.AreSame(log.Statuses[0], runner.LoopStatus);
        await AssertFaultedByTheEndAsync(runner, open).ConfigureAwait(false);
    }


    /// <summary>
    /// A start refused over a missing delegate faults the queued call also when the runner's token was signalled before
    /// the start, because the token did not end the run.
    /// </summary>
    [TestMethod]
    public async Task ASignalledTokenDoesNotCancelTheCallOfAStartWithoutADelegate()
    {
        QuePaxaVersionedRunner<string> runner = new(Host());
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        Task<bool> queued = Learn(runner, 5UL);
        CancelHere(stop);

        ArgumentNullException refused = await Assert.ThrowsExactlyAsync<ArgumentNullException>(
            () => RunEnds.Settled(runner.RunAsync(null!, LoopEnds.Ignored, stop.Token))).ConfigureAwait(false);

        Assert.AreEqual(LoopState.Faulted, runner.LoopStatus.State);
        Assert.AreSame(refused, runner.LoopStatus.Failure);
        await AssertFaultedByTheEndAsync(runner, queued).ConfigureAwait(false);
    }


    /// <summary>Asserts the state of a runner's loop, which is one that carries no failure.</summary>
    /// <param name="expected">The expected state.</param>
    /// <param name="runner">The runner.</param>
    private static void AssertStatus(LoopState expected, QuePaxaVersionedRunner<string> runner)
    {
        LoopStatus status = runner.LoopStatus;

        Assert.AreEqual(expected, status.State);
        Assert.IsNull(status.Failure);
    }


    /// <summary>
    /// Asserts that a started runner refuses a further call, one with a store and one without, and that neither calls its
    /// delegate.
    /// </summary>
    /// <param name="runner">The runner.</param>
    private async Task AssertSecondCallsAreRefusedAsync(QuePaxaVersionedRunner<string> runner)
    {
        LoopEndLog log = new();
        _ = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => RunEnds.Settled(runner.RunAsync(EphemeralPersistence.VersionedNode<string>(), log.Observe, TestContext.CancellationToken))).ConfigureAwait(false);
        _ = await Assert.ThrowsExactlyAsync<ArgumentNullException>(
            () => RunEnds.Settled(runner.RunAsync(null!, log.Observe, TestContext.CancellationToken))).ConfigureAwait(false);

        Assert.IsEmpty(log.Statuses);
    }


    /// <summary>Asserts how the end of a run completed a call it left open.</summary>
    /// <param name="runner">The ended runner.</param>
    /// <param name="call">The call.</param>
    /// <param name="outcome">How the run ended.</param>
    private async Task AssertAbandonedAsync(QuePaxaVersionedRunner<string> runner, Task<bool> call, Outcome outcome)
    {
        if(runner.LoopStatus.State == LoopState.Faulted)
        {
            await AssertFaultedByTheEndAsync(runner, call).ConfigureAwait(false);

            return;
        }

        RunEnds.AssertClosed(runner, TestContext.CancellationToken);
        OperationCanceledException cancelled = await Assert.ThrowsAsync<OperationCanceledException>(() => call).ConfigureAwait(false);
        Assert.AreEqual(outcome.RunnerToken, cancelled.CancellationToken);
    }


    /// <summary>Asserts that a faulted end faulted a call with the status the runner reads.</summary>
    /// <param name="runner">The ended runner.</param>
    /// <param name="call">The call.</param>
    private async Task AssertFaultedByTheEndAsync(QuePaxaVersionedRunner<string> runner, Task<bool> call)
    {
        RunEnds.AssertClosed(runner, TestContext.CancellationToken);
        LoopEndedException abandoned = await Assert.ThrowsExactlyAsync<LoopEndedException>(() => call).ConfigureAwait(false);

        Assert.AreSame(runner.LoopStatus, abandoned.Status);
        Assert.IsNotNull(abandoned.InnerException);
        Assert.AreSame(runner.LoopStatus.Failure, abandoned.InnerException);
    }


    /// <summary>
    /// Runs a runner to the given end on the calling thread, inside the call that starts it, and asserts that the run is
    /// over when that call returns.
    /// </summary>
    /// <param name="host">The node of the runner.</param>
    /// <param name="runner">The runner, which has not been started and holds a queued learn that owes a write.</param>
    /// <param name="end">The end.</param>
    /// <param name="observeLoopEnd">The delegate told of the end.</param>
    /// <returns>How the run ended.</returns>
    private async Task<Outcome> EndAsync(QuePaxaVersionedNode<string> host, QuePaxaVersionedRunner<string> runner, LoopEnd end, ObserveLoopEndDelegate observeLoopEnd)
    {
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        Exception? cause = end switch
        {
            LoopEnd.Cancelled => new OperationCanceledException(stop.Token),
            LoopEnd.Faulted => new IOException("The durable store is unavailable."),
            _ => null
        };
        PersistVersionedNodeDelegate<string>? persistNode = end switch
        {
            LoopEnd.Cancelled => (_, _) => StopInside(stop, cause!),
            LoopEnd.Faulted => (_, _) => throw cause!,
            LoopEnd.NullDelegate => null,
            _ => EphemeralPersistence.VersionedNode<string>()
        };
        if(end == LoopEnd.Completed)
        {
            runner.Complete();
        }

        QuePaxaVersionedRunner<string> owner = new(host);
        Task ownerRun = end == LoopEnd.RefusedClaim
            ? owner.RunAsync(EphemeralPersistence.VersionedNode<string>(), LoopEnds.Ignored, TestContext.CancellationToken)
            : Task.CompletedTask;

        Task run = RunEnds.Settled(runner.RunAsync(persistNode!, observeLoopEnd, stop.Token));
        Exception? thrown = run.IsCompletedSuccessfully ? null : await Assert.ThrowsAsync<Exception>(() => run).ConfigureAwait(false);

        RunEnds.Complete(owner, TestContext.CancellationToken);
        await ownerRun.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        return new Outcome(thrown, cause, run.IsCanceled, stop.Token);
    }


    /// <summary>A write that signals the loop's own token and gives up under it, so the loop is cancelled in its write.</summary>
    /// <param name="stop">The source of the loop's token.</param>
    /// <param name="cancellation">The cancellation the write ends with.</param>
    /// <returns>Nothing, because the write always throws.</returns>
    private static ValueTask StopInside(CancellationTokenSource stop, Exception cancellation)
    {
        CancelHere(stop);

        throw cancellation;
    }


    /// <summary>Signals a token on the calling thread, so that the loop ends on that thread.</summary>
    /// <param name="stop">The source of the token.</param>
    private static void CancelHere(CancellationTokenSource stop) => stop.Cancel();


    /// <summary>The state a runner reads after an end.</summary>
    /// <param name="end">The end.</param>
    /// <returns>The state.</returns>
    private static LoopState StateAfter(LoopEnd end) => end switch
    {
        LoopEnd.Completed => LoopState.Completed,
        LoopEnd.Cancelled => LoopState.Cancelled,
        _ => LoopState.Faulted
    };


    /// <summary>
    /// Runs one more runner with nothing to do over a node, which completes on a free node and faults on an owned one. Its
    /// queue is completed before the start, so an admitted run has ended when the call returns.
    /// </summary>
    /// <param name="host">The node.</param>
    /// <returns>The state the further runner reads after its run.</returns>
    private LoopState StateOfAFurtherRun(QuePaxaVersionedNode<string> host)
    {
        QuePaxaVersionedRunner<string> further = new(host);
        further.Complete();
        Task run = RunEnds.Settled(further.RunAsync(EphemeralPersistence.VersionedNode<string>(), LoopEnds.Ignored, TestContext.CancellationToken));
        _ = run.Exception;

        return further.LoopStatus.State;
    }


    /// <summary>Queues a learn that owes a write.</summary>
    /// <param name="runner">The runner.</param>
    /// <param name="version">The version of the learned record.</param>
    /// <returns>The task of the learn.</returns>
    private Task<bool> Learn(QuePaxaVersionedRunner<string> runner, ulong version)
    {
        return runner.LearnAsync(Record(version, Third), LearnDurability.Durable, TestContext.CancellationToken).AsTask();
    }


    private static QuePaxaVersionedNode<string> Host() => new(Configuration, Membership.Member(First), Record(4UL, Second));


    private static VersionedValue<string> Record(ulong version, ReplicaId writer)
    {
        return new VersionedValue<string>(new RegisterVersion(version), writer, ProposerEpoch.First, 0, Configuration, "committed");
    }


    private static ReplicaId Replica(byte id)
    {
        Span<byte> buffer = stackalloc byte[ReplicaId.Size];
        buffer[0] = id;

        return ReplicaId.FromSpan(buffer);
    }


    /// <summary>How a run ended.</summary>
    /// <param name="Thrown">What the call that ran the loop threw, or <see langword="null"/> when it returned.</param>
    /// <param name="Cause">What the store threw to end the loop, or <see langword="null"/> when the store did not end it.</param>
    /// <param name="IsCancelled">Whether the task of the run ended cancelled.</param>
    /// <param name="RunnerToken">The token the runner was started with.</param>
    private sealed record Outcome(Exception? Thrown, Exception? Cause, bool IsCancelled, CancellationToken RunnerToken);


    /// <summary>A store that holds every write until the test releases it or the loop's token is signalled.</summary>
    private sealed class HeldStore
    {
        private TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Whether a write has reached the store.</summary>
        public bool IsEntered { get; private set; }


        /// <summary>Lets every write complete.</summary>
        public void Release() => Released.SetResult();


        public async ValueTask PersistAsync(QuePaxaVersionedNodeState<string> state, CancellationToken cancellationToken)
        {
            IsEntered = true;
            await Released.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
