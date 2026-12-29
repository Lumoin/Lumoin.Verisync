using Lumoin.Verisync.Core;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// Drives the message-driven runner deterministically: each test enqueues every work item the scenario needs
/// — host triggers, peer envelopes, proposals — then completes the runner's channel and awaits
/// <see cref="RaftRunner{TCommand}.RunAsync"/>, which drains the single-consumer queue in order and returns.
/// Draining the FIFO to completion is the synchronization boundary, never a wall clock: there is no
/// <c>Stopwatch</c>, no <c>Task.Delay</c>, no poll-until-deadline. Every wait observes
/// <see cref="TestContext.CancellationToken"/>, through which the harness ends a hung test and which settles
/// nothing. Peers are synthetic — their replies are fed in directly and the runner's outbound sends are
/// captured — because the cluster-wide protocol (election safety, replication, commit, Figure 8) is proven
/// deterministically against the synchronous core in <c>RaftNodeTests</c>; here the subject is the runner's
/// own contract: single-consumer ordering, persist-before-send, the in-order apply seam, proposal fault
/// isolation, restart-from-persisted-state, the abandonment of pending and in-flight proposals when the loop
/// faults or is cancelled, and the fail-fast producer contract after <see cref="RaftRunner{TCommand}.Complete"/>.
/// </summary>
[TestClass]
internal sealed class RaftRunnerTests
{
    private static ReplicaId N1 { get; } = Replica(1);
    private static ReplicaId N2 { get; } = Replica(2);
    private static ReplicaId N3 { get; } = Replica(3);

    private static ImmutableArray<ReplicaId> Members { get; } = [N1, N2, N3];

    public TestContext TestContext { get; set; } = null!;


    [TestMethod]
    public async Task TriggerElectionRoutesTheCampaignAndElectsTheLeader()
    {
        //A triggered campaign plus one granting peer reply (self-vote and one peer is a 2-of-3 majority) drives
        //the runner's node to leader for term one, and the campaign was broadcast (a vote request was sent).
        Runner runner = new(new RaftNode<string>(N1, Members), TestContext.CancellationToken);
        await using ConfiguredAsyncDisposable cleanup = runner.ConfigureAwait(false);

        await runner.TriggerElectionAsync().ConfigureAwait(false);
        await runner.SubmitAsync(RaftEnvelope<string>.ForVoteReply(N2, new RequestVoteReply(Term.First, true))).ConfigureAwait(false);
        await runner.DrainAsync().ConfigureAwait(false);

        Assert.AreEqual(RaftRole.Leader, runner.Node.Role);
        Assert.AreEqual(Term.First, runner.Node.CurrentTerm);
        Assert.IsGreaterThan(0L, runner.SendCount);
    }


    [TestMethod]
    public async Task ProposeOnTheLeaderCommitsAndAppliesInOrder()
    {
        //Three proposals on the leader take indices one, two, three; one follower acknowledging match index
        //three is a majority for the current-term entries, so the commit point advances and the apply seam
        //observes the identical (index, command) sequence in order — no gaps, no reordering, no duplicates.
        Runner runner = new(new RaftNode<string>(N1, Members), TestContext.CancellationToken);
        await using ConfiguredAsyncDisposable cleanup = runner.ConfigureAwait(false);

        await runner.TriggerElectionAsync().ConfigureAwait(false);
        await runner.SubmitAsync(RaftEnvelope<string>.ForVoteReply(N2, new RequestVoteReply(Term.First, true))).ConfigureAwait(false);

        Task<LogIndex> first = runner.ProposeAsync("alpha");
        Task<LogIndex> second = runner.ProposeAsync("beta");
        Task<LogIndex> third = runner.ProposeAsync("gamma");

        await runner.SubmitAsync(RaftEnvelope<string>.ForAppendReply(N2, new AppendEntriesReply(Term.First, AppendEntriesRefusal.None, new LogIndex(3)))).ConfigureAwait(false);
        await runner.DrainAsync().ConfigureAwait(false);

        Assert.AreEqual(LogIndex.First, await first.ConfigureAwait(false));
        Assert.AreEqual(new LogIndex(2), await second.ConfigureAwait(false));
        Assert.AreEqual(new LogIndex(3), await third.ConfigureAwait(false));

        (LogIndex Index, string Command)[] expected = [(LogIndex.First, "alpha"), (new LogIndex(2), "beta"), (new LogIndex(3), "gamma")];
        Assert.AreSequenceEqual(expected, runner.Applied.ToArray());
    }


    [TestMethod]
    public async Task ProposeOnAFollowerFaultsWithInvalidOperationAndTheLoopSurvives()
    {
        //A propose addressed to a non-leader faults its own task with InvalidOperationException; a second
        //propose queued behind it faults the same way, proving the first fault did not tear down the consumer
        //loop, and the run task itself completes normally.
        Runner runner = new(new RaftNode<string>(N2, Members), TestContext.CancellationToken);
        await using ConfiguredAsyncDisposable cleanup = runner.ConfigureAwait(false);

        Task<LogIndex> first = runner.ProposeAsync("nope");
        Task<LogIndex> second = runner.ProposeAsync("still-nope");

        await runner.DrainAsync().ConfigureAwait(false);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => first).ConfigureAwait(false);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => second).ConfigureAwait(false);
        Assert.AreEqual(RaftRole.Follower, runner.Node.Role);
    }


    [TestMethod]
    public async Task PersistIsObservedBeforeTheOutboundSend()
    {
        //The HANDLE -> PERSIST -> APPLY -> SEND sequence means the durable snapshot lands before any outbound
        //envelope that could carry it. Across the runner's recorded delegate firings the first send must be
        //preceded by a persist, so a peer never observes state that is not yet durable.
        Runner runner = new(new RaftNode<string>(N1, Members), TestContext.CancellationToken);
        await using ConfiguredAsyncDisposable cleanup = runner.ConfigureAwait(false);

        await runner.TriggerElectionAsync().ConfigureAwait(false);
        await runner.SubmitAsync(RaftEnvelope<string>.ForVoteReply(N2, new RequestVoteReply(Term.First, true))).ConfigureAwait(false);
        await runner.DrainAsync().ConfigureAwait(false);

        string[] events = runner.Events.ToArray();
        int firstPersist = Array.IndexOf(events, "persist");
        int firstSend = Array.IndexOf(events, "send");
        Assert.IsGreaterThan(-1, firstPersist);
        Assert.IsGreaterThan(-1, firstSend);
        Assert.IsLessThan(firstSend, firstPersist);
    }


    [TestMethod]
    public async Task ApplyIsInOrderWithNoGapsOrDuplicatesWithinAProcessLifetime()
    {
        //Within one process lifetime the apply seam is exactly-once and in order: with five committed entries
        //the observed indices must be 1, 2, 3, 4, 5 with no repeats and no holes.
        Runner runner = new(new RaftNode<string>(N1, Members), TestContext.CancellationToken);
        await using ConfiguredAsyncDisposable cleanup = runner.ConfigureAwait(false);

        await runner.TriggerElectionAsync().ConfigureAwait(false);
        await runner.SubmitAsync(RaftEnvelope<string>.ForVoteReply(N2, new RequestVoteReply(Term.First, true))).ConfigureAwait(false);

        for(int i = 0; i < 5; i++)
        {
            _ = runner.ProposeAsync($"cmd-{i}");
        }

        await runner.SubmitAsync(RaftEnvelope<string>.ForAppendReply(N2, new AppendEntriesReply(Term.First, AppendEntriesRefusal.None, new LogIndex(5)))).ConfigureAwait(false);
        await runner.DrainAsync().ConfigureAwait(false);

        LogIndex[] indices = runner.Applied.Select(entry => entry.Index).ToArray();
        LogIndex[] expected = [LogIndex.First, new(2), new(3), new(4), new(5)];
        Assert.AreSequenceEqual(expected, indices);
    }


    [TestMethod]
    public async Task ARestartedNodeReappliesFromPersistedStateOnCatchUp()
    {
        //A follower restarted from its last persisted state (a fresh node via FromState behind a fresh runner)
        //rejoins, and a heartbeat catches it up so it reapplies the committed content. Apply is at-least-once
        //across restart, so convergence of the applied content is the assertion.
        var entries = ImmutableArray.Create(new RaftLogEntry<string>(Term.First, "one"), new RaftLogEntry<string>(Term.First, "two"));
        (LogIndex Index, string Command)[] expected = [(LogIndex.First, "one"), (new LogIndex(2), "two")];
        RaftNodeState<string> persisted;

        //First lifetime: the follower receives the two entries with a leader commit of two, applies them, and
        //persists a durable state captured for the restart.
        {
            Runner original = new(new RaftNode<string>(N2, Members), TestContext.CancellationToken);
            await using ConfiguredAsyncDisposable cleanup = original.ConfigureAwait(false);

            await original.SubmitAsync(RaftEnvelope<string>.ForAppendRequest(N1, new AppendEntriesRequest<string>(Term.First, N1, LogIndex.BeforeFirst, Term.Zero, entries, new LogIndex(2)))).ConfigureAwait(false);
            await original.DrainAsync().ConfigureAwait(false);

            Assert.AreSequenceEqual(expected, original.Applied.ToArray());
            persisted = original.LastPersisted ?? throw new InvalidOperationException("The follower never persisted a state to restart from.");
        }

        //Second lifetime: a fresh runner over the restored node. The commit index is volatile, so the restored
        //node rediscovers it from the leader's heartbeat and reapplies the committed prefix (at-least-once).
        {
            Runner restarted = new(RaftNode<string>.FromState(N2, Members, persisted), TestContext.CancellationToken);
            await using ConfiguredAsyncDisposable cleanup = restarted.ConfigureAwait(false);

            await restarted.SubmitAsync(RaftEnvelope<string>.ForAppendRequest(N1, new AppendEntriesRequest<string>(Term.First, N1, new LogIndex(2), Term.First, [], new LogIndex(2)))).ConfigureAwait(false);
            await restarted.DrainAsync().ConfigureAwait(false);

            Assert.AreSequenceEqual(expected, restarted.Applied.ToArray());
        }
    }


    [TestMethod]
    public async Task AFaultingHookFaultsThePendingAndInFlightProposalsAndLaterProposalsFailFast()
    {
        //A persist hook that throws (the documented fail-closed path for a broken durable store) ends the
        //loop; the in-flight proposal and every queued one must fault instead of hanging forever, and a
        //proposal issued after the fault must fail fast on the completed channel. Every await on a proposal
        //task observes the test's token through WaitAsync, so the harness can end a regression to the
        //orphaning behaviour. This scenario drives a raw runner because it needs a bespoke persist hook the
        //shared harness does not expose.
        CancellationToken cancellationToken = TestContext.CancellationToken;

        RaftNode<string> node = new(N1, [N1]);
        RaftRunner<string> runner = new(node);

        //The election persists once before any proposal, so the gate arms on the second persist — the first
        //proposal's — and the trigger/propose FIFO order makes the sequence deterministic without polling.
        int persistCalls = 0;
        TaskCompletionSource persistEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource persistGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        PersistRaftStateDelegate<string> persist = async (_, _) =>
        {
            if(Interlocked.Increment(ref persistCalls) == 1)
            {
                return;
            }

            persistEntered.TrySetResult();
            await persistGate.Task.ConfigureAwait(false);

            throw new IOException("The durable store failed.");
        };

        Task run = runner.RunAsync(DiscardSend, persist, IgnoreDivergence, null, LoopEnds.Ignored, cancellationToken);

        //A lone node is its own majority, so the triggered election makes it leader before the proposals.
        await runner.TriggerElectionAsync(cancellationToken).ConfigureAwait(false);

        Task<LogIndex> inFlight = runner.ProposeAsync("first", cancellationToken);
        //The election behind the proposal writes too, so a loop that skipped the proposal still enters the hook and ends.
        await runner.TriggerElectionAsync(cancellationToken).ConfigureAwait(false);
        await RunEnds.SignalledAsync(persistEntered.Task, run, cancellationToken).ConfigureAwait(false);

        //The loop is parked inside the first proposal's persist, so the second proposal stays queued.
        Task<LogIndex> queued = runner.ProposeAsync("second", cancellationToken);
        Assert.IsFalse(inFlight.IsCompleted);
        Assert.IsFalse(queued.IsCompleted);

        persistGate.SetResult();

        //The loop surfaces the store failure, and both proposals fault with the abandonment exception that
        //carries the same loop failure as its inner exception.
        IOException loopFault = await Assert.ThrowsExactlyAsync<IOException>(() => run.WaitAsync(cancellationToken)).ConfigureAwait(false);
        LoopEndedException inFlightFault = await Assert.ThrowsExactlyAsync<LoopEndedException>(() => RunEnds.Settled(inFlight)).ConfigureAwait(false);
        LoopEndedException queuedFault = await Assert.ThrowsExactlyAsync<LoopEndedException>(() => RunEnds.Settled(queued)).ConfigureAwait(false);
        Assert.AreSame(loopFault, inFlightFault.InnerException);
        Assert.AreSame(loopFault, queuedFault.InnerException);

        await Assert.ThrowsExactlyAsync<ChannelClosedException>(
            () => RunEnds.Settled(runner.ProposeAsync("third", cancellationToken))).ConfigureAwait(false);
    }


    [TestMethod]
    public async Task CancellationMidDispatchCancelsTheInFlightAndQueuedProposals()
    {
        //Cancellation that lands between a proposal's dequeue and its result — here inside its persist hook —
        //must cancel that in-flight proposal along with the queued ones, not leave it forever pending with
        //neither a result nor a cancellation. Every await observes the test's token through WaitAsync so the
        //harness can end a regression to the orphaning behaviour; that token also surfaces as
        //TaskCanceledException, so the IsCanceled asserts on the proposal tasks are the discriminating check.
        using CancellationTokenSource stopSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);

        RaftNode<string> node = new(N1, [N1]);
        RaftRunner<string> runner = new(node);

        int persistCalls = 0;
        TaskCompletionSource persistEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        PersistRaftStateDelegate<string> persist = async (_, persistToken) =>
        {
            if(Interlocked.Increment(ref persistCalls) == 1)
            {
                return;
            }

            persistEntered.TrySetResult();
            await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, persistToken).ConfigureAwait(false);
        };

        Task run = runner.RunAsync(DiscardSend, persist, IgnoreDivergence, null, LoopEnds.Ignored, stopSource.Token);

        await runner.TriggerElectionAsync(stopSource.Token).ConfigureAwait(false);

        Task<LogIndex> inFlight = runner.ProposeAsync("hangs", stopSource.Token);
        //The election behind the proposal writes too, so a loop that skipped the proposal still enters the hook and ends.
        await runner.TriggerElectionAsync(stopSource.Token).ConfigureAwait(false);
        await RunEnds.SignalledAsync(persistEntered.Task, run, TestContext.CancellationToken).ConfigureAwait(false);
        Task<LogIndex> queued = runner.ProposeAsync("waits", stopSource.Token);

        await stopSource.CancelAsync().ConfigureAwait(false);

        await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => run.WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);
        await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => RunEnds.Settled(inFlight)).ConfigureAwait(false);
        await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => RunEnds.Settled(queued)).ConfigureAwait(false);
        Assert.IsTrue(inFlight.IsCanceled);
        Assert.IsTrue(queued.IsCanceled);
    }


    [TestMethod]
    public async Task ProposalsAndTriggersFailFastAfterComplete()
    {
        //Complete() is the documented wind-down; afterwards the producers fault with ChannelClosedException —
        //the documented fail-fast — rather than enqueuing work no loop will ever dispatch.
        RaftNode<string> node = new(N1, [N1]);
        RaftRunner<string> runner = new(node);
        Task run = runner.RunAsync(DiscardSend, EphemeralPersistence.RaftState<string>(), IgnoreDivergence, null, LoopEnds.Ignored, TestContext.CancellationToken);

        RunEnds.Complete(runner, TestContext.CancellationToken);
        await run.ConfigureAwait(false);

        await Assert.ThrowsExactlyAsync<ChannelClosedException>(
            () => RunEnds.Settled(runner.ProposeAsync("late", TestContext.CancellationToken))).ConfigureAwait(false);
        await Assert.ThrowsExactlyAsync<ChannelClosedException>(
            () => runner.TriggerHeartbeatAsync(TestContext.CancellationToken).AsTask()).ConfigureAwait(false);
    }


    [TestMethod]
    public async Task RunAsyncWithANullSendFailsClosedInsteadOfHangingAPendingProposal()
    {
        //A proposal enqueued before the runner starts would hang forever if RunAsync(null) threw its argument
        //validation without completing the writer. The fix fails closed exactly as an early loop exit does, so
        //the pending proposal faults and a later proposal fails fast. Every await observes the test's
        //token through WaitAsync, so the harness can end a regression to the hanging behaviour.
        CancellationToken cancellationToken = TestContext.CancellationToken;

        RaftNode<string> node = new(N1, [N1]);
        RaftRunner<string> runner = new(node);

        Task<LogIndex> pending = runner.ProposeAsync("orphan", cancellationToken);

        ArgumentNullException validation = await Assert.ThrowsExactlyAsync<ArgumentNullException>(
            () => RunEnds.Settled(runner.RunAsync(null!, EphemeralPersistence.RaftState<string>(), IgnoreDivergence, null, LoopEnds.Ignored, cancellationToken))).ConfigureAwait(false);

        //The pending proposal faults with the abandonment exception carrying the validation failure as its inner.
        LoopEndedException pendingFault = await Assert.ThrowsExactlyAsync<LoopEndedException>(
            () => RunEnds.Settled(pending)).ConfigureAwait(false);
        Assert.AreSame(validation, pendingFault.InnerException);
        Assert.AreEqual("send", validation.ParamName);

        //The writer is completed, so a proposal issued afterwards fails fast rather than hanging on a dead runner.
        await Assert.ThrowsExactlyAsync<ChannelClosedException>(
            () => RunEnds.Settled(runner.ProposeAsync("late", cancellationToken))).ConfigureAwait(false);
    }


    [TestMethod]
    public async Task CancellationAttributesTheRunnerTokenToTheCancelledProposals()
    {
        //When the runner's own token cancels the loop mid-dispatch, the cancelled in-flight and queued proposals
        //must carry that token as their cancellation cause rather than a token-less cancellation that loses the
        //attribution. Every await observes the test's token, so the harness can end a regression that hangs.
        using CancellationTokenSource stopSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);

        RaftNode<string> node = new(N1, [N1]);
        RaftRunner<string> runner = new(node);

        int persistCalls = 0;
        TaskCompletionSource persistEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        PersistRaftStateDelegate<string> persist = async (_, persistToken) =>
        {
            if(Interlocked.Increment(ref persistCalls) == 1)
            {
                return;
            }

            persistEntered.TrySetResult();
            await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, persistToken).ConfigureAwait(false);
        };

        Task run = runner.RunAsync(DiscardSend, persist, IgnoreDivergence, null, LoopEnds.Ignored, stopSource.Token);

        await runner.TriggerElectionAsync(stopSource.Token).ConfigureAwait(false);

        Task<LogIndex> inFlight = runner.ProposeAsync("hangs", stopSource.Token);
        //The election behind the proposal writes too, so a loop that skipped the proposal still enters the hook and ends.
        await runner.TriggerElectionAsync(stopSource.Token).ConfigureAwait(false);
        await RunEnds.SignalledAsync(persistEntered.Task, run, TestContext.CancellationToken).ConfigureAwait(false);
        Task<LogIndex> queued = runner.ProposeAsync("waits", stopSource.Token);

        await stopSource.CancelAsync().ConfigureAwait(false);

        await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => run.WaitAsync(TestContext.CancellationToken)).ConfigureAwait(false);
        TaskCanceledException inFlightCancel = await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => RunEnds.Settled(inFlight)).ConfigureAwait(false);
        TaskCanceledException queuedCancel = await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => RunEnds.Settled(queued)).ConfigureAwait(false);
        Assert.AreEqual(stopSource.Token, inFlightCancel.CancellationToken);
        Assert.AreEqual(stopSource.Token, queuedCancel.CancellationToken);
    }


    [TestMethod]
    public async Task AHookCancellationUnrelatedToTheRunnerTokenFaultsTheProposalsInsteadOfCancelling()
    {
        //A hook that throws OperationCanceledException for its own reasons — carrying a token unrelated to the
        //runner's, while the runner token is never signalled — is a hook failure, not a clean stop, so the loop
        //must FAULT the pending proposals rather than cancel them. That is the misclassification the narrowed
        //catch filter closes. Every await observes the test's token through WaitAsync.
        CancellationToken cancellationToken = TestContext.CancellationToken;

        RaftNode<string> node = new(N1, [N1]);
        RaftRunner<string> runner = new(node);

        using CancellationTokenSource hookSource = new();
        OperationCanceledException hookFailure = new(hookSource.Token);
        int persistCalls = 0;
        TaskCompletionSource persistEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource persistGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        PersistRaftStateDelegate<string> persist = async (_, _) =>
        {
            if(Interlocked.Increment(ref persistCalls) == 1)
            {
                return;
            }

            persistEntered.TrySetResult();
            await persistGate.Task.ConfigureAwait(false);
            await hookSource.CancelAsync().ConfigureAwait(false);

            throw hookFailure;
        };

        Task run = runner.RunAsync(DiscardSend, persist, IgnoreDivergence, null, LoopEnds.Ignored, cancellationToken);

        await runner.TriggerElectionAsync(cancellationToken).ConfigureAwait(false);

        Task<LogIndex> inFlight = runner.ProposeAsync("first", cancellationToken);
        //The election behind the proposal writes too, so a loop that skipped the proposal still enters the hook and ends.
        await runner.TriggerElectionAsync(cancellationToken).ConfigureAwait(false);
        await RunEnds.SignalledAsync(persistEntered.Task, run, cancellationToken).ConfigureAwait(false);
        Task<LogIndex> queued = runner.ProposeAsync("second", cancellationToken);

        persistGate.SetResult();

        //The hook's OperationCanceledException ends the loop and surfaces on the run task as a cancellation; how
        //it surfaces there is not the subject, so it is swallowed. The proposals are the subject.
        try
        {
            await run.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch(OperationCanceledException)
        {
            //Expected: the loop re-throws the hook's OCE, cancelling the run task.
        }

        //Because the runner token was never signalled, the proposals FAULT with the wrapping exception carrying
        //the hook's OCE as its inner, rather than cancelling on a token that was not the runner's.
        LoopEndedException inFlightFault = await Assert.ThrowsExactlyAsync<LoopEndedException>(() => RunEnds.Settled(inFlight)).ConfigureAwait(false);
        LoopEndedException queuedFault = await Assert.ThrowsExactlyAsync<LoopEndedException>(() => RunEnds.Settled(queued)).ConfigureAwait(false);
        Assert.AreSame(hookFailure, inFlightFault.InnerException);
        Assert.AreSame(hookFailure, queuedFault.InnerException);
        Assert.IsFalse(inFlight.IsCanceled);
        Assert.IsFalse(queued.IsCanceled);
    }


    /// <summary>Pins persist-before-send for the inbound-VoteRequest reply path specifically, distinct from the
    /// campaign-broadcast path PersistIsObservedBeforeTheOutboundSend already covers.</summary>
    [TestMethod]
    public async Task RespondingToAnInboundVoteRequestPersistsBeforeTheReply()
    {
        Runner runner = new(new RaftNode<string>(N1, Members), TestContext.CancellationToken);
        await using ConfiguredAsyncDisposable cleanup = runner.ConfigureAwait(false);

        RequestVoteRequest request = new(Term.First, N2, LogIndex.BeforeFirst, Term.Zero);
        await runner.SubmitAsync(RaftEnvelope<string>.ForVoteRequest(N2, request)).ConfigureAwait(false);
        await runner.DrainAsync().ConfigureAwait(false);

        Assert.AreSequenceEqual(["persist", "send"], runner.Events.ToArray());
    }


    /// <summary>Pins that the constructor rejects a null node with the documented ArgumentNullException.</summary>
    [TestMethod]
    public void ConstructorThrowsArgumentNullExceptionForANullNode()
    {
        ArgumentNullException exception = Assert.ThrowsExactly<ArgumentNullException>(() => new RaftRunner<string>(null!));
        Assert.AreEqual("node", exception.ParamName);
    }


    /// <summary>On a lone node the leader is its own majority, so Propose's commit advance is visible without a
    /// peer ack; the apply seam must observe it in the same dispatch, not merely after a later item.</summary>
    [TestMethod]
    public async Task ProposingOnASingleNodeClusterAppliesTheEntryImmediately()
    {
        Runner runner = new(new RaftNode<string>(N1, [N1]), TestContext.CancellationToken);
        await using ConfiguredAsyncDisposable cleanup = runner.ConfigureAwait(false);

        await runner.TriggerElectionAsync().ConfigureAwait(false);
        Task<LogIndex> propose = runner.ProposeAsync("solo");
        await runner.DrainAsync().ConfigureAwait(false);

        Assert.AreEqual(LogIndex.First, await propose.ConfigureAwait(false));
        Assert.AreSequenceEqual([(LogIndex.First, "solo")], runner.Applied.ToArray());
    }


    /// <summary>Pins that becoming leader on a vote reply persists before broadcasting to every peer — the second
    /// persist/send round the first-index-only assertion in PersistIsObservedBeforeTheOutboundSend cannot see.</summary>
    [TestMethod]
    public async Task BecomingLeaderViaVoteReplyPersistsThenBroadcastsToEveryPeer()
    {
        Runner runner = new(new RaftNode<string>(N1, Members), TestContext.CancellationToken);
        await using ConfiguredAsyncDisposable cleanup = runner.ConfigureAwait(false);

        await runner.TriggerElectionAsync().ConfigureAwait(false);
        await runner.SubmitAsync(RaftEnvelope<string>.ForVoteReply(N2, new RequestVoteReply(Term.First, true))).ConfigureAwait(false);
        await runner.DrainAsync().ConfigureAwait(false);

        Assert.AreSequenceEqual(["persist", "send", "send", "persist", "send", "send"], runner.Events.ToArray());
    }


    /// <summary>A successful propose must attempt replication immediately: two sends from the campaign, two more
    /// from becoming leader, and two more from the propose account for the total once everything has drained.</summary>
    [TestMethod]
    public async Task ProposingOnTheLeaderBroadcastsAnAppendRequestToEveryPeer()
    {
        Runner runner = new(new RaftNode<string>(N1, Members), TestContext.CancellationToken);
        await using ConfiguredAsyncDisposable cleanup = runner.ConfigureAwait(false);

        await runner.TriggerElectionAsync().ConfigureAwait(false);
        await runner.SubmitAsync(RaftEnvelope<string>.ForVoteReply(N2, new RequestVoteReply(Term.First, true))).ConfigureAwait(false);
        Task<LogIndex> propose = runner.ProposeAsync("alpha");
        await runner.DrainAsync().ConfigureAwait(false);

        Assert.AreEqual(LogIndex.First, await propose.ConfigureAwait(false));
        Assert.AreEqual(6L, runner.SendCount);
    }


    /// <summary>A persist hook that keeps nothing dispatches a work item for which persistence is due without
    /// writing.</summary>
    [TestMethod]
    public async Task ElectionUnderEphemeralPersistenceCompletesWithoutThrowing()
    {
        RaftNode<string> node = new(N1, [N1]);
        RaftRunner<string> runner = new(node);
        Task run = runner.RunAsync(DiscardSend, EphemeralPersistence.RaftState<string>(), IgnoreDivergence, null, LoopEnds.Ignored, TestContext.CancellationToken);

        await runner.TriggerElectionAsync(TestContext.CancellationToken).ConfigureAwait(false);
        RunEnds.Complete(runner, TestContext.CancellationToken);

        await run.ConfigureAwait(false);
        Assert.AreEqual(RaftRole.Leader, node.Role);
    }


    /// <summary>Pins that SubmitAsync rejects an envelope violating the exactly-one-payload invariant, isolated
    /// from the null-envelope guard by passing a non-null but empty envelope.</summary>
    [TestMethod]
    public async Task SubmitAsyncThrowsArgumentExceptionForAnEnvelopeCarryingNoPayload()
    {
        RaftRunner<string> runner = new(new RaftNode<string>(N1, Members));
        RaftEnvelope<string> malformed = new(N1, null, null, null, null);

        ArgumentException exception = await Assert.ThrowsExactlyAsync<ArgumentException>(
            () => runner.SubmitAsync(malformed, TestContext.CancellationToken).AsTask()).ConfigureAwait(false);
        Assert.AreEqual("envelope", exception.ParamName);
    }


    /// <summary>
    /// A same-term prefix mismatch persists before the immediate retry to the same follower while the retreat
    /// moves the next index, and a second mismatch at the first index is not answered: the request it would
    /// repeat is the one just refused. The heartbeat after it sends to both peers again.
    /// </summary>
    [TestMethod]
    public async Task APrefixMismatchIsAnsweredAtOnceOnlyWhileTheRetreatMoves()
    {
        RaftNodeState<string> stored = new(Term.First, [], [new RaftLogEntry<string>(Term.First, "one")]);
        Runner runner = new(RaftNode<string>.FromState(N1, Members, stored), TestContext.CancellationToken);
        await using ConfiguredAsyncDisposable cleanup = runner.ConfigureAwait(false);
        Term elected = new(2);
        RaftEnvelope<string> mismatch = RaftEnvelope<string>.ForAppendReply(N2, new AppendEntriesReply(elected, AppendEntriesRefusal.PrefixMismatch, LogIndex.BeforeFirst));

        await runner.TriggerElectionAsync().ConfigureAwait(false);
        await runner.SubmitAsync(RaftEnvelope<string>.ForVoteReply(N2, new RequestVoteReply(elected, true))).ConfigureAwait(false);
        await runner.SubmitAsync(mismatch).ConfigureAwait(false);
        await runner.SubmitAsync(mismatch).ConfigureAwait(false);
        await runner.TriggerHeartbeatAsync().ConfigureAwait(false);
        await runner.DrainAsync().ConfigureAwait(false);

        Assert.AreSequenceEqual(
            ["persist", "send", "send", "persist", "send", "send", "persist", "send", "persist", "send", "send"],
            runner.Events.ToArray());
        (ReplicaId to, RaftEnvelope<string> retry) = runner.Sent.ElementAt(4);
        Assert.AreEqual(N2, to);
        Assert.AreEqual(LogIndex.BeforeFirst, retry.AppendRequest!.PrevLogIndex);
        Assert.HasCount(1, retry.AppendRequest.Entries);
        Assert.IsEmpty(runner.Divergences.ToArray());
    }


    /// <summary>
    /// The member that restarted without its durable state gives its vote to a candidate that lacks a committed
    /// entry. The follower that knows the entry committed refuses the new leader's first append, both hosts are
    /// told, and the leader sends that follower nothing more, at a heartbeat or a proposal.
    /// </summary>
    /// <remarks>
    /// The leader's own votes and the refusing follower's reply are produced by real nodes, and each runner is
    /// drained before its output is carried to the other.
    /// </remarks>
    [TestMethod]
    public async Task ADivergedFollowerIsReportedOnBothSidesAndSentNothingMore()
    {
        //N1 led term one and committed one entry with N2, which then lost its state; N3 never heard of it.
        Runner follower = new(FollowerWithACommittedEntry(), TestContext.CancellationToken);
        await using ConfiguredAsyncDisposable followerCleanup = follower.ConfigureAwait(false);
        Term second = new(2);
        RaftNode<string> amnesiac = new(N2, Members);
        RaftNode<string> candidate = RaftNode<string>.FromState(N3, Members, new RaftNodeState<string>(Term.First, [], []));
        RequestVoteReply granted = amnesiac.HandleRequestVote(candidate.StartElection());
        Assert.IsTrue(candidate.ReceiveVote(N2, granted));
        Assert.AreEqual(second, candidate.CurrentTerm);
        _ = candidate.Propose("replacement");

        await follower.SubmitAsync(RaftEnvelope<string>.ForAppendRequest(N3, candidate.CreateAppendEntries(N1))).ConfigureAwait(false);
        await follower.DrainAsync().ConfigureAwait(false);

        Assert.AreSequenceEqual(["persist", "apply", "diverged", "send"], follower.Events.ToArray());
        Assert.AreSequenceEqual([new RaftDivergence(RaftRole.Follower, N3, second, AppendEntriesRefusal.CommittedEntryConflict)], follower.Divergences.ToArray());
        (ReplicaId answered, RaftEnvelope<string> refusal) = Assert.ContainsSingle(follower.Sent);
        Assert.AreEqual(N3, answered);

        Runner leader = new(candidate, TestContext.CancellationToken);
        await using ConfiguredAsyncDisposable leaderCleanup = leader.ConfigureAwait(false);
        await leader.SubmitAsync(refusal).ConfigureAwait(false);
        await leader.TriggerHeartbeatAsync().ConfigureAwait(false);
        Task<LogIndex> later = leader.ProposeAsync("later");
        await leader.DrainAsync().ConfigureAwait(false);

        Assert.AreEqual(new LogIndex(2), await later.ConfigureAwait(false));
        Assert.AreSequenceEqual([new RaftDivergence(RaftRole.Leader, N1, second, AppendEntriesRefusal.CommittedEntryConflict)], leader.Divergences.ToArray());

        //The heartbeat and the proposal each reach the healthy follower and nothing reaches the diverged one.
        Assert.AreSequenceEqual([N2, N2], leader.Sent.Select(static sent => sent.To).ToArray());
        Assert.IsTrue(candidate.HasDiverged(N1));
    }


    /// <summary>
    /// Follower and leader runners exchange envelopes until neither has one left. A follower three entries
    /// behind with an uncommitted entry of an earlier term converges in four appends, each retreat being
    /// answered at once.
    /// </summary>
    /// <remarks>
    /// The two loops run side by side over an in-memory relay. The leader's transport counts its appends, and the
    /// follower's success at the end of the leader's log is what ends the exchange.
    /// </remarks>
    [TestMethod]
    public async Task AnHonestMismatchRetreatsAndConvergesInOneExchangePerEntry()
    {
        Term second = new(2);
        ImmutableArray<RaftLogEntry<string>> held = [new RaftLogEntry<string>(second, "a"), new RaftLogEntry<string>(second, "b"), new RaftLogEntry<string>(second, "c")];
        RaftNode<string> leaderNode = RaftNode<string>.FromState(N1, Members, new RaftNodeState<string>(second, [], held));
        RaftNode<string> followerNode = RaftNode<string>.FromState(N2, Members, new RaftNodeState<string>(Term.First, [], [new RaftLogEntry<string>(Term.First, "stale")]));
        RequestVoteRequest campaign = leaderNode.StartElection();
        Assert.IsTrue(leaderNode.ReceiveVote(N3, new RequestVoteReply(campaign.Term, true)));
        RaftRunner<string> leader = new(leaderNode);
        RaftRunner<string> follower = new(followerNode);
        List<LogIndex> appendedAfter = [];
        List<AppendEntriesRefusal> answers = [];
        List<RaftDivergence> divergences = [];
        TaskCompletionSource converged = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ValueTask Observe(RaftDivergence divergence, CancellationToken cancellationToken)
        {
            divergences.Add(divergence);

            return ValueTask.CompletedTask;
        }

        Task leading = leader.RunAsync(async (to, envelope, token) =>
        {
            if(to == N2)
            {
                appendedAfter.Add(envelope.AppendRequest!.PrevLogIndex);
                await follower.SubmitAsync(envelope, token).ConfigureAwait(false);
            }
        }, EphemeralPersistence.RaftState<string>(), Observe, null, LoopEnds.Ignored, TestContext.CancellationToken);
        Task following = follower.RunAsync(async (_, envelope, token) =>
        {
            answers.Add(envelope.AppendReply!.Refusal);
            await leader.SubmitAsync(envelope, token).ConfigureAwait(false);
            if(envelope.AppendReply.Success)
            {
                converged.TrySetResult();
            }
        }, EphemeralPersistence.RaftState<string>(), Observe, null, LoopEnds.Ignored, TestContext.CancellationToken);

        await leader.TriggerHeartbeatAsync(TestContext.CancellationToken).ConfigureAwait(false);
        await RunEnds.SignalledAsync(converged.Task, Task.WhenAny(leading, following).Unwrap(), TestContext.CancellationToken).ConfigureAwait(false);
        RunEnds.Complete(leader, TestContext.CancellationToken);
        await leading.ConfigureAwait(false);
        RunEnds.Complete(follower, TestContext.CancellationToken);
        await following.ConfigureAwait(false);

        Assert.AreSequenceEqual([new LogIndex(3), new LogIndex(2), LogIndex.First, LogIndex.BeforeFirst], appendedAfter);
        Assert.AreSequenceEqual([AppendEntriesRefusal.PrefixMismatch, AppendEntriesRefusal.PrefixMismatch, AppendEntriesRefusal.PrefixMismatch, AppendEntriesRefusal.None], answers);
        Assert.AreSequenceEqual(held.ToArray(), followerNode.Log.ToArray());
        Assert.IsEmpty(divergences);
    }


    /// <summary>
    /// A follower whose leader recognizes no answer in it is not probed: the refusal that says nothing about the
    /// log moves no index and causes no send.
    /// </summary>
    [TestMethod]
    public async Task ARefusalThatSaysNothingAboutTheLogCausesNoSend()
    {
        RaftNodeState<string> stored = new(Term.First, [], [new RaftLogEntry<string>(Term.First, "one")]);
        Runner runner = new(RaftNode<string>.FromState(N1, Members, stored), TestContext.CancellationToken);
        await using ConfiguredAsyncDisposable cleanup = runner.ConfigureAwait(false);
        Term elected = new(2);

        await runner.TriggerElectionAsync().ConfigureAwait(false);
        await runner.SubmitAsync(RaftEnvelope<string>.ForVoteReply(N2, new RequestVoteReply(elected, true))).ConfigureAwait(false);
        await runner.SubmitAsync(RaftEnvelope<string>.ForAppendReply(N2, new AppendEntriesReply(elected, AppendEntriesRefusal.LeaderNotRecognized, LogIndex.BeforeFirst))).ConfigureAwait(false);
        await runner.DrainAsync().ConfigureAwait(false);

        Assert.AreSequenceEqual(["persist", "send", "send", "persist", "send", "send", "persist"], runner.Events.ToArray());
        Assert.AreEqual(LogIndex.First, runner.Node.CreateAppendEntries(N2).PrevLogIndex);
    }


    /// <summary>A null divergence hook is refused by name before the loop starts.</summary>
    [TestMethod]
    public async Task RunAsyncWithANullDivergenceHookIsRefused()
    {
        RaftRunner<string> runner = new(new RaftNode<string>(N1, [N1]));

        ArgumentNullException refused = await Assert.ThrowsExactlyAsync<ArgumentNullException>(
            () => RunEnds.Settled(runner.RunAsync(DiscardSend, EphemeralPersistence.RaftState<string>(), null!, null, LoopEnds.Ignored, TestContext.CancellationToken))).ConfigureAwait(false);

        Assert.AreEqual("observeDivergence", refused.ParamName);
    }


    /// <summary>Pins that SubmitAsync rejects a null envelope synchronously, before any enqueue.</summary>
    [TestMethod]
    public async Task SubmitAsyncThrowsArgumentNullExceptionForANullEnvelope()
    {
        RaftRunner<string> runner = new(new RaftNode<string>(N1, Members));

        ArgumentNullException exception = await Assert.ThrowsExactlyAsync<ArgumentNullException>(
            () => runner.SubmitAsync(null!, TestContext.CancellationToken).AsTask()).ConfigureAwait(false);
        Assert.AreEqual("envelope", exception.ParamName);
    }


    /// <summary>Pins that a second RunAsync call on the same runner faults instead of starting a second consumer.</summary>
    [TestMethod]
    public async Task RunAsyncThrowsInvalidOperationExceptionWhenCalledASecondTime()
    {
        RaftNode<string> node = new(N1, [N1]);
        RaftRunner<string> runner = new(node);
        Task first = runner.RunAsync(DiscardSend, EphemeralPersistence.RaftState<string>(), IgnoreDivergence, null, LoopEnds.Ignored, TestContext.CancellationToken);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => RunEnds.Settled(runner.RunAsync(DiscardSend, EphemeralPersistence.RaftState<string>(), IgnoreDivergence, null, LoopEnds.Ignored, TestContext.CancellationToken))).ConfigureAwait(false);

        RunEnds.Complete(runner, TestContext.CancellationToken);
        await first.ConfigureAwait(false);
    }


    /// <summary>A successful reply with nothing left to catch up persists but does not trigger the continuation
    /// resend: neither a success nor an empty freshly built request is a reason to send.</summary>
    [TestMethod]
    public async Task SuccessfulReplyWithNothingLeftToSendPersistsButTriggersNoResend()
    {
        Runner runner = new(new RaftNode<string>(N1, Members), TestContext.CancellationToken);
        await using ConfiguredAsyncDisposable cleanup = runner.ConfigureAwait(false);

        await runner.TriggerElectionAsync().ConfigureAwait(false);
        await runner.SubmitAsync(RaftEnvelope<string>.ForVoteReply(N2, new RequestVoteReply(Term.First, true))).ConfigureAwait(false);
        await runner.SubmitAsync(RaftEnvelope<string>.ForAppendReply(N2, new AppendEntriesReply(Term.First, AppendEntriesRefusal.None, LogIndex.BeforeFirst))).ConfigureAwait(false);
        await runner.DrainAsync().ConfigureAwait(false);

        Assert.AreSequenceEqual(
            ["persist", "send", "send", "persist", "send", "send", "persist"],
            runner.Events.ToArray());
    }


    /// <summary>A leader given an append reply by a replica outside the membership keeps its loop and commits a later proposal.</summary>
    [TestMethod]
    public async Task ALeaderSurvivesAnAppendReplyFromAStrangerAndStillCommits()
    {
        Runner runner = new(new RaftNode<string>(N1, Members), TestContext.CancellationToken);
        await using ConfiguredAsyncDisposable cleanup = runner.ConfigureAwait(false);

        await runner.TriggerElectionAsync().ConfigureAwait(false);
        await runner.SubmitAsync(RaftEnvelope<string>.ForVoteReply(N2, new RequestVoteReply(Term.First, true))).ConfigureAwait(false);
        await runner.SubmitAsync(RaftEnvelope<string>.ForAppendReply(Replica(9), new AppendEntriesReply(Term.First, AppendEntriesRefusal.PrefixMismatch, LogIndex.BeforeFirst))).ConfigureAwait(false);
        Task<LogIndex> propose = runner.ProposeAsync("alpha");
        await runner.SubmitAsync(RaftEnvelope<string>.ForAppendReply(N2, new AppendEntriesReply(Term.First, AppendEntriesRefusal.None, LogIndex.First))).ConfigureAwait(false);
        await runner.DrainAsync().ConfigureAwait(false);

        Assert.AreEqual(LogIndex.First, await propose.ConfigureAwait(false));
        Assert.AreSequenceEqual([(LogIndex.First, "alpha")], runner.Applied.ToArray());
    }


    /// <summary>A vote request, an append request and a vote reply from outside the membership are all dropped.</summary>
    [TestMethod]
    public async Task EnvelopesFromAStrangerProduceNoPersistNoSendAndNoStateChange()
    {
        Runner runner = new(new RaftNode<string>(N1, Members), TestContext.CancellationToken);
        await using ConfiguredAsyncDisposable cleanup = runner.ConfigureAwait(false);
        ReplicaId stranger = Replica(9);
        ImmutableArray<RaftLogEntry<string>> entries = [new RaftLogEntry<string>(Term.First, "one")];

        await runner.SubmitAsync(RaftEnvelope<string>.ForVoteRequest(stranger, new RequestVoteRequest(Term.First, stranger, LogIndex.BeforeFirst, Term.Zero))).ConfigureAwait(false);
        await runner.SubmitAsync(RaftEnvelope<string>.ForAppendRequest(stranger, new AppendEntriesRequest<string>(Term.First, stranger, LogIndex.BeforeFirst, Term.Zero, entries, LogIndex.First))).ConfigureAwait(false);
        await runner.SubmitAsync(RaftEnvelope<string>.ForVoteReply(stranger, new RequestVoteReply(Term.First, true))).ConfigureAwait(false);
        await runner.DrainAsync().ConfigureAwait(false);

        Assert.IsEmpty(runner.Events.ToArray());
        Assert.AreEqual(Term.Zero, runner.Node.CurrentTerm);
        Assert.IsNull(runner.Node.VotedFor);
        Assert.IsEmpty(runner.Node.Log);
    }


    /// <summary>A member's vote request naming another member as the candidate is dropped.</summary>
    [TestMethod]
    public async Task AVoteRequestNamingAnotherMemberThanItsSenderIsDropped()
    {
        Runner runner = new(new RaftNode<string>(N1, Members), TestContext.CancellationToken);
        await using ConfiguredAsyncDisposable cleanup = runner.ConfigureAwait(false);

        await runner.SubmitAsync(RaftEnvelope<string>.ForVoteRequest(N2, new RequestVoteRequest(Term.First, N3, LogIndex.BeforeFirst, Term.Zero))).ConfigureAwait(false);
        await runner.DrainAsync().ConfigureAwait(false);

        Assert.IsEmpty(runner.Events.ToArray());
        Assert.AreEqual(Term.Zero, runner.Node.CurrentTerm);
        Assert.IsNull(runner.Node.VotedFor);
    }


    /// <summary>A member's append request naming another member as the leader is dropped.</summary>
    [TestMethod]
    public async Task AnAppendRequestNamingAnotherMemberThanItsSenderIsDropped()
    {
        Runner runner = new(new RaftNode<string>(N1, Members), TestContext.CancellationToken);
        await using ConfiguredAsyncDisposable cleanup = runner.ConfigureAwait(false);
        ImmutableArray<RaftLogEntry<string>> entries = [new RaftLogEntry<string>(Term.First, "one")];

        await runner.SubmitAsync(RaftEnvelope<string>.ForAppendRequest(N2, new AppendEntriesRequest<string>(Term.First, N3, LogIndex.BeforeFirst, Term.Zero, entries, LogIndex.First))).ConfigureAwait(false);
        await runner.DrainAsync().ConfigureAwait(false);

        Assert.IsEmpty(runner.Events.ToArray());
        Assert.AreEqual(Term.Zero, runner.Node.CurrentTerm);
        Assert.IsEmpty(runner.Node.Log);
    }


    /// <summary>
    /// An entry committed in memory whose write failed is applied by a further runner's first heartbeat only
    /// after that heartbeat has made it durable.
    /// </summary>
    [TestMethod]
    public async Task AHeartbeatPersistsAnOwedEntryBeforeItAppliesIt()
    {
        RaftNode<string> node = await NodeOwingAFailedProposalAsync([N1]).ConfigureAwait(false);

        //A lone node is its own majority, so the entry is committed in memory although no store holds it.
        Assert.AreEqual(LogIndex.First, node.CommitIndex);

        Runner runner = new(node, TestContext.CancellationToken);
        await using ConfiguredAsyncDisposable cleanup = runner.ConfigureAwait(false);

        await runner.TriggerHeartbeatAsync().ConfigureAwait(false);
        await runner.DrainAsync().ConfigureAwait(false);

        Assert.AreSequenceEqual(["persist", "apply"], runner.Events.ToArray());
        Assert.HasCount(1, runner.LastPersisted!.Log);
        Assert.AreSequenceEqual([(LogIndex.First, "owed")], runner.Applied.ToArray());
    }


    /// <summary>
    /// A leader's heartbeat carries an entry whose write failed only after the entry is durable, and a
    /// heartbeat that finds nothing owed costs no write.
    /// </summary>
    [TestMethod]
    public async Task AHeartbeatPersistsAnOwedEntryBeforeItSendsItAndTheNextHeartbeatWritesNothing()
    {
        RaftNode<string> node = await NodeOwingAFailedProposalAsync(Members).ConfigureAwait(false);

        Assert.AreEqual(RaftRole.Leader, node.Role);
        Assert.AreEqual(LogIndex.BeforeFirst, node.CommitIndex);

        Runner runner = new(node, TestContext.CancellationToken);
        await using ConfiguredAsyncDisposable cleanup = runner.ConfigureAwait(false);

        await runner.TriggerHeartbeatAsync().ConfigureAwait(false);
        await runner.TriggerHeartbeatAsync().ConfigureAwait(false);
        await runner.DrainAsync().ConfigureAwait(false);

        Assert.AreSequenceEqual(["persist", "send", "send", "send", "send"], runner.Events.ToArray());
    }


    /// <summary>
    /// A heartbeat whose owed write fails again ends the loop with nothing applied and nothing sent, and the
    /// write stays owed for the runner after it.
    /// </summary>
    [TestMethod]
    public async Task AHeartbeatWhoseOwedWriteFailsAppliesNothingAndLeavesTheWriteOwed()
    {
        RaftNode<string> node = await NodeOwingAFailedProposalAsync([N1]).ConfigureAwait(false);
        List<string> applied = [];
        RaftRunner<string> failing = new(node);

        await failing.TriggerHeartbeatAsync(TestContext.CancellationToken).ConfigureAwait(false);
        failing.Complete();

        _ = await Assert.ThrowsExactlyAsync<IOException>(() => failing.RunAsync(
            DiscardSend,
            FailOnceTheLogHoldsAnEntry,
            IgnoreDivergence,
            (_, command, _) =>
            {
                applied.Add(command);

                return ValueTask.CompletedTask;
            },
            LoopEnds.Ignored,
            TestContext.CancellationToken)).ConfigureAwait(false);

        Assert.IsEmpty(applied);

        Runner recovered = new(node, TestContext.CancellationToken);
        await using ConfiguredAsyncDisposable cleanup = recovered.ConfigureAwait(false);

        await recovered.TriggerHeartbeatAsync().ConfigureAwait(false);
        await recovered.DrainAsync().ConfigureAwait(false);

        Assert.AreSequenceEqual(["persist", "apply"], recovered.Events.ToArray());
    }


    /// <summary>A heartbeat on a node restored from its store costs no write, because the restored state is durable.</summary>
    [TestMethod]
    public async Task AHeartbeatOnARestoredNodeWritesNothing()
    {
        RaftNodeState<string> stored = new(Term.First, ImmutableArray.Create(N1.AsSpan()), [new RaftLogEntry<string>(Term.First, "one")]);
        Runner runner = new(RaftNode<string>.FromState(N1, Members, stored), TestContext.CancellationToken);
        await using ConfiguredAsyncDisposable cleanup = runner.ConfigureAwait(false);

        await runner.TriggerHeartbeatAsync().ConfigureAwait(false);
        await runner.DrainAsync().ConfigureAwait(false);

        Assert.IsEmpty(runner.Events.ToArray());
    }


    /// <summary>
    /// A second runner over a node a running loop owns is refused, its queued proposal faults with the refusal,
    /// and the owning loop keeps its claim and its node.
    /// </summary>
    /// <remarks>
    /// The second runner has never run, so its once-only guard cannot be what refuses it. The refused run is
    /// awaited under a bound because a loop that is admitted instead never completes on its own.
    /// </remarks>
    [TestMethod]
    public async Task ASecondRunnerOverAnOwnedNodeIsRefusedAndItsQueuedProposalFaults()
    {
        RaftNode<string> node = new(N1, [N1]);
        RaftRunner<string> owner = new(node);
        RaftRunner<string> intruder = new(node);
        Task run = owner.RunAsync(DiscardSend, EphemeralPersistence.RaftState<string>(), IgnoreDivergence, null, LoopEnds.Ignored, TestContext.CancellationToken);

        Task<LogIndex> queued = intruder.ProposeAsync("intruding", TestContext.CancellationToken);

        InvalidOperationException refused = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => RunEnds.Settled(intruder.RunAsync(DiscardSend, EphemeralPersistence.RaftState<string>(), IgnoreDivergence, null, LoopEnds.Ignored, TestContext.CancellationToken))).ConfigureAwait(false);

        LoopEndedException abandoned = await Assert.ThrowsExactlyAsync<LoopEndedException>(
            () => RunEnds.Settled(queued)).ConfigureAwait(false);
        Assert.AreSame(refused, abandoned.InnerException);
        _ = await Assert.ThrowsExactlyAsync<ChannelClosedException>(
            () => RunEnds.Settled(intruder.ProposeAsync("late", TestContext.CancellationToken))).ConfigureAwait(false);

        //A direct call reads whether the refusal dropped the owner's claim, which the owner's own work cannot.
        Assert.ThrowsExactly<InvalidOperationException>(() => _ = node.ToState());

        await owner.TriggerElectionAsync(TestContext.CancellationToken).ConfigureAwait(false);
        Task<LogIndex> served = owner.ProposeAsync("owned", TestContext.CancellationToken);
        RunEnds.Complete(owner, TestContext.CancellationToken);
        await run.ConfigureAwait(false);

        Assert.AreEqual(LogIndex.First, await RunEnds.Settled(served).ConfigureAwait(false));
        Assert.HasCount(1, node.Log);
    }


    /// <summary>
    /// A further runner takes the node once the earlier loop has ended, whether that loop drained, faulted or
    /// was cancelled.
    /// </summary>
    [TestMethod]
    public async Task AFurtherRunnerTakesTheNodeOnceTheEarlierLoopHasEnded()
    {
        RaftNode<string> node = new(N1, [N1]);
        Runner drained = new(node, TestContext.CancellationToken);
        await using ConfiguredAsyncDisposable drainedCleanup = drained.ConfigureAwait(false);
        await drained.TriggerElectionAsync().ConfigureAwait(false);
        await drained.DrainAsync().ConfigureAwait(false);

        RaftRunner<string> faulted = new(node);
        Task<LogIndex> failing = faulted.ProposeAsync("first", TestContext.CancellationToken);
        faulted.Complete();
        _ = await Assert.ThrowsExactlyAsync<IOException>(
            () => faulted.RunAsync(DiscardSend, FailOnceTheLogHoldsAnEntry, IgnoreDivergence, null, LoopEnds.Ignored, TestContext.CancellationToken)).ConfigureAwait(false);
        _ = await Assert.ThrowsExactlyAsync<LoopEndedException>(() => RunEnds.Settled(failing)).ConfigureAwait(false);

        using CancellationTokenSource stopped = new();
        await stopped.CancelAsync().ConfigureAwait(false);
        RaftRunner<string> cancelled = new(node);
        _ = await Assert.ThrowsAsync<OperationCanceledException>(
            () => cancelled.RunAsync(DiscardSend, EphemeralPersistence.RaftState<string>(), IgnoreDivergence, null, LoopEnds.Ignored, stopped.Token)).ConfigureAwait(false);

        Runner last = new(node, TestContext.CancellationToken);
        await using ConfiguredAsyncDisposable lastCleanup = last.ConfigureAwait(false);
        Task<LogIndex> second = last.ProposeAsync("second");
        await last.DrainAsync().ConfigureAwait(false);

        Assert.AreEqual(new LogIndex(2), await second.ConfigureAwait(false));
    }


    /// <summary>A refused second call on the owning runner leaves its loop accepting and serving work.</summary>
    [TestMethod]
    public async Task ARefusedSecondRunOfTheOwnerLeavesItServingWork()
    {
        RaftNode<string> node = new(N1, [N1]);
        RaftRunner<string> owner = new(node);
        Task run = owner.RunAsync(DiscardSend, EphemeralPersistence.RaftState<string>(), IgnoreDivergence, null, LoopEnds.Ignored, TestContext.CancellationToken);

        _ = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => RunEnds.Settled(owner.RunAsync(DiscardSend, EphemeralPersistence.RaftState<string>(), IgnoreDivergence, null, LoopEnds.Ignored, TestContext.CancellationToken))).ConfigureAwait(false);

        ValueTask election = owner.TriggerElectionAsync(TestContext.CancellationToken);
        Assert.IsTrue(election.IsCompletedSuccessfully, "The owning runner no longer accepts work.");
        Task<LogIndex> served = owner.ProposeAsync("owned", TestContext.CancellationToken);
        RunEnds.Complete(owner, TestContext.CancellationToken);
        await run.ConfigureAwait(false);

        Assert.AreEqual(LogIndex.First, await RunEnds.Settled(served).ConfigureAwait(false));
    }


    /// <summary>
    /// A queued proposal exposes the completion task named by cancellation when the runner stops before
    /// dispatching it.
    /// </summary>
    [TestMethod]
    public async Task AQueuedProposalKeepsItsCompletionTaskWhenTheRunnerStopsBeforeDispatch()
    {
        RaftRunner<string> runner = new(new RaftNode<string>(N1, [N1]));
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        await stop.CancelAsync().ConfigureAwait(false);
        Task<LogIndex> call = runner.ProposeAsync("queued", TestContext.CancellationToken);

        _ = await Assert.ThrowsAsync<OperationCanceledException>(
            () => runner.RunAsync(DiscardSend, EphemeralPersistence.RaftState<string>(), IgnoreDivergence, null, LoopEnds.Ignored, stop.Token)).ConfigureAwait(false);
        TaskCanceledException cancelled = await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => RunEnds.Settled(call)).ConfigureAwait(false);

        Assert.AreSame(call, cancelled.Task);
        Assert.AreEqual(stop.Token, cancelled.CancellationToken);
    }


    /// <summary>
    /// A runner's applied watermark starts at the beginning of the log, so the first item it dispatches over a
    /// node that already holds a committed entry applies that entry.
    /// </summary>
    /// <param name="item">The kind of the first item.</param>
    [TestMethod]
    [DataRow(FirstItem.Election)]
    [DataRow(FirstItem.VoteRequest)]
    [DataRow(FirstItem.VoteReply)]
    public async Task TheFirstItemOfARunnerAppliesWhatItsNodeAlreadyCommitted(FirstItem item)
    {
        Runner runner = new(FollowerWithACommittedEntry(), TestContext.CancellationToken);
        await using ConfiguredAsyncDisposable cleanup = runner.ConfigureAwait(false);

        switch(item)
        {
            case FirstItem.Election:
                await runner.TriggerElectionAsync().ConfigureAwait(false);
                break;

            case FirstItem.VoteRequest:
                await runner.SubmitAsync(RaftEnvelope<string>.ForVoteRequest(N2, new RequestVoteRequest(new Term(2), N2, LogIndex.First, Term.First))).ConfigureAwait(false);
                break;

            default:
                await runner.SubmitAsync(RaftEnvelope<string>.ForVoteReply(N2, new RequestVoteReply(Term.First, true))).ConfigureAwait(false);
                break;
        }

        await runner.DrainAsync().ConfigureAwait(false);

        Assert.AreSequenceEqual([(LogIndex.First, "committed")], runner.Applied.ToArray());
    }


    /// <summary>
    /// A confirmation below the end of the leader's log is answered at once with the entries above it.
    /// </summary>
    [TestMethod]
    public async Task AConfirmationBelowTheLogEndIsAnsweredWithTheEntriesAboveIt()
    {
        Runner runner = new(new RaftNode<string>(N1, Members), TestContext.CancellationToken);
        await using ConfiguredAsyncDisposable cleanup = runner.ConfigureAwait(false);

        await runner.TriggerElectionAsync().ConfigureAwait(false);
        await runner.SubmitAsync(RaftEnvelope<string>.ForVoteReply(N2, new RequestVoteReply(Term.First, true))).ConfigureAwait(false);
        Task<LogIndex> propose = runner.ProposeAsync("alpha");
        await runner.SubmitAsync(RaftEnvelope<string>.ForAppendReply(N2, new AppendEntriesReply(Term.First, AppendEntriesRefusal.None, LogIndex.BeforeFirst))).ConfigureAwait(false);
        await runner.DrainAsync().ConfigureAwait(false);

        Assert.AreEqual(LogIndex.First, await propose.ConfigureAwait(false));
        Assert.AreEqual(7L, runner.SendCount);
        (ReplicaId to, RaftEnvelope<string> resent) = runner.Sent.ElementAt(6);
        Assert.AreEqual(N2, to);
        Assert.HasCount(1, resent.AppendRequest!.Entries);
    }


    /// <summary>
    /// A vote granted in the node's own term is owed to the store until a write of it succeeds, so a further
    /// runner writes it at its first heartbeat.
    /// </summary>
    [TestMethod]
    public async Task AGrantedVoteWhoseWriteFailedIsWrittenAtTheNextHeartbeat()
    {
        RaftNode<string> node = RaftNode<string>.FromState(N1, Members, new RaftNodeState<string>(Term.First, [], []));
        RaftEnvelope<string> request = RaftEnvelope<string>.ForVoteRequest(N2, new RequestVoteRequest(Term.First, N2, LogIndex.BeforeFirst, Term.Zero));

        await AssertAHeartbeatWritesAfterAFailedWriteAsync(node, request).ConfigureAwait(false);

        Assert.AreEqual(N2, node.VotedFor);
    }


    /// <summary>
    /// Entries a follower appended are owed to the store until a write of them succeeds, whether or not the
    /// append also raised the term.
    /// </summary>
    /// <param name="termValue">The term of the append, above the stored term when the append raises it.</param>
    /// <param name="count">The number of entries appended.</param>
    [TestMethod]
    [DataRow(1, 1)]
    [DataRow(2, 2)]
    public async Task AppendedEntriesWhoseWriteFailedAreWrittenAtTheNextHeartbeat(int termValue, int count)
    {
        RaftNode<string> node = RaftNode<string>.FromState(N1, Members, new RaftNodeState<string>(Term.First, [], []));
        Term term = new(termValue);
        ImmutableArray<RaftLogEntry<string>> entries = [.. Enumerable.Range(0, count).Select(_ => new RaftLogEntry<string>(term, "a"))];
        RaftEnvelope<string> request = RaftEnvelope<string>.ForAppendRequest(N2, new AppendEntriesRequest<string>(term, N2, LogIndex.BeforeFirst, Term.Zero, entries, LogIndex.BeforeFirst));

        await AssertAHeartbeatWritesAfterAFailedWriteAsync(node, request).ConfigureAwait(false);

        Assert.HasCount(count, node.Log);
    }


    /// <summary>
    /// Proposals a host made directly on a leader are owed to the store, so a runner's first heartbeat writes
    /// them before it sends them.
    /// </summary>
    [TestMethod]
    public async Task DirectProposalsAreWrittenAtTheNextHeartbeatBeforeTheyAreSent()
    {
        RaftNode<string> node = new(N1, Members);
        RequestVoteRequest campaign = node.StartElection();
        Assert.IsTrue(node.ReceiveVote(N2, new RequestVoteReply(campaign.Term, true)));
        _ = node.Propose("first");
        _ = node.Propose("second");
        Runner runner = new(node, TestContext.CancellationToken);
        await using ConfiguredAsyncDisposable cleanup = runner.ConfigureAwait(false);

        await runner.TriggerHeartbeatAsync().ConfigureAwait(false);
        await runner.DrainAsync().ConfigureAwait(false);

        Assert.AreSequenceEqual(["persist", "send", "send"], runner.Events.ToArray());
    }


    /// <summary>
    /// A loop that suspends on its empty queue resumes off the caller's synchronization context.
    /// </summary>
    [TestMethod]
    public async Task TheIdleLoopResumesOffTheCallersContext()
    {
        RaftNode<string> node = new(N1, [N1]);
        RaftRunner<string> runner = new(node);
        PostCountingSynchronizationContext context = new();
        Task run = context.Start(() => runner.RunAsync(DiscardSend, EphemeralPersistence.RaftState<string>(), IgnoreDivergence, null, LoopEnds.Ignored, TestContext.CancellationToken));

        await runner.TriggerElectionAsync(TestContext.CancellationToken).ConfigureAwait(false);
        RunEnds.Complete(runner, TestContext.CancellationToken);
        await run.ConfigureAwait(false);

        Assert.AreEqual(RaftRole.Leader, node.Role);
        Assert.AreEqual(0, context.Posts);
    }


    /// <summary>
    /// A dispatch that suspends in a hook resumes off the caller's synchronization context at every level of
    /// the loop. Exactly one hook call suspends, and every call before it completes synchronously.
    /// </summary>
    /// <param name="suspension">The dispatch and the hook call that suspends.</param>
    [TestMethod]
    [DataRow(Suspension.ElectionPersist)]
    [DataRow(Suspension.ElectionApply)]
    [DataRow(Suspension.ElectionSend)]
    [DataRow(Suspension.HeartbeatPersist)]
    [DataRow(Suspension.HeartbeatApply)]
    [DataRow(Suspension.HeartbeatSend)]
    [DataRow(Suspension.VoteRequestPersist)]
    [DataRow(Suspension.VoteRequestApply)]
    [DataRow(Suspension.VoteRequestSend)]
    [DataRow(Suspension.VoteReplyPersist)]
    [DataRow(Suspension.VoteReplyApply)]
    [DataRow(Suspension.VoteReplySend)]
    [DataRow(Suspension.AppendRequestPersist)]
    [DataRow(Suspension.AppendRequestApply)]
    [DataRow(Suspension.AppendRequestDiverged)]
    [DataRow(Suspension.AppendRequestSend)]
    [DataRow(Suspension.AppendReplyPersist)]
    [DataRow(Suspension.AppendReplyApply)]
    [DataRow(Suspension.AppendReplyDiverged)]
    [DataRow(Suspension.AppendReplySend)]
    [DataRow(Suspension.ProposalPersist)]
    [DataRow(Suspension.ProposalApply)]
    [DataRow(Suspension.ProposalSend)]
    public async Task ASuspendedDispatchResumesOffTheCallersContext(Suspension suspension)
    {
        RaftNode<string> node = NodeFor(suspension);
        RaftRunner<string> runner = new(node);
        await EnqueueAsync(runner, suspension).ConfigureAwait(false);
        RunEnds.Complete(runner, TestContext.CancellationToken);

        TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool entered = false;
        ValueTask Reach(HookKind hook)
        {
            if(entered || hook != HookOf(suspension))
            {
                return ValueTask.CompletedTask;
            }

            entered = true;

            return new ValueTask(gate.Task);
        }

        PostCountingSynchronizationContext context = new();
        Task run = context.Start(() => runner.RunAsync(
            (_, _, _) => Reach(HookKind.Send),
            (_, _) => Reach(HookKind.Persist),
            (_, _) => Reach(HookKind.Diverged),
            (_, _, _) => Reach(HookKind.Apply),
            LoopEnds.Ignored,
            TestContext.CancellationToken));

        Assert.IsTrue(entered, "The dispatch did not reach the hook call under test.");
        Assert.IsFalse(run.IsCompleted);

        gate.SetResult();
        await run.ConfigureAwait(false);

        Assert.AreEqual(0, context.Posts);
    }


    /// <summary>The first item a runner is given.</summary>
    internal enum FirstItem
    {
        Election,
        VoteRequest,
        VoteReply
    }


    /// <summary>The dispatch under test and the hook call in it that suspends.</summary>
    internal enum Suspension
    {
        ElectionPersist,
        ElectionApply,
        ElectionSend,
        HeartbeatPersist,
        HeartbeatApply,
        HeartbeatSend,
        VoteRequestPersist,
        VoteRequestApply,
        VoteRequestSend,
        VoteReplyPersist,
        VoteReplyApply,
        VoteReplySend,
        AppendRequestPersist,
        AppendRequestApply,
        AppendRequestDiverged,
        AppendRequestSend,
        AppendReplyPersist,
        AppendReplyApply,
        AppendReplyDiverged,
        AppendReplySend,
        ProposalPersist,
        ProposalApply,
        ProposalSend
    }


    private enum HookKind
    {
        Persist,
        Apply,
        Diverged,
        Send
    }


    /// <summary>Names the hook whose call suspends.</summary>
    /// <param name="suspension">The dispatch and hook under test.</param>
    /// <returns>The hook.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Thrown for a value outside the enumeration.</exception>
    private static HookKind HookOf(Suspension suspension) => suspension switch
    {
        Suspension.ElectionPersist or Suspension.HeartbeatPersist or Suspension.VoteRequestPersist or Suspension.VoteReplyPersist
            or Suspension.AppendRequestPersist or Suspension.AppendReplyPersist or Suspension.ProposalPersist => HookKind.Persist,
        Suspension.ElectionApply or Suspension.HeartbeatApply or Suspension.VoteRequestApply or Suspension.VoteReplyApply
            or Suspension.AppendRequestApply or Suspension.AppendReplyApply or Suspension.ProposalApply => HookKind.Apply,
        Suspension.AppendRequestDiverged or Suspension.AppendReplyDiverged => HookKind.Diverged,
        Suspension.ElectionSend or Suspension.HeartbeatSend or Suspension.VoteRequestSend or Suspension.VoteReplySend
            or Suspension.AppendRequestSend or Suspension.AppendReplySend or Suspension.ProposalSend => HookKind.Send,
        _ => throw new ArgumentOutOfRangeException(nameof(suspension), suspension, "The suspension names no hook.")
    };


    /// <summary>Builds the node whose state lets the dispatch reach the hook call under test.</summary>
    /// <param name="suspension">The dispatch and hook under test.</param>
    /// <returns>The node.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Thrown for a value outside the enumeration.</exception>
    private static RaftNode<string> NodeFor(Suspension suspension)
    {
        switch(suspension)
        {
            case Suspension.ElectionApply or Suspension.HeartbeatApply or Suspension.VoteRequestApply
                or Suspension.VoteReplyApply or Suspension.AppendRequestDiverged:
                return FollowerWithACommittedEntry();

            case Suspension.HeartbeatPersist:
                RaftNode<string> candidate = new(N1, Members);
                _ = candidate.StartElection();

                return candidate;

            case Suspension.VoteReplySend:
                RaftNode<string> campaigning = new(N1, Members);
                _ = campaigning.StartElection();

                return campaigning;

            case Suspension.HeartbeatSend or Suspension.AppendReplyPersist or Suspension.AppendReplyDiverged
                or Suspension.ProposalPersist or Suspension.ProposalSend:
                return ElectedLeader(Members);

            case Suspension.ProposalApply:
                RaftNode<string> alone = new(N1, [N1]);
                _ = alone.StartElection();

                return alone;

            case Suspension.AppendReplyApply or Suspension.AppendReplySend:
                RaftNode<string> leader = ElectedLeader(Members);
                _ = leader.Propose("held");

                return leader;

            case Suspension.ElectionPersist or Suspension.ElectionSend or Suspension.VoteRequestPersist
                or Suspension.VoteRequestSend or Suspension.VoteReplyPersist or Suspension.AppendRequestPersist
                or Suspension.AppendRequestApply or Suspension.AppendRequestSend:
                return new RaftNode<string>(N1, Members);

            default:
                throw new ArgumentOutOfRangeException(nameof(suspension), suspension, "The suspension names no dispatch.");
        }
    }


    private static RaftNode<string> ElectedLeader(ImmutableArray<ReplicaId> members)
    {
        RaftNode<string> node = new(N1, members);
        Assert.IsTrue(node.ReceiveVote(N2, new RequestVoteReply(node.StartElection().Term, true)));

        return node;
    }


    /// <summary>Queues the one work item that drives the dispatch under test.</summary>
    /// <param name="runner">The runner, which has not started.</param>
    /// <param name="suspension">The dispatch and hook under test.</param>
    /// <returns>A task that completes once the item is queued.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Thrown for a value outside the enumeration.</exception>
    private async Task EnqueueAsync(RaftRunner<string> runner, Suspension suspension)
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        switch(suspension)
        {
            case Suspension.ElectionPersist or Suspension.ElectionApply or Suspension.ElectionSend:
                await runner.TriggerElectionAsync(cancellationToken).ConfigureAwait(false);
                break;

            case Suspension.HeartbeatPersist or Suspension.HeartbeatApply or Suspension.HeartbeatSend:
                await runner.TriggerHeartbeatAsync(cancellationToken).ConfigureAwait(false);
                break;

            case Suspension.VoteRequestPersist or Suspension.VoteRequestApply or Suspension.VoteRequestSend:
                await runner.SubmitAsync(RaftEnvelope<string>.ForVoteRequest(N2, new RequestVoteRequest(new Term(2), N2, LogIndex.First, Term.First)), cancellationToken).ConfigureAwait(false);
                break;

            case Suspension.VoteReplyPersist or Suspension.VoteReplyApply or Suspension.VoteReplySend:
                await runner.SubmitAsync(RaftEnvelope<string>.ForVoteReply(N2, new RequestVoteReply(Term.First, true)), cancellationToken).ConfigureAwait(false);
                break;

            case Suspension.AppendRequestPersist or Suspension.AppendRequestApply or Suspension.AppendRequestSend:
                ImmutableArray<RaftLogEntry<string>> entries = [new RaftLogEntry<string>(Term.First, "one")];
                await runner.SubmitAsync(RaftEnvelope<string>.ForAppendRequest(N2, new AppendEntriesRequest<string>(Term.First, N2, LogIndex.BeforeFirst, Term.Zero, entries, LogIndex.First)), cancellationToken).ConfigureAwait(false);
                break;

            case Suspension.AppendRequestDiverged:
                ImmutableArray<RaftLogEntry<string>> conflicting = [new RaftLogEntry<string>(new Term(2), "replacement")];
                await runner.SubmitAsync(RaftEnvelope<string>.ForAppendRequest(N3, new AppendEntriesRequest<string>(new Term(2), N3, LogIndex.BeforeFirst, Term.Zero, conflicting, LogIndex.BeforeFirst)), cancellationToken).ConfigureAwait(false);
                break;

            case Suspension.AppendReplyPersist or Suspension.AppendReplyApply or Suspension.AppendReplySend or Suspension.AppendReplyDiverged:
                AppendEntriesReply reply = suspension switch
                {
                    Suspension.AppendReplyApply => new AppendEntriesReply(Term.First, AppendEntriesRefusal.None, LogIndex.First),
                    Suspension.AppendReplyDiverged => new AppendEntriesReply(Term.First, AppendEntriesRefusal.CommittedEntryConflict, LogIndex.BeforeFirst),
                    _ => new AppendEntriesReply(Term.First, AppendEntriesRefusal.None, LogIndex.BeforeFirst)
                };
                await runner.SubmitAsync(RaftEnvelope<string>.ForAppendReply(N2, reply), cancellationToken).ConfigureAwait(false);
                break;

            case Suspension.ProposalPersist or Suspension.ProposalApply or Suspension.ProposalSend:
                _ = runner.ProposeAsync("proposed", cancellationToken);
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(suspension), suspension, "The suspension names no dispatch.");
        }
    }


    /// <summary>
    /// Has a first runner handle <paramref name="envelope"/> over <paramref name="node"/> with a store that
    /// fails, then asserts that a further runner's heartbeat writes.
    /// </summary>
    /// <param name="node">The restored node, which owes nothing.</param>
    /// <param name="envelope">The envelope whose handling changes the durable state.</param>
    /// <returns>A task that completes once the assertion ran.</returns>
    private async Task AssertAHeartbeatWritesAfterAFailedWriteAsync(RaftNode<string> node, RaftEnvelope<string> envelope)
    {
        RaftRunner<string> failing = new(node);
        await failing.SubmitAsync(envelope, TestContext.CancellationToken).ConfigureAwait(false);
        failing.Complete();
        _ = await Assert.ThrowsExactlyAsync<IOException>(() => failing.RunAsync(
            DiscardSend,
            static (_, _) => ValueTask.FromException(new IOException("The durable store is unavailable.")),
            IgnoreDivergence,
            null,
            LoopEnds.Ignored,
            TestContext.CancellationToken)).ConfigureAwait(false);

        Runner recovered = new(node, TestContext.CancellationToken);
        await using ConfiguredAsyncDisposable cleanup = recovered.ConfigureAwait(false);

        await recovered.TriggerHeartbeatAsync().ConfigureAwait(false);
        await recovered.DrainAsync().ConfigureAwait(false);

        Assert.AreSequenceEqual(["persist"], recovered.Events.ToArray());
    }


    /// <summary>A refused second call on the owning runner does not release the claim its loop holds.</summary>
    [TestMethod]
    public async Task ARefusedSecondRunOfTheOwnerKeepsItsClaim()
    {
        RaftNode<string> node = new(N1, [N1]);
        RaftRunner<string> owner = new(node);
        Task run = owner.RunAsync(DiscardSend, EphemeralPersistence.RaftState<string>(), IgnoreDivergence, null, LoopEnds.Ignored, TestContext.CancellationToken);

        _ = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => RunEnds.Settled(owner.RunAsync(DiscardSend, EphemeralPersistence.RaftState<string>(), IgnoreDivergence, null, LoopEnds.Ignored, TestContext.CancellationToken))).ConfigureAwait(false);

        Assert.ThrowsExactly<InvalidOperationException>(() => _ = node.ToState());

        RunEnds.Complete(owner, TestContext.CancellationToken);
        await run.ConfigureAwait(false);
    }


    /// <summary>
    /// Every member that changes the node, and the two that read several of its values at once, refuse an
    /// outside caller while a loop owns the node, change nothing, and answer once the loop has ended.
    /// </summary>
    /// <remarks>
    /// The node is a leader at the time of the calls, so the leader checks of the proposal and of the append
    /// request cannot be what refuses them.
    /// </remarks>
    [TestMethod]
    public async Task DirectCallsOnAnOwnedNodeAreRefused()
    {
        RaftNode<string> node = new(N1, Members);
        RequestVoteRequest campaign = node.StartElection();
        Assert.IsTrue(node.ReceiveVote(N2, new RequestVoteReply(campaign.Term, true)));
        RaftRunner<string> runner = new(node);
        Task run = runner.RunAsync(DiscardSend, EphemeralPersistence.RaftState<string>(), IgnoreDivergence, null, LoopEnds.Ignored, TestContext.CancellationToken);

        Action[] calls =
        [
            () => _ = node.CreateAppendEntries(N2),
            () => _ = node.ToState(),
            () => _ = node.Propose("direct"),
            () => node.ReceiveAppendEntriesReply(N2, new AppendEntriesReply(campaign.Term, AppendEntriesRefusal.None, LogIndex.BeforeFirst)),
            () => _ = node.HandleRequestVote(new RequestVoteRequest(new Term(5), N2, new LogIndex(9), new Term(4))),
            () => _ = node.ReceiveVote(N3, new RequestVoteReply(new Term(6), false)),
            () => _ = node.HandleAppendEntries(new AppendEntriesRequest<string>(new Term(7), N2, LogIndex.BeforeFirst, Term.Zero, [], LogIndex.BeforeFirst)),
            () => _ = node.StartElection()
        ];

        foreach(Action call in calls)
        {
            Assert.ThrowsExactly<InvalidOperationException>(call);
        }

        Assert.AreEqual(RaftRole.Leader, node.Role);
        Assert.AreEqual(campaign.Term, node.CurrentTerm);

        RunEnds.Complete(runner, TestContext.CancellationToken);
        await run.ConfigureAwait(false);

        Assert.IsEmpty(node.Log);

        //The same calls in the same order succeed on the released node, so ownership is what refused them.
        foreach(Action call in calls)
        {
            call();
        }

        Assert.AreEqual(new Term(8), node.CurrentTerm);
    }


    /// <summary>
    /// An append whose entry terms decrease is answered with a refusal, and the state written beside that
    /// answer is one the node restores from.
    /// </summary>
    [TestMethod]
    public async Task ARefusedAppendPersistsAStateTheNodeRestoresFrom()
    {
        Runner runner = new(new RaftNode<string>(N1, Members), TestContext.CancellationToken);
        await using ConfiguredAsyncDisposable cleanup = runner.ConfigureAwait(false);
        ImmutableArray<RaftLogEntry<string>> decreasing = [new RaftLogEntry<string>(new Term(2), "a"), new RaftLogEntry<string>(Term.First, "b")];

        await runner.SubmitAsync(RaftEnvelope<string>.ForAppendRequest(N2, new AppendEntriesRequest<string>(new Term(2), N2, LogIndex.BeforeFirst, Term.Zero, decreasing, new LogIndex(2)))).ConfigureAwait(false);
        await runner.DrainAsync().ConfigureAwait(false);

        Assert.IsNotNull(runner.LastPersisted);
        Assert.IsEmpty(runner.LastPersisted.Log);
        Assert.IsEmpty(runner.Applied.ToArray());
        Assert.AreEqual(new Term(2), RaftNode<string>.FromState(N1, Members, runner.LastPersisted).CurrentTerm);
    }


    /// <summary>
    /// Builds a leader of <paramref name="members"/> whose proposal of one entry failed at the store and whose
    /// loop ended on that failure, which leaves the entry in memory and its write owed.
    /// </summary>
    /// <param name="members">The membership, in which <see cref="N1"/> is the leader.</param>
    /// <returns>The node, released by the ended loop.</returns>
    private async Task<RaftNode<string>> NodeOwingAFailedProposalAsync(ImmutableArray<ReplicaId> members)
    {
        RaftNode<string> node = new(N1, members);
        RaftRunner<string> failed = new(node);

        //The granted vote completes the three-member election, and a lone node drops it as a stranger's.
        await failed.TriggerElectionAsync(TestContext.CancellationToken).ConfigureAwait(false);
        await failed.SubmitAsync(RaftEnvelope<string>.ForVoteReply(N2, new RequestVoteReply(Term.First, true)), TestContext.CancellationToken).ConfigureAwait(false);
        Task<LogIndex> propose = failed.ProposeAsync("owed", TestContext.CancellationToken);
        failed.Complete();

        _ = await Assert.ThrowsExactlyAsync<IOException>(
            () => failed.RunAsync(DiscardSend, FailOnceTheLogHoldsAnEntry, IgnoreDivergence, null, LoopEnds.Ignored, TestContext.CancellationToken)).ConfigureAwait(false);
        _ = await Assert.ThrowsExactlyAsync<LoopEndedException>(() => RunEnds.Settled(propose)).ConfigureAwait(false);

        Assert.HasCount(1, node.Log);

        return node;
    }


    /// <summary>The deposed leader of term one, which committed one entry on <see cref="N1"/> and <see cref="N2"/>.</summary>
    /// <returns>The node, holding the entry as committed.</returns>
    private static RaftNode<string> FollowerWithACommittedEntry()
    {
        RaftNode<string> node = new(N1, Members);
        Assert.IsTrue(node.ReceiveVote(N2, new RequestVoteReply(node.StartElection().Term, true)));
        LogIndex index = node.Propose("committed");
        node.ReceiveAppendEntriesReply(N2, new AppendEntriesReply(node.CurrentTerm, AppendEntriesRefusal.None, index));
        Assert.AreEqual(index, node.CommitIndex);

        return node;
    }


    /// <summary>Acknowledges every state whose log is empty and fails every other one.</summary>
    /// <param name="state">The state to persist.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A completed task for an empty log and a faulted one otherwise.</returns>
    private static ValueTask FailOnceTheLogHoldsAnEntry(RaftNodeState<string> state, CancellationToken cancellationToken)
    {
        return state.Log.IsEmpty
            ? ValueTask.CompletedTask
            : ValueTask.FromException(new IOException("The durable store is unavailable."));
    }


    private static ValueTask DiscardSend(ReplicaId to, RaftEnvelope<string> envelope, CancellationToken cancellationToken)
    {
        return ValueTask.CompletedTask;
    }


    private static ValueTask IgnoreDivergence(RaftDivergence divergence, CancellationToken cancellationToken)
    {
        return ValueTask.CompletedTask;
    }


    private static ReplicaId Replica(byte id)
    {
        Span<byte> buffer = stackalloc byte[ReplicaId.Size];
        buffer[0] = id;

        return ReplicaId.FromSpan(buffer);
    }


    /// <summary>
    /// A single real RaftRunner wired to capturing delegates.
    /// </summary>
    /// <remarks>
    /// Work is enqueued through the runner's own producer API; DrainAsync completes the channel and awaits the
    /// consumer loop, so every queued item is processed in FIFO order before control returns — a deterministic
    /// completion signal, never a timed wait. The capturing delegates run on the loop and their queues are read
    /// only after the run task has completed.
    /// </remarks>
    private sealed class Runner: IAsyncDisposable
    {
        private readonly RaftRunner<string> runner;
        private readonly Task runTask;
        private readonly CancellationToken token;
        private long sends;


        public Runner(RaftNode<string> node, CancellationToken cancellationToken)
        {
            Node = node;
            token = cancellationToken;
            runner = new RaftRunner<string>(node);
            runTask = runner.RunAsync(Send, Persist, Observe, Apply, LoopEnds.Ignored, cancellationToken);
        }


        public RaftNode<string> Node { get; }

        public ConcurrentQueue<(LogIndex Index, string Command)> Applied { get; } = new();

        /// <summary>
        /// Records each persist, apply, diverged and send firing in order; the persist-first invariant is read off
        /// this.
        /// </summary>
        public ConcurrentQueue<string> Events { get; } = new();

        public ConcurrentQueue<RaftDivergence> Divergences { get; } = new();

        /// <summary>Every envelope handed to the transport, with its destination.</summary>
        public ConcurrentQueue<(ReplicaId To, RaftEnvelope<string> Envelope)> Sent { get; } = new();

        public RaftNodeState<string>? LastPersisted { get; private set; }

        /// <summary>Every proposal made, each of which the loop completes before it ends.</summary>
        private List<Task<LogIndex>> Proposals { get; } = [];

        public long SendCount => Interlocked.Read(ref sends);


        public ValueTask TriggerElectionAsync() => runner.TriggerElectionAsync(token);

        public ValueTask TriggerHeartbeatAsync() => runner.TriggerHeartbeatAsync(token);

        public ValueTask SubmitAsync(RaftEnvelope<string> envelope) => runner.SubmitAsync(envelope, token);

        public Task<LogIndex> ProposeAsync(string command)
        {
            Task<LogIndex> proposal = runner.ProposeAsync(command, token);
            Proposals.Add(proposal);

            return proposal;
        }


        public async Task DrainAsync()
        {
            RunEnds.Complete(runner, token);
            await runTask.ConfigureAwait(false);
            foreach(Task<LogIndex> proposal in Proposals)
            {
                _ = RunEnds.Settled(proposal);
            }
        }


        public async ValueTask DisposeAsync()
        {
            RunEnds.Complete(runner, token);

            try
            {
                await runTask.ConfigureAwait(false);
            }
            catch(OperationCanceledException)
            {
                //A cancelled run is an expected shutdown path; the test owns the token's lifetime.
            }
        }


        private ValueTask Send(ReplicaId to, RaftEnvelope<string> envelope, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref sends);
            Events.Enqueue("send");
            Sent.Enqueue((to, envelope));

            return ValueTask.CompletedTask;
        }


        private ValueTask Observe(RaftDivergence divergence, CancellationToken cancellationToken)
        {
            Divergences.Enqueue(divergence);
            Events.Enqueue("diverged");

            return ValueTask.CompletedTask;
        }


        private ValueTask Persist(RaftNodeState<string> state, CancellationToken cancellationToken)
        {
            LastPersisted = state;
            Events.Enqueue("persist");

            return ValueTask.CompletedTask;
        }


        private ValueTask Apply(LogIndex index, string command, CancellationToken cancellationToken)
        {
            Applied.Enqueue((index, command));
            Events.Enqueue("apply");

            return ValueTask.CompletedTask;
        }
    }
}
