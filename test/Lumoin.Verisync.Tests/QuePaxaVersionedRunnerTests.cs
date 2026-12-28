using Lumoin.Verisync.Core;
using Lumoin.Verisync.Json;
using System.Buffers;
using System.Collections.Immutable;
using System.Text.Json;
using System.Threading.Channels;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// The versioned runner's suite. The subjects are the durability gate a reply waits on, the decline that
/// faults one call while the loop keeps serving, the learn that rides the same queue, and the abandonment
/// that faults every unanswered call when the loop ends — each pinned against the runner as a transport
/// host drives it, with every wait on the test's token so the harness can end a wedged loop.
/// </summary>
[TestClass]
internal sealed class QuePaxaVersionedRunnerTests
{
    public TestContext TestContext { get; set; } = null!;

    private static ReplicaId First { get; } = Replica(1);
    private static ReplicaId Second { get; } = Replica(2);
    private static ReplicaId Third { get; } = Replica(3);

    /// <summary>A replica outside the membership under test, which a removed host stands in for.</summary>
    private static ReplicaId Stranger { get; } = Replica(9);

    /// <summary>The host the membership admits for <see cref="First"/>, which every host here serves under.</summary>
    private static HostId FirstHost { get; } = Membership.Member(First);

    /// <summary>The host for <see cref="Stranger"/>, which no membership under test lists.</summary>
    private static HostId StrangerHost { get; } = Membership.Member(Stranger);

    /// <summary>
    /// The genesis membership every host in this suite runs under, and the membership every record it holds
    /// carries forward unchanged.
    /// </summary>
    private static QuePaxaConfiguration Configuration { get; } = QuePaxaConfiguration.CreateGenesis(Membership.Of(First, Second, Third));

    /// <summary>
    /// A membership over the same replicas in the same order on a different chain, which is what an
    /// independently bootstrapped cluster mints.
    /// </summary>
    private static QuePaxaConfiguration ForeignChain { get; } = QuePaxaConfiguration.CreateGenesis(Membership.Of(First, Second, Stranger)).Without(Stranger).With(Membership.Member(Third));

    private static RecorderStep Four { get; } = RecorderStep.RoundOnePhaseZero;
    private static RecorderStep Five { get; } = RecorderStep.FromRoundAndPhase(1, 1);


    [TestMethod]
    public async Task AReplyIsWithheldUntilThePersistReturns()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> runner = new(host);
        GatedStore store = new();
        Task run = runner.RunAsync(store.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken);

        Task<VersionedRecordReply<VersionedValue<string>>> call = runner.RecordAsync(Request(5UL, ProposalPriority.Lowest, Second, "a"), TestContext.CancellationToken).AsTask();

        await RunEnds.SignalledAsync(store.Entered.WaitAsync(TestContext.CancellationToken), call, TestContext.CancellationToken).ConfigureAwait(false);
        Assert.IsFalse(call.IsCompleted);

        store.Release.Release();
        VersionedRecordReply<VersionedValue<string>> reply = await call.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(new RegisterVersion(5UL), reply.Version);
        Assert.HasCount(1, store.States);

        RunEnds.Complete(runner, TestContext.CancellationToken);
        await run.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
    }


    /// <summary>
    /// The node stays readable beside its own loop, and every mutating touch still throws under the claim.
    /// </summary>
    /// <remarks>
    /// The export is what a wire host serves an operations endpoint from — which membership am I in, which
    /// version do I serve — without keeping a second reference beside the runner. It widens what a host can
    /// read and nothing it can interleave, because the ownership claim guards every mutating member for the
    /// life of the loop.
    /// </remarks>
    [TestMethod]
    public async Task TheNodeStaysReadableBesideItsOwnLoop()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> runner = new(host);
        Task run = runner.RunAsync(EphemeralPersistence.VersionedNode<string>(), LoopEnds.Ignored, TestContext.CancellationToken);

        //A served call proves the loop is live and the ownership claim installed, so the reads and the
        //refusal below are measured beside a genuinely running loop rather than before it.
        VersionedRecordReply<VersionedValue<string>> reply = await runner.RecordAsync(Request(5UL, ProposalPriority.Lowest, Second, "a"), TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(new RegisterVersion(5UL), reply.Version);
        Assert.AreSame(host, runner.Node);
        Assert.AreEqual(new RegisterVersion(5UL), runner.Node.Instance.Version);
        Assert.AreEqual(Configuration, runner.Node.Instance.Configuration);
        _ = Assert.ThrowsExactly<InvalidOperationException>(() => runner.Node.Learn(Record(5UL, First)));

        RunEnds.Complete(runner, TestContext.CancellationToken);
        await run.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
    }


    [TestMethod]
    public async Task ARequestThatChangesNothingCostsNoFurtherWriteAndIsStillAnswered()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> runner = new(host);
        RecordingStore store = new();
        Task run = runner.RunAsync(store.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken);

        VersionedRecordRequest<VersionedValue<string>> request = Request(5UL, ProposalPriority.Lowest, Second, "a");
        VersionedRecordReply<VersionedValue<string>> firstReply = await runner.RecordAsync(request, TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
        VersionedRecordReply<VersionedValue<string>> secondReply = await runner.RecordAsync(request, TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        //Two replies from one durable write: the redelivery changed nothing and the state it rests on was
        //already made durable, so a runner persisting per request rather than per changed state fails here.
        Assert.AreEqual(firstReply.Reply.Step, secondReply.Reply.Step);
        Assert.HasCount(1, store.States);

        RunEnds.Complete(runner, TestContext.CancellationToken);
        await run.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
    }


    [TestMethod]
    public async Task ARedeliveryAfterAFailedPersistWritesAgainBeforeItAnswers()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> failed = new(host);
        FailingStore failing = new();
        Task failedRun = failed.RunAsync(failing.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken);

        VersionedRecordRequest<VersionedValue<string>> request = Request(5UL, ProposalPriority.Lowest, Second, "a");
        Task<VersionedRecordReply<VersionedValue<string>>> failedCall = failed.RecordAsync(request, TestContext.CancellationToken).AsTask();

        await AssertAnsweredOrAbandonedAsync(failed, failedCall, failedRun).ConfigureAwait(false);
        LoopEndedException fault = await Assert.ThrowsExactlyAsync<LoopEndedException>(
            () => failedCall.WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);
        Assert.IsInstanceOfType<IOException>(fault.InnerException);
        _ = await Assert.ThrowsExactlyAsync<IOException>(() => failedRun.WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);
        Assert.AreEqual(1, failing.Attempts);

        QuePaxaRecorder<VersionedValue<string>> afterFailure = host.Recorder;
        QuePaxaVersionedRunner<string> fresh = new(host);
        RecordingStore store = new();
        Task freshRun = fresh.RunAsync(store.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken);

        VersionedRecordReply<VersionedValue<string>> reply = await fresh.RecordAsync(request, TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        //The redelivery changed nothing, so the same-instance premise the retried write rests on is pinned
        //inline: a gate comparing around the request rather than against what was written would skip here.
        Assert.AreSame(afterFailure, host.Recorder);
        Assert.HasCount(1, store.States);
        Assert.AreEqual(new RegisterVersion(5UL), reply.Version);

        VersionedRecordReply<VersionedValue<string>> third = await fresh.RecordAsync(request, TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(reply.Reply.Step, third.Reply.Step);
        Assert.HasCount(1, store.States);

        RunEnds.Complete(fresh, TestContext.CancellationToken);
        await freshRun.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
    }


    [TestMethod]
    public async Task AFailedPersistFaultsTheCallInsteadOfAnsweringIt()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> runner = new(host);
        FailingStore store = new();
        Task run = runner.RunAsync(store.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken);

        Task<VersionedRecordReply<VersionedValue<string>>> call = runner.RecordAsync(Request(5UL, ProposalPriority.Lowest, Second, "a"), TestContext.CancellationToken).AsTask();

        await AssertAnsweredOrAbandonedAsync(runner, call, run).ConfigureAwait(false);
        LoopEndedException fault = await Assert.ThrowsExactlyAsync<LoopEndedException>(
            () => call.WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);

        Assert.IsInstanceOfType<IOException>(fault.InnerException);
        Assert.AreEqual(TaskStatus.Faulted, call.Status);
        _ = await Assert.ThrowsExactlyAsync<IOException>(() => run.WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);
    }


    [TestMethod]
    public async Task AFailedPersistFaultsEveryQueuedCallInsteadOfLeavingThemSilent()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> runner = new(host);
        FailingStore store = new();

        Task<VersionedRecordReply<VersionedValue<string>>> first = runner.RecordAsync(Request(5UL, ProposalPriority.Lowest, Second, "a"), TestContext.CancellationToken).AsTask();
        Task<VersionedRecordReply<VersionedValue<string>>> second = runner.RecordAsync(Request(5UL, new ProposalPriority(7), Second, "b"), TestContext.CancellationToken).AsTask();
        Task<VersionedRecordReply<VersionedValue<string>>> third = runner.RecordAsync(Request(5UL, new ProposalPriority(9), Second, "c"), TestContext.CancellationToken).AsTask();

        Task run = runner.RunAsync(store.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken);

        //The waits observe the test's token, so the harness can end a runner that abandons nothing.
        await AssertAnsweredOrAbandonedAsync(runner, first, run).ConfigureAwait(false);
        _ = await Assert.ThrowsExactlyAsync<LoopEndedException>(() => first.WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);
        _ = await Assert.ThrowsExactlyAsync<LoopEndedException>(() => second.WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);
        _ = await Assert.ThrowsExactlyAsync<LoopEndedException>(() => third.WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);
        _ = await Assert.ThrowsExactlyAsync<IOException>(() => run.WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);
    }


    [TestMethod]
    public async Task ADeclineFaultsOnlyItsOwnCallAndTheHostKeepsServing()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> runner = new(host);
        RecordingStore store = new();
        Task run = runner.RunAsync(store.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken);

        _ = await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(
            () => runner.RecordAsync(Request(7UL, ProposalPriority.Lowest, Second, "above"), TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);

        VersionedRecordReply<VersionedValue<string>> reply = await runner.RecordAsync(Request(5UL, ProposalPriority.Lowest, Second, "live"), TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(new RegisterVersion(5UL), reply.Version);

        RunEnds.Complete(runner, TestContext.CancellationToken);
        await run.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
    }


    /// <summary>
    /// A chain refusal and an inner-version refusal fault their own calls and the loop keeps serving. Both are
    /// rules a filter reading the version alone cannot see: the request names the live version, so such a
    /// filter would call the host's refusal a defect and end the loop on the first one.
    /// </summary>
    /// <remarks>
    /// The write count is read only after <see cref="QuePaxaVersionedRunner{TValue}.Complete"/> and a drained
    /// loop, because a call's completion is no barrier for the dispatcher's own writes.
    /// </remarks>
    [TestMethod]
    public async Task AChainOrRecordDeclineFaultsItsOwnCallAndTheLoopKeepsServing()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> runner = new(host);
        RecordingStore store = new();
        Task run = runner.RunAsync(store.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken);

        //A record of another chain, addressed to the version this host does serve.
        _ = await Assert.ThrowsExactlyAsync<ArgumentException>(
            () => runner.RecordAsync(Carrying(5UL, 5UL, ForeignChain, ProposalPriority.Lowest, Second, "foreign"), TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);

        //A record whose own version disagrees with the envelope it arrived in.
        _ = await Assert.ThrowsExactlyAsync<ArgumentException>(
            () => runner.RecordAsync(Carrying(5UL, 4UL, Configuration, ProposalPriority.Lowest, Second, "torn"), TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);

        //The loop that faulted them is the one that answers this, which is the whole claim.
        VersionedRecordReply<VersionedValue<string>> reply = await runner.RecordAsync(Request(5UL, ProposalPriority.Lowest, Second, "live"), TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(new RegisterVersion(5UL), reply.Version);

        RunEnds.Complete(runner, TestContext.CancellationToken);
        await run.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        //One write, for the one request that was served: a refusal precedes every mutation, so it owes none.
        Assert.HasCount(1, store.States);
    }


    /// <summary>
    /// A record of another chain faults its own learn and the loop keeps serving. A loop that ended on it
    /// would take a host down for a defect at someone else's publisher, and the refusal is exactly what a
    /// publisher wired across two chains produces.
    /// </summary>
    /// <remarks>
    /// The fault stands beside the ordinary answer it must remain distinguishable from: a record of this
    /// host's own chain that does not advance reports false through the same call, so a caller reading the
    /// result alone could not tell a wiring defect from a repeated dissemination. The write count is read only
    /// after <see cref="QuePaxaVersionedRunner{TValue}.Complete"/> and a drained loop, because a call's
    /// completion is no barrier for the dispatcher's own writes.
    /// </remarks>
    [TestMethod]
    public async Task ALearnOfAnotherChainsRecordFaultsItsOwnCallAndTheLoopKeepsServing()
    {
        VersionedValue<string> held = Record(4UL, Second);
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, held);
        QuePaxaVersionedRunner<string> runner = new(host);
        RecordingStore store = new();
        Task run = runner.RunAsync(store.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken);

        //Strictly newer than the held record and over the same replicas in the same order, so the chain is the
        //only rule that can refuse it.
        VersionedValue<string> foreign = Record(5UL, Second, ForeignChain);

        ArgumentException refused = await Assert.ThrowsExactlyAsync<ArgumentException>(
            () => runner.LearnAsync(foreign, LearnDurability.InMemory, TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);

        Assert.AreEqual("committed", refused.ParamName);
        Assert.AreSame(held, host.Committed);

        //The ordinary answer through the same call, which a refusal reported as a result would be
        //indistinguishable from.
        Assert.IsFalse(await runner.LearnAsync(Record(4UL, Second), LearnDurability.InMemory, TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false));

        //The loop that faulted the refusal is the one that adopts this and answers the read, which is the
        //whole claim.
        Assert.IsTrue(await runner.LearnAsync(Record(5UL, Third), LearnDurability.InMemory, TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false));

        VersionedValue<string>? read = await runner.ReadCommittedAsync(TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(new RegisterVersion(5UL), read!.Version);

        RunEnds.Complete(runner, TestContext.CancellationToken);
        await run.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        //One write, for the read that persisted what the learn moved: the refusal owed none.
        Assert.HasCount(1, store.States);
    }


    /// <summary>
    /// A boundary push from a publisher wired to another chain is refused at the receiving host, which keeps
    /// the record and the membership it had. The seam records the arrival, so what refused the record is the
    /// host and not a seam that declined to hand it over.
    /// </summary>
    /// <remarks>
    /// The push names <see cref="LearnDurability.Durable"/> as a boundary push does, so the refusal is reached
    /// ahead of the durability gate rather than by a store that refused the write. The write count is read
    /// only after <see cref="QuePaxaVersionedRunner{TValue}.Complete"/> and a drained loop, because a call's
    /// completion is no barrier for the dispatcher's own writes.
    /// </remarks>
    [TestMethod]
    public async Task APushedRecordOfAnotherChainIsRefusedAndLeavesTheHostOnItsOwnChain()
    {
        VersionedValue<string> held = Record(4UL, Second);
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, held);
        QuePaxaVersionedRunner<string> runner = new(host);
        RecordingStore store = new();
        Task run = runner.RunAsync(store.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken);

        LearnSeamSpy seam = new(runner);
        PushingPublisher publisher = new(First, seam);

        //The conversion is the contract: this is what a deployment assigns where the register expects a push.
        PublishCommittedRecordDelegate<string> push = publisher.PublishAsync;

        //A record another chain decided, installing a membership of that chain, which is the shape a boundary
        //push carries and the one that would poison this host silently.
        VersionedValue<string> foreign = Record(5UL, Second, ForeignChain.With(Membership.Member(Stranger)));

        _ = await Assert.ThrowsExactlyAsync<ArgumentException>(
            () => push(foreign, [First], TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);

        //The push reached the seam and the seam handed the record over, so the refusal is the host's own act.
        Assert.HasCount(1, seam.Named);
        Assert.AreEqual(LearnDurability.Durable, seam.Named[0]);

        Assert.AreSame(held, host.Committed);
        Assert.AreEqual(Configuration, host.ActiveConfiguration);
        Assert.IsFalse(host.ActiveConfiguration.Contains(Stranger));

        //The loop kept serving, so this host's own chain still disseminates into it.
        Assert.IsTrue(await runner.LearnAsync(Record(5UL, Third, Configuration.With(Membership.Member(Stranger))), LearnDurability.InMemory, TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false));

        RunEnds.Complete(runner, TestContext.CancellationToken);
        await run.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        //One write, for the learn that installed a membership: the refused push owed none.
        Assert.HasCount(1, store.States);
        Assert.AreEqual(Configuration.Cluster, store.States[0].ActiveConfiguration.Cluster);
    }


    /// <summary>
    /// A host a configuration change removed declines every record request and its loop stays alive, because a
    /// removal is an operability rule rather than a failure. The host still learns, still checkpoints and still
    /// answers a catch-up read, which is how a removed host is decommissioned by its deployment rather than by
    /// crashing.
    /// </summary>
    /// <remarks>
    /// The write count is read only after <see cref="QuePaxaVersionedRunner{TValue}.Complete"/> and a drained
    /// loop, because a call's completion is no barrier for the dispatcher's own writes.
    /// </remarks>
    [TestMethod]
    public async Task AHostOutsideItsMembershipDeclinesAndItsLoopKeepsLearning()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, StrangerHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> runner = new(host);
        RecordingStore store = new();
        Task run = runner.RunAsync(store.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken);

        Assert.IsFalse(host.ActiveConfiguration.Contains(Stranger));

        _ = await Assert.ThrowsExactlyAsync<ArgumentException>(
            () => runner.RecordAsync(Request(5UL, ProposalPriority.Lowest, Second, "a"), TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);

        //The learn is what makes the loop's survival observable: a loop that ended on the decline would fault
        //this with the loop failure instead of adopting the record.
        Assert.IsTrue(await runner.LearnAsync(Record(5UL, Third), LearnDurability.InMemory, TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false));

        VersionedValue<string>? read = await runner.ReadCommittedAsync(TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(new RegisterVersion(5UL), read!.Version);

        RunEnds.Complete(runner, TestContext.CancellationToken);
        await run.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        //One write, for the read that persisted what the learn moved: the decline owed none.
        Assert.HasCount(1, store.States);
    }


    [TestMethod]
    public async Task ADeclineIsAFaultAndNeverAReply()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> runner = new(host);
        Task run = runner.RunAsync(EphemeralPersistence.VersionedNode<string>(), LoopEnds.Ignored, TestContext.CancellationToken);

        Task<VersionedRecordReply<VersionedValue<string>>> declined = runner.RecordAsync(Request(7UL, ProposalPriority.Lowest, Second, "above"), TestContext.CancellationToken).AsTask();

        ArgumentOutOfRangeException fault = await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(
            () => declined.WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);

        //The prohibition is absent code: no runner-defined decline type may exist, so the fault is exactly
        //the host's own exception and no version travels in a typed field a wire host could serialize.
        Assert.AreEqual(TaskStatus.Faulted, declined.Status);
        foreach(System.Reflection.PropertyInfo property in fault.GetType().GetProperties())
        {
            Assert.AreNotEqual(typeof(RegisterVersion), property.PropertyType);
        }

        RunEnds.Complete(runner, TestContext.CancellationToken);
        await run.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
    }


    [TestMethod]
    public async Task AnInMemoryLearnStillCostsNoWrite()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> runner = new(host);
        RecordingStore store = new();
        Task run = runner.RunAsync(store.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken);

        bool advanced = await runner.LearnAsync(Record(5UL, Third), LearnDurability.InMemory, TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        Assert.IsTrue(advanced);
        Assert.AreEqual(new RegisterVersion(6UL), host.LiveVersion);

        //The no-write assertion runs only after the loop has drained, because a learn's completion is set
        //before the dispatch finishes and an assert racing the loop can miss a write the mutant just made.
        RunEnds.Complete(runner, TestContext.CancellationToken);
        await run.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
        Assert.IsEmpty(store.States);
    }


    [TestMethod]
    public async Task ALearnedRecordIsDurableBeforeTheFirstReplyThatDependsOnIt()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> runner = new(host);
        GatedStore store = new();
        Task run = runner.RunAsync(store.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken);

        VersionedValue<string> learned = Record(5UL, Third);
        Assert.IsTrue(await runner.LearnAsync(learned, LearnDurability.InMemory, TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false));

        Task<VersionedRecordReply<VersionedValue<string>>> call = runner.RecordAsync(Request(6UL, ProposalPriority.Lowest, Third, "a"), TestContext.CancellationToken).AsTask();

        await RunEnds.SignalledAsync(store.Entered.WaitAsync(TestContext.CancellationToken), call, TestContext.CancellationToken).ConfigureAwait(false);
        Assert.IsFalse(call.IsCompleted);

        store.Release.Release();
        VersionedRecordReply<VersionedValue<string>> reply = await call.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(new RegisterVersion(6UL), reply.Version);
        Assert.HasCount(1, store.States);
        Assert.AreSame(learned, store.States[0].Committed);
        Assert.AreEqual(new RegisterVersion(6UL), store.States[0].RecorderVersion);

        RunEnds.Complete(runner, TestContext.CancellationToken);
        await run.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
    }


    [TestMethod]
    public async Task ARestoredHostCostsNoWriteForARequestItAlreadyRecorded()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> runner = new(host);
        RecordingStore store = new();
        Task run = runner.RunAsync(store.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken);

        VersionedRecordRequest<VersionedValue<string>> request = Request(5UL, ProposalPriority.Lowest, Second, "a");
        _ = await runner.RecordAsync(request, TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
        RunEnds.Complete(runner, TestContext.CancellationToken);
        await run.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
        Assert.HasCount(1, store.States);

        QuePaxaVersionedNode<string> restored = QuePaxaVersionedNode<string>.FromState(Configuration, FirstHost, store.States[0]);
        QuePaxaVersionedRunner<string> fresh = new(restored);
        RecordingStore after = new();
        Task freshRun = fresh.RunAsync(after.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken);

        VersionedRecordReply<VersionedValue<string>> reply = await fresh.RecordAsync(request, TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(new RegisterVersion(5UL), reply.Version);
        Assert.IsEmpty(after.States);

        RunEnds.Complete(fresh, TestContext.CancellationToken);
        await freshRun.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
    }


    [TestMethod]
    public async Task ARepeatedDisseminationIsAdoptedSilently()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> runner = new(host);
        RecordingStore store = new();
        Task run = runner.RunAsync(store.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken);

        Assert.IsTrue(await runner.LearnAsync(Record(5UL, Third), LearnDurability.InMemory, TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false));
        Assert.IsFalse(await runner.LearnAsync(Record(5UL, Third), LearnDurability.InMemory, TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false));
        Assert.IsFalse(await runner.LearnAsync(Record(4UL, Second), LearnDurability.InMemory, TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false));

        Assert.AreEqual(new RegisterVersion(6UL), host.LiveVersion);

        //Asserted after the drain for the same reason the lone-learn vector is: no assert may race the loop.
        RunEnds.Complete(runner, TestContext.CancellationToken);
        await run.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
        Assert.IsEmpty(store.States);
    }


    [TestMethod]
    public async Task OverlappingCallsAreServedOneAtATimeAndEachGetsItsOwnReply()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> runner = new(host);
        RecordingStore store = new();

        Task<VersionedRecordReply<VersionedValue<string>>> first = runner.RecordAsync(Request(5UL, Four, ProposalPriority.Lowest, Second, "a"), TestContext.CancellationToken).AsTask();
        Task<VersionedRecordReply<VersionedValue<string>>> second = runner.RecordAsync(Request(5UL, Five, ProposalPriority.Lowest, Second, "a"), TestContext.CancellationToken).AsTask();

        Task run = runner.RunAsync(store.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken);

        //Each task's reply carries the step its own call produced, which is the per-call correlation the
        //endpoint delegate demands, and the persisted states advance one at a time in arrival order.
        Assert.AreEqual(Four, (await first.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false)).Reply.Step);
        Assert.AreEqual(Five, (await second.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false)).Reply.Step);
        Assert.HasCount(2, store.States);
        Assert.AreEqual(Four, store.States[0].Recorder.Step);
        Assert.AreEqual(Five, store.States[1].Recorder.Step);

        RunEnds.Complete(runner, TestContext.CancellationToken);
        await run.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
    }


    [TestMethod]
    public async Task ACallCancelledByItsOwnTokenCompletesInsteadOfHanging()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> runner = new(host);
        GatedStore store = new();
        Task run = runner.RunAsync(store.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken);

        Task<VersionedRecordReply<VersionedValue<string>>> held = runner.RecordAsync(Request(5UL, Four, ProposalPriority.Lowest, Second, "a"), TestContext.CancellationToken).AsTask();
        await RunEnds.SignalledAsync(store.Entered.WaitAsync(TestContext.CancellationToken), held, TestContext.CancellationToken).ConfigureAwait(false);

        using CancellationTokenSource cancellation = new();
        Task<VersionedRecordReply<VersionedValue<string>>> cancelled = runner.RecordAsync(Request(5UL, Five, ProposalPriority.Lowest, Second, "a"), cancellation.Token).AsTask();
        await cancellation.CancelAsync().ConfigureAwait(false);

        _ = await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => cancelled.WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);

        //The cancelled call's queued work still runs, which is the safe direction: recording it twice is
        //the identity, while dropping it would make the host's state depend on a caller's patience.
        store.Release.Release();
        _ = await held.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
        await store.Entered.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
        store.Release.Release();

        RunEnds.Complete(runner, TestContext.CancellationToken);
        await run.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
        Assert.HasCount(2, store.States);
    }


    [TestMethod]
    public async Task TheLoopRunsOnceAndARestartTakesAFreshRunner()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> runner = new(host);
        Task run = runner.RunAsync(EphemeralPersistence.VersionedNode<string>(), LoopEnds.Ignored, TestContext.CancellationToken);

        _ = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => RunEnds.Settled(runner.RunAsync(EphemeralPersistence.VersionedNode<string>(), LoopEnds.Ignored, TestContext.CancellationToken))).ConfigureAwait(false);

        RunEnds.Complete(runner, TestContext.CancellationToken);
        await run.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        //With the loop ended the node's claim is released, so the once-only guard is the only rule that can
        //refuse here: a reordering that took the claim before the guard would be invisible without this arm.
        _ = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => RunEnds.Settled(runner.RunAsync(EphemeralPersistence.VersionedNode<string>(), LoopEnds.Ignored, TestContext.CancellationToken))).ConfigureAwait(false);
    }


    [TestMethod]
    public async Task WorkQueuedAfterCompletionFailsFastInsteadOfHanging()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> runner = new(host);
        Task run = runner.RunAsync(EphemeralPersistence.VersionedNode<string>(), LoopEnds.Ignored, TestContext.CancellationToken);
        RunEnds.Complete(runner, TestContext.CancellationToken);
        await run.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        _ = await Assert.ThrowsExactlyAsync<ChannelClosedException>(
            () => runner.RecordAsync(Request(5UL, ProposalPriority.Lowest, Second, "a"), TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);
        _ = await Assert.ThrowsExactlyAsync<ChannelClosedException>(
            () => runner.LearnAsync(Record(5UL, Third), LearnDurability.InMemory, TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);
        _ = await Assert.ThrowsExactlyAsync<ChannelClosedException>(
            () => runner.MakeDurableAsync(TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);

        //The same fail-fast holds after a loop that ended on a failed write, so a producer never parks on a
        //runner that will not dispatch again.
        QuePaxaVersionedNode<string> second = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> failed = new(second);
        FailingStore store = new();
        Task failedRun = failed.RunAsync(store.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken);
        Task<VersionedRecordReply<VersionedValue<string>>> call = failed.RecordAsync(Request(5UL, ProposalPriority.Lowest, Second, "a"), TestContext.CancellationToken).AsTask();

        await AssertAnsweredOrAbandonedAsync(failed, call, failedRun).ConfigureAwait(false);
        _ = await Assert.ThrowsExactlyAsync<LoopEndedException>(() => call.WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);
        _ = await Assert.ThrowsExactlyAsync<IOException>(() => failedRun.WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);
        _ = await Assert.ThrowsExactlyAsync<ChannelClosedException>(
            () => failed.RecordAsync(Request(5UL, ProposalPriority.Lowest, Second, "b"), TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);
    }


    [TestMethod]
    public async Task QueuedWorkTakesEffectOnlyWhenTheLoopDispatchesIt()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> runner = new(host);
        VersionedValue<string>? committed = host.Committed;
        QuePaxaRecorder<VersionedValue<string>> recorder = host.Recorder;

        Task<VersionedRecordReply<VersionedValue<string>>> call = runner.RecordAsync(Request(5UL, ProposalPriority.Lowest, Second, "a"), TestContext.CancellationToken).AsTask();
        Task<bool> learn = runner.LearnAsync(Record(5UL, Third), LearnDurability.InMemory, TestContext.CancellationToken).AsTask();

        Assert.IsFalse(call.IsCompleted);
        Assert.IsFalse(learn.IsCompleted);
        Assert.AreSame(committed, host.Committed);
        Assert.AreSame(recorder, host.Recorder);

        Task run = runner.RunAsync(EphemeralPersistence.VersionedNode<string>(), LoopEnds.Ignored, TestContext.CancellationToken);

        _ = await call.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
        Assert.IsTrue(await learn.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false));
        Assert.AreEqual(new RegisterVersion(6UL), host.LiveVersion);

        RunEnds.Complete(runner, TestContext.CancellationToken);
        await run.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
    }


    [TestMethod]
    public async Task AHostRestartedFromWhatTheRunnerWroteAnswersTheSameWay()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> runner = new(host);
        SerializingStore store = new();
        Task run = runner.RunAsync(store.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken);

        VersionedRecordRequest<VersionedValue<string>> request = Request(5UL, ProposalPriority.Lowest, Second, "a");
        VersionedRecordReply<VersionedValue<string>> before = await runner.RecordAsync(request, TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
        RunEnds.Complete(runner, TestContext.CancellationToken);
        await run.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        QuePaxaVersionedNodeState<string> state = QuePaxaMessageJson.CreateVersionedNodeStateDeserializer(ReadValue)(new ReadOnlySequence<byte>(store.Bytes!));
        QuePaxaVersionedNode<string> restored = QuePaxaVersionedNode<string>.FromState(Configuration, FirstHost, state);
        QuePaxaVersionedRunner<string> fresh = new(restored);
        RecordingStore after = new();
        Task freshRun = fresh.RunAsync(after.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken);

        VersionedRecordReply<VersionedValue<string>> replayed = await fresh.RecordAsync(request, TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(before.Version, replayed.Version);
        Assert.AreEqual(before.Reply.Step, replayed.Reply.Step);
        Assert.AreEqual(before.Reply.First.Key, replayed.Reply.First.Key);
        Assert.IsEmpty(after.States);

        RunEnds.Complete(fresh, TestContext.CancellationToken);
        await freshRun.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
    }


    [TestMethod]
    public async Task EphemeralPersistenceAnswersImmediatelyAndCheckpointsAreNoOps()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> runner = new(host);
        Task run = runner.RunAsync(EphemeralPersistence.VersionedNode<string>(), LoopEnds.Ignored, TestContext.CancellationToken);

        VersionedRecordReply<VersionedValue<string>> reply = await runner.RecordAsync(Request(5UL, ProposalPriority.Lowest, Second, "a"), TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
        await runner.MakeDurableAsync(TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(new RegisterVersion(5UL), reply.Version);

        RunEnds.Complete(runner, TestContext.CancellationToken);
        await run.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
    }


    [TestMethod]
    public async Task ADeclineOnAHostPastTheFailedWriteCostsNoWriteAndLeavesTheStateAlone()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> runner = new(host);
        RecordingStore store = new();
        Task run = runner.RunAsync(store.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken);

        //The learn moves the host past its durable baseline without a checkpoint, so the no-write assertion
        //below reaches the arm where a wrongly-placed gate would actually fire. The durability must stay
        //in-memory: a durable learn checkpoints the host and deletes the vector's whole subject.
        Assert.IsTrue(await runner.LearnAsync(Record(5UL, Third), LearnDurability.InMemory, TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false));
        VersionedValue<string>? committed = host.Committed;
        QuePaxaRecorder<VersionedValue<string>> recorder = host.Recorder;

        _ = await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(
            () => runner.RecordAsync(Request(5UL, ProposalPriority.Lowest, Second, "closed"), TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);

        Assert.IsEmpty(store.States);
        Assert.AreSame(committed, host.Committed);
        Assert.AreSame(recorder, host.Recorder);

        RunEnds.Complete(runner, TestContext.CancellationToken);
        await run.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
    }


    [TestMethod]
    public async Task ASpentHostDeclinesEachCallAndTheLoopKeepsServing()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(RegisterVersion.MaxValue.Value - 1, Second));
        QuePaxaVersionedRunner<string> runner = new(host);
        RecordingStore store = new();
        Task run = runner.RunAsync(store.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken);

        //The learn must owe no write: the snapshot of a spent host throws, and the loop this vector needs alive
        //ends before it can decline anything. So the durability is in-memory and the host holds the version just
        //below the last one, because a learn that skips a version owes a write.
        Assert.IsTrue(await runner.LearnAsync(new VersionedValue<string>(RegisterVersion.MaxValue, Third, ProposerEpoch.First, 0, Configuration, "spent"), LearnDurability.InMemory, TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false));

        //The spent-range refusal is a different exception type than the version mismatch, and both must
        //fault their own call: a decline filter narrowed to the range type would end the loop here instead.
        _ = await Assert.ThrowsExactlyAsync<ConsensusRefusedException>(
            () => runner.RecordAsync(Request(5UL, ProposalPriority.Lowest, Second, "a"), TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);
        _ = await Assert.ThrowsExactlyAsync<ConsensusRefusedException>(
            () => runner.RecordAsync(Request(6UL, ProposalPriority.Lowest, Second, "b"), TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);

        Assert.IsEmpty(store.States);

        RunEnds.Complete(runner, TestContext.CancellationToken);
        await run.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
    }


    [TestMethod]
    public async Task RunnerCancellationCancelsPendingCallsRatherThanFaultingThem()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> runner = new(host);
        GatedStore store = new();
        using CancellationTokenSource cancellation = new();
        Task run = runner.RunAsync(store.PersistAsync, LoopEnds.Ignored, cancellation.Token);

        Task<VersionedRecordReply<VersionedValue<string>>> held = runner.RecordAsync(Request(5UL, Four, ProposalPriority.Lowest, Second, "a"), TestContext.CancellationToken).AsTask();
        await RunEnds.SignalledAsync(store.Entered.WaitAsync(TestContext.CancellationToken), held, TestContext.CancellationToken).ConfigureAwait(false);
        Task<VersionedRecordReply<VersionedValue<string>>> queued = runner.RecordAsync(Request(5UL, Five, ProposalPriority.Lowest, Second, "a"), TestContext.CancellationToken).AsTask();

        await cancellation.CancelAsync().ConfigureAwait(false);

        //A stopped host reads as cancelled and a refusing one as faulted, and a caller must be able to tell
        //them apart, so neither pending call may surface the stop as a fault.
        await AssertAnsweredOrAbandonedAsync(runner, held, run).ConfigureAwait(false);
        TaskCanceledException first = await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => held.WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);
        TaskCanceledException second = await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => queued.WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);

        Assert.AreEqual(cancellation.Token, first.CancellationToken);
        Assert.AreEqual(cancellation.Token, second.CancellationToken);

        //The loop's own task surfaces whichever cancellation exception the interrupted await threw, so the
        //exact subtype is the await's business; the pending calls above are the exact-type contract.
        _ = await Assert.ThrowsAsync<OperationCanceledException>(() => run.WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);
    }


    /// <summary>
    /// A queued record call exposes the completion task named by cancellation when the runner stops before dispatch.
    /// </summary>
    [TestMethod]
    public async Task AQueuedRecordCallKeepsItsCompletionTaskWhenTheRunnerStopsBeforeDispatch()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> runner = new(host);
        CancellationToken stop = new(canceled: true);
        Task<VersionedRecordReply<VersionedValue<string>>> call = runner.RecordAsync(
            Request(5UL, Four, ProposalPriority.Lowest, Second, "a"), TestContext.CancellationToken).AsTask();

        _ = await Assert.ThrowsAsync<OperationCanceledException>(
            () => runner.RunAsync(EphemeralPersistence.VersionedNode<string>(), LoopEnds.Ignored, stop)).ConfigureAwait(false);
        await AssertQueueClosedAsync(runner).ConfigureAwait(false);
        TaskCanceledException cancelled = await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => call).ConfigureAwait(false);

        Assert.AreSame(call, cancelled.Task);
        Assert.AreEqual(stop, cancelled.CancellationToken);
    }


    /// <summary>
    /// A queued catch-up read exposes the completion task named by cancellation when the runner stops before dispatch.
    /// </summary>
    [TestMethod]
    public async Task AQueuedCatchUpReadKeepsItsCompletionTaskWhenTheRunnerStopsBeforeDispatch()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> runner = new(host);
        CancellationToken stop = new(canceled: true);
        Task<VersionedValue<string>?> call = runner.ReadCommittedAsync(TestContext.CancellationToken).AsTask();

        _ = await Assert.ThrowsAsync<OperationCanceledException>(
            () => runner.RunAsync(EphemeralPersistence.VersionedNode<string>(), LoopEnds.Ignored, stop)).ConfigureAwait(false);
        await AssertQueueClosedAsync(runner).ConfigureAwait(false);
        TaskCanceledException cancelled = await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => call).ConfigureAwait(false);

        Assert.AreSame(call, cancelled.Task);
        Assert.AreEqual(stop, cancelled.CancellationToken);
    }


    /// <summary>
    /// A queued checkpoint exposes the completion task named by cancellation when the runner stops before dispatch.
    /// </summary>
    [TestMethod]
    public async Task AQueuedCheckpointKeepsItsCompletionTaskWhenTheRunnerStopsBeforeDispatch()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> runner = new(host);
        CancellationToken stop = new(canceled: true);
        Task call = runner.MakeDurableAsync(TestContext.CancellationToken).AsTask();

        _ = await Assert.ThrowsAsync<OperationCanceledException>(
            () => runner.RunAsync(EphemeralPersistence.VersionedNode<string>(), LoopEnds.Ignored, stop)).ConfigureAwait(false);
        await AssertQueueClosedAsync(runner).ConfigureAwait(false);
        TaskCanceledException cancelled = await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => call).ConfigureAwait(false);

        Assert.AreSame(call, cancelled.Task);
        Assert.AreEqual(stop, cancelled.CancellationToken);
    }


    /// <summary>
    /// A queued learn exposes the completion task named by cancellation when the runner stops before dispatch.
    /// </summary>
    [TestMethod]
    public async Task AQueuedLearnKeepsItsCompletionTaskWhenTheRunnerStopsBeforeDispatch()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> runner = new(host);
        CancellationToken stop = new(canceled: true);
        Task<bool> call = runner.LearnAsync(Record(5UL, Second), LearnDurability.InMemory, TestContext.CancellationToken).AsTask();

        _ = await Assert.ThrowsAsync<OperationCanceledException>(
            () => runner.RunAsync(EphemeralPersistence.VersionedNode<string>(), LoopEnds.Ignored, stop)).ConfigureAwait(false);
        await AssertQueueClosedAsync(runner).ConfigureAwait(false);
        TaskCanceledException cancelled = await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => call).ConfigureAwait(false);

        Assert.AreSame(call, cancelled.Task);
        Assert.AreEqual(stop, cancelled.CancellationToken);
    }


    [TestMethod]
    public async Task ADeclinedCallKeepsItsFaultWhenTheLoopLaterEnds()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> runner = new(host);
        FailingStore store = new();
        Task run = runner.RunAsync(store.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken);

        Task<VersionedRecordReply<VersionedValue<string>>> declined = runner.RecordAsync(Request(7UL, ProposalPriority.Lowest, Second, "above"), TestContext.CancellationToken).AsTask();
        _ = await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() => declined.WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);

        Task<VersionedRecordReply<VersionedValue<string>>> failing = runner.RecordAsync(Request(5UL, ProposalPriority.Lowest, Second, "a"), TestContext.CancellationToken).AsTask();
        await AssertAnsweredOrAbandonedAsync(runner, failing, run).ConfigureAwait(false);
        _ = await Assert.ThrowsExactlyAsync<LoopEndedException>(() => failing.WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);
        _ = await Assert.ThrowsExactlyAsync<IOException>(() => run.WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);

        //The abandonment must not rewrite a call that already answered for itself.
        _ = await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() => declined.WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);
    }


    [TestMethod]
    public async Task NullArgumentsAreRefused()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() => _ = new QuePaxaVersionedRunner<string>(null!));

        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> runner = new(host);

        //Behind a completed queue an accepted null is answered at once, and with another exception.
        runner.Complete();

        _ = await Assert.ThrowsExactlyAsync<ArgumentNullException>(async () => _ = await runner.RecordAsync(null!, TestContext.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
        _ = await Assert.ThrowsExactlyAsync<ArgumentNullException>(async () => _ = await runner.LearnAsync(null!, LearnDurability.InMemory, TestContext.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
    }


    [TestMethod]
    public async Task ASecondRunnerOverAnOwnedNodeIsRefusedAndTheFirstKeepsServing()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> owner = new(host);
        QuePaxaVersionedRunner<string> intruder = new(host);
        Task run = owner.RunAsync(EphemeralPersistence.VersionedNode<string>(), LoopEnds.Ignored, TestContext.CancellationToken);

        //The intruder's own once-only guard is untouched, so the node's claim is the only rule that can
        //refuse this loop and a sibling guard cannot stand in for it. The wait observes the test's token like
        //every other in this suite, because a loop that is admitted rather than refused never completes on its
        //own.
        _ = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => RunEnds.Settled(intruder.RunAsync(EphemeralPersistence.VersionedNode<string>(), LoopEnds.Ignored, TestContext.CancellationToken))).ConfigureAwait(false);

        //A direct call reads whether the refused claim survived, which serving cannot: the loop drives the
        //ungated cores and would keep answering over a node whose claim the intruder had dropped.
        Assert.ThrowsExactly<InvalidOperationException>(() => _ = host.Handle(Request(5UL, ProposalPriority.Lowest, Second, "direct")));

        VersionedRecordReply<VersionedValue<string>> reply = await owner.RecordAsync(Request(5UL, ProposalPriority.Lowest, Second, "a"), TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(new RegisterVersion(5UL), reply.Version);

        RunEnds.Complete(owner, TestContext.CancellationToken);
        await run.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
    }


    [TestMethod]
    public async Task ARunnerRefusedTheClaimFaultsItsQueuedCallsAndLeavesTheOwnerItsNode()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> owner = new(host);
        QuePaxaVersionedRunner<string> intruder = new(host);
        Task run = owner.RunAsync(EphemeralPersistence.VersionedNode<string>(), LoopEnds.Ignored, TestContext.CancellationToken);

#pragma warning disable RS0030 // Only an uncancellable call hands back the loop's own source, whose completion is readable without waiting on a continuation.
        Task<VersionedRecordReply<VersionedValue<string>>> queued = intruder.RecordAsync(Request(5UL, ProposalPriority.Lowest, Second, "a"), CancellationToken.None).AsTask();
#pragma warning restore RS0030

        InvalidOperationException refused = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => RunEnds.Settled(intruder.RunAsync(EphemeralPersistence.VersionedNode<string>(), LoopEnds.Ignored, TestContext.CancellationToken))).ConfigureAwait(false);

        Assert.IsTrue(queued.IsCompleted);
        LoopEndedException abandoned = await Assert.ThrowsExactlyAsync<LoopEndedException>(() => queued).ConfigureAwait(false);
        Assert.AreSame(refused, abandoned.InnerException);

        Assert.ThrowsExactly<InvalidOperationException>(() => _ = host.Handle(Request(5UL, ProposalPriority.Lowest, Second, "direct")));
        VersionedRecordReply<VersionedValue<string>> reply = await owner.RecordAsync(Request(5UL, ProposalPriority.Lowest, Second, "a"), TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(new RegisterVersion(5UL), reply.Version);

        RunEnds.Complete(owner, TestContext.CancellationToken);
        await run.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
    }


    [TestMethod]
    public async Task AFreshRunnerTakesTheNodeOnceTheFirstLoopHasEnded()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> completed = new(host);
        Task completedRun = completed.RunAsync(EphemeralPersistence.VersionedNode<string>(), LoopEnds.Ignored, TestContext.CancellationToken);
        RunEnds.Complete(completed, TestContext.CancellationToken);
        await completedRun.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        //The claim is released before the loop's task completes, which is what lets the fresh runner take it.
        QuePaxaVersionedRunner<string> afterDrain = new(host);
        Task afterDrainRun = afterDrain.RunAsync(EphemeralPersistence.VersionedNode<string>(), LoopEnds.Ignored, TestContext.CancellationToken);
        VersionedRecordReply<VersionedValue<string>> served = await afterDrain.RecordAsync(Request(5UL, ProposalPriority.Lowest, Second, "a"), TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(new RegisterVersion(5UL), served.Version);

        RunEnds.Complete(afterDrain, TestContext.CancellationToken);
        await afterDrainRun.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        //The failure exit takes the same path, which is the shape the documented restart after a failed write
        //rests on: the claim is released on every end and not at the drained end of the loop alone.
        QuePaxaVersionedNode<string> failedHost = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> failed = new(failedHost);
        FailingStore failing = new();
        Task failedRun = failed.RunAsync(failing.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken);
        Task<VersionedRecordReply<VersionedValue<string>>> failedCall = failed.RecordAsync(Request(5UL, ProposalPriority.Lowest, Second, "a"), TestContext.CancellationToken).AsTask();

        await AssertAnsweredOrAbandonedAsync(failed, failedCall, failedRun).ConfigureAwait(false);
        _ = await Assert.ThrowsExactlyAsync<LoopEndedException>(() => failedCall.WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);
        _ = await Assert.ThrowsExactlyAsync<IOException>(() => failedRun.WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);

        QuePaxaVersionedRunner<string> afterFailure = new(failedHost);
        RecordingStore store = new();
        Task afterFailureRun = afterFailure.RunAsync(store.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken);
        VersionedRecordReply<VersionedValue<string>> retried = await afterFailure.RecordAsync(Request(5UL, ProposalPriority.Lowest, Second, "a"), TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(new RegisterVersion(5UL), retried.Version);

        RunEnds.Complete(afterFailure, TestContext.CancellationToken);
        await afterFailureRun.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        Assert.HasCount(1, store.States);
    }


    [TestMethod]
    public async Task ARefusedSecondRunAsyncDoesNotReleaseTheOwnersClaim()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> owner = new(host);
        Task run = owner.RunAsync(EphemeralPersistence.VersionedNode<string>(), LoopEnds.Ignored, TestContext.CancellationToken);

        //Both refusals are awaited under a bound, because a call admitted where it should have been refused
        //returns a loop that runs until the queue closes, and an unbounded await would wedge here instead of
        //reddening.
        _ = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => RunEnds.Settled(owner.RunAsync(EphemeralPersistence.VersionedNode<string>(), LoopEnds.Ignored, TestContext.CancellationToken))).ConfigureAwait(false);

        //A once-only refusal that reached a release would drop the claim the running loop still holds, so
        //the second runner is what reads whether the refusal path released anything.
        QuePaxaVersionedRunner<string> intruder = new(host);

        _ = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => RunEnds.Settled(intruder.RunAsync(EphemeralPersistence.VersionedNode<string>(), LoopEnds.Ignored, TestContext.CancellationToken))).ConfigureAwait(false);

        RunEnds.Complete(owner, TestContext.CancellationToken);
        await run.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
    }


    [TestMethod]
    public async Task ADirectCheckpointOnAnOwnedHostIsRefused()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> runner = new(host);
        RecordingStore store = new();
        Task run = runner.RunAsync(store.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken);

        //The learn leaves the host owing a write, so the refused checkpoint is observable as a write that
        //never happened rather than as one the gate would have skipped anyway.
        Assert.IsTrue(await runner.LearnAsync(Record(5UL, Third), LearnDurability.InMemory, TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false));

        //The delegate is non-null, so the null guard cannot be the rule that fires here.
        _ = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            async () => await host.MakeDurableAsync(store.PersistAsync, TestContext.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);

        RunEnds.Complete(runner, TestContext.CancellationToken);
        await run.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
        Assert.IsEmpty(store.States);

        //The same call on the now-unowned host succeeds, so ownership is the only difference between them.
        await host.MakeDurableAsync(store.PersistAsync, TestContext.CancellationToken).ConfigureAwait(false);

        Assert.HasCount(1, store.States);
    }


    [TestMethod]
    public async Task ADirectHandleOnAnOwnedHostIsRefused()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> runner = new(host);
        Task run = runner.RunAsync(EphemeralPersistence.VersionedNode<string>(), LoopEnds.Ignored, TestContext.CancellationToken);
        QuePaxaRecorder<VersionedValue<string>> before = host.Recorder;

        //The request names the LIVE version, so neither the version refusal nor the spent-range one can fire
        //and the latch is the only rule left. A vector that tripped a sibling guard would pin nothing.
        Assert.ThrowsExactly<InvalidOperationException>(() => _ = host.Handle(Request(5UL, ProposalPriority.Lowest, Second, "a")));
        Assert.AreSame(before, host.Recorder);

        RunEnds.Complete(runner, TestContext.CancellationToken);
        await run.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        _ = host.Handle(Request(5UL, ProposalPriority.Lowest, Second, "a"));

        Assert.AreNotSame(before, host.Recorder);
    }


    [TestMethod]
    public async Task ADirectLearnOnAnOwnedHostIsRefused()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> runner = new(host);
        Task run = runner.RunAsync(EphemeralPersistence.VersionedNode<string>(), LoopEnds.Ignored, TestContext.CancellationToken);
        VersionedValue<string>? committed = host.Committed;
        VersionedValue<string> advancing = Record(5UL, Third);

        //The record is non-null and strictly newer, so neither the null guard nor the non-advancing arm is
        //what refuses it.
        Assert.ThrowsExactly<InvalidOperationException>(() => _ = host.Learn(advancing));
        Assert.AreSame(committed, host.Committed);

        RunEnds.Complete(runner, TestContext.CancellationToken);
        await run.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        Assert.IsTrue(host.Learn(advancing));
        Assert.AreSame(advancing, host.Committed);
    }


    [TestMethod]
    public async Task ToStateOnAnOwnedHostIsRefused()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> runner = new(host);
        Task run = runner.RunAsync(EphemeralPersistence.VersionedNode<string>(), LoopEnds.Ignored, TestContext.CancellationToken);

        //The host is not spent, so the snapshot's own live-version throw cannot fire and the latch is the
        //only rule left. A snapshot is the one composite read on this surface: it pairs a record with the
        //register of the instance that record implies, and a learn replaces those two in two stores, so a
        //reader beside the loop can produce exactly the torn pairing FromState exists to refuse.
        Assert.ThrowsExactly<InvalidOperationException>(() => _ = host.ToState());

        RunEnds.Complete(runner, TestContext.CancellationToken);
        await run.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        QuePaxaVersionedNodeState<string> snapshot = host.ToState();

        Assert.AreSame(host.Committed, snapshot.Committed);
        Assert.AreEqual(new RegisterVersion(5UL), snapshot.RecorderVersion);
    }


    [TestMethod]
    public async Task ADurableLearnIsPersistedBeforeItCompletes()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> runner = new(host);
        GatedStore store = new();
        Task run = runner.RunAsync(store.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken);

        VersionedValue<string> learned = Record(5UL, Third);
        Task<bool> learn = runner.LearnAsync(learned, LearnDurability.Durable, TestContext.CancellationToken).AsTask();

        await RunEnds.SignalledAsync(store.Entered.WaitAsync(TestContext.CancellationToken), learn, TestContext.CancellationToken).ConfigureAwait(false);
        Assert.IsFalse(learn.IsCompleted);

        store.Release.Release();

        //Order, not count: the adoption is reported only after the write the caller asked for has returned.
        Assert.IsTrue(await learn.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false));
        Assert.HasCount(1, store.States);
        Assert.AreSame(learned, store.States[0].Committed);
        Assert.AreEqual(new RegisterVersion(6UL), store.States[0].RecorderVersion);

        RunEnds.Complete(runner, TestContext.CancellationToken);
        await run.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
    }


    [TestMethod]
    public async Task ACallerDrivenCheckpointAfterAnInMemoryLearnIsStillTheEscapeHatch()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> runner = new(host);
        RecordingStore store = new();
        Task run = runner.RunAsync(store.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken);

        VersionedValue<string> learned = Record(5UL, Third);
        Assert.IsTrue(await runner.LearnAsync(learned, LearnDurability.InMemory, TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false));
        await runner.MakeDurableAsync(TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        //The durability parameter added an option rather than replacing the checkpoint, which stays the path
        //for a host that learns in memory and acknowledges the dissemination later.
        Assert.HasCount(1, store.States);
        Assert.AreSame(learned, store.States[0].Committed);

        RunEnds.Complete(runner, TestContext.CancellationToken);
        await run.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
    }


    [TestMethod]
    public async Task ADurableLearnThatFailsToPersistFaultsInsteadOfReportingAdoption()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> runner = new(host);
        FailingStore store = new();
        Task run = runner.RunAsync(store.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken);

        Task<bool> learn = runner.LearnAsync(Record(5UL, Third), LearnDurability.Durable, TestContext.CancellationToken).AsTask();

        //The fail-closed arm: a learn whose write failed never reports an adoption a crash would lose, on any
        //path, abandonment included.
        await AssertAnsweredOrAbandonedAsync(runner, learn, run).ConfigureAwait(false);
        LoopEndedException fault = await Assert.ThrowsExactlyAsync<LoopEndedException>(
            () => learn.WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);

        Assert.IsInstanceOfType<IOException>(fault.InnerException);
        Assert.AreEqual(TaskStatus.Faulted, learn.Status);
        _ = await Assert.ThrowsExactlyAsync<IOException>(() => run.WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);
        Assert.AreEqual(1, store.Attempts);
    }


    [TestMethod]
    public async Task AFreshRunnersCheckpointWritesWhatAFailedDurableLearnLeftOwed()
    {
        VersionedValue<string> learned = Record(5UL, Third);
        QuePaxaVersionedNode<string> host = await HostOwingAFailedDurableLearnAsync(learned).ConfigureAwait(false);
        QuePaxaVersionedRunner<string> afterFailure = new(host);
        RecordingStore store = new();
        Task afterFailureRun = afterFailure.RunAsync(store.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken);

        //The first checkpoint carries the write the failed learn left owed with no further learn, and the second
        //finds nothing owed because the first advanced the baseline.
        await afterFailure.MakeDurableAsync(TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
        await afterFailure.MakeDurableAsync(TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        RunEnds.Complete(afterFailure, TestContext.CancellationToken);
        await afterFailureRun.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        Assert.HasCount(1, store.States);
        Assert.AreSame(learned, store.States[0].Committed);
    }


    [TestMethod]
    public async Task AFreshRunnersCatchUpReadWritesWhatAFailedDurableLearnLeftOwedBeforeItAnswers()
    {
        VersionedValue<string> learned = Record(5UL, Third);
        QuePaxaVersionedNode<string> host = await HostOwingAFailedDurableLearnAsync(learned).ConfigureAwait(false);
        QuePaxaVersionedRunner<string> afterFailure = new(host);
        RecordingStore store = new();
        Task afterFailureRun = afterFailure.RunAsync(store.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken);

        VersionedValue<string>? read = await afterFailure.ReadCommittedAsync(TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreSame(learned, read);

        RunEnds.Complete(afterFailure, TestContext.CancellationToken);
        await afterFailureRun.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        Assert.HasCount(1, store.States);
        Assert.AreSame(learned, store.States[0].Committed);
    }


    [TestMethod]
    public async Task AFreshRunnersRedeliveredDurableLearnWritesWhatTheFailedOneLeftOwed()
    {
        VersionedValue<string> learned = Record(5UL, Third);
        QuePaxaVersionedNode<string> host = await HostOwingAFailedDurableLearnAsync(learned).ConfigureAwait(false);
        QuePaxaVersionedRunner<string> afterFailure = new(host);
        RecordingStore store = new();
        Task afterFailureRun = afterFailure.RunAsync(store.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken);

        //The redelivery advances nothing because the failed learn already stands adopted in memory, and it
        //still runs the gate.
        Assert.IsFalse(await afterFailure.LearnAsync(learned, LearnDurability.Durable, TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false));

        RunEnds.Complete(afterFailure, TestContext.CancellationToken);
        await afterFailureRun.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        Assert.HasCount(1, store.States);
        Assert.AreSame(learned, store.States[0].Committed);
    }


    [TestMethod]
    public async Task AFreshRunnerThatStartsAndDrainsWritesNothingAndLeavesTheWriteOwed()
    {
        VersionedValue<string> learned = Record(5UL, Third);
        QuePaxaVersionedNode<string> host = await HostOwingAFailedDurableLearnAsync(learned).ConfigureAwait(false);
        QuePaxaVersionedRunner<string> idle = new(host);
        RecordingStore untouched = new();
        Task idleRun = idle.RunAsync(untouched.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken);

        RunEnds.Complete(idle, TestContext.CancellationToken);
        await idleRun.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        Assert.IsEmpty(untouched.States);

        //Starting a loop is not a gate, so the owed write survives a runner that never ran one.
        QuePaxaVersionedRunner<string> afterIdle = new(host);
        RecordingStore store = new();
        Task afterIdleRun = afterIdle.RunAsync(store.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken);

        await afterIdle.MakeDurableAsync(TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        RunEnds.Complete(afterIdle, TestContext.CancellationToken);
        await afterIdleRun.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        Assert.HasCount(1, store.States);
        Assert.AreSame(learned, store.States[0].Committed);
    }


    [TestMethod]
    public async Task ADurableLearnOnAHostThatAlreadyOwesNothingCostsNoWrite()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> runner = new(host);
        RecordingStore store = new();
        Task run = runner.RunAsync(store.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken);

        _ = await runner.RecordAsync(Request(5UL, ProposalPriority.Lowest, Second, "a"), TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
        Assert.HasCount(1, store.States);

        Assert.IsFalse(await runner.LearnAsync(Record(4UL, Second), LearnDurability.Durable, TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false));

        //The count assertion runs only after the drain, because a learn's completion is set before its
        //dispatch finishes and an assert racing the loop can miss a write the gate should have skipped.
        RunEnds.Complete(runner, TestContext.CancellationToken);
        await run.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
        Assert.HasCount(1, store.States);
    }


    [TestMethod]
    public async Task ADurableLearnThatAdvancesNothingStillWritesWhatIsOwed()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> runner = new(host);
        RecordingStore store = new();
        Task run = runner.RunAsync(store.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken);

        //The in-memory learn leaves the host past its durable baseline, so the durable learn of the SAME
        //record advances nothing and still owes a write. The sibling vector pins the zero-cost arm, where
        //the host owes nothing; this one pins that the durability is what runs the gate and not the
        //adoption, which a dispatch gating the checkpoint on the adoption would fail while passing there.
        VersionedValue<string> learned = Record(5UL, Third);
        Assert.IsTrue(await runner.LearnAsync(learned, LearnDurability.InMemory, TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false));
        Assert.IsFalse(await runner.LearnAsync(learned, LearnDurability.Durable, TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false));

        RunEnds.Complete(runner, TestContext.CancellationToken);
        await run.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        Assert.HasCount(1, store.States);
        Assert.AreSame(learned, store.States[0].Committed);
    }


    [TestMethod]
    public async Task ADurableLearnUnderEphemeralPersistenceCompletesSuccessfully()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> runner = new(host);
        Task run = runner.RunAsync(EphemeralPersistence.VersionedNode<string>(), LoopEnds.Ignored, TestContext.CancellationToken);

        //A run that keeps nothing completes every producer in memory, so the durable arm is a no-op here.
        Assert.IsTrue(await runner.LearnAsync(Record(5UL, Third), LearnDurability.Durable, TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false));
        Assert.AreEqual(new RegisterVersion(6UL), host.LiveVersion);

        RunEnds.Complete(runner, TestContext.CancellationToken);
        await run.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
    }


    [TestMethod]
    public async Task ADurableLearnIntoTheSpentRangeEndsTheLoopAsACheckpointDoes()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> runner = new(host);
        RecordingStore store = new();
        Task run = runner.RunAsync(store.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken);

        Task<bool> learn = runner.LearnAsync(new VersionedValue<string>(RegisterVersion.MaxValue, Third, ProposerEpoch.First, 0, Configuration, "spent"), LearnDurability.Durable, TestContext.CancellationToken).AsTask();

        //The gate fires on a host that serves no version, the snapshot throws, and the loop ends with the
        //learn faulted: the checkpoint's terminal contract reached one call earlier than it was.
        await AssertAnsweredOrAbandonedAsync(runner, learn, run).ConfigureAwait(false);
        LoopEndedException fault = await Assert.ThrowsExactlyAsync<LoopEndedException>(
            () => learn.WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);

        //The call is faulted with the loop's failure wrapped, because the call did not fail on its own
        //account, and the loop itself ends carrying the refusal that ended it.
        Assert.IsInstanceOfType<ConsensusRefusedException>(fault.InnerException);

        ConsensusRefusedException ended = await Assert.ThrowsExactlyAsync<ConsensusRefusedException>(() => run.WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);

        Assert.AreEqual(ConsensusRefusal.VersionRangeSpent, ended.Refusal);
        Assert.IsEmpty(store.States);
    }


    [TestMethod]
    public async Task AnUndefinedLearnDurabilityIsRefused()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> runner = new(host);
        RecordingStore store = new();
        Task run = runner.RunAsync(store.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken);
        VersionedValue<string>? committed = host.Committed;

        //The refusal is at the call site and enqueues nothing, so a value cast in from a wire or a
        //configuration cannot take the in-memory arm and lose the crash safety the caller asked for.
        _ = await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(
            async () => _ = await runner.LearnAsync(Record(5UL, Third), (LearnDurability)7, TestContext.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);

        Assert.AreSame(committed, host.Committed);
        Assert.IsTrue(await runner.LearnAsync(Record(5UL, Third), LearnDurability.InMemory, TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false));

        RunEnds.Complete(runner, TestContext.CancellationToken);
        await run.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
    }


    /// <summary>
    /// A learn that installed a membership is durable across a crash even though it named the in-memory
    /// durability. The durability must stay in memory: a durable learn checkpoints the host on the rule that
    /// was already there, and would leave the membership rule pinned by nothing at all.
    /// </summary>
    /// <remarks>
    /// The host crashes before it serves anything, which is the window the rule closes: a record adopted in
    /// memory and never written is one the crash loses, and the membership it installs may have no other
    /// copy inside itself. The write count is read only after
    /// <see cref="QuePaxaVersionedRunner{TValue}.Complete"/> and a drained loop, because a call's completion
    /// is no barrier for the dispatcher's own writes.
    /// </remarks>
    [TestMethod]
    public async Task AnInMemoryLearnThatInstallsAMembershipIsHeldAcrossACrash()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> runner = new(host);
        RecordingStore store = new();
        Task run = runner.RunAsync(store.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken);

        VersionedValue<string> installing = Record(5UL, Third, Configuration.With(Membership.Member(Stranger)));
        Assert.IsTrue(await runner.LearnAsync(installing, LearnDurability.InMemory, TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false));

        RunEnds.Complete(runner, TestContext.CancellationToken);
        await run.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        Assert.HasCount(1, store.States);
        Assert.AreSame(installing, store.States[0].Committed);

        //The crash: the runner and the host are gone, and what comes back is built from the store alone.
        QuePaxaVersionedNode<string> restored = QuePaxaVersionedNode<string>.FromState(Configuration, FirstHost, store.States[0]);

        Assert.AreEqual(new RegisterVersion(5UL), restored.Committed!.Version);
        Assert.AreEqual(installing.NextConfiguration, restored.ActiveConfiguration);
        Assert.IsTrue(restored.ActiveConfiguration.Contains(Stranger), "The restored host runs under the membership the lost record installed.");
    }


    /// <summary>
    /// The push names the durability it requires at the receiving host, and the record it pushed survives the
    /// crash that follows it.
    /// </summary>
    /// <remarks>
    /// The naming is read at the receiving seam, on the argument itself, because it is the only observable
    /// that separates the two rules: the record is written either way, so no crash-and-restore outcome can
    /// tell a sender that named the durability from one that leaned on the receiver's own rule. The barrier
    /// before the crash is the pushed learn's own completion, since a learn made durable before it completes
    /// is durable when the push returns, and never a delay.
    /// </remarks>
    [TestMethod]
    public async Task APushedMembershipChangeNamesADurableLearnAndIsHeldAcrossACrash()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> runner = new(host);
        RecordingStore store = new();
        Task run = runner.RunAsync(store.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken);

        LearnSeamSpy seam = new(runner);
        PushingPublisher publisher = new(First, seam);

        //The conversion is the contract: this is what a deployment assigns where the register expects a push.
        PublishCommittedRecordDelegate<string> push = publisher.PublishAsync;
        VersionedValue<string> installing = Record(5UL, Third, Configuration.With(Membership.Member(Stranger)));

        await push(installing, [First, Second, Third, Stranger], TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        Assert.HasCount(1, seam.Named);
        Assert.AreEqual(LearnDurability.Durable, seam.Named[0], "The push leaned on the receiver's own rule instead of naming the durability it requires.");

        //The push has returned, so the durable image the crash would leave behind is the one the store holds.
        QuePaxaVersionedNodeState<string> durable = store.States[^1];

        RunEnds.Complete(runner, TestContext.CancellationToken);
        await run.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        QuePaxaVersionedNode<string> restored = QuePaxaVersionedNode<string>.FromState(Configuration, FirstHost, durable);

        Assert.AreSame(installing, restored.Committed);
        Assert.AreEqual(installing.NextConfiguration, restored.ActiveConfiguration);
        Assert.IsTrue(restored.ActiveConfiguration.Contains(Stranger));
    }


    /// <summary>
    /// One leaderless learn after another is written, though the recorder reference never moved across the
    /// second one.
    /// </summary>
    /// <remarks>
    /// Each record removes its own writer, which is the self-removal a deployment performs and what leaves
    /// the instance after it leaderless at every host holding the record. A leaderless recorder is a shared
    /// singleton, so the second learn holds the same reference across the learn while the committed record
    /// moves, and the durability gate's committed arm is the only one that can fire. A gate reading the
    /// recorder alone would skip the second write and a restart would re-open a decided instance. The counts
    /// are read only after the drain, because a call's completion is no barrier for the dispatcher's own
    /// writes.
    /// </remarks>
    [TestMethod]
    public async Task OneLeaderlessLearnAfterAnotherIsWrittenThoughTheRecorderNeverMoved()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> runner = new(host);
        RecordingStore store = new();
        Task run = runner.RunAsync(store.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken);

        VersionedValue<string> first = Record(5UL, Third, Configuration.Without(Third));
        VersionedValue<string> second = Record(6UL, Second, Configuration.Without(Third).Without(Second));

        Assert.IsTrue(await runner.LearnAsync(first, LearnDurability.InMemory, TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false));

        QuePaxaRecorder<VersionedValue<string>> leaderless = host.Recorder;

        Assert.IsNull(leaderless.ConfiguredLeader, "The first record left a leader behind, so the sequence never reaches the arm it is about.");
        Assert.IsTrue(await runner.LearnAsync(second, LearnDurability.InMemory, TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false));

        //The singleton premise, inline: the second learn moved the record and left the recorder where it was.
        Assert.AreSame(leaderless, host.Recorder);
        Assert.IsNull(host.Recorder.ConfiguredLeader);

        //A checkpoint after the sequence writes nothing, so the second learn's write had already landed.
        await runner.MakeDurableAsync(TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        RunEnds.Complete(runner, TestContext.CancellationToken);
        await run.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        Assert.HasCount(2, store.States);
        Assert.AreSame(first, store.States[0].Committed);
        Assert.AreSame(second, store.States[1].Committed);
    }


    /// <summary>
    /// An ordinary learn writes nothing even when the membership it carries is a fresh copy of the one the
    /// host already runs under.
    /// </summary>
    /// <remarks>
    /// The prohibition is absent code — no learn that installed nothing may cost a write — so a positive
    /// vector is what pins it, and the two memberships are equal by value and unequal by reference so the
    /// same vector separates a structural comparison from one reading the backing array's identity. Two
    /// configurations sharing one array would leave both rules unpinned, which is what the premise assertion
    /// below reads.
    /// </remarks>
    [TestMethod]
    public async Task AnOrdinaryLearnUnderAnEquallyValuedMembershipWritesNothing()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> runner = new(host);
        RecordingStore store = new();
        Task run = runner.RunAsync(store.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken);

        QuePaxaConfiguration copied = QuePaxaConfiguration.Create(Configuration.Cluster, Membership.Of(First, Second, Third));

        Assert.AreEqual(Configuration, copied);
        Assert.IsFalse(Configuration.Members.Equals(copied.Members), "The two member lists are one array, so this vector cannot tell a structural comparison from a reference one.");
        Assert.IsTrue(await runner.LearnAsync(Record(5UL, Third, copied), LearnDurability.InMemory, TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false));
        Assert.AreEqual(new RegisterVersion(6UL), host.LiveVersion);

        RunEnds.Complete(runner, TestContext.CancellationToken);
        await run.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
        Assert.IsEmpty(store.States);
    }


    /// <summary>
    /// A retry of a membership-installing learn whose write failed makes that write before it completes,
    /// although it names the in-memory durability and advances nothing.
    /// </summary>
    [TestMethod]
    public async Task ARetriedInMemoryLearnWritesTheMembershipItsFailedAttemptLeftOwed()
    {
        VersionedValue<string> installing = Record(5UL, Third, Configuration.With(Membership.Member(Stranger)));
        QuePaxaVersionedNode<string> host = await HostOwingAFailedMembershipLearnAsync(installing).ConfigureAwait(false);

        await AssertAnInMemoryLearnWritesBeforeItCompletesAsync(host, installing, advances: false).ConfigureAwait(false);
    }


    /// <summary>
    /// A later in-memory learn that keeps a membership whose own write failed makes the write before it
    /// completes, although the membership did not move across that learn.
    /// </summary>
    [TestMethod]
    public async Task ALaterInMemoryLearnWritesTheMembershipAFailedLearnLeftOwed()
    {
        QuePaxaConfiguration grown = Configuration.With(Membership.Member(Stranger));
        QuePaxaVersionedNode<string> host = await HostOwingAFailedMembershipLearnAsync(Record(5UL, Third, grown)).ConfigureAwait(false);

        await AssertAnInMemoryLearnWritesBeforeItCompletesAsync(host, Record(6UL, Second, grown), advances: true).ConfigureAwait(false);
    }


    /// <summary>
    /// An in-memory learn that returns the membership to the one the store still holds, after the learn that
    /// left it failed to persist, makes its write before it completes, because it installs a membership too.
    /// </summary>
    [TestMethod]
    public async Task AnInMemoryLearnReturningToTheDurableMembershipAfterAFailedChangeStillWrites()
    {
        QuePaxaVersionedNode<string> host = await HostOwingAFailedMembershipLearnAsync(Record(5UL, Third, Configuration.With(Membership.Member(Stranger)))).ConfigureAwait(false);

        await AssertAnInMemoryLearnWritesBeforeItCompletesAsync(host, Record(6UL, Second, Configuration), advances: true).ConfigureAwait(false);
    }


    /// <summary>
    /// An in-memory learn that moves no membership costs no write on a host that owes none: one whose owed
    /// membership write has completed, and one restored from that write.
    /// </summary>
    [TestMethod]
    public async Task AnInMemoryLearnThatMovesNoMembershipOnAHostThatOwesNoneWritesNothing()
    {
        QuePaxaConfiguration grown = Configuration.With(Membership.Member(Stranger));
        VersionedValue<string> installing = Record(5UL, Third, grown);
        VersionedValue<string> keeping = Record(6UL, Second, grown);
        QuePaxaVersionedNode<string> host = await HostOwingAFailedMembershipLearnAsync(installing).ConfigureAwait(false);
        QuePaxaVersionedRunner<string> runner = new(host);
        RecordingStore store = new();
        Task run = runner.RunAsync(store.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken);

        Assert.IsFalse(await runner.LearnAsync(installing, LearnDurability.InMemory, TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false));
        Assert.IsTrue(await runner.LearnAsync(keeping, LearnDurability.InMemory, TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false));
        Assert.IsFalse(await runner.LearnAsync(keeping, LearnDurability.InMemory, TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false));

        RunEnds.Complete(runner, TestContext.CancellationToken);
        await run.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        //The one write is the owed one, and neither learn after it added another.
        Assert.HasCount(1, store.States);
        Assert.AreSame(installing, store.States[0].Committed);

        QuePaxaVersionedRunner<string> restoredRunner = new(QuePaxaVersionedNode<string>.FromState(Configuration, FirstHost, store.States[0]));
        RecordingStore untouched = new();
        Task restoredRun = restoredRunner.RunAsync(untouched.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken);

        Assert.IsTrue(await restoredRunner.LearnAsync(keeping, LearnDurability.InMemory, TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false));

        RunEnds.Complete(restoredRunner, TestContext.CancellationToken);
        await restoredRun.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        Assert.IsEmpty(untouched.States);
    }


    /// <summary>
    /// An in-memory learn that skips a version is written before it completes, although the membership it carries is
    /// the one the host runs under. The skipped version can have installed another membership and the learned one
    /// changed it back, so the learned record can be the only copy of an installed membership.
    /// </summary>
    /// <param name="held">The version the host holds a record of, or zero for a host that holds none.</param>
    [TestMethod]
    [DataRow(0UL)]
    [DataRow(4UL)]
    public async Task AnInMemoryLearnThatSkipsAVersionIsWrittenBeforeItCompletes(ulong held)
    {
        VersionedValue<string> learned = Record(held + 2, Second);
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, held == 0 ? null : Record(held, Second));

        Assert.AreEqual(host.ActiveConfiguration, learned.NextConfiguration, "The learned record moves the membership, so the write below would not be the skip's.");

        await AssertAnInMemoryLearnWritesBeforeItCompletesAsync(host, learned, advances: true).ConfigureAwait(false);
    }


    /// <summary>
    /// An in-memory learn of the version directly after the one the host holds, under an unchanged membership, is
    /// answered with no write. A host that holds no record treats version one as that version.
    /// </summary>
    /// <param name="held">The version the host holds a record of, or zero for a host that holds none.</param>
    [TestMethod]
    [DataRow(0UL)]
    [DataRow(4UL)]
    public async Task AnInMemoryLearnOfTheNextVersionUnderTheSameMembershipWritesNothing(ulong held)
    {
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, held == 0 ? null : Record(held, Second));
        QuePaxaVersionedRunner<string> runner = new(host);
        RecordingStore store = new();
        Task run = runner.RunAsync(store.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken);

        for(ulong step = 1; step <= 3; step++)
        {
            Assert.IsTrue(await runner.LearnAsync(Record(held + step, Third), LearnDurability.InMemory, TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false));
        }

        RunEnds.Complete(runner, TestContext.CancellationToken);
        await run.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        Assert.IsEmpty(store.States);
        Assert.AreEqual(new RegisterVersion(held + 4), host.LiveVersion);
    }


    /// <summary>
    /// The write a skipping learn owes stays owed when the store refuses it. A later in-memory learn that skips
    /// nothing and moves no membership makes the write before it completes, and so does a retry of the same record.
    /// </summary>
    /// <param name="isRetry">Whether the later learn carries the record whose write failed.</param>
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ALaterInMemoryLearnMakesTheWriteAFailedSkippingLearnLeftOwed(bool isRetry)
    {
        VersionedValue<string> skipping = Record(6UL, Third);
        QuePaxaVersionedNode<string> host = await HostOwingAFailedMembershipLearnAsync(skipping).ConfigureAwait(false);

        await AssertAnInMemoryLearnWritesBeforeItCompletesAsync(host, isRetry ? skipping : Record(7UL, Second), advances: !isRetry).ConfigureAwait(false);
    }


    [TestMethod]
    public async Task ACatchUpReadPersistsBeforeItRepublishes()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> runner = new(host);
        GatedStore store = new();
        Task run = runner.RunAsync(store.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken);

        VersionedValue<string> learned = Record(5UL, Third);
        Assert.IsTrue(await runner.LearnAsync(learned, LearnDurability.InMemory, TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false));

        Task<VersionedValue<string>?> read = runner.ReadCommittedAsync(TestContext.CancellationToken).AsTask();

        await RunEnds.SignalledAsync(store.Entered.WaitAsync(TestContext.CancellationToken), read, TestContext.CancellationToken).ConfigureAwait(false);
        Assert.IsFalse(read.IsCompleted);

        store.Release.Release();
        VersionedValue<string>? reported = await read.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        //Order, not count: what leaves for a peer to build the next version on is a value the store holds.
        Assert.AreSame(learned, reported);
        Assert.HasCount(1, store.States);
        Assert.AreSame(learned, store.States[0].Committed);

        RunEnds.Complete(runner, TestContext.CancellationToken);
        await run.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
    }


    [TestMethod]
    public async Task ACatchUpReadOnAHostThatOwesNothingCostsNoWrite()
    {
        VersionedValue<string> committed = Record(4UL, Second);
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, committed);
        QuePaxaVersionedRunner<string> runner = new(host);
        RecordingStore store = new();
        Task run = runner.RunAsync(store.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken);

        _ = await runner.RecordAsync(Request(5UL, ProposalPriority.Lowest, Second, "a"), TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
        Assert.HasCount(1, store.States);

        VersionedValue<string>? reported = await runner.ReadCommittedAsync(TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreSame(committed, reported);

        //The count assertion runs only after the drain, for the reason the learn vectors state: a call's
        //completion is not a loop barrier and a demoted read's extra write can land after the assert read.
        RunEnds.Complete(runner, TestContext.CancellationToken);
        await run.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
        Assert.HasCount(1, store.States);
    }


    [TestMethod]
    public async Task ACatchUpReadIsQueuedRatherThanServedFromTheProducer()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> runner = new(host);
        QuePaxaRecorder<VersionedValue<string>> recorder = host.Recorder;

        Task<VersionedValue<string>?> read = runner.ReadCommittedAsync(TestContext.CancellationToken).AsTask();

        //A read answered from the producer thread would complete here, off the loop and off the gate.
        Assert.IsFalse(read.IsCompleted);
        Assert.AreSame(recorder, host.Recorder);

        Task run = runner.RunAsync(EphemeralPersistence.VersionedNode<string>(), LoopEnds.Ignored, TestContext.CancellationToken);

        Assert.AreSame(host.Committed, await read.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false));

        RunEnds.Complete(runner, TestContext.CancellationToken);
        await run.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
    }


    [TestMethod]
    public async Task ACatchUpReadThatFailsToPersistFaultsInsteadOfRepublishing()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> runner = new(host);
        FailingStore store = new();
        Task run = runner.RunAsync(store.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken);

        Assert.IsTrue(await runner.LearnAsync(Record(5UL, Third), LearnDurability.InMemory, TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false));

        Task<VersionedValue<string>?> read = runner.ReadCommittedAsync(TestContext.CancellationToken).AsTask();

        //The prohibition's positive vector: no record is produced for this read on any path, abandonment
        //included, so a republish can never escape a failed write.
        await AssertAnsweredOrAbandonedAsync(runner, read, run).ConfigureAwait(false);
        LoopEndedException fault = await Assert.ThrowsExactlyAsync<LoopEndedException>(
            () => read.WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);

        Assert.IsInstanceOfType<IOException>(fault.InnerException);
        _ = await Assert.ThrowsExactlyAsync<IOException>(() => run.WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);
        Assert.AreEqual(TaskStatus.Faulted, read.Status);
    }


    [TestMethod]
    public async Task ACatchUpReadOnASpentHostEndsTheLoopAsACheckpointDoes()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(RegisterVersion.MaxValue.Value - 1, Second));
        QuePaxaVersionedRunner<string> runner = new(host);
        RecordingStore store = new();
        Task run = runner.RunAsync(store.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken);

        //The learn puts the host past its baseline at the last version, so the read owes a write and the
        //snapshot it would take serves no version. The learned version directly follows the held one, so the
        //learn itself owes none and the read is the call that reaches the snapshot.
        Assert.IsTrue(await runner.LearnAsync(new VersionedValue<string>(RegisterVersion.MaxValue, Third, ProposerEpoch.First, 0, Configuration, "spent"), LearnDurability.InMemory, TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false));

        Task<VersionedValue<string>?> read = runner.ReadCommittedAsync(TestContext.CancellationToken).AsTask();

        //Same terminal-by-design contract the checkpoint carries: the loop ends through the snapshot's throw
        //with the read faulted, which is safe because such a host declines every call without a write and a
        //deployment retires a spent key.
        await AssertAnsweredOrAbandonedAsync(runner, read, run).ConfigureAwait(false);
        LoopEndedException fault = await Assert.ThrowsExactlyAsync<LoopEndedException>(
            () => read.WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);

        Assert.IsInstanceOfType<ConsensusRefusedException>(fault.InnerException);

        ConsensusRefusedException ended = await Assert.ThrowsExactlyAsync<ConsensusRefusedException>(() => run.WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);

        Assert.AreEqual(ConsensusRefusal.VersionRangeSpent, ended.Refusal);
        Assert.IsEmpty(store.States);
    }


    [TestMethod]
    public async Task ACatchUpReadIsARecordReader()
    {
        QuePaxaLeaderSchedule schedule = Schedule();
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> runner = new(host);
        Task run = runner.RunAsync(EphemeralPersistence.VersionedNode<string>(), LoopEnds.Ignored, TestContext.CancellationToken);

        VersionedValue<string> learned = Record(5UL, Third);
        Assert.IsTrue(await runner.LearnAsync(learned, LearnDurability.InMemory, TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false));

        //The conversion is the contract: a durability knob on the signature would break this assignment, and
        //a wire host's catch-up wiring is this one line.
        ReadCommittedRecordDelegate<string> reader = runner.ReadCommittedAsync;
        QuePaxaVersionedRegister<string> register = new(
            Configuration,
            First,
            ProposerEpoch.First,
            schedule.Schedule.BaseDelay,
            _ => runner.RecordAsync,
            ProposalPriority.Cryptographic,
            attemptsPerRecorder: 1,
            new UnwaitedTimeProvider(),
            resolveCommittedRecordReader: member => member.Equals(First) ? reader : throw new InvalidOperationException($"This test runs one host and it is not {member}."));

        VersionedValue<string>? caughtUp = await register.ReadAsync(Timeout.InfiniteTimeSpan, TestContext.CancellationToken).WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreSame(learned, caughtUp);
        Assert.AreEqual(new RegisterVersion(6UL), register.NextVersion);

        RunEnds.Complete(runner, TestContext.CancellationToken);
        await run.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
    }


    [TestMethod]
    public async Task AReadSkipsAHostWhoseRunnerStoppedAndStillEndsOnTheCallersOwnCancellation()
    {
        QuePaxaLeaderSchedule schedule = Schedule();
        QuePaxaVersionedNode<string> stopping = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> stoppingRunner = new(stopping);
        GatedStore held = new();
        using CancellationTokenSource stoppingToken = new();
        Task stoppingRun = stoppingRunner.RunAsync(held.PersistAsync, LoopEnds.Ignored, stoppingToken.Token);

        //Parking the stopping host's loop inside a held write is what leaves the register's read pending on
        //it, so the stop reaches the reader as the read's own cancellation rather than as a closed channel.
        Task<VersionedRecordReply<VersionedValue<string>>> parked = stoppingRunner.RecordAsync(Request(5UL, ProposalPriority.Lowest, Second, "park"), TestContext.CancellationToken).AsTask();
        await RunEnds.SignalledAsync(held.Entered.WaitAsync(TestContext.CancellationToken), parked, TestContext.CancellationToken).ConfigureAwait(false);

        QuePaxaVersionedNode<string> surviving = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> survivingRunner = new(surviving);
        Task survivingRun = survivingRunner.RunAsync(EphemeralPersistence.VersionedNode<string>(), LoopEnds.Ignored, TestContext.CancellationToken);
        VersionedValue<string> learned = Record(5UL, Third);
        Assert.IsTrue(await survivingRunner.LearnAsync(learned, LearnDurability.InMemory, TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false));

        //The membership's order is what a read walks, so the stopped host is the first member and the
        //surviving one the second: the cancellation this vector is about has to arrive before the answer.
        QuePaxaVersionedRegister<string> register = new(
            Configuration,
            First,
            ProposerEpoch.First,
            schedule.Schedule.BaseDelay,
            _ => stoppingRunner.RecordAsync,
            ProposalPriority.Cryptographic,
            attemptsPerRecorder: 1,
            new UnwaitedTimeProvider(),
            resolveCommittedRecordReader: member => member.Equals(First)
                ? stoppingRunner.ReadCommittedAsync
                : member.Equals(Second)
                    ? survivingRunner.ReadCommittedAsync
                    : throw new InvalidOperationException($"This test runs two hosts and neither is {member}."));

        //The caller's own token is never signalled here, so the cancellation the stopped host answers with is
        //that host's unavailability wearing a cancellation's type; a reader that rethrew it would abort the
        //catch-up at every host after it and learn nothing from any of them.
        Task<VersionedValue<string>?> catchUp = register.ReadAsync(Timeout.InfiniteTimeSpan, TestContext.CancellationToken);
        await stoppingToken.CancelAsync().ConfigureAwait(false);

        await AssertAnsweredOrAbandonedAsync(stoppingRunner, catchUp, stoppingRun).ConfigureAwait(false);
        Assert.AreSame(learned, await catchUp.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false));

        await AssertAnsweredOrAbandonedAsync(stoppingRunner, parked, stoppingRun).ConfigureAwait(false);
        _ = await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => parked.WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);
        _ = await Assert.ThrowsAsync<OperationCanceledException>(() => stoppingRun.WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);
        RunEnds.Complete(survivingRunner, TestContext.CancellationToken);
        await survivingRun.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        //The filter's other arm: a cancellation that IS the caller's own signal still ends the round, so a
        //caller that stopped asking is not handed a stale answer assembled from the hosts after it.
        QuePaxaVersionedNode<string> blocking = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> blockingRunner = new(blocking);
        GatedStore blocked = new();
        Task blockingRun = blockingRunner.RunAsync(blocked.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken);
        Task<VersionedRecordReply<VersionedValue<string>>> blockedCall = blockingRunner.RecordAsync(Request(5UL, ProposalPriority.Lowest, Second, "park"), TestContext.CancellationToken).AsTask();
        await RunEnds.SignalledAsync(blocked.Entered.WaitAsync(TestContext.CancellationToken), blockedCall, TestContext.CancellationToken).ConfigureAwait(false);

        QuePaxaVersionedRegister<string> caller = new(
            Configuration,
            First,
            ProposerEpoch.First,
            schedule.Schedule.BaseDelay,
            _ => blockingRunner.RecordAsync,
            ProposalPriority.Cryptographic,
            attemptsPerRecorder: 1,
            new UnwaitedTimeProvider(),
            resolveCommittedRecordReader: _ => blockingRunner.ReadCommittedAsync);

        using CancellationTokenSource callerToken = new();
        Task<VersionedValue<string>?> ownCancellation = caller.ReadAsync(Timeout.InfiniteTimeSpan, callerToken.Token);
        await callerToken.CancelAsync().ConfigureAwait(false);

        _ = await Assert.ThrowsAsync<OperationCanceledException>(() => ownCancellation.WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);

        blocked.Release.Release();
        _ = await blockedCall.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
        RunEnds.Complete(blockingRunner, TestContext.CancellationToken);
        await blockingRun.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
    }


    [TestMethod]
    public async Task ACatchUpReadAfterCompletionFailsFastInsteadOfHanging()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> runner = new(host);
        Task run = runner.RunAsync(EphemeralPersistence.VersionedNode<string>(), LoopEnds.Ignored, TestContext.CancellationToken);
        RunEnds.Complete(runner, TestContext.CancellationToken);
        await run.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        //The fourth producer fails fast like the other three rather than parking on a loop that will never
        //dispatch it.
        _ = await Assert.ThrowsExactlyAsync<ChannelClosedException>(
            () => runner.ReadCommittedAsync(TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);
    }


    [TestMethod]
    public async Task ACatchUpReadPendingWhenTheRunnerStopsIsCancelledRatherThanFaulted()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> runner = new(host);
        GatedStore store = new();
        using CancellationTokenSource cancellation = new();
        Task run = runner.RunAsync(store.PersistAsync, LoopEnds.Ignored, cancellation.Token);

        Task<VersionedRecordReply<VersionedValue<string>>> held = runner.RecordAsync(Request(5UL, Four, ProposalPriority.Lowest, Second, "a"), TestContext.CancellationToken).AsTask();
        await RunEnds.SignalledAsync(store.Entered.WaitAsync(TestContext.CancellationToken), held, TestContext.CancellationToken).ConfigureAwait(false);
        Task<VersionedValue<string>?> queued = runner.ReadCommittedAsync(TestContext.CancellationToken).AsTask();

        await cancellation.CancelAsync().ConfigureAwait(false);

        //Without an abandonment arm of its own the pending read hangs until the harness cancels the test's token,
        //and the token compared below then belongs to the test rather than to the runner.
        await AssertAnsweredOrAbandonedAsync(runner, queued, run).ConfigureAwait(false);
        TaskCanceledException cancelled = await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => queued.WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);

        Assert.AreEqual(cancellation.Token, cancelled.CancellationToken);
        _ = await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => held.WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);
        _ = await Assert.ThrowsAsync<OperationCanceledException>(() => run.WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);
    }


    /// <summary>
    /// A checkpoint still queued when the loop ends is completed with the loop's own cause: faulted with the loop failure
    /// when a failed write ended it, and cancelled under the runner's token when that token stopped it.
    /// </summary>
    /// <remarks>
    /// Each checkpoint waits behind a request whose write fails or is held, so the loop ends with the checkpoint queued
    /// rather than dispatched and the abandonment is the only code that can complete it. A caller's attempt budget acts
    /// on the difference: a fault reads as a host that failed and a cancellation as a host that stopped.
    /// </remarks>
    [TestMethod]
    public async Task ACheckpointPendingWhenTheLoopEndsIsFaultedByAFailedWriteAndCancelledByAStop()
    {
        QuePaxaVersionedNode<string> failedHost = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> failed = new(failedHost);
        FailingStore failing = new();

        //Both calls are queued before the loop starts, so the checkpoint is still queued when the request's write fails.
        Task<VersionedRecordReply<VersionedValue<string>>> failedCall = failed.RecordAsync(Request(5UL, ProposalPriority.Lowest, Second, "a"), TestContext.CancellationToken).AsTask();
        Task failedCheckpoint = failed.MakeDurableAsync(TestContext.CancellationToken).AsTask();
        Task failedRun = failed.RunAsync(failing.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken);

        await AssertAnsweredOrAbandonedAsync(failed, failedCheckpoint, failedRun).ConfigureAwait(false);
        LoopEndedException fault = await Assert.ThrowsExactlyAsync<LoopEndedException>(
            () => failedCheckpoint.WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);

        Assert.IsInstanceOfType<IOException>(fault.InnerException);
        _ = await Assert.ThrowsExactlyAsync<LoopEndedException>(() => failedCall.WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);
        _ = await Assert.ThrowsExactlyAsync<IOException>(() => failedRun.WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);
        Assert.AreEqual(1, failing.Attempts);

        //The loop is parked inside a held write when its token is signalled.
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> runner = new(host);
        GatedStore store = new();
        using CancellationTokenSource cancellation = new();
        Task run = runner.RunAsync(store.PersistAsync, LoopEnds.Ignored, cancellation.Token);

        Task<VersionedRecordReply<VersionedValue<string>>> held = runner.RecordAsync(Request(5UL, ProposalPriority.Lowest, Second, "a"), TestContext.CancellationToken).AsTask();
        await RunEnds.SignalledAsync(store.Entered.WaitAsync(TestContext.CancellationToken), held, TestContext.CancellationToken).ConfigureAwait(false);
        Task queued = runner.MakeDurableAsync(TestContext.CancellationToken).AsTask();

        await cancellation.CancelAsync().ConfigureAwait(false);

        await AssertAnsweredOrAbandonedAsync(runner, queued, run).ConfigureAwait(false);
        TaskCanceledException cancelled = await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => queued.WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);

        Assert.AreEqual(cancellation.Token, cancelled.CancellationToken);
        _ = await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => held.WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);
        _ = await Assert.ThrowsAsync<OperationCanceledException>(() => run.WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);
    }


    /// <summary>
    /// The loop never resumes on the synchronization context of the thread that started it, whether it starts idle or
    /// starts by dispatching work queued before it, and whichever arm that first dispatch takes.
    /// </summary>
    /// <remarks>
    /// A host that starts its loop on a thread carrying a context, a UI thread among them, would otherwise have the
    /// dispatch after the loop's first suspension posted back to that thread, where a host blocked on it stalls its own
    /// consensus. Only the first suspension runs on the starting thread, so each runner reaches exactly one await there:
    /// the idle runner the queue read, and each of the others the durability gate of one arm together with the dispatch
    /// around it. The context counts what is posted to it and runs each posting on the thread pool, so a loop that
    /// captured it still completes and the vector reddens on the count rather than on a hang. The count is read only
    /// after each loop has drained, because a call's completion is no barrier for the dispatcher's own continuations.
    /// </remarks>
    [TestMethod]
    public async Task TheLoopNeverResumesOnTheContextOfTheThreadThatStartedIt()
    {
        PostCountingSynchronizationContext context = new();

        //Nothing is queued, so the loop's first suspension is the queue read.
        QuePaxaVersionedRunner<string> idle = new(new QuePaxaVersionedNode<string>(Configuration, FirstHost, Record(4UL, Second)));
        Task idleRun = context.Start(() => idle.RunAsync(EphemeralPersistence.VersionedNode<string>(), LoopEnds.Ignored, TestContext.CancellationToken));
        _ = await idle.RecordAsync(Request(5UL, ProposalPriority.Lowest, Second, "a"), TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
        RunEnds.Complete(idle, TestContext.CancellationToken);
        await idleRun.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(0, context.Posts, "The queue read resumed on the starting thread's context.");

        //A request queued before the loop starts is dispatched on the starting thread, and its write holds there.
        QuePaxaVersionedRunner<string> recording = new(new QuePaxaVersionedNode<string>(Configuration, FirstHost, Record(4UL, Second)));
        GatedStore recordStore = new();
        Task<VersionedRecordReply<VersionedValue<string>>> call = recording.RecordAsync(Request(5UL, ProposalPriority.Lowest, Second, "a"), TestContext.CancellationToken).AsTask();
        Task recordingRun = context.Start(() => recording.RunAsync(recordStore.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken));
        await RunEnds.SignalledAsync(recordStore.Entered.WaitAsync(TestContext.CancellationToken), call, TestContext.CancellationToken).ConfigureAwait(false);
        recordStore.Release.Release();
        _ = await call.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
        RunEnds.Complete(recording, TestContext.CancellationToken);
        await recordingRun.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(0, context.Posts, "The record arm or the dispatch around it resumed on the starting thread's context.");

        //A durable learn queued before the loop starts holds in its own write on the starting thread.
        QuePaxaVersionedRunner<string> learning = new(new QuePaxaVersionedNode<string>(Configuration, FirstHost, Record(4UL, Second)));
        GatedStore learnStore = new();
        Task<bool> learn = learning.LearnAsync(Record(5UL, Third), LearnDurability.Durable, TestContext.CancellationToken).AsTask();
        Task learningRun = context.Start(() => learning.RunAsync(learnStore.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken));
        await RunEnds.SignalledAsync(learnStore.Entered.WaitAsync(TestContext.CancellationToken), learn, TestContext.CancellationToken).ConfigureAwait(false);
        learnStore.Release.Release();
        Assert.IsTrue(await learn.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false));
        RunEnds.Complete(learning, TestContext.CancellationToken);
        await learningRun.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(0, context.Posts, "The learn arm resumed on the starting thread's context.");

        //An in-memory learn ahead of the checkpoint costs no write, so the checkpoint's write is the first to hold.
        QuePaxaVersionedRunner<string> checkpointing = new(new QuePaxaVersionedNode<string>(Configuration, FirstHost, Record(4UL, Second)));
        GatedStore checkpointStore = new();
        Task<bool> owed = checkpointing.LearnAsync(Record(5UL, Third), LearnDurability.InMemory, TestContext.CancellationToken).AsTask();
        Task checkpoint = checkpointing.MakeDurableAsync(TestContext.CancellationToken).AsTask();
        Task checkpointingRun = context.Start(() => checkpointing.RunAsync(checkpointStore.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken));
        await RunEnds.SignalledAsync(checkpointStore.Entered.WaitAsync(TestContext.CancellationToken), checkpoint, TestContext.CancellationToken).ConfigureAwait(false);
        checkpointStore.Release.Release();
        Assert.IsTrue(await owed.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false));
        await checkpoint.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
        RunEnds.Complete(checkpointing, TestContext.CancellationToken);
        await checkpointingRun.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(0, context.Posts, "The checkpoint arm resumed on the starting thread's context.");

        //A catch-up read queued behind an in-memory learn holds in its own write on the starting thread.
        QuePaxaVersionedRunner<string> reading = new(new QuePaxaVersionedNode<string>(Configuration, FirstHost, Record(4UL, Second)));
        GatedStore readStore = new();
        Task<bool> unwritten = reading.LearnAsync(Record(5UL, Third), LearnDurability.InMemory, TestContext.CancellationToken).AsTask();
        Task<VersionedValue<string>?> read = reading.ReadCommittedAsync(TestContext.CancellationToken).AsTask();
        Task readingRun = context.Start(() => reading.RunAsync(readStore.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken));
        await RunEnds.SignalledAsync(readStore.Entered.WaitAsync(TestContext.CancellationToken), read, TestContext.CancellationToken).ConfigureAwait(false);
        readStore.Release.Release();
        Assert.IsTrue(await unwritten.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false));
        VersionedValue<string>? reported = await read.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(new RegisterVersion(5UL), reported!.Version);

        RunEnds.Complete(reading, TestContext.CancellationToken);
        await readingRun.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(0, context.Posts, "The read arm resumed on the starting thread's context.");
    }


    private static VersionedRecordRequest<VersionedValue<string>> Request(ulong version, ProposalPriority priority, ReplicaId owner, string value)
    {
        return Request(version, Four, priority, owner, value);
    }


    private static VersionedRecordRequest<VersionedValue<string>> Request(ulong version, RecorderStep step, ProposalPriority priority, ReplicaId owner, string value)
    {
        RegisterVersion at = new(version);
        VersionedValue<string> record = new(at, owner, ProposerEpoch.First, 0, Configuration, value);
        PrioritizedProposal<VersionedValue<string>> proposal = new(new ProposalKey(priority, ProposerLane.For(owner)), record);

        return new VersionedRecordRequest<VersionedValue<string>>(at, new RecordRequest<VersionedValue<string>>(step, proposal));
    }


    /// <summary>
    /// Builds a request whose envelope and whose carried record can be made to disagree, which is what the
    /// refusals beyond the version bound are pinned with.
    /// </summary>
    /// <param name="addressed">The version the envelope names.</param>
    /// <param name="written">The version the carried record was written at.</param>
    /// <param name="under">The membership the carried record names.</param>
    /// <param name="priority">The proposal's priority.</param>
    /// <param name="owner">The replica proposing, whose lane zero owns the proposal.</param>
    /// <param name="value">The application value.</param>
    /// <returns>The request.</returns>
    private static VersionedRecordRequest<VersionedValue<string>> Carrying(ulong addressed, ulong written, QuePaxaConfiguration under, ProposalPriority priority, ReplicaId owner, string value)
    {
        VersionedValue<string> record = new(new RegisterVersion(written), owner, ProposerEpoch.First, 0, under, value);
        PrioritizedProposal<VersionedValue<string>> proposal = new(new ProposalKey(priority, ProposerLane.For(owner)), record);

        return new VersionedRecordRequest<VersionedValue<string>>(new RegisterVersion(addressed), new RecordRequest<VersionedValue<string>>(Four, proposal));
    }


    private static VersionedValue<string> Record(ulong version, ReplicaId writer)
    {
        return Record(version, writer, Configuration);
    }


    /// <summary>
    /// A committed record naming the membership the version after it runs under, which is what a
    /// reconfiguration decides and what an ordinary write carries forward unchanged.
    /// </summary>
    /// <param name="version">The version the record was written at.</param>
    /// <param name="writer">The replica that wrote it, from which the next instance's leader is derived.</param>
    /// <param name="membership">The membership the record installs.</param>
    /// <returns>The record.</returns>
    private static VersionedValue<string> Record(ulong version, ReplicaId writer, QuePaxaConfiguration membership)
    {
        return new VersionedValue<string>(new RegisterVersion(version), writer, ProposerEpoch.First, 0, membership, "committed");
    }


    private static QuePaxaLeaderSchedule Schedule()
    {
        ImmutableArray<ReplicaId> order = [First, Second, Third];

        return new QuePaxaLeaderSchedule(HedgingSchedule.Create(order, TimeSpan.FromMilliseconds(10)));
    }


    private static ReplicaId Replica(byte id)
    {
        Span<byte> buffer = stackalloc byte[ReplicaId.Size];
        buffer[0] = id;

        return ReplicaId.FromSpan(buffer);
    }


    private static void WriteValue(Utf8JsonWriter writer, string value) => writer.WriteStringValue(value);


    private static string ReadValue(JsonElement element) => element.GetString()!;


    /// <summary>
    /// Awaits a call or the end of the loop it was queued on, whichever comes first. A loop abandons its open calls in
    /// the step that closes its queue, so a loop that ended with the queue open leaves the call unanswered for good.
    /// </summary>
    /// <param name="runner">The runner the call was made on.</param>
    /// <param name="call">The call.</param>
    /// <param name="run">The runner's loop, which has to end without being wound down.</param>
    private async Task AssertAnsweredOrAbandonedAsync(QuePaxaVersionedRunner<string> runner, Task call, Task run)
    {
        if(await Task.WhenAny(call, run).WaitAsync(TestContext.CancellationToken).ConfigureAwait(false) == run)
        {
            await AssertQueueClosedAsync(runner).ConfigureAwait(false);
        }
    }


    /// <summary>Asserts that a runner whose loop has ended refuses further work at once.</summary>
    /// <param name="runner">The runner.</param>
    private async Task AssertQueueClosedAsync(QuePaxaVersionedRunner<string> runner)
    {
        _ = await Assert.ThrowsExactlyAsync<ChannelClosedException>(
            () => RunEnds.Settled(runner.MakeDurableAsync(TestContext.CancellationToken).AsTask())).ConfigureAwait(false);
    }


    /// <summary>
    /// Builds a host whose durable learn of <paramref name="learned"/> failed at the store and whose loop ended
    /// on that failure, which leaves the record adopted in memory and its write owed.
    /// </summary>
    /// <param name="learned">The record the failed learn carried, one version past the host's own.</param>
    /// <returns>The host, released by the ended loop.</returns>
    private async Task<QuePaxaVersionedNode<string>> HostOwingAFailedDurableLearnAsync(VersionedValue<string> learned)
    {
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> failed = new(host);
        FailingStore failing = new();
        Task failedRun = failed.RunAsync(failing.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken);

        Task<bool> learn = failed.LearnAsync(learned, LearnDurability.Durable, TestContext.CancellationToken).AsTask();
        await AssertAnsweredOrAbandonedAsync(failed, learn, failedRun).ConfigureAwait(false);
        _ = await Assert.ThrowsExactlyAsync<LoopEndedException>(
            () => learn.WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);
        _ = await Assert.ThrowsExactlyAsync<IOException>(() => failedRun.WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);

        Assert.AreEqual(1, failing.Attempts);
        Assert.AreSame(learned, host.Committed);

        return host;
    }


    /// <summary>
    /// Builds a host whose in-memory learn of <paramref name="installing"/> failed at the store and whose loop
    /// ended on that failure, which leaves the record held in memory and its write owed.
    /// </summary>
    /// <param name="installing">A record that owes a write in memory: one that installs a membership or skips a version past the host's own.</param>
    /// <returns>The host, released by the ended loop.</returns>
    private async Task<QuePaxaVersionedNode<string>> HostOwingAFailedMembershipLearnAsync(VersionedValue<string> installing)
    {
        QuePaxaVersionedNode<string> host = new(Configuration, FirstHost, Record(4UL, Second));
        QuePaxaVersionedRunner<string> failed = new(host);
        FailingStore failing = new();
        Task failedRun = failed.RunAsync(failing.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken);

        Task<bool> learn = failed.LearnAsync(installing, LearnDurability.InMemory, TestContext.CancellationToken).AsTask();
        await AssertAnsweredOrAbandonedAsync(failed, learn, failedRun).ConfigureAwait(false);
        _ = await Assert.ThrowsExactlyAsync<LoopEndedException>(
            () => learn.WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);
        _ = await Assert.ThrowsExactlyAsync<IOException>(() => failedRun.WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);

        Assert.AreEqual(1, failing.Attempts);
        Assert.AreEqual(installing.NextConfiguration, host.ActiveConfiguration);

        return host;
    }


    /// <summary>
    /// Learns <paramref name="record"/> in memory through a fresh runner over <paramref name="host"/> and
    /// asserts that the learn reaches the store before it completes and that the store then holds the record.
    /// </summary>
    /// <param name="host">The host owing the write.</param>
    /// <param name="record">The record to learn.</param>
    /// <param name="advances">Whether the learn is expected to advance the host.</param>
    /// <returns>A task that completes once the loop has drained.</returns>
    private async Task AssertAnInMemoryLearnWritesBeforeItCompletesAsync(QuePaxaVersionedNode<string> host, VersionedValue<string> record, bool advances)
    {
        QuePaxaVersionedRunner<string> runner = new(host);
        GatedStore store = new();
        Task run = runner.RunAsync(store.PersistAsync, LoopEnds.Ignored, TestContext.CancellationToken);

        //The store holds the write until it is released, so a learn that owes the write cannot complete first
        //and one that skips it completes without the store ever being entered.
        Task entered = store.Entered.WaitAsync(TestContext.CancellationToken);
        Task<bool> learn = runner.LearnAsync(record, LearnDurability.InMemory, TestContext.CancellationToken).AsTask();
        Task first = await Task.WhenAny(entered, learn).WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreSame(entered, first, "The learn completed with its write still owed.");
        Assert.IsFalse(learn.IsCompleted);

        store.Release.Release();

        Assert.AreEqual(advances, await learn.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false));

        RunEnds.Complete(runner, TestContext.CancellationToken);
        await run.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        Assert.HasCount(1, store.States);

        QuePaxaVersionedNode<string> restored = QuePaxaVersionedNode<string>.FromState(Configuration, FirstHost, store.States[0]);

        Assert.AreSame(record, restored.Committed);
        Assert.AreEqual(record.NextConfiguration, restored.ActiveConfiguration);
    }


    /// <summary>A store that records every state it is asked to persist and completes immediately.</summary>
    private sealed class RecordingStore
    {
        public List<QuePaxaVersionedNodeState<string>> States { get; } = [];

        public ValueTask PersistAsync(QuePaxaVersionedNodeState<string> state, CancellationToken cancellationToken)
        {
            States.Add(state);

            return ValueTask.CompletedTask;
        }
    }


    /// <summary>A store that signals entry and holds each write until the test releases it.</summary>
    private sealed class GatedStore
    {
        public SemaphoreSlim Entered { get; } = new(0);

        public SemaphoreSlim Release { get; } = new(0);

        public List<QuePaxaVersionedNodeState<string>> States { get; } = [];

        public async ValueTask PersistAsync(QuePaxaVersionedNodeState<string> state, CancellationToken cancellationToken)
        {
            Entered.Release();
            await Release.WaitAsync(cancellationToken).ConfigureAwait(false);
            States.Add(state);
        }
    }


    /// <summary>A store whose every write fails, counting the attempts.</summary>
    private sealed class FailingStore
    {
        public int Attempts { get; private set; }

        public ValueTask PersistAsync(QuePaxaVersionedNodeState<string> state, CancellationToken cancellationToken)
        {
            Attempts++;

            return ValueTask.FromException(new IOException("The durable store is unavailable."));
        }
    }


    /// <summary>
    /// A receiving seam that records the durability every pushed learn named before handing the record to the
    /// host's runner, so a vector reads what the sender named rather than what the receiver did about it.
    /// </summary>
    /// <param name="runner">The receiving host's runner, which is the sequenced path into that host.</param>
    private sealed class LearnSeamSpy(QuePaxaVersionedRunner<string> runner)
    {
        /// <summary>Every durability a pushed learn named, in arrival order.</summary>
        public List<LearnDurability> Named { get; } = [];


        /// <summary>Hands a pushed record to the host under the durability the sender named.</summary>
        /// <param name="committed">The pushed record.</param>
        /// <param name="durability">How far the sender requires the learn to get.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns><see langword="true"/> when the record advanced the host.</returns>
        public ValueTask<bool> LearnAsync(VersionedValue<string> committed, LearnDurability durability, CancellationToken cancellationToken)
        {
            Named.Add(durability);

            return runner.LearnAsync(committed, durability, cancellationToken);
        }
    }


    /// <summary>
    /// A push that offers a decided record to the hosts its audience names, through the receiving seam of the
    /// one host this vector runs.
    /// </summary>
    /// <param name="member">The member whose seam this push can reach.</param>
    /// <param name="seam">That member's receiving seam.</param>
    /// <remarks>
    /// It names <see cref="LearnDurability.Durable"/> at the receiving host, which is the sender's own
    /// obligation rather than a bet on what the receiver does with the record: the record that installs a
    /// membership may be the only copy of it inside the membership it installs, and the sender is the one
    /// that knows the push crosses a boundary. A member it cannot reach simply does not learn, which is an
    /// operability cost and never a failure of the write.
    /// </remarks>
    private sealed class PushingPublisher(ReplicaId member, LearnSeamSpy seam)
    {
        /// <summary>Offers <paramref name="committed"/> to every host of <paramref name="audience"/> this push reaches.</summary>
        /// <param name="committed">The decided record.</param>
        /// <param name="audience">The hosts to offer it to.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task that completes once the record has been offered.</returns>
        public async ValueTask PublishAsync(VersionedValue<string> committed, ImmutableArray<ReplicaId> audience, CancellationToken cancellationToken)
        {
            foreach(ReplicaId target in audience)
            {
                if(target.Equals(member))
                {
                    _ = await seam.LearnAsync(committed, LearnDurability.Durable, cancellationToken).ConfigureAwait(false);
                }
            }
        }
    }


    /// <summary>A store that writes each state through the JSON codec, keeping the last encoding.</summary>
    private sealed class SerializingStore
    {
        public byte[]? Bytes { get; private set; }

        public ValueTask PersistAsync(QuePaxaVersionedNodeState<string> state, CancellationToken cancellationToken)
        {
            var buffer = new ArrayBufferWriter<byte>();
            QuePaxaMessageJson.CreateVersionedNodeStateSerializer<string>(WriteValue)(state, buffer);
            Bytes = buffer.WrittenSpan.ToArray();

            return ValueTask.CompletedTask;
        }
    }
}
