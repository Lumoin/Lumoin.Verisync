using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Lumoin.Verisync.Core;

/// <summary>
/// Drives a single <see cref="RaftNode{TCommand}"/> over a message-driven loop, adding the production story
/// the in-memory node leaves to its host: a single-consumer work queue that preserves the node's
/// single-threaded contract, a persist-before-output durability seam, and an apply seam over the committed
/// command stream. It is the log-replication counterpart to the runner role
/// <see cref="ConsensusNode{TValue}"/> plays for the register plane.
/// </summary>
/// <typeparam name="TCommand">The application command type replicated and ordered by the log.</typeparam>
/// <remarks>
/// <para>
/// All inbound work — an envelope from a peer, a host election or heartbeat trigger, or a client proposal —
/// is enqueued onto an unbounded channel; <see cref="RunAsync"/> is the sole consumer and the only code that
/// touches the node, so the node's "one message at a time, not safe for concurrent calls" contract holds
/// even though <see cref="SubmitAsync"/>, the triggers, and <see cref="ProposeAsync"/> are thread-safe
/// producers callable from anywhere. The loop holds an exclusive claim on the node while it runs, so a second
/// runner over the same node is refused until the first loop has ended.
/// </para>
/// <para>
/// Every handled work item runs the same sequence: handle it against the node, then make
/// <see cref="RaftNode{TCommand}.ToState"/> durable through the persist hook, then apply every newly committed
/// entry to the apply hook in index order, then send any outbound envelopes. An envelope, an election and an
/// accepted proposal persist unconditionally, rather than only when the durable triple changed. A heartbeat
/// changes nothing and persists only when the node holds state no persist hook has acknowledged. Nothing is
/// therefore applied to the host's state machine and nothing leaves the process that rests on state the hook
/// has not acknowledged. The one exception is the hook <see cref="EphemeralPersistence.RaftState{TCommand}"/>
/// returns, under which no snapshot is taken, nothing is acknowledged and nothing survives a restart.
/// </para>
/// <para>
/// A persist hook that throws ends the loop and leaves the node ahead of the store. A further runner may be
/// started over the same node once the earlier loop has ended: the owed write stays recorded on the node, and
/// the first item that persists makes it before anything is applied or sent. Alternatively the host restores
/// a node with <see cref="RaftNode{TCommand}.FromState"/>, which starts from what the store holds. The applied
/// watermark belongs to the runner in both cases, so a new runner applies the committed entries from the
/// first index again, as <see cref="ApplyCommittedDelegate{TCommand}"/> describes.
/// </para>
/// <para>
/// An envelope's <see cref="RaftEnvelope{TCommand}.From"/> must be a member of the node's membership, and a
/// vote or append request must name that sender as its candidate or leader. Any other envelope is dropped:
/// the node is not touched, nothing is persisted, and nothing is sent.
/// </para>
/// <para>
/// <strong>Liveness stays external.</strong> The runner adds no timers and draws no entropy: elections and
/// heartbeats happen only when the host calls <see cref="TriggerElectionAsync"/> or
/// <see cref="TriggerHeartbeatAsync"/>, exactly as <see cref="RaftNode{TCommand}"/> requires.
/// </para>
/// <para>
/// A leader answers a follower's append reply at once when the reply moved that follower's next index back, or
/// when it confirmed a prefix and the log holds entries above it. Any other reply waits for the next heartbeat
/// or proposal. A follower that <see cref="RaftNode{TCommand}.HasDiverged(ReplicaId)"/> reports is sent nothing,
/// heartbeats included, until a later reply of it succeeds or the term changes. No honest cluster reaches that
/// state, because an elected leader's log holds every committed entry and only admissible terms, so no member
/// that kept its durable state refuses one that way. A diverged follower hears no leader, so its host may start
/// elections that end the leadership at a higher term, until the operator that
/// <see cref="ObserveRaftDivergenceDelegate"/> tells has rebuilt one of the two members.
/// </para>
/// </remarks>
public sealed class RaftRunner<TCommand>
{
    private readonly RaftNode<TCommand> node;
    private readonly Channel<WorkItem> work = Channel.CreateUnbounded<WorkItem>(new UnboundedChannelOptions
    {
        SingleReader = true
    });

    //Runner-local applied watermark; the highest index this runner has already handed to the apply hook.
    //Volatile bookkeeping like the node's commit index, it starts at zero and is touched only by RunAsync.
    private LogIndex lastApplied;

    //Guards single entry into RunAsync. The node's single-threaded contract assumes exactly one consumer.
    private int started;

    /// <summary>
    /// What <see cref="LoopStatus"/> reports. The call that owns the run is its only writer, and the reference is
    /// written and read as a whole, so no reader sees a state without its failure.
    /// </summary>
    private LoopStatus loopStatus = LoopStatus.NotStarted;


    /// <summary>
    /// Creates a runner over <paramref name="node"/>. The runner owns the node for the duration of
    /// <see cref="RunAsync"/>, and the node refuses a second runner and any outside call that would change it
    /// while the loop is running. Constructing a runner claims nothing.
    /// </summary>
    /// <param name="node">The node to drive.</param>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="node"/> is <see langword="null"/>.</exception>
    public RaftRunner(RaftNode<TCommand> node)
    {
        ArgumentNullException.ThrowIfNull(node);

        this.node = node;
    }


    /// <summary>
    /// The status of this runner's loop, which a host may read at any time and from any thread: whether the loop has
    /// not started, runs, or has ended and how, with the exception that ended it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="LoopState.NotStarted"/> holds from construction. The call of <see cref="RunAsync"/> that owns the run
    /// publishes <see cref="LoopState.Running"/> after it has taken the claim on the node and before it reads its queue.
    /// A reader may for a moment read <see cref="LoopState.NotStarted"/> while the claim is held, or
    /// <see cref="LoopState.Running"/> while it is already released, and never reads an ended value before the release. The
    /// three ended values are final. <see cref="LoopState.Completed"/> says that the queue drained after
    /// <see cref="Complete"/>, and <see cref="LoopState.Cancelled"/> that the token given to <see cref="RunAsync"/>
    /// ended the loop. <see cref="LoopState.Faulted"/> says that anything else ended it, and
    /// <see cref="Core.LoopStatus.Failure"/> is then the very exception that call throws, except when the
    /// <see cref="ObserveLoopEndDelegate"/> throws as well: that call then throws an <see cref="AggregateException"/>
    /// whose first inner exception is the failure. A call that owns the run and is refused at its start, over a null
    /// delegate or over a node another runner owns, ends the runner as <see cref="LoopState.Faulted"/> too. A call that
    /// does not own the run changes nothing here.
    /// </para>
    /// <para>
    /// An end has four steps in this order: the claim on the node is released, this property reads the ended value, the
    /// <see cref="ObserveLoopEndDelegate"/> given to <see cref="RunAsync"/> is called with that same instance, and the
    /// calls still open are completed. The task of <see cref="RunAsync"/> completes after all four. An ended value can
    /// therefore be read only once this runner holds no claim on the node, so a fresh runner over the same node is not
    /// refused on this runner's account, and a host whose call faulted or was cancelled because the loop ended never
    /// reads <see cref="LoopState.Running"/> afterwards.
    /// </para>
    /// </remarks>
    public LoopStatus LoopStatus => Volatile.Read(ref loopStatus);


    /// <summary>
    /// Runs the single-consumer loop until the channel is completed by <see cref="Complete"/> (after which it
    /// drains and returns) or <paramref name="cancellationToken"/> is signalled (after which it throws).
    /// </summary>
    /// <param name="send">The outbound transport edge; see <see cref="SendRaftEnvelopeDelegate{TCommand}"/>.</param>
    /// <param name="persistState">
    /// The durability hook. It receives an immutable snapshot and is awaited before anything that rests on the
    /// snapshotted state is applied or sent: after every handled envelope, election and accepted proposal, and
    /// at a heartbeat when an earlier write is still owed. Given the instance
    /// <see cref="EphemeralPersistence.RaftState{TCommand}"/> returns, no snapshot is taken and the node
    /// records nothing as durable; any other delegate, one that does nothing included, is invoked as a durable
    /// store.
    /// </param>
    /// <param name="observeDivergence">
    /// The hook told that this node and a peer hold logs that disagree where they cannot, on the refusing
    /// follower and on the refused leader alike; see <see cref="ObserveRaftDivergenceDelegate"/>.
    /// </param>
    /// <param name="applyCommitted">
    /// An optional apply hook. When supplied it is awaited for each newly committed entry, in index order.
    /// When <see langword="null"/>, the commit watermark still advances but no application happens.
    /// </param>
    /// <param name="observeLoopEnd">
    /// The hook told once how the loop ended, after the claim on the node is released and before the end completes any
    /// open proposal; see <see cref="ObserveLoopEndDelegate"/>.
    /// </param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes when the channel is drained after completion.</returns>
    /// <exception cref="ArgumentNullException">
    /// Thrown if <paramref name="send"/>, <paramref name="persistState"/>, <paramref name="observeDivergence"/> or
    /// <paramref name="observeLoopEnd"/> is <see langword="null"/>.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// Thrown if <see cref="RunAsync"/> has already been called, or if another runner's loop over the same node is
    /// still running.
    /// </exception>
    /// <exception cref="OperationCanceledException">Thrown when <paramref name="cancellationToken"/> ends the loop and <paramref name="observeLoopEnd"/> returns.</exception>
    /// <exception cref="AggregateException">
    /// Thrown when <paramref name="observeLoopEnd"/> throws after an end other than a drained queue. The first inner
    /// exception is the one that ended the loop or refused its start and the second is the delegate's. After a drained
    /// queue the delegate's exception propagates by itself.
    /// </exception>
    /// <remarks>
    /// <para>
    /// A throwing <paramref name="send"/>, <paramref name="persistState"/>, <paramref name="observeDivergence"/>
    /// or <paramref name="applyCommitted"/> propagates out of this method and ends the loop — the fail-closed
    /// posture, since a node whose transport, durable store, or state machine has failed cannot keep serving. A
    /// faulted proposal (proposing on a non-leader) only faults its own <see cref="Task"/> and never ends the
    /// loop. Whenever the loop ends early, every proposal not yet completed — the queued ones and the one being
    /// dispatched — is completed before the exception leaves this method: cancelled on cancellation, faulted with a
    /// <see cref="LoopEndedException"/> carrying the ended status, and the loop failure as its inner exception,
    /// otherwise. The work channel is completed just before that, so a later <see cref="ProposeAsync"/>,
    /// <see cref="SubmitAsync"/>, or trigger fails fast with <see cref="ChannelClosedException"/> instead of
    /// enqueuing into a loop that no longer runs. It stays open while <paramref name="observeLoopEnd"/> runs, unless
    /// <see cref="Complete"/> has closed it: a proposal made then is accepted and is completed with the other open ones,
    /// and an envelope or a trigger enqueued then is dropped undispatched. A null <paramref name="send"/>, <paramref name="persistState"/>,
    /// <paramref name="observeDivergence"/> or <paramref name="observeLoopEnd"/> fails the same way before the loop
    /// even starts: the writer is completed and every already-enqueued proposal is faulted, so the misuse cannot leave
    /// a proposal waiting on a runner that will never run.
    /// </para>
    /// <para>
    /// The loop claims the node before it dispatches anything, and a node another running loop owns refuses the
    /// claim. A refused run completes its own writer and faults its own queued proposals in the same way, and it
    /// leaves the owning loop undisturbed. The once-only guard precedes the claim, so a second call on this
    /// runner cannot take or drop the claim the first call holds. However the loop ends, the claim is released
    /// first, <see cref="LoopStatus"/> then reports the end, <paramref name="observeLoopEnd"/> is called third, every
    /// proposal not yet completed is completed fourth, and this task completes last, so a further runner over the same
    /// node can take the claim as soon as any of them shows the end.
    /// </para>
    /// <para>
    /// The call that owns the run calls <paramref name="observeLoopEnd"/> exactly once on every end, a start that fails
    /// over another null delegate or a refused claim included, with the instance <see cref="LoopStatus"/> then reads.
    /// A call that does not own the run never calls it. It runs on the thread that ends the loop, should return
    /// promptly and may start a fresh runner over the node. It must not wait for an open proposal of this runner or for
    /// the returned task, because both complete only after it has returned.
    /// </para>
    /// <para>
    /// How the loop ended decides what <see cref="LoopStatus"/> reads, what awaiting the returned task throws and how the
    /// proposals still open are completed. When <paramref name="observeLoopEnd"/> returns, or is itself the missing delegate:
    /// </para>
    /// <list type="bullet">
    /// <item><description>
    /// The queue drained after <see cref="Complete"/>: the task completes, and the status is
    /// <see cref="LoopState.Completed"/> with no failure.
    /// </description></item>
    /// <item><description>
    /// The runner's token ended the loop: awaiting throws the <see cref="OperationCanceledException"/> the loop caught and
    /// the task ends cancelled. The status is <see cref="LoopState.Cancelled"/> with no failure, and the open proposals
    /// are cancelled under that token.
    /// </description></item>
    /// <item><description>
    /// Anything else ended the loop or refused its start: awaiting throws that very exception, the status is
    /// <see cref="LoopState.Faulted"/> with it, and the open proposals fault with a <see cref="LoopEndedException"/>,
    /// whether or not the runner's token is signalled by then. The task faults, except that it ends cancelled when
    /// <paramref name="send"/>, <paramref name="persistState"/>, <paramref name="observeDivergence"/> or
    /// <paramref name="applyCommitted"/> threw an <see cref="OperationCanceledException"/> of its own while the runner's
    /// token was not signalled.
    /// </description></item>
    /// </list>
    /// <para>
    /// When <paramref name="observeLoopEnd"/> throws, the status stands and the open proposals are completed as if it had
    /// returned, and only the task differs:
    /// </para>
    /// <list type="bullet">
    /// <item><description>
    /// After a drained queue, awaiting throws the delegate's exception itself. The task ends cancelled when that is an
    /// <see cref="OperationCanceledException"/> and faults otherwise.
    /// </description></item>
    /// <item><description>
    /// After any other end, the task faults with an <see cref="AggregateException"/> of the exception that ended the loop
    /// or refused its start and the delegate's, in that order, also when either is an
    /// <see cref="OperationCanceledException"/>. When the runner's token ended the loop, the first is the
    /// <see cref="OperationCanceledException"/> the loop caught, which the status does not carry.
    /// </description></item>
    /// </list>
    /// </remarks>
    public async Task RunAsync(
        SendRaftEnvelopeDelegate<TCommand> send,
        PersistRaftStateDelegate<TCommand> persistState,
        ObserveRaftDivergenceDelegate observeDivergence,
        ApplyCommittedDelegate<TCommand>? applyCommitted,
        ObserveLoopEndDelegate observeLoopEnd,
        CancellationToken cancellationToken = default)
    {
        if(send is null || persistState is null || observeDivergence is null || observeLoopEnd is null)
        {
            //Argument validation fails before the loop can run, and a runner started without a required
            //delegate will never dispatch. Fail closed exactly as an early loop exit does — complete the
            //writer and fault every already-enqueued proposal — so a pre-enqueued or later proposal surfaces
            //the misuse loudly instead of hanging forever. The fault only runs when this call would have owned
            //the run, so a concurrent healthy run keeps its channel.
            string missing = send is null
                ? nameof(send)
                : persistState is null ? nameof(persistState) : observeDivergence is null ? nameof(observeDivergence) : nameof(observeLoopEnd);
            ArgumentNullException validation = new(missing);
            if(Interlocked.Exchange(ref started, 1) == 0)
            {
                string neverRun = $"The runner loop was started with a null {missing} delegate and will never run; the inner exception is the validation failure.";
                if(EndRun(LoopStatus.Faulted(validation), holdsClaim: false, null, neverRun, observeLoopEnd, cancellationToken) is { } observerFailure)
                {
                    throw new AggregateException(validation, observerFailure);
                }
            }

            throw validation;
        }

        if(Interlocked.Exchange(ref started, 1) != 0)
        {
            throw new InvalidOperationException("RunAsync may only be called once per runner.");
        }

        try
        {
            node.ClaimForRunner();
        }
        catch(InvalidOperationException refused)
        {
            //The once-only guard has admitted this call, so no other loop will ever drain this queue. The
            //claim belongs to another runner and stays with it.
            const string NeverRun = "The runner loop was refused its node and will never run; the inner exception is the refusal.";
            if(EndRun(LoopStatus.Faulted(refused), holdsClaim: false, null, NeverRun, observeLoopEnd, cancellationToken) is { } observerFailure)
            {
                throw new AggregateException(refused, observerFailure);
            }

            throw;
        }

        Volatile.Write(ref loopStatus, LoopStatus.Running);

        //The proposal being dispatched has already left the channel, so the drain below cannot see it; track
        //it here so an early loop exit completes it along with the queued ones instead of orphaning it.
        ProposeItem? inFlight = null;

        const string Ended = "The runner loop ended before the proposal completed; the inner exception is the loop failure.";
        try
        {
            await foreach(WorkItem item in work.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                inFlight = item as ProposeItem;
                await DispatchAsync(item, send, persistState, observeDivergence, applyCommitted, cancellationToken).ConfigureAwait(false);
                inFlight = null;
            }
        }
        catch(OperationCanceledException cancelled) when(cancellationToken.IsCancellationRequested)
        {
            //The runner's own token cancelled the loop, so the pending proposals cancel under it and carry
            //that token as their cancellation cause. A hook's internal cancellation — an OperationCanceledException
            //thrown for the hook's own reasons while the runner token is not signalled — fails this filter and
            //flows to the fault path below, where it faults the proposals rather than masquerading as a clean stop.
            if(EndRun(LoopStatus.Cancelled, holdsClaim: true, inFlight, Ended, observeLoopEnd, cancellationToken) is { } observerFailure)
            {
                throw new AggregateException(cancelled, observerFailure);
            }

            throw;
        }
        catch(Exception exception)
        {
            if(EndRun(LoopStatus.Faulted(exception), holdsClaim: true, inFlight, Ended, observeLoopEnd, cancellationToken) is { } observerFailure)
            {
                throw new AggregateException(exception, observerFailure);
            }

            throw;
        }

        if(EndRun(LoopStatus.Completed, holdsClaim: true, null, Ended, observeLoopEnd, cancellationToken) is { } failure)
        {
            ExceptionDispatchInfo.Throw(failure);
        }
    }


    /// <summary>
    /// Submits an inbound envelope received from a peer for the runner to handle.
    /// </summary>
    /// <param name="envelope">The envelope to handle.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes once the envelope is enqueued.</returns>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="envelope"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Thrown if <paramref name="envelope"/> does not carry exactly one payload.</exception>
    /// <exception cref="ChannelClosedException">
    /// Thrown through the returned task when the queue is closed: by <see cref="Complete"/>, or by the end of the loop
    /// once the <see cref="ObserveLoopEndDelegate"/> has returned or thrown. Until then the work is accepted, and work
    /// enqueued while that delegate runs is dropped undispatched.
    /// </exception>
    public ValueTask SubmitAsync(RaftEnvelope<TCommand> envelope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        envelope.EnsureSinglePayload(nameof(envelope));

        return work.Writer.WriteAsync(new EnvelopeItem(envelope), cancellationToken);
    }


    /// <summary>
    /// Proposes <paramref name="command"/> to the cluster through this node.
    /// </summary>
    /// <param name="command">The command to replicate.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// A task that completes with the command's log index once the leader has appended it, or faults
    /// with <see cref="InvalidOperationException"/> when this node is not the leader, or with
    /// <see cref="LoopEndedException"/> when the runner loop ends before the proposal completes (the inner exception
    /// then carries the loop failure). The task is cancelled when the runner is cancelled before the proposal completes.
    /// </returns>
    /// <remarks>
    /// The returned task reflects the leader's local append, not cluster commitment; commitment is observed
    /// through the apply hook as the entry crosses the commit threshold. Proposing on a non-leader faults this
    /// task alone and never disturbs the runner loop. A faulted or cancelled proposal means the proposal did
    /// not COMPLETE, not that the command is absent: the append and the persist precede the task's completion,
    /// so a proposal abandoned mid-dispatch may already sit in the leader's durable log and may later commit.
    /// A host that retries on fault or cancellation must therefore tolerate or deduplicate a possible
    /// duplicate command. A proposal issued once the queue is closed — by <see cref="Complete"/>, or by the end of the
    /// loop once the <see cref="ObserveLoopEndDelegate"/> has returned or thrown — faults with
    /// <see cref="ChannelClosedException"/> instead of hanging on a loop that will never dispatch it. Until then a
    /// proposal is accepted, and one made while that delegate runs ends as the other open proposals do, as
    /// <see cref="RunAsync"/> describes.
    /// </remarks>
    public Task<LogIndex> ProposeAsync(TCommand command, CancellationToken cancellationToken = default)
    {
        var source = new TaskCompletionSource<LogIndex>(TaskCreationOptions.RunContinuationsAsynchronously);
        ValueTask write = work.Writer.WriteAsync(new ProposeItem(command, source), cancellationToken);
        if(write.IsCompletedSuccessfully)
        {
            return source.Task;
        }

        return AwaitWriteThenSource(write, source);
    }


    /// <summary>
    /// Triggers an election: the host's signal that it judges the leader lost. The runner calls
    /// <see cref="RaftNode{TCommand}.StartElection"/> and broadcasts the vote request to every peer.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes once the trigger is enqueued.</returns>
    /// <exception cref="ChannelClosedException">
    /// Thrown through the returned task when the queue is closed: by <see cref="Complete"/>, or by the end of the loop
    /// once the <see cref="ObserveLoopEndDelegate"/> has returned or thrown. Until then the work is accepted, and work
    /// enqueued while that delegate runs is dropped undispatched.
    /// </exception>
    public ValueTask TriggerElectionAsync(CancellationToken cancellationToken = default)
    {
        return work.Writer.WriteAsync(ElectionItem.Instance, cancellationToken);
    }


    /// <summary>
    /// Triggers a round of heartbeats: when this node is the leader, the runner sends a per-follower
    /// <see cref="RaftNode{TCommand}.CreateAppendEntries(ReplicaId)"/> to every peer; otherwise it sends nothing.
    /// </summary>
    /// <remarks>
    /// A heartbeat costs no write while everything the node holds is durable. When an earlier write is still
    /// owed, the runner makes it first in any role, and a write that fails ends the loop with nothing applied
    /// and nothing sent.
    /// </remarks>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes once the trigger is enqueued.</returns>
    /// <exception cref="ChannelClosedException">
    /// Thrown through the returned task when the queue is closed: by <see cref="Complete"/>, or by the end of the loop
    /// once the <see cref="ObserveLoopEndDelegate"/> has returned or thrown. Until then the work is accepted, and work
    /// enqueued while that delegate runs is dropped undispatched.
    /// </exception>
    public ValueTask TriggerHeartbeatAsync(CancellationToken cancellationToken = default)
    {
        return work.Writer.WriteAsync(HeartbeatItem.Instance, cancellationToken);
    }


    /// <summary>
    /// Completes the work channel: no further work is accepted, and <see cref="RunAsync"/> returns once the
    /// already-queued items are drained. After this call a <see cref="SubmitAsync"/>, <see cref="ProposeAsync"/>,
    /// <see cref="TriggerElectionAsync"/>, or <see cref="TriggerHeartbeatAsync"/> faults its returned task with
    /// <see cref="ChannelClosedException"/>. A loop that ends without this call closes the queue itself, once the
    /// <see cref="ObserveLoopEndDelegate"/> has returned or thrown, and accepts work until then.
    /// </summary>
    public void Complete()
    {
        work.Writer.TryComplete();
    }


    private static async Task<LogIndex> AwaitWriteThenSource(ValueTask write, TaskCompletionSource<LogIndex> source)
    {
        await write.ConfigureAwait(false);

        return await source.Task.ConfigureAwait(false);
    }


    private async ValueTask DispatchAsync(
        WorkItem item,
        SendRaftEnvelopeDelegate<TCommand> send,
        PersistRaftStateDelegate<TCommand> persistState,
        ObserveRaftDivergenceDelegate observeDivergence,
        ApplyCommittedDelegate<TCommand>? applyCommitted,
        CancellationToken cancellationToken)
    {
        switch(item)
        {
            case EnvelopeItem envelopeItem:
                await HandleEnvelopeAsync(envelopeItem.Envelope, send, persistState, observeDivergence, applyCommitted, cancellationToken).ConfigureAwait(false);

                break;

            case ElectionItem:
                RequestVoteRequest voteRequest = node.StartElectionForOwner();
                await PersistAsync(persistState, cancellationToken).ConfigureAwait(false);
                await ApplyAsync(applyCommitted, cancellationToken).ConfigureAwait(false);
                await BroadcastAsync(RaftEnvelope<TCommand>.ForVoteRequest(node.Id, voteRequest), send, cancellationToken).ConfigureAwait(false);

                break;

            case HeartbeatItem:
                //Building requests mutates nothing, so a heartbeat persists only what is still owed: a failed
                //write, or any change under a hook that keeps nothing. That write precedes the apply walk and the sends, because the owed
                //entries may already be committed in memory and are part of the requests built here.
                if(node.OwesDurableWrite)
                {
                    await PersistAsync(persistState, cancellationToken).ConfigureAwait(false);
                }

                await ApplyAsync(applyCommitted, cancellationToken).ConfigureAwait(false);
                if(node.Role == RaftRole.Leader)
                {
                    await SendToEachPeerAsync(send, cancellationToken).ConfigureAwait(false);
                }

                break;

            case ProposeItem proposeItem:
                await HandleProposeAsync(proposeItem, send, persistState, applyCommitted, cancellationToken).ConfigureAwait(false);

                break;

            default:
                throw new InvalidOperationException($"Unknown work item kind '{item.GetType().Name}'.");
        }
    }


    private async ValueTask HandleEnvelopeAsync(
        RaftEnvelope<TCommand> envelope,
        SendRaftEnvelopeDelegate<TCommand> send,
        PersistRaftStateDelegate<TCommand> persistState,
        ObserveRaftDivergenceDelegate observeDivergence,
        ApplyCommittedDelegate<TCommand>? applyCommitted,
        CancellationToken cancellationToken)
    {
        ReplicaId from = envelope.From;

        //A sender outside the membership, or a request naming someone other than its sender, is dropped before
        //the node sees it, so nothing is persisted and nothing is sent to it.
        if(!node.Members.Contains(from)
            || (envelope.VoteRequest is { } named && !named.CandidateId.Equals(from))
            || (envelope.AppendRequest is { } claimed && !claimed.LeaderId.Equals(from)))
        {
            return;
        }


        if(envelope.VoteRequest is { } voteRequest)
        {
            RequestVoteReply reply = node.HandleRequestVoteForOwner(voteRequest);
            await PersistAsync(persistState, cancellationToken).ConfigureAwait(false);
            await ApplyAsync(applyCommitted, cancellationToken).ConfigureAwait(false);
            await send(from, RaftEnvelope<TCommand>.ForVoteReply(node.Id, reply), cancellationToken).ConfigureAwait(false);

            return;
        }

        if(envelope.VoteReply is { } voteReply)
        {
            bool elected = node.ReceiveVoteForOwner(from, voteReply);
            await PersistAsync(persistState, cancellationToken).ConfigureAwait(false);
            await ApplyAsync(applyCommitted, cancellationToken).ConfigureAwait(false);
            if(elected)
            {
                await SendToEachPeerAsync(send, cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        if(envelope.AppendRequest is { } appendRequest)
        {
            AppendEntriesReply reply = node.HandleAppendEntriesForOwner(appendRequest);
            await PersistAsync(persistState, cancellationToken).ConfigureAwait(false);
            await ApplyAsync(applyCommitted, cancellationToken).ConfigureAwait(false);
            if(reply.IsDivergence)
            {
                await observeDivergence(new RaftDivergence(RaftRole.Follower, from, reply.Term, reply.Refusal), cancellationToken).ConfigureAwait(false);
            }

            await send(from, RaftEnvelope<TCommand>.ForAppendReply(node.Id, reply), cancellationToken).ConfigureAwait(false);

            return;
        }

        if(envelope.AppendReply is { } appendReply)
        {
            AppendReplyEffect effect = node.ReceiveAppendEntriesReplyForOwner(from, appendReply);
            await PersistAsync(persistState, cancellationToken).ConfigureAwait(false);
            await ApplyAsync(applyCommitted, cancellationToken).ConfigureAwait(false);
            if(effect == AppendReplyEffect.Diverged)
            {
                await observeDivergence(new RaftDivergence(RaftRole.Leader, from, appendReply.Term, appendReply.Refusal), cancellationToken).ConfigureAwait(false);
            }

            //One reply causes at most one request, and only a reply that moved something causes one. A retreat
            //lowers the next index, which has a floor, and a refusal at the floor sends nothing. A confirmation
            //sends only the entries above it, and the confirmation of that request covers the log as it stood
            //when the request was built, so another one is due only after a further proposal. The exchange that
            //one heartbeat starts therefore ends whatever the follower answers.
            if(effect is AppendReplyEffect.Retreated or AppendReplyEffect.Confirmed)
            {
                AppendEntriesRequest<TCommand> request = node.CreateAppendEntriesForOwner(from);
                if(effect == AppendReplyEffect.Retreated || !request.Entries.IsEmpty)
                {
                    await send(from, RaftEnvelope<TCommand>.ForAppendRequest(node.Id, request), cancellationToken).ConfigureAwait(false);
                }
            }

            return;
        }

        //SubmitAsync validates the single-payload invariant before enqueue, so a malformed envelope never
        //reaches here; guard anyway so a future caller bypassing SubmitAsync fails closed.
        throw new ArgumentException("A Raft envelope must carry exactly one payload.", nameof(envelope));
    }


    private async ValueTask HandleProposeAsync(
        ProposeItem proposeItem,
        SendRaftEnvelopeDelegate<TCommand> send,
        PersistRaftStateDelegate<TCommand> persistState,
        ApplyCommittedDelegate<TCommand>? applyCommitted,
        CancellationToken cancellationToken)
    {
        if(node.Role != RaftRole.Leader)
        {
            //Fault the proposal alone; the loop must keep running for a non-leader node.
            proposeItem.Source.TrySetException(new InvalidOperationException("Only the leader can propose commands."));

            return;
        }

        LogIndex index = node.ProposeForOwner(proposeItem.Command);
        await PersistAsync(persistState, cancellationToken).ConfigureAwait(false);
        await ApplyAsync(applyCommitted, cancellationToken).ConfigureAwait(false);
        proposeItem.Source.TrySetResult(index);
        await SendToEachPeerAsync(send, cancellationToken).ConfigureAwait(false);
    }


    private ValueTask PersistAsync(PersistRaftStateDelegate<TCommand> persistState, CancellationToken cancellationToken)
    {
        if(EphemeralPersistence.KeepsNothing(persistState))
        {
            return ValueTask.CompletedTask;
        }

        return node.PersistAsync(persistState, cancellationToken);
    }


    private async ValueTask ApplyAsync(ApplyCommittedDelegate<TCommand>? applyCommitted, CancellationToken cancellationToken)
    {
        LogIndex commitIndex = node.CommitIndex;
        while(lastApplied < commitIndex)
        {
            LogIndex next = lastApplied.Next();
            if(applyCommitted is not null)
            {
                await applyCommitted(next, node.Log[next.Position].Command, cancellationToken).ConfigureAwait(false);
            }

            lastApplied = next;
        }
    }


    private async ValueTask BroadcastAsync(RaftEnvelope<TCommand> envelope, SendRaftEnvelopeDelegate<TCommand> send, CancellationToken cancellationToken)
    {
        foreach(ReplicaId peer in node.Members)
        {
            if(peer.Equals(node.Id))
            {
                continue;
            }

            await send(peer, envelope, cancellationToken).ConfigureAwait(false);
        }
    }


    /// <summary>Sends every peer that has not diverged the append its replication progress asks for.</summary>
    /// <param name="send">The outbound transport edge.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes once every request was handed to the transport.</returns>
    private async ValueTask SendToEachPeerAsync(SendRaftEnvelopeDelegate<TCommand> send, CancellationToken cancellationToken)
    {
        foreach(ReplicaId peer in node.Members)
        {
            if(peer.Equals(node.Id) || node.HasDiverged(peer))
            {
                continue;
            }

            AppendEntriesRequest<TCommand> request = node.CreateAppendEntriesForOwner(peer);
            await send(peer, RaftEnvelope<TCommand>.ForAppendRequest(node.Id, request), cancellationToken).ConfigureAwait(false);
        }
    }


    /// <summary>
    /// Ends the run, which every end of an owning call goes through exactly once: releases the claim on the node where
    /// one is held, publishes the status, calls the host's delegate, and completes the proposals still open.
    /// </summary>
    /// <param name="ended">The status the loop ended with.</param>
    /// <param name="holdsClaim">Whether this runner holds the claim on the node.</param>
    /// <param name="inFlight">The proposal being dispatched when the loop ended, or <see langword="null"/> when there is none.</param>
    /// <param name="openMessage">What the fault of an open proposal says, which is used only when the loop ended on a failure.</param>
    /// <param name="observeLoopEnd">The host's delegate, which is <see langword="null"/> only when that is why the start failed.</param>
    /// <param name="cancellationToken">The runner's token.</param>
    /// <returns>The exception the host's delegate threw, or <see langword="null"/> when it returned.</returns>
    private Exception? EndRun(
        LoopStatus ended,
        bool holdsClaim,
        ProposeItem? inFlight,
        string openMessage,
        ObserveLoopEndDelegate? observeLoopEnd,
        CancellationToken cancellationToken)
    {
        //Whoever learns of the end from the status, the delegate or a proposal finds the node free. The release happens
        //exactly once, because a second one could drop the claim of a further runner that has taken the node in between.
        if(holdsClaim)
        {
            node.ReleaseFromRunner();
        }

        Volatile.Write(ref loopStatus, ended);

        Exception? observerFailure = null;
        try
        {
            observeLoopEnd?.Invoke(ended);
        }
        catch(Exception exception)
        {
            observerFailure = exception;
        }

        AbandonPendingProposals(ended, inFlight, openMessage, cancellationToken);

        return observerFailure;
    }


    /// <summary>
    /// Stops accepting work and completes every proposal still open: faulted with one <see cref="LoopEndedException"/>
    /// when the loop ended on a failure, and cancelled under the runner's token otherwise. A drained queue leaves none
    /// open.
    /// </summary>
    /// <param name="ended">The published status the loop ended with.</param>
    /// <param name="inFlight">The proposal being dispatched when the loop ended, or <see langword="null"/> when there is none.</param>
    /// <param name="openMessage">What the fault of an open proposal says.</param>
    /// <param name="cancellationToken">The runner's token.</param>
    private void AbandonPendingProposals(LoopStatus ended, ProposeItem? inFlight, string openMessage, CancellationToken cancellationToken)
    {
        //Completing the writer first makes a later ProposeAsync fail fast with ChannelClosedException, and
        //guarantees the drain below observes every write that succeeded before the completion.
        work.Writer.TryComplete();

        LoopEndedException? fault = ended.State == LoopState.Faulted ? new LoopEndedException(ended, openMessage) : null;
        if(inFlight is not null)
        {
            AbandonProposal(inFlight, fault, cancellationToken);
        }

        while(work.Reader.TryRead(out WorkItem? item))
        {
            if(item is ProposeItem proposeItem)
            {
                AbandonProposal(proposeItem, fault, cancellationToken);
            }
        }
    }


    /// <summary>Completes one proposal the loop's end left open.</summary>
    /// <param name="proposeItem">The proposal.</param>
    /// <param name="fault">The fault of the proposal, or <see langword="null"/> to cancel it.</param>
    /// <param name="cancellationToken">The runner's token, which a cancelled proposal carries.</param>
    private static void AbandonProposal(ProposeItem proposeItem, LoopEndedException? fault, CancellationToken cancellationToken)
    {
        //TrySet* keeps this a no-op for a proposal whose dispatch already set its result or non-leader fault.
        //A cancellation carries the runner token so the cancelled proposal task attributes its cancellation
        //to that token; a loop failure faults it with the wrapping exception instead, where the token is unused.
        if(fault is null)
        {
            proposeItem.Source.TrySetCanceled(cancellationToken);
        }
        else
        {
            proposeItem.Source.TrySetException(fault);
        }
    }


    private abstract record WorkItem;


    private sealed record EnvelopeItem(RaftEnvelope<TCommand> Envelope): WorkItem;


    private sealed record ProposeItem(TCommand Command, TaskCompletionSource<LogIndex> Source): WorkItem;


    private sealed record ElectionItem: WorkItem
    {
        public static ElectionItem Instance { get; } = new();
    }


    private sealed record HeartbeatItem: WorkItem
    {
        public static HeartbeatItem Instance { get; } = new();
    }
}
