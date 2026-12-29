using Lumoin.Verisync.Core;
using System.Threading.Channels;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// The storage decision every run loop requires: a host names a store or names that it keeps nothing.
/// </summary>
/// <remarks>
/// Each host is pinned three ways: a null delegate is refused, the instance
/// <see cref="EphemeralPersistence"/> returns leaves nothing recorded as durable, and a delegate the host
/// wrote itself that does nothing is invoked and counted as a completed write. Durability is read through a
/// later run over the same node, because what a node records as durable decides what that run writes. Every
/// count is read after the loop has drained.
/// </remarks>
[TestClass]
internal sealed class EphemeralPersistenceTests
{
    /// <summary>The context of the running test.</summary>
    public TestContext TestContext { get; set; } = null!;

    /// <summary>The first replica.</summary>
    private static ReplicaId First { get; } = Replica(1);

    /// <summary>The second replica.</summary>
    private static ReplicaId Second { get; } = Replica(2);

    /// <summary>The third replica.</summary>
    private static ReplicaId Third { get; } = Replica(3);

    /// <summary>The genesis membership of the versioned hosts.</summary>
    private static QuePaxaConfiguration Configuration { get; } = QuePaxaConfiguration.CreateGenesis(Membership.Of(First, Second, Third));


    [TestMethod]
    public void EachMethodReturnsOneInstancePerTypeArgument()
    {
        Assert.AreSame(EphemeralPersistence.Acceptor<string>(), EphemeralPersistence.Acceptor<string>());
        Assert.AreSame(EphemeralPersistence.Recorder<string>(), EphemeralPersistence.Recorder<string>());
        Assert.AreSame(EphemeralPersistence.RaftState<string>(), EphemeralPersistence.RaftState<string>());
        Assert.AreSame(EphemeralPersistence.VersionedNode<string>(), EphemeralPersistence.VersionedNode<string>());

        Assert.AreNotSame((object)EphemeralPersistence.Acceptor<string>(), EphemeralPersistence.Acceptor<int>());
        Assert.AreNotSame((object)EphemeralPersistence.Recorder<string>(), EphemeralPersistence.Recorder<int>());
        Assert.AreNotSame((object)EphemeralPersistence.RaftState<string>(), EphemeralPersistence.RaftState<int>());
        Assert.AreNotSame((object)EphemeralPersistence.VersionedNode<string>(), EphemeralPersistence.VersionedNode<int>());
    }


    [TestMethod]
    public void EveryDelegateCompletesSynchronously()
    {
        QuePaxaVersionedNode<string> versioned = new(Configuration, Membership.Member(First), Record(4UL, Second));
        RaftNode<string> raft = new(First, [First]);

        ValueTask acceptor = EphemeralPersistence.Acceptor<string>()(FastAcceptor<string>.Initial, TestContext.CancellationToken);
        ValueTask recorder = EphemeralPersistence.Recorder<string>()(QuePaxaRecorder<string>.Leaderless, TestContext.CancellationToken);
        ValueTask raftState = EphemeralPersistence.RaftState<string>()(raft.ToState(), TestContext.CancellationToken);
        ValueTask versionedNode = EphemeralPersistence.VersionedNode<string>()(versioned.ToState(), TestContext.CancellationToken);

        Assert.IsTrue(acceptor.IsCompletedSuccessfully);
        Assert.IsTrue(recorder.IsCompletedSuccessfully);
        Assert.IsTrue(raftState.IsCompletedSuccessfully);
        Assert.IsTrue(versionedNode.IsCompletedSuccessfully);
    }


    [TestMethod]
    public async Task TheAcceptorNodeRefusesANullDelegateBeforeItReadsARequest()
    {
        ConsensusNode<string> node = new();
        Channel<ConsensusRequest<string>> requests = Channel.CreateUnbounded<ConsensusRequest<string>>();
        await requests.Writer.WriteAsync(new PrepareRequest<string>(FastBallot.Classic(2, First)), TestContext.CancellationToken).ConfigureAwait(false);
        requests.Writer.Complete();

        ArgumentNullException refusal = await Assert.ThrowsExactlyAsync<ArgumentNullException>(
            () => node.RunAsync(requests.Reader.ReadAllAsync(TestContext.CancellationToken), (_, _) => ValueTask.CompletedTask, null!, TestContext.CancellationToken)).ConfigureAwait(false);

        Assert.AreEqual("persistAcceptor", refusal.ParamName);
        Assert.AreSame(FastAcceptor<string>.Initial, node.Acceptor);
    }


    [TestMethod]
    public async Task TheAcceptorNodeRecordsNothingAsDurableUnderEphemeralPersistence()
    {
        ConsensusNode<string> node = new();
        AcceptRequest<string> request = new(FastBallot.Classic(2, First), "v");

        await RunAsync(node, request, EphemeralPersistence.Acceptor<string>()).ConfigureAwait(false);

        //The redelivery leaves the acceptor as it is, so it is written only because nothing was recorded.
        int writes = 0;
        await RunAsync(node, request, (_, _) =>
        {
            writes++;

            return ValueTask.CompletedTask;
        }).ConfigureAwait(false);

        Assert.AreEqual(1, writes);
    }


    [TestMethod]
    public async Task TheAcceptorNodeTreatsAHostsOwnNoOpDelegateAsAStore()
    {
        ConsensusNode<string> node = new();
        AcceptRequest<string> request = new(FastBallot.Classic(2, First), "v");
        int writes = 0;
        ValueTask Count(FastAcceptor<string> acceptor, CancellationToken cancellationToken)
        {
            writes++;

            return ValueTask.CompletedTask;
        }

        await RunAsync(node, request, Count).ConfigureAwait(false);

        Assert.AreEqual(1, writes);

        //The first run recorded the write, so the redelivery owes none.
        await RunAsync(node, request, Count).ConfigureAwait(false);

        Assert.AreEqual(1, writes);
    }


    [TestMethod]
    public async Task TheRecorderNodeRefusesANullDelegateBeforeItReadsARequest()
    {
        QuePaxaNode<string> node = new(QuePaxaRecorder<string>.Leaderless);
        Channel<RecordRequest<string>> requests = Channel.CreateUnbounded<RecordRequest<string>>();
        await requests.Writer.WriteAsync(RecorderRequest(), TestContext.CancellationToken).ConfigureAwait(false);
        requests.Writer.Complete();

        ArgumentNullException refusal = await Assert.ThrowsExactlyAsync<ArgumentNullException>(
            () => node.RunAsync(requests.Reader.ReadAllAsync(TestContext.CancellationToken), (_, _) => ValueTask.CompletedTask, null!, TestContext.CancellationToken)).ConfigureAwait(false);

        Assert.AreEqual("persistRecorder", refusal.ParamName);
        Assert.AreEqual(0UL, node.Generation);
    }


    [TestMethod]
    public async Task TheRecorderNodeRecordsNothingAsDurableUnderEphemeralPersistence()
    {
        QuePaxaNode<string> node = new(QuePaxaRecorder<string>.Leaderless);

        await RunAsync(node, RecorderRequest(), EphemeralPersistence.Recorder<string>()).ConfigureAwait(false);

        //The redelivery changes nothing, so it is written only because no generation was recorded.
        int writes = 0;
        await RunAsync(node, RecorderRequest(), (_, _) =>
        {
            writes++;

            return ValueTask.CompletedTask;
        }).ConfigureAwait(false);

        Assert.AreEqual(1, writes);
    }


    [TestMethod]
    public async Task TheRecorderNodeTreatsAHostsOwnNoOpDelegateAsAStore()
    {
        QuePaxaNode<string> node = new(QuePaxaRecorder<string>.Leaderless);
        int writes = 0;
        ValueTask Count(QuePaxaRecorder<string> recorder, CancellationToken cancellationToken)
        {
            writes++;

            return ValueTask.CompletedTask;
        }

        await RunAsync(node, RecorderRequest(), Count).ConfigureAwait(false);

        Assert.AreEqual(1, writes);

        await RunAsync(node, RecorderRequest(), Count).ConfigureAwait(false);

        Assert.AreEqual(1, writes);
    }


    [TestMethod]
    public async Task TheRaftRunnerRefusesANullDelegateAndFaultsTheQueuedProposal()
    {
        RaftRunner<string> runner = new(new RaftNode<string>(First, [First]));
        Task<LogIndex> pending = runner.ProposeAsync("orphan", TestContext.CancellationToken);

        ArgumentNullException refusal = await Assert.ThrowsExactlyAsync<ArgumentNullException>(
            () => RunEnds.Settled(runner.RunAsync((_, _, _) => ValueTask.CompletedTask, null!, (_, _) => ValueTask.CompletedTask, null, LoopEnds.Ignored, TestContext.CancellationToken))).ConfigureAwait(false);

        Assert.AreEqual("persistState", refusal.ParamName);
        LoopEndedException fault = await Assert.ThrowsExactlyAsync<LoopEndedException>(
            () => RunEnds.Settled(pending)).ConfigureAwait(false);
        Assert.AreSame(refusal, fault.InnerException);
        _ = await Assert.ThrowsExactlyAsync<ChannelClosedException>(
            () => RunEnds.Settled(runner.ProposeAsync("late", TestContext.CancellationToken))).ConfigureAwait(false);
    }


    [TestMethod]
    public async Task TheRaftRunnerLeavesTheWriteOwedUnderEphemeralPersistence()
    {
        RaftNode<string> node = new(First, [First]);

        await CampaignAsync(node, EphemeralPersistence.RaftState<string>()).ConfigureAwait(false);

        //A heartbeat writes only what is owed, so a write here shows that the campaign recorded none.
        int writes = 0;
        await HeartbeatAsync(node, (_, _) =>
        {
            writes++;

            return ValueTask.CompletedTask;
        }).ConfigureAwait(false);

        Assert.AreEqual(1, writes);
    }


    [TestMethod]
    public async Task TheRaftRunnerTreatsAHostsOwnNoOpDelegateAsAStore()
    {
        RaftNode<string> node = new(First, [First]);
        int writes = 0;
        ValueTask Count(RaftNodeState<string> state, CancellationToken cancellationToken)
        {
            writes++;

            return ValueTask.CompletedTask;
        }

        await CampaignAsync(node, Count).ConfigureAwait(false);

        Assert.AreEqual(1, writes);

        await HeartbeatAsync(node, Count).ConfigureAwait(false);

        Assert.AreEqual(1, writes);
    }


    [TestMethod]
    public async Task TheVersionedRunnerRefusesANullDelegateAndLeavesTheNodeUnclaimed()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, Membership.Member(First), Record(4UL, Second));
        QuePaxaVersionedRunner<string> runner = new(host);
        Task<VersionedValue<string>?> pending = runner.ReadCommittedAsync(TestContext.CancellationToken).AsTask();

        ArgumentNullException refusal = await Assert.ThrowsExactlyAsync<ArgumentNullException>(
            () => RunEnds.Settled(runner.RunAsync(null!, LoopEnds.Ignored, TestContext.CancellationToken))).ConfigureAwait(false);

        Assert.AreEqual("persistNode", refusal.ParamName);
        _ = await Assert.ThrowsExactlyAsync<ChannelClosedException>(
            () => RunEnds.Settled(runner.ReadCommittedAsync(TestContext.CancellationToken).AsTask())).ConfigureAwait(false);
        LoopEndedException fault = await Assert.ThrowsExactlyAsync<LoopEndedException>(
            () => pending.WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);
        Assert.AreSame(refusal, fault.InnerException);

        //A claimed node refuses a direct learn, so this one succeeding shows that no claim is held.
        Assert.IsTrue(host.Learn(Record(5UL, Third)));
    }


    [TestMethod]
    public async Task ANullDelegateOnARunningVersionedRunnerLeavesItsLoopServing()
    {
        QuePaxaVersionedRunner<string> runner = new(new QuePaxaVersionedNode<string>(Configuration, Membership.Member(First), Record(4UL, Second)));
        Task run = runner.RunAsync(EphemeralPersistence.VersionedNode<string>(), LoopEnds.Ignored, TestContext.CancellationToken);

        _ = await Assert.ThrowsExactlyAsync<ArgumentNullException>(
            () => RunEnds.Settled(runner.RunAsync(null!, LoopEnds.Ignored, TestContext.CancellationToken))).ConfigureAwait(false);

        VersionedValue<string>? committed = await runner.ReadCommittedAsync(TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(new RegisterVersion(4UL), committed?.Version);
        RunEnds.Complete(runner, TestContext.CancellationToken);
        await run.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
    }


    [TestMethod]
    public async Task TheVersionedRunnerRecordsNothingAsDurableUnderEphemeralPersistence()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, Membership.Member(First), Record(4UL, Second));

        await ServeAndCheckpointAsync(host, EphemeralPersistence.VersionedNode<string>()).ConfigureAwait(false);

        int writes = 0;
        await CheckpointAsync(host, (_, _) =>
        {
            writes++;

            return ValueTask.CompletedTask;
        }).ConfigureAwait(false);

        Assert.AreEqual(1, writes);
    }


    [TestMethod]
    public async Task AHostDrivingTheNodeItselfRecordsNothingAsDurableUnderEphemeralPersistence()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, Membership.Member(First), Record(4UL, Second));
        Assert.IsTrue(host.Learn(Record(5UL, Second)));

        await host.MakeDurableAsync(EphemeralPersistence.VersionedNode<string>(), TestContext.CancellationToken).ConfigureAwait(false);

        int writes = 0;
        await host.MakeDurableAsync((_, _) =>
        {
            writes++;

            return ValueTask.CompletedTask;
        }, TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(1, writes);
    }


    [TestMethod]
    public async Task TheVersionedRunnerTreatsAHostsOwnNoOpDelegateAsAStore()
    {
        QuePaxaVersionedNode<string> host = new(Configuration, Membership.Member(First), Record(4UL, Second));
        int writes = 0;
        ValueTask Count(QuePaxaVersionedNodeState<string> state, CancellationToken cancellationToken)
        {
            writes++;

            return ValueTask.CompletedTask;
        }

        await ServeAndCheckpointAsync(host, Count).ConfigureAwait(false);

        Assert.AreEqual(1, writes);

        await CheckpointAsync(host, Count).ConfigureAwait(false);

        Assert.AreEqual(1, writes);
    }


    /// <summary>
    /// A host that learned its way to <see cref="RegisterVersion.MaxValue"/> has no snapshot to take, so a
    /// checkpoint and a read succeed only where no snapshot is attempted.
    /// </summary>
    [TestMethod]
    public async Task TheVersionedRunnerTakesNoSnapshotUnderEphemeralPersistence()
    {
        QuePaxaVersionedRunner<string> runner = new(new QuePaxaVersionedNode<string>(Configuration, Membership.Member(First), Record(4UL, Second)));
        Task run = runner.RunAsync(EphemeralPersistence.VersionedNode<string>(), LoopEnds.Ignored, TestContext.CancellationToken);
        VersionedValue<string> spent = new(RegisterVersion.MaxValue, Third, ProposerEpoch.First, 0, Configuration, "spent");

        Assert.IsTrue(await runner.LearnAsync(spent, LearnDurability.Durable, TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false));
        await runner.MakeDurableAsync(TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
        VersionedValue<string>? committed = await runner.ReadCommittedAsync(TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreSame(spent, committed);
        RunEnds.Complete(runner, TestContext.CancellationToken);
        await run.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
    }


    /// <summary>Drives <paramref name="node"/> over the one request and drains the loop.</summary>
    /// <param name="node">The node to drive.</param>
    /// <param name="request">The request to serve.</param>
    /// <param name="persist">The delegate the loop runs under.</param>
    /// <returns>A task that completes once the loop has drained.</returns>
    private async Task RunAsync(ConsensusNode<string> node, ConsensusRequest<string> request, PersistAcceptorDelegate<string> persist)
    {
        Channel<ConsensusRequest<string>> requests = Channel.CreateUnbounded<ConsensusRequest<string>>();
        await requests.Writer.WriteAsync(request, TestContext.CancellationToken).ConfigureAwait(false);
        requests.Writer.Complete();

        await node.RunAsync(requests.Reader.ReadAllAsync(TestContext.CancellationToken), (_, _) => ValueTask.CompletedTask, persist, TestContext.CancellationToken).ConfigureAwait(false);
    }


    /// <summary>Drives <paramref name="node"/> over the one request and drains the loop.</summary>
    /// <param name="node">The node to drive.</param>
    /// <param name="request">The request to serve.</param>
    /// <param name="persist">The delegate the loop runs under.</param>
    /// <returns>A task that completes once the loop has drained.</returns>
    private async Task RunAsync(QuePaxaNode<string> node, RecordRequest<string> request, PersistRecorderDelegate<string> persist)
    {
        Channel<RecordRequest<string>> requests = Channel.CreateUnbounded<RecordRequest<string>>();
        await requests.Writer.WriteAsync(request, TestContext.CancellationToken).ConfigureAwait(false);
        requests.Writer.Complete();

        await node.RunAsync(requests.Reader.ReadAllAsync(TestContext.CancellationToken), (_, _) => ValueTask.CompletedTask, persist, TestContext.CancellationToken).ConfigureAwait(false);
    }


    /// <summary>Runs one election on a fresh runner over <paramref name="node"/> and drains it.</summary>
    /// <param name="node">The node to drive.</param>
    /// <param name="persist">The delegate the loop runs under.</param>
    /// <returns>A task that completes once the loop has drained.</returns>
    private async Task CampaignAsync(RaftNode<string> node, PersistRaftStateDelegate<string> persist)
    {
        RaftRunner<string> runner = new(node);
        await runner.TriggerElectionAsync(TestContext.CancellationToken).ConfigureAwait(false);
        RunEnds.Complete(runner, TestContext.CancellationToken);

        await runner.RunAsync((_, _, _) => ValueTask.CompletedTask, persist, (_, _) => ValueTask.CompletedTask, null, LoopEnds.Ignored, TestContext.CancellationToken).ConfigureAwait(false);
    }


    /// <summary>Runs one heartbeat on a fresh runner over <paramref name="node"/> and drains it.</summary>
    /// <param name="node">The node to drive.</param>
    /// <param name="persist">The delegate the loop runs under.</param>
    /// <returns>A task that completes once the loop has drained.</returns>
    private async Task HeartbeatAsync(RaftNode<string> node, PersistRaftStateDelegate<string> persist)
    {
        RaftRunner<string> runner = new(node);
        await runner.TriggerHeartbeatAsync(TestContext.CancellationToken).ConfigureAwait(false);
        RunEnds.Complete(runner, TestContext.CancellationToken);

        await runner.RunAsync((_, _, _) => ValueTask.CompletedTask, persist, (_, _) => ValueTask.CompletedTask, null, LoopEnds.Ignored, TestContext.CancellationToken).ConfigureAwait(false);
    }


    /// <summary>Serves one record request and one checkpoint on a fresh runner over <paramref name="host"/>.</summary>
    /// <param name="host">The host to drive.</param>
    /// <param name="persist">The delegate the loop runs under.</param>
    /// <returns>A task that completes once the loop has drained.</returns>
    private async Task ServeAndCheckpointAsync(QuePaxaVersionedNode<string> host, PersistVersionedNodeDelegate<string> persist)
    {
        QuePaxaVersionedRunner<string> runner = new(host);
        RegisterVersion at = new(5UL);
        PrioritizedProposal<VersionedValue<string>> proposal = new(new ProposalKey(ProposalPriority.Lowest, ProposerLane.For(Second)), Record(5UL, Second));
        VersionedRecordRequest<VersionedValue<string>> request = new(at, new RecordRequest<VersionedValue<string>>(RecorderStep.RoundOnePhaseZero, proposal));
        Task<VersionedRecordReply<VersionedValue<string>>> call = runner.RecordAsync(request, TestContext.CancellationToken).AsTask();
        Task checkpoint = runner.MakeDurableAsync(TestContext.CancellationToken).AsTask();
        RunEnds.Complete(runner, TestContext.CancellationToken);

        await runner.RunAsync(persist, LoopEnds.Ignored, TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(at, (await call.ConfigureAwait(false)).Version);
        await checkpoint.ConfigureAwait(false);
    }


    /// <summary>Runs one checkpoint on a fresh runner over <paramref name="host"/> and drains it.</summary>
    /// <param name="host">The host to drive.</param>
    /// <param name="persist">The delegate the loop runs under.</param>
    /// <returns>A task that completes once the loop has drained.</returns>
    private async Task CheckpointAsync(QuePaxaVersionedNode<string> host, PersistVersionedNodeDelegate<string> persist)
    {
        QuePaxaVersionedRunner<string> runner = new(host);
        Task checkpoint = runner.MakeDurableAsync(TestContext.CancellationToken).AsTask();
        RunEnds.Complete(runner, TestContext.CancellationToken);

        await runner.RunAsync(persist, LoopEnds.Ignored, TestContext.CancellationToken).ConfigureAwait(false);
        await checkpoint.ConfigureAwait(false);
    }


    /// <summary>A record request at the first step a recorder accepts.</summary>
    /// <returns>The request.</returns>
    private static RecordRequest<string> RecorderRequest()
    {
        return new RecordRequest<string>(RecorderStep.RoundOnePhaseZero, new PrioritizedProposal<string>(new ProposalKey(new ProposalPriority(5UL), ProposerLane.For(First)), "a"));
    }


    /// <summary>A committed record under the genesis membership.</summary>
    /// <param name="version">The version the record was written at.</param>
    /// <param name="writer">The replica that wrote it.</param>
    /// <returns>The record.</returns>
    private static VersionedValue<string> Record(ulong version, ReplicaId writer)
    {
        return new VersionedValue<string>(new RegisterVersion(version), writer, ProposerEpoch.First, 0, Configuration, "committed");
    }


    /// <summary>A replica identity whose first byte is <paramref name="id"/>.</summary>
    /// <param name="id">The distinguishing byte.</param>
    /// <returns>The identity.</returns>
    private static ReplicaId Replica(byte id)
    {
        Span<byte> buffer = stackalloc byte[ReplicaId.Size];
        buffer[0] = id;

        return ReplicaId.FromSpan(buffer);
    }
}
