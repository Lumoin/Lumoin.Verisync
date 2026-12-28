using System;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Lumoin.Verisync.Core;

/// <summary>
/// Drives one <see cref="QuePaxaVersionedNode{TValue}"/> over a single-consumer work queue, answering
/// every call on its own completion, so a declined instance faults that call alone while the host keeps
/// serving.
/// </summary>
/// <typeparam name="TValue">The application value type.</typeparam>
/// <remarks>
/// <para>
/// All inbound work is enqueued and <see cref="RunAsync"/> is the sole consumer and the only code that
/// touches the node, so the node's one-at-a-time contract holds even though <see cref="RecordAsync"/>,
/// <see cref="LearnAsync"/>, <see cref="MakeDurableAsync"/> and <see cref="ReadCommittedAsync"/> are
/// thread-safe producers callable from any connection. Exactly one runner owns a node and the node
/// enforces it: <see cref="RunAsync"/> claims the node for the life of its loop, a second runner's
/// <see cref="RunAsync"/> over a claimed node throws, and the node's own mutating members throw while
/// the claim is held. <see cref="RunAsync"/> runs once, and a host that must restart after a failed
/// write builds a fresh runner over the same node — the claim is released when the loop ends on any
/// path and before <see cref="RunAsync"/>'s task completes, so the fresh claim succeeds — which is what
/// keeps the durability baseline on the node rather than in the loop.
/// </para>
/// <para>
/// <see cref="RecordAsync"/> is a <see cref="VersionedRecorderEndpointDelegate{TValue}"/> over
/// <see cref="VersionedValue{TValue}"/> and needs no reply sink, because a reply's destination is the
/// call that asked for it, which is also what makes correlation per call as that delegate requires. A
/// host that cannot serve the addressed request faults the call and nothing else, and the fault is the
/// exception <see cref="QuePaxaVersionedNode{TValue}.Handle"/> threw, unwrapped and unwrapped alone: a
/// decline is the host's own act, so the caller receives exactly what the host raised and the runner
/// introduces no type, no reply and no version of its own. A wire host must reduce it to an opaque fault
/// carrying the call's correlation and nothing else, because the exception names the live version only
/// in prose and no protocol field carries it. Which throws are declines is
/// <see cref="QuePaxaVersionedNode{TValue}.Declines"/>'s answer and not this loop's, so a rule the host
/// gains — a chain it refuses, a membership it is outside of — arrives here as a decline rather than as a
/// defect that ends the loop.
/// </para>
/// <para>
/// The reply is handed to its call only after the state it rests on is durable, so a first proposal or
/// a committed record a proposer has read is never unpersisted. A persist failure ends the loop, the
/// reply computed for the call whose write failed is discarded and never delivered on any path,
/// abandonment included, and every call not yet answered is completed before the exception leaves
/// <see cref="RunAsync"/> — faulted with a <see cref="LoopEndedException"/> wrapping the loop
/// failure, because the call did not fail on its own account, or cancelled under the runner's token
/// when that is the cause — since a proposer's attempt budget acts on faults and hangs on silence.
/// </para>
/// <para>
/// A learn is queued beside the requests rather than applied from outside, because the node is not safe
/// for concurrent calls. <see cref="LearnAsync"/>'s result reports adoption in memory — applied, not
/// durable — under <see cref="LearnDurability.InMemory"/>; what such a learn changes becomes durable
/// with the first reply that depends on it, or with <see cref="MakeDurableAsync"/>, which sequences a
/// checkpoint through the same queue. Under <see cref="LearnDurability.Durable"/> the host's state is
/// made durable before the call completes. The one exception is a learn that may have installed a membership,
/// which is one that moves <see cref="QuePaxaVersionedNode{TValue}.ActiveConfiguration"/> or skips a version. It
/// owes a write under either durability, because the record that installs a membership may be the only copy of it
/// inside the membership it installs, and every later learn owes that write too until one completes. A record of
/// another chain faults its own learn and leaves the loop serving, on the rule the request path follows:
/// <see cref="QuePaxaVersionedNode{TValue}.DeclinesLearn"/> is what the filter reads there, as
/// <see cref="QuePaxaVersionedNode{TValue}.Declines"/> is on the request path.
/// </para>
/// <para>
/// A catch-up read goes through <see cref="ReadCommittedAsync"/>, which makes the state durable before
/// it reports the record. A read served beside this queue rather than through it may republish a record
/// the host learned and has not persisted; that was judged safe under crash faults — the record was
/// decided by a quorum, and losing the learn costs availability, never safety — but a peer that adopts
/// the republished record moves to the next version on it, so the sequenced read persists first and the
/// gate makes that free whenever the host owes no write.
/// </para>
/// <para>
/// A call cancelled by its own token completes cancelled even though its queued work still runs,
/// because an endpoint that ignored its token would block a cancelled proposal indefinitely.
/// Continuations are asynchronous, so a resumed proposer's next send cannot re-enter this queue on the
/// loop's own thread.
/// </para>
/// </remarks>
public sealed class QuePaxaVersionedRunner<TValue>
{
    private readonly Channel<WorkItem> work = Channel.CreateUnbounded<WorkItem>(new UnboundedChannelOptions
    {
        SingleReader = true
    });

    private int started;

    /// <summary>
    /// What <see cref="LoopStatus"/> reports. The call that owns the run is its only writer, and the reference is
    /// written and read as a whole, so no reader sees a state without its failure.
    /// </summary>
    private LoopStatus loopStatus = LoopStatus.NotStarted;


    /// <summary>
    /// Initializes a runner over <paramref name="node"/>.
    /// </summary>
    /// <param name="node">The host this runner drives. Exactly one runner owns a node at a time, which <see cref="RunAsync"/> claims and the node enforces.</param>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="node"/> is <see langword="null"/>.</exception>
    public QuePaxaVersionedRunner(QuePaxaVersionedNode<TValue> node)
    {
        ArgumentNullException.ThrowIfNull(node);

        Node = node;
    }


    /// <summary>
    /// The host this runner drives. Its documented off-loop reads —
    /// <see cref="QuePaxaVersionedNode{TValue}.Committed"/>, <see cref="QuePaxaVersionedNode{TValue}.LiveVersion"/>,
    /// <see cref="QuePaxaVersionedNode{TValue}.Serves"/>, <see cref="QuePaxaVersionedNode{TValue}.Instance"/>,
    /// <see cref="QuePaxaVersionedNode{TValue}.Recorder"/>, and the immutable
    /// <see cref="QuePaxaVersionedNode{TValue}.Genesis"/> and <see cref="QuePaxaVersionedNode{TValue}.Self"/> —
    /// stay open beside the running loop, which is what a wire host serves an operations endpoint from
    /// without keeping a second reference to the node. Every mutating member throws under the loop's
    /// ownership claim, so the export widens what a host can read and nothing it can interleave.
    /// </summary>
    public QuePaxaVersionedNode<TValue> Node { get; }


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
    /// Queues a record request and completes with its reply once the loop has served it and the state
    /// the reply rests on is durable.
    /// </summary>
    /// <param name="request">The request to serve.</param>
    /// <param name="cancellationToken">The caller's token; the returned task completes when it signals, though the queued work still runs.</param>
    /// <returns>The reply, after the state it rests on is durable.</returns>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="request"/> is <see langword="null"/>.</exception>
    /// <exception cref="ChannelClosedException">
    /// Thrown through the returned task when the queue is closed: by <see cref="Complete"/>, or by the end of the loop
    /// once the <see cref="ObserveLoopEndDelegate"/> has returned or thrown. Until then a call is accepted, and one made
    /// while that delegate runs ends as the other open calls do, as <see cref="RunAsync"/> describes.
    /// </exception>
    /// <remarks>
    /// This method is a <see cref="VersionedRecorderEndpointDelegate{TValue}"/> over
    /// <see cref="VersionedValue{TValue}"/>: assign it where that delegate is expected. A declined
    /// instance faults the returned task with the exception the host threw; the queued work of a
    /// cancelled call is left to run, because recording it twice is the identity.
    /// </remarks>
    public ValueTask<VersionedRecordReply<VersionedValue<TValue>>> RecordAsync(VersionedRecordRequest<VersionedValue<TValue>> request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var source = new TaskCompletionSource<VersionedRecordReply<VersionedValue<TValue>>>(TaskCreationOptions.RunContinuationsAsynchronously);
        ValueTask write = work.Writer.WriteAsync(new RecordItem(request, source), cancellationToken);
        if(write.IsCompletedSuccessfully)
        {
            return new ValueTask<VersionedRecordReply<VersionedValue<TValue>>>(source.Task.WaitAsync(cancellationToken));
        }

        return AwaitEnqueued(write, source.Task, cancellationToken);
    }


    /// <summary>
    /// Queues a committed record for adoption and completes with whether it advanced the host.
    /// </summary>
    /// <param name="committed">A decided record.</param>
    /// <param name="durability">How far the learn must get before this call completes.</param>
    /// <param name="cancellationToken">The caller's token; the returned task completes when it signals, though the queued work still runs.</param>
    /// <returns><see langword="true"/> when the record advanced the host in memory.</returns>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="committed"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Thrown if <paramref name="durability"/> is not a defined <see cref="LearnDurability"/>.</exception>
    /// <exception cref="ArgumentException">Thrown through the returned task when the record names a chain other than the host's, which faults this call alone.</exception>
    /// <exception cref="ChannelClosedException">
    /// Thrown through the returned task when the queue is closed: by <see cref="Complete"/>, or by the end of the loop
    /// once the <see cref="ObserveLoopEndDelegate"/> has returned or thrown. Until then a call is accepted, and one made
    /// while that delegate runs ends as the other open calls do, as <see cref="RunAsync"/> describes.
    /// </exception>
    /// <remarks>
    /// <para>
    /// This method is a <see cref="ReceiveCommittedRecordDelegate{TValue}"/> by method-group conversion:
    /// assign it where that delegate is expected, which is the receiving end a
    /// <see cref="PublishCommittedRecordDelegate{TValue}"/> implementation delivers into.
    /// </para>
    /// <para>
    /// Under <see cref="LearnDurability.InMemory"/> what the learn changes becomes durable with the first
    /// reply that depends on it or with <see cref="MakeDurableAsync"/>, which stays the caller-driven
    /// checkpoint. Under <see cref="LearnDurability.Durable"/> the host's state is made durable through
    /// the same gate before this call completes, so a failed write faults the learn rather than reporting
    /// an adoption a crash could lose, and a non-advancing learn still runs the gate because the caller
    /// asked for a checkpoint and the gate turns it into no write whenever nothing is owed.
    /// </para>
    /// <para>
    /// A learn that moves <see cref="QuePaxaVersionedNode{TValue}.ActiveConfiguration"/>, or whose version is not
    /// the one directly after the held record's, is made durable under either durability, and that asymmetry is
    /// deliberate. A host that holds no record takes the first version directly and any later one as a skip. A
    /// skip counts because a version the host never saw can have changed the membership and the learned one
    /// changed it back, so the learned record can be an installing one although the two memberships are equal.
    /// Eager persistence per disseminated record is the demotion the durability knob exists to avoid, while the
    /// record that installs a membership may be the only copy of it inside the membership it installs, so a host
    /// that adopted it in memory and crashed would lose that copy. The write is owed from that learn until a
    /// durable write completes. When it fails, a retry and every later learn owe it, whether or not they
    /// advance the host or move the membership again. A learn of the next version that moves no membership, on a
    /// host that owes no such write, costs none, and a loop that keeps nothing still keeps the whole gate vacuous.
    /// </para>
    /// <para>
    /// The result reports adoption in memory whichever durability was asked for. After a
    /// <see cref="LearnDurability.Durable"/> call that completed the state IS durable, and after one that
    /// faulted nothing is promised, so there is nothing a second flag could say.
    /// </para>
    /// <para>
    /// A <see cref="LearnDurability.Durable"/> learn faulted by a failed write stands adopted in memory
    /// when it advanced the host, because the record is installed before the write is attempted.
    /// <see cref="QuePaxaVersionedNode{TValue}.Committed"/> then answers the learned record while the store
    /// holds the earlier one. The write stays owed on the node, and a fresh runner over it makes that write
    /// at its first gate, as <see cref="RunAsync"/> describes.
    /// </para>
    /// <para>
    /// A record of another chain faults this call with the host's own refusal and leaves the loop serving,
    /// exactly as a declined request does at <see cref="RecordAsync"/>. The refusal is a fault rather than a
    /// value the result carries, because the result reports adoption and a caller told <see langword="false"/>
    /// would read a wiring defect as the ordinary record that did not advance, while the two ask for opposite
    /// acts: one is a record already held and the other is a publisher to rewire.
    /// </para>
    /// <para>
    /// A <see cref="LearnDurability.Durable"/> learn to <see cref="RegisterVersion.MaxValue"/> fires the
    /// gate on a host that serves no version and ends the loop through the snapshot's documented throw,
    /// with the learn faulted. That is the same terminal-by-design contract
    /// <see cref="MakeDurableAsync"/> carries, reached one call earlier: such a host declines every call
    /// without a write, and a deployment retires a spent key.
    /// </para>
    /// <para>
    /// A runner running on <see cref="EphemeralPersistence.VersionedNode{TValue}"/> completes either
    /// durability successfully with nothing written, as every other producer does there.
    /// </para>
    /// </remarks>
    public ValueTask<bool> LearnAsync(VersionedValue<TValue> committed, LearnDurability durability, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(committed);
        if(durability is not (LearnDurability.InMemory or LearnDurability.Durable))
        {
            throw new ArgumentOutOfRangeException(nameof(durability), durability, "A learn is either applied in memory or made durable before it completes, and no other durability is defined. An undefined value taking the in-memory arm would silently lose the crash safety a caller asked for.");
        }

        var source = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        ValueTask write = work.Writer.WriteAsync(new LearnItem(committed, durability, source), cancellationToken);
        if(write.IsCompletedSuccessfully)
        {
            return new ValueTask<bool>(source.Task.WaitAsync(cancellationToken));
        }

        return AwaitEnqueued(write, source.Task, cancellationToken);
    }


    /// <summary>
    /// Queues a catch-up read and completes with the host's committed record once that record is durable.
    /// </summary>
    /// <param name="cancellationToken">The caller's token; the returned task completes when it signals, though the queued work still runs.</param>
    /// <returns>The committed record the host has learned, or <see langword="null"/> when it has learned none.</returns>
    /// <exception cref="ChannelClosedException">
    /// Thrown through the returned task when the queue is closed: by <see cref="Complete"/>, or by the end of the loop
    /// once the <see cref="ObserveLoopEndDelegate"/> has returned or thrown. Until then a call is accepted, and one made
    /// while that delegate runs ends as the other open calls do, as <see cref="RunAsync"/> describes.
    /// </exception>
    /// <remarks>
    /// <para>
    /// This method is a <see cref="ReadCommittedRecordDelegate{TValue}"/>: assign it where that delegate
    /// is expected, as <see cref="QuePaxaVersionedRegister{TValue}"/> does for its catch-up. It carries no
    /// durability knob deliberately, both because the knob would break that conversion and because a
    /// republish is not permitted to be unpersisted: a replica adopts what a host reports and moves to the
    /// next version on it, so a record republished before it was written is one a crash loses while a peer
    /// has already built on it.
    /// </para>
    /// <para>
    /// The record is read after the gate has returned, so what leaves is a value the store holds. The
    /// write costs nothing whenever the host owes none, which is every host that has answered a request
    /// since its last learn; a host that owes one owes it because it learned and has not replied since, or
    /// because a write failed, which are the states where republishing is the hazard.
    /// </para>
    /// <para>
    /// A sequenced <see cref="ObserveCommittedVersionDelegate"/> is built from this rather than from a
    /// second unsequenced reader:
    /// <c>async token =&gt; (await runner.ReadCommittedAsync(token).ConfigureAwait(false))?.Version ?? RegisterVersion.Unwritten</c>.
    /// </para>
    /// <para>
    /// A read on a host that learned its way to <see cref="RegisterVersion.MaxValue"/> without an
    /// intervening write ends the loop through the snapshot's documented throw, with the read faulted,
    /// which is the same terminal-by-design contract <see cref="MakeDurableAsync"/> carries.
    /// </para>
    /// </remarks>
    public ValueTask<VersionedValue<TValue>?> ReadCommittedAsync(CancellationToken cancellationToken = default)
    {
        var source = new TaskCompletionSource<VersionedValue<TValue>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        ValueTask write = work.Writer.WriteAsync(new ReadItem(source), cancellationToken);
        if(write.IsCompletedSuccessfully)
        {
            return new ValueTask<VersionedValue<TValue>?>(source.Task.WaitAsync(cancellationToken));
        }

        return AwaitEnqueued(write, source.Task, cancellationToken);
    }


    /// <summary>
    /// Queues a durability checkpoint and completes once the host's state is durable.
    /// </summary>
    /// <param name="cancellationToken">The caller's token; the returned task completes when it signals, though the queued work still runs.</param>
    /// <returns>A task that completes once the state is durable, or successfully with nothing written when the loop runs on <see cref="EphemeralPersistence.VersionedNode{TValue}"/>.</returns>
    /// <exception cref="ChannelClosedException">
    /// Thrown through the returned task when the queue is closed: by <see cref="Complete"/>, or by the end of the loop
    /// once the <see cref="ObserveLoopEndDelegate"/> has returned or thrown. Until then a call is accepted, and one made
    /// while that delegate runs ends as the other open calls do, as <see cref="RunAsync"/> describes.
    /// </exception>
    /// <remarks>
    /// This is one of the four paths on which the committed arm of the durability gate fires alone,
    /// beside a <see cref="LearnDurability.Durable"/> learn, a learn that moves
    /// <see cref="QuePaxaVersionedNode{TValue}.ActiveConfiguration"/>, skips a version or finds the write of an
    /// earlier such learn still owed, and
    /// <see cref="ReadCommittedAsync"/>: a
    /// learned record that advanced no recorder — the shared leaderless singleton across a
    /// learn — becomes durable through one of the four or with the next dependent reply, whichever
    /// comes first. None of the four is a reply path, and a dependent reply that finds the write owed carries it itself. A checkpoint on a
    /// host that learned its way to <see cref="RegisterVersion.MaxValue"/> without an intervening write
    /// ends the loop through the snapshot's documented throw, which is terminal by design: such a host
    /// declines every call without a write, and a deployment retires a spent key. While a runner owns the
    /// node, <see cref="QuePaxaVersionedNode{TValue}.MakeDurableAsync"/> refuses a direct call; this
    /// method is the checkpoint there.
    /// </remarks>
    public ValueTask MakeDurableAsync(CancellationToken cancellationToken = default)
    {
        var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ValueTask write = work.Writer.WriteAsync(new DurableItem(source), cancellationToken);
        if(write.IsCompletedSuccessfully)
        {
            return new ValueTask(source.Task.WaitAsync(cancellationToken));
        }

        return AwaitEnqueuedPlain(write, source.Task, cancellationToken);
    }


    /// <summary>
    /// Stops accepting work; the loop drains what was already queued and returns.
    /// </summary>
    /// <remarks>
    /// A producer that runs after this faults fast with <see cref="ChannelClosedException"/> instead of
    /// hanging on a loop that will never dispatch it. A loop that ends without this call closes the queue itself, once
    /// the <see cref="ObserveLoopEndDelegate"/> has returned or thrown, and accepts calls until then.
    /// </remarks>
    public void Complete()
    {
        _ = work.Writer.TryComplete();
    }


    /// <summary>
    /// Dispatches queued work against the node, one item at a time, until the queue is completed or the
    /// token is signalled.
    /// </summary>
    /// <param name="persistNode">
    /// The durability hook. The node's state is made durable through it before any reply that rests on that
    /// state is handed to its call, through the gate on
    /// <see cref="QuePaxaVersionedNode{TValue}.MakeDurableAsync"/>. Given the instance
    /// <see cref="EphemeralPersistence.VersionedNode{TValue}"/> returns, the gate never runs: replies leave
    /// with no write, checkpoints complete successfully, no snapshot is taken, nothing is recorded as durable
    /// and nothing survives a restart. Any other delegate, one that does nothing included, is invoked as a
    /// durable store.
    /// </param>
    /// <param name="observeLoopEnd">
    /// The hook told once how the loop ended, after the claim on the node is released and before the end completes any
    /// open call; see <see cref="ObserveLoopEndDelegate"/>.
    /// </param>
    /// <param name="cancellationToken">The runner's token; signalling it ends the loop and cancels every unanswered call under it.</param>
    /// <returns>A task that completes when the queue is drained after <see cref="Complete"/>.</returns>
    /// <exception cref="ArgumentNullException">
    /// Thrown if <paramref name="persistNode"/> or <paramref name="observeLoopEnd"/> is <see langword="null"/>. A call
    /// that would have owned the run leaves the node unclaimed, stops accepting work and faults every queued call with
    /// a <see cref="LoopEndedException"/> whose inner exception is the one thrown here.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// Thrown when called a second time — a restart after a failure takes a fresh runner over the same node — and
    /// when another runner already owns the node. In the second case this runner stops accepting work, and every
    /// call queued on it faults with a <see cref="LoopEndedException"/> whose inner exception is the one
    /// thrown here, while the owning runner keeps its claim.
    /// </exception>
    /// <exception cref="AggregateException">
    /// Thrown when <paramref name="observeLoopEnd"/> throws after an end other than a drained queue. The first inner
    /// exception is the one that ended the loop or refused its start and the second is the delegate's. After a drained
    /// queue the delegate's exception propagates by itself.
    /// </exception>
    /// <exception cref="OperationCanceledException">Thrown when <paramref name="cancellationToken"/> ends the loop and <paramref name="observeLoopEnd"/> returns.</exception>
    /// <remarks>
    /// <para>
    /// A throwing persist delegate ends the loop: the call whose write failed is faulted and its
    /// computed reply discarded, every queued call is faulted too, both with a <see cref="LoopEndedException"/> that
    /// carries the ended status and the loop failure as inner exception,
    /// the writer is completed so later producers fail fast, and the exception then propagates out —
    /// the fail-closed posture the sibling loops share, since a host whose durable store is gone cannot
    /// keep promising state it may lose.
    /// </para>
    /// <para>
    /// How the loop ended decides what <see cref="LoopStatus"/> reads, what awaiting the returned task throws and how the
    /// calls still open are completed. When <paramref name="observeLoopEnd"/> returns, or is itself the missing delegate:
    /// </para>
    /// <list type="bullet">
    /// <item><description>
    /// The queue drained after <see cref="Complete"/>: the task completes, and the status is
    /// <see cref="LoopState.Completed"/> with no failure.
    /// </description></item>
    /// <item><description>
    /// The runner's token ended the loop: awaiting throws the <see cref="OperationCanceledException"/> the loop caught and
    /// the task ends cancelled. The status is <see cref="LoopState.Cancelled"/> with no failure, and the open calls are
    /// cancelled under that token.
    /// </description></item>
    /// <item><description>
    /// Anything else ended the loop or refused its start: awaiting throws that very exception, the status is
    /// <see cref="LoopState.Faulted"/> with it, and the open calls fault with a <see cref="LoopEndedException"/>, whether
    /// or not the runner's token is signalled by then. The task faults, except that it ends cancelled when the persist
    /// delegate threw an <see cref="OperationCanceledException"/> of its own while the runner's token was not signalled.
    /// </description></item>
    /// </list>
    /// <para>
    /// When <paramref name="observeLoopEnd"/> throws, the status stands and the open calls are completed as if it had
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
    /// <para>
    /// The queue stays open while <paramref name="observeLoopEnd"/> runs, unless <see cref="Complete"/> has closed it. A
    /// call made then is accepted and is completed with the other open calls, and a call made after those were completed
    /// faults with <see cref="ChannelClosedException"/>.
    /// </para>
    /// <para>
    /// The call that owns the run calls <paramref name="observeLoopEnd"/> exactly once on every end, a start that fails
    /// over a null <paramref name="persistNode"/> or a refused claim included, with the instance
    /// <see cref="LoopStatus"/> then reads. A call that does not own the run never calls it. It runs on the thread that
    /// ends the loop, should return promptly and may start a fresh runner over the node. It must not wait for an open call
    /// of this runner or for the returned task, because both complete only after it has returned.
    /// </para>
    /// <para>
    /// After a failed write the node holds in memory what the store does not, and the node's open reads
    /// answer from memory. A host restarts by building a fresh runner over the same node and running its
    /// loop. The owed write is made at the first gate that runs there — a request, a
    /// <see cref="LearnDurability.Durable"/> learn, any learn while the write of an installing one is owed,
    /// <see cref="MakeDurableAsync"/> or <see cref="ReadCommittedAsync"/> — and starting the loop is not a gate, so a host that wants its
    /// state durable before it serves awaits <see cref="MakeDurableAsync"/> first.
    /// </para>
    /// <para>
    /// The once-only guard precedes the claim, so a second call on this runner faults before it can
    /// touch a claim the first call holds and can neither steal nor drop it. However the loop ends, the claim
    /// is released first, <see cref="LoopStatus"/> then reports the end, <paramref name="observeLoopEnd"/> is called
    /// third, every call not yet answered is completed fourth, and this task completes last, which is what lets a fresh
    /// runner over the same node claim it as soon as any of them shows the end.
    /// </para>
    /// </remarks>
    public async Task RunAsync(PersistVersionedNodeDelegate<TValue> persistNode, ObserveLoopEndDelegate observeLoopEnd, CancellationToken cancellationToken = default)
    {
        if(persistNode is null || observeLoopEnd is null)
        {
            //A runner started without a delegate never dispatches, so its queued calls are completed here
            //rather than left waiting. A call that would not have owned the run leaves a running loop's queue.
            ArgumentNullException validation = new(persistNode is null ? nameof(persistNode) : nameof(observeLoopEnd));
            if(Interlocked.Exchange(ref started, 1) == 0
                && EndRun(LoopStatus.Faulted(validation), holdsClaim: false, null, observeLoopEnd, cancellationToken) is { } observerFailure)
            {
                throw new AggregateException(validation, observerFailure);
            }

            throw validation;
        }

        if(Interlocked.Exchange(ref started, 1) != 0)
        {
            throw new InvalidOperationException("The loop runs once per runner; a restart after a failure takes a fresh runner over the same node.");
        }

        try
        {
            Node.ClaimForRunner();
        }
        catch(InvalidOperationException refused)
        {
            //This runner never held the claim, so it completes its own queue and releases nothing.
            if(EndRun(LoopStatus.Faulted(refused), holdsClaim: false, null, observeLoopEnd, cancellationToken) is { } observerFailure)
            {
                throw new AggregateException(refused, observerFailure);
            }

            throw;
        }

        Volatile.Write(ref loopStatus, LoopStatus.Running);

        WorkItem? inFlight = null;
        try
        {
            await foreach(WorkItem item in work.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                inFlight = item;
                await DispatchAsync(item, persistNode, cancellationToken).ConfigureAwait(false);
                inFlight = null;
            }
        }
        catch(OperationCanceledException cancelled) when(cancellationToken.IsCancellationRequested)
        {
            if(EndRun(LoopStatus.Cancelled, holdsClaim: true, inFlight, observeLoopEnd, cancellationToken) is { } observerFailure)
            {
                throw new AggregateException(cancelled, observerFailure);
            }

            throw;
        }
        catch(Exception exception)
        {
            if(EndRun(LoopStatus.Faulted(exception), holdsClaim: true, inFlight, observeLoopEnd, cancellationToken) is { } observerFailure)
            {
                throw new AggregateException(exception, observerFailure);
            }

            throw;
        }

        if(EndRun(LoopStatus.Completed, holdsClaim: true, null, observeLoopEnd, cancellationToken) is { } failure)
        {
            ExceptionDispatchInfo.Throw(failure);
        }
    }


    /// <summary>
    /// Ends the run, which every end of an owning call goes through exactly once: releases the claim on the node where
    /// one is held, publishes the status, calls the host's delegate, and completes the calls still open.
    /// </summary>
    /// <param name="ended">The status the loop ended with.</param>
    /// <param name="holdsClaim">Whether this runner holds the claim on the node.</param>
    /// <param name="inFlight">The item being dispatched when the loop ended, or <see langword="null"/> when there is none.</param>
    /// <param name="observeLoopEnd">The host's delegate, which is <see langword="null"/> only when that is why the start failed.</param>
    /// <param name="cancellationToken">The runner's token.</param>
    /// <returns>The exception the host's delegate threw, or <see langword="null"/> when it returned.</returns>
    private Exception? EndRun(LoopStatus ended, bool holdsClaim, WorkItem? inFlight, ObserveLoopEndDelegate? observeLoopEnd, CancellationToken cancellationToken)
    {
        //Whoever learns of the end from the status, the delegate or a call finds the node free. The release happens
        //exactly once, because a second one could drop the claim of a fresh runner that has taken the node in between.
        if(holdsClaim)
        {
            Node.ReleaseFromRunner();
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

        Abandon(ended, inFlight, cancellationToken);

        return observerFailure;
    }


    private async ValueTask DispatchAsync(WorkItem item, PersistVersionedNodeDelegate<TValue> persistNode, CancellationToken cancellationToken)
    {
        bool writes = !EphemeralPersistence.KeepsNothing(persistNode);
        switch(item)
        {
            case RecordItem record:
                VersionedRecordReply<VersionedValue<TValue>> reply;
                try
                {
                    reply = Node.HandleForOwner(record.Request);
                }
                catch(Exception refusal) when(Node.Declines(record.Request))
                {
                    //Every documented refusal precedes any mutation on the host, so the loop keeps serving;
                    //a throw at a request the host does serve is a defect and ends the loop instead. The
                    //filter reads the host's own classifier rather than a version test of its own, so a
                    //membership or chain refusal is a decline here and not a defect.
                    _ = record.Source.TrySetException(refusal);

                    return;
                }

                if(writes)
                {
                    await Node.MakeDurableForOwnerAsync(persistNode, cancellationToken).ConfigureAwait(false);
                }

                _ = record.Source.TrySetResult(reply);
                break;
            case LearnItem learn:
                //The adoption is computed before the write and handed over after it, so a failed write
                //leaves the loop without ever reporting an adoption the crash would lose.
                bool advanced;
                try
                {
                    advanced = Node.LearnForOwner(learn.Committed);
                }
                catch(Exception refusal) when(Node.DeclinesLearn(learn.Committed))
                {
                    //A record of another chain is a defect at the publisher that pushed it and not a failure
                    //of this host, and the refusal precedes any mutation, so it faults its own call and the
                    //loop keeps serving. The filter reads the host's own classifier, as the record arm's
                    //does, so the refusal reaches the caller as a fault while a record that merely did not
                    //advance still reports false.
                    _ = learn.Source.TrySetException(refusal);

                    return;
                }

                //A learn that may have installed a membership is checkpointed under either durability, because the
                //record carrying that membership may be the only copy of it inside the membership it
                //installs, and a host that lost it would come back serving an instance under the membership
                //the change replaced. The host keeps the debt until a write completes, so a retry after a
                //failed write still owes the write even though the retried record advances nothing, and a
                //learn of the next version under the same membership writes nothing on a host that owes none.
                if(writes && (learn.Durability == LearnDurability.Durable || Node.OwesLearnWrite))
                {
                    await Node.MakeDurableForOwnerAsync(persistNode, cancellationToken).ConfigureAwait(false);
                }

                _ = learn.Source.TrySetResult(advanced);
                break;
            case DurableItem durable:
                if(writes)
                {
                    await Node.MakeDurableForOwnerAsync(persistNode, cancellationToken).ConfigureAwait(false);
                }

                _ = durable.Source.TrySetResult();
                break;
            case ReadItem read:
                if(writes)
                {
                    await Node.MakeDurableForOwnerAsync(persistNode, cancellationToken).ConfigureAwait(false);
                }

                _ = read.Source.TrySetResult(Node.Committed);
                break;
        }
    }


    /// <summary>
    /// Stops accepting work and completes every call still open: faulted with one <see cref="LoopEndedException"/> when
    /// the loop ended on a failure, and cancelled under the runner's token otherwise. A drained queue leaves none open.
    /// </summary>
    /// <param name="ended">The published status the loop ended with.</param>
    /// <param name="inFlight">The item being dispatched when the loop ended, or <see langword="null"/> when there is none.</param>
    /// <param name="cancellationToken">The runner's token.</param>
    private void Abandon(LoopStatus ended, WorkItem? inFlight, CancellationToken cancellationToken)
    {
        //Completing the writer first makes a later producer fail fast with ChannelClosedException, and
        //lets the drain below observe every write that had already succeeded.
        _ = work.Writer.TryComplete();

        LoopEndedException? fault = ended.State == LoopState.Faulted
            ? new LoopEndedException(ended, "The runner loop ended before the call completed; the inner exception is the loop failure.")
            : null;

        if(inFlight is not null)
        {
            CompleteAbandoned(inFlight, fault, cancellationToken);
        }

        while(work.Reader.TryRead(out WorkItem? item))
        {
            CompleteAbandoned(item, fault, cancellationToken);
        }
    }


    /// <summary>
    /// Completes one call the loop's end left open. A call its dispatch already answered or already faulted with its
    /// decline is left as it is, so a declined call keeps its decline through a later loop end.
    /// </summary>
    /// <param name="item">The queued item of the call.</param>
    /// <param name="fault">The fault of the call, or <see langword="null"/> to cancel it.</param>
    /// <param name="cancellationToken">The runner's token, which a cancelled call carries.</param>
    private static void CompleteAbandoned(WorkItem item, LoopEndedException? fault, CancellationToken cancellationToken)
    {
        switch(item)
        {
            case RecordItem record when fault is null:
                _ = record.Source.TrySetCanceled(cancellationToken);
                break;
            case RecordItem record:
                _ = record.Source.TrySetException(fault);
                break;
            case LearnItem learn when fault is null:
                _ = learn.Source.TrySetCanceled(cancellationToken);
                break;
            case LearnItem learn:
                _ = learn.Source.TrySetException(fault);
                break;
            case DurableItem durable when fault is null:
                _ = durable.Source.TrySetCanceled(cancellationToken);
                break;
            case DurableItem durable:
                _ = durable.Source.TrySetException(fault);
                break;
            case ReadItem read when fault is null:
                _ = read.Source.TrySetCanceled(cancellationToken);
                break;
            case ReadItem read:
                _ = read.Source.TrySetException(fault);
                break;
        }
    }


    private static async ValueTask<TResult> AwaitEnqueued<TResult>(ValueTask write, Task<TResult> completion, CancellationToken cancellationToken)
    {
        await write.ConfigureAwait(false);

        return await completion.WaitAsync(cancellationToken).ConfigureAwait(false);
    }


    private static async ValueTask AwaitEnqueuedPlain(ValueTask write, Task completion, CancellationToken cancellationToken)
    {
        await write.ConfigureAwait(false);
        await completion.WaitAsync(cancellationToken).ConfigureAwait(false);
    }


    private abstract record WorkItem;

    private sealed record RecordItem(VersionedRecordRequest<VersionedValue<TValue>> Request, TaskCompletionSource<VersionedRecordReply<VersionedValue<TValue>>> Source): WorkItem;

    private sealed record LearnItem(VersionedValue<TValue> Committed, LearnDurability Durability, TaskCompletionSource<bool> Source): WorkItem;

    private sealed record DurableItem(TaskCompletionSource Source): WorkItem;

    private sealed record ReadItem(TaskCompletionSource<VersionedValue<TValue>?> Source): WorkItem;
}
