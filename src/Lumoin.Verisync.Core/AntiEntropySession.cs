using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Lumoin.Verisync.Core;

/// <summary>
/// Drives one point-to-point reconciliation session over a message-driven loop, the host-side runner for a
/// single set-reconciliation exchange. All inbound work -- a peer envelope through <see cref="SubmitAsync"/> or
/// <see cref="SubmitAndWaitAsync"/>, or a host batch trigger through <see cref="TriggerBatchAsync"/> -- is
/// enqueued onto an unbounded single-reader channel; <see cref="RunAsync"/> is the sole consumer and the only code
/// that touches the encoder, the decoder, and the state machine.
/// </summary>
/// <typeparam name="TElement">The application element type the items identify and the elements messages carry.</typeparam>
/// <remarks>
/// <para>
/// A host runs a session when it finds itself out of step with a peer -- a replica whose
/// <see cref="GossipDigest.IsBehind"/> or <see cref="GossipDigest.IsAheadOf"/> against a peer holds reconciles
/// against it. That selection of peer and roles is host-side gossip policy, above this runner; the runner adds
/// no timers and draws no entropy, so a responder streams symbols only when the host calls
/// <see cref="TriggerBatchAsync"/>, which also says how many.
/// </para>
/// <para>
/// A session pins ONE set version: the constructor either seeds the encoder from the projected item snapshot
/// or binds an enumeration of one pinned snapshot, and builds the decoder (initiator) once, so a stream prefix
/// covers a single set version. A host may restrict the projected snapshot -- for example to above-frontier state,
/// to keep the difference small -- but the restriction boundary must be one below which the two replicas'
/// restricted states are KNOWN identical, for example a previously certified convergence point, not merely
/// event-stable, because observed-remove knowledge is not a dotted event and does not travel with clock stability.
/// </para>
/// <para>
/// A session is add-only by default -- a difference of present elements converges -- and becomes remove-aware
/// when constructed with a local causal context. A remove-aware session exchanges each side's context once,
/// right after the offer, and propagates observed removes as drops, so a tombstone never resurrects; an
/// add-only session sends and accepts no context.
/// </para>
/// <para>
/// After the done signal the exchange moves in one direction at a time and one part at a time: the initiator's
/// fetch, the responder's answer to it, then the initiator's push. Each part is one frame of at most
/// <see cref="MaxTransferPartEntries"/> entries, and the receiver asks for the next with a continue frame, so
/// neither side holds more than one part of the other's transfer in flight and a transfer of any size fits the
/// channel.
/// </para>
/// <para>
/// In a remove-aware session the entries of an answer and of a push ascend by dot: the replica's bytes, unsigned,
/// and then the counter. The receiver folds with each part exactly the context that part accounts for, which is the
/// peer's counter for every replica below the part's last entry, that entry's own counter for its replica, and
/// nothing for a replica above. The peer's whole context is folded once, when this side's incoming transfer is
/// whole. An exchange that ends between two parts therefore keeps what it applied and covers no dot of an entry
/// that never arrived: a context that did would make the next session classify that entry as observed and removed,
/// a permanent false drop. Because every outbound send happens inside the single consumer loop, the session's
/// writes to the transport are serialized BY CONSTRUCTION -- two tasks cannot tear a frame on one shared writer.
/// </para>
/// <para>
/// In both modes the initiator's last send is a completion frame counting its transfers, and the responder
/// answers it. The initiator converges only on the landed answer. A responder's host may refuse what it is
/// handed by throwing <see cref="ReconciliationRefusedException"/> from an apply or merge hook: the session then
/// tells the initiator at once, hands its host nothing further, and ignores what the initiator sent before the
/// refusal reached it, so both sides end <see cref="AntiEntropySessionState.Refused"/> with the host's words in
/// <see cref="Refusal"/>. A refusal does not undo a part applied before it. An initiator wound down while its
/// completion frame is unanswered ends <see cref="AntiEntropySessionState.Unanswered"/>, and either side wound down
/// between the done signal and that frame ends <see cref="AntiEntropySessionState.Incomplete"/>; neither has
/// converged. The session has no timer, so how long to wait is the host's policy.
/// </para>
/// <para>
/// A session refuses its peer in two more cases, and then throws. A responder whose contract the offer does not
/// match answers with a refusal before it reports <see cref="PeerProtocolViolation.ContractMismatch"/>. Either
/// side that must send a frame its channel cannot carry sends a refusal in its place and reports
/// <see cref="ReconciliationTransferTooLargeException"/>: a causal context is one frame, and a run of symbols and a
/// part of a transfer are halved until they fit, so the channel's maximum frame length bounds the replicas a context
/// can name, the width of one symbol, and the largest single entry, not the size of a difference. A side that receives a
/// refusal ends <see cref="AntiEntropySessionState.Refused"/>; one the refusal does not reach, because the connection failed
/// with it, ends at whatever state its own wind-down gives, and never converged.
/// </para>
/// <para>
/// Two limits hold what one peer can cost: <see cref="MaxAbsorbedSymbols"/> bounds the memory its symbols take, and
/// <see cref="MaxCounterAdvance"/> bounds how far its context moves the local counters. A peer past
/// either faults the session with <see cref="PeerProtocolException"/>. A context that claims the local replica
/// issued more than it did is the host's to detect, because the session is not told which replica it runs for.
/// </para>
/// <para>
/// A remove-aware responder holds every drop against what it served. A drop is legal only for the dots of entries
/// served in this session, and one that names any other dot faults the session with
/// <see cref="PeerProtocolViolation.DropNamesUnservedEntry"/> before any of it is applied, so a peer cannot remove
/// an entry it was not shown. What a responder keeps of a fetch that arrives in parts is bounded by the number of
/// items the session was built with.
/// </para>
/// <para>
/// The work channel has no bound, so backpressure is the host's: a peer that sends faster than the loop consumes
/// grows the queue, and awaiting <see cref="SubmitAsync"/> does not slow the reader down. A host bounds it with
/// <see cref="SubmitAndWaitAsync"/>, whose task ends when the envelope has been handled: a host that awaits each
/// call holds one frame outstanding, and a host that reads on only while fewer than a chosen number of those tasks
/// are unfinished holds at most that number.
/// Once <see cref="RunAsync"/> has ended, whether it returned, faulted, or was cancelled, the session is spent: what
/// was queued is discarded, every wait on it faults, and a later submission faults with
/// <see cref="ChannelClosedException"/>.
/// </para>
/// </remarks>
public sealed class AntiEntropySession<TElement>: IDisposable
{
    private readonly Channel<WorkItem> work = Channel.CreateUnbounded<WorkItem>(new UnboundedChannelOptions
    {
        SingleReader = true
    });

    /// <summary>The incremental encoder of an item-list session, null over an enumeration.</summary>
    private readonly ReconciliationEncoder? encoder;

    /// <summary>The snapshot encoder of an enumeration session, null over an item list.</summary>
    private readonly ReconciliationSnapshotEncoder? snapshotEncoder;
    private readonly ReconciliationDecoder? decoder;

    //Advisory lifecycle phase, written only by the consumer loop and read by hosts. Stored as the int backing
    //of AntiEntropySessionState behind Volatile.Read/Write so a host's cross-thread read is never torn.
    private int stateValue;

    //Whether the session converged through the reconciliation path, as opposed to being wound down. Written
    //only by the consumer loop; a naked int behind Volatile.Read/Write (not a property) because the volatile
    //ref semantics require a field, mirroring stateValue.
    private int convergedValue;

    //The words the exchange was refused with, null while none is recorded. Written only by the consumer loop; a
    //field because the volatile ref semantics require one, mirroring stateValue.
    private string? refusalValue;

    /// <summary>The value of <c>started</c> while no run was started and the session is not disposed.</summary>
    private const int NotStarted = 0;

    /// <summary>The value of <c>started</c> once a run was started.</summary>
    private const int RunStarted = 1;

    /// <summary>The value of <c>started</c> once the session was disposed before any run.</summary>
    private const int DisposedBeforeRun = 2;

    //Guards single entry into RunAsync. The encoder, decoder, and state machine assume exactly one consumer. It leaves
    //NotStarted once, by a compare-exchange, and never changes again.
    private int started;

    /// <summary>One once <see cref="Dispose"/> has been called, and zero before. A field, because it is passed by reference to <see cref="Interlocked"/>.</summary>
    private int disposeRequested;

    /// <summary>One once the run no longer uses anything the session holds, and zero before. A field, because it is passed by reference to <see cref="Interlocked"/>.</summary>
    private int runEnded;

    /// <summary>One once either side has taken on the release of the session's components, and zero before. A field, because it is passed by reference to <see cref="Interlocked"/>.</summary>
    private int releaseClaimed;

    //The peer's causal context, captured once from the inbound context message before any symbol completes the
    //decode; null until captured, and never set in an add-only session. Written and read only by the consumer
    //loop, which serializes every handler, so no synchronization guards it.
    private VectorClock? peerContext;

    //Where the transfers after the done signal stand. Written and read only by the consumer loop.
    private TransferPhase phase;

    //The most entries the next part this side sends may hold. It starts at MaxTransferPartEntries, and a frame the
    //channel reports as too large lowers it for the rest of the exchange. Used only by the consumer loop.
    private int partLimit;

    //The most symbols the next frame of a run may hold. No frame has been refused at the start, so it starts without a
    //bound, and a frame the channel reports as too large lowers it for the rest of the exchange. Used only by the
    //consumer loop.
    private int symbolFrameLimit = int.MaxValue;

    //The buffer of one symbol an initiator folds this side's symbol and the peer's in, rented for the first symbol it
    //absorbs and returned with the session's other components. Used only by the consumer loop until then.
    private IMemoryOwner<byte>? symbolScratch;

    //The items this initiator fetches, and how many of them its fetch parts have named so far. Written and read only
    //by the consumer loop.
    private ImmutableArray<ReadOnlyMemory<byte>> plannedFetch = ImmutableArray<ReadOnlyMemory<byte>>.Empty;
    private int fetchedCount;

    //How many of the planned entries have been sent. Written and read only by the consumer loop.
    private int sentEntryCount;

    //The pooled copy of the fetch a responder is receiving or answering, null at every other time. Written and read
    //only by the consumer loop while a run is active.
    private ReconciliationItemArena? keptFetch;

    //The dot of the last entry received in a remove-aware session, null before the first. A side receives one
    //transfer of entries, so it is that transfer's. Written and read only by the consumer loop.
    private DotState? lastReceivedDot;

    //Whether this responder's own host refused what it was handed, as opposed to the peer refusing or a frame that
    //did not fit. Written and read only by the consumer loop.
    private bool hasRefusedTransfer;

    //The number of transfer envelopes -- carrying an Elements or Drop payload -- this initiator has sent in this
    //session; it stamps the completion frame. Written and read only by the consumer loop, like the state fields,
    //and incremented immediately after each transfer send returns.
    private int initiatorTransferCount;

    //The number of transfer envelopes this responder has received and applied in this session, one per part of the
    //push and one per drop. A completion frame's transfer count must equal it before the peer's whole context is
    //folded -- a cardinality cross-check that catches a lost, truncated, or duplicated transfer. Written and read
    //only by the consumer loop.
    private int responderTransferCount;

    /// <summary>
    /// The keys of the dots a remove-aware responder has served, the only ones a drop may name. Written and read
    /// only by the consumer loop, and empty on every other session.
    /// </summary>
    private HashSet<(ContentAddress Replica, long Counter)> ServedDots { get; } = [];

    /// <summary>The fetched items no answer part has carried yet, viewing <c>plannedFetch</c>; empty on a responder.</summary>
    private HashSet<ContentAddress> OutstandingItems { get; } = [];

    /// <summary>The items the kept fetch names, viewing its pooled copy; empty on an initiator.</summary>
    private HashSet<ContentAddress> KeptItems { get; } = [];

    /// <summary>
    /// The entries this side sends, in the order they travel: an initiator's push, or a responder's answer, whose items
    /// view the kept fetch.
    /// </summary>
    private List<PlannedEntry> PlannedEntries { get; } = [];

    /// <summary>The injected pool a responder's kept fetch is rented from.</summary>
    private MemoryPool<byte> Pool { get; }

    /// <summary>The number of items an item-list session was built over; zero over an enumeration, whose passes count theirs.</summary>
    private int ListedItemCount { get; }


    /// <summary>
    /// Creates a session over <paramref name="items"/>, renting the encoder's and decoder's cell stores from
    /// <paramref name="pool"/> and seeding the encoder from the items.
    /// If construction fails after a component was built, that component is released before the failure propagates.
    /// </summary>
    /// <remarks>
    /// The session copies each item exactly once, into the encoder, and holds no reference to the caller's
    /// memories after construction.
    /// </remarks>
    /// <param name="role">The fixed role this side plays for the session's lifetime.</param>
    /// <param name="contract">The contract both sides must agree on before symbols subtract.</param>
    /// <param name="items">The projected item snapshot this set version reconciles.</param>
    /// <param name="symbolCapacityHint">The number of symbols whose cells the encoder and decoder reserve in advance; at least one. The stores grow past it as needed.</param>
    /// <param name="maxAbsorbedSymbols">The most symbols an initiator absorbs from the peer; at least one. See <see cref="MaxAbsorbedSymbols"/> for how to choose it.</param>
    /// <param name="maxCounterAdvance">The most a peer's counters may advance the local clock in a remove-aware session; at least one. See <see cref="MaxCounterAdvance"/> for how to choose it.</param>
    /// <param name="maxTransferPartEntries">The most entries one part of a transfer this side sends may hold; at least one. See <see cref="MaxTransferPartEntries"/> for how to choose it.</param>
    /// <param name="pool">The pool the session rents from. The session never disposes it.</param>
    /// <param name="localContext">
    /// The local causal context the session exchanges to become remove-aware, typically a dotted projection's
    /// context; <see langword="null"/> for an add-only session, which sends and accepts no context. When non-null
    /// it is reconstructed with <see cref="VectorClock.FromState"/>, so a malformed context fails closed at
    /// construction, as the item snapshot does.
    /// </param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="contract"/>, <paramref name="items"/>, or <paramref name="pool"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="role"/> is not a defined value, or <paramref name="symbolCapacityHint"/>, <paramref name="maxAbsorbedSymbols"/>, <paramref name="maxCounterAdvance"/>, or <paramref name="maxTransferPartEntries"/> is below one.</exception>
    /// <exception cref="ArgumentException">Thrown when an item's length differs from the contract's item width, two items are byte-equal, or <paramref name="localContext"/> is one <see cref="VectorClock.FromState"/> refuses.</exception>
    /// <exception cref="AggregateException">Thrown when construction fails after a component was built and that component's release also fails; both failures are carried.</exception>
    public AntiEntropySession(AntiEntropyRole role, ReconciliationContract contract, IReadOnlyCollection<ReadOnlyMemory<byte>> items, int symbolCapacityHint, int maxAbsorbedSymbols, long maxCounterAdvance, int maxTransferPartEntries, MemoryPool<byte> pool, VectorClockState? localContext = null)
    {
        if(role is not (AntiEntropyRole.Initiator or AntiEntropyRole.Responder))
        {
            throw new ArgumentOutOfRangeException(nameof(role), role, "The role must be a defined value.");
        }

        ArgumentNullException.ThrowIfNull(contract);
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(pool);

        if(symbolCapacityHint < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(symbolCapacityHint), symbolCapacityHint, "The symbol capacity hint must be at least one.");
        }

        if(maxAbsorbedSymbols < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxAbsorbedSymbols), maxAbsorbedSymbols, "The maximum absorbed symbols must be at least one.");
        }

        if(maxCounterAdvance < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxCounterAdvance), maxCounterAdvance, "The maximum counter advance must be at least one.");
        }

        if(maxTransferPartEntries < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxTransferPartEntries), maxTransferPartEntries, "The maximum transfer part entries must be at least one.");
        }

        Role = role;
        Contract = contract;
        MaxAbsorbedSymbols = maxAbsorbedSymbols;
        MaxCounterAdvance = maxCounterAdvance;
        MaxTransferPartEntries = maxTransferPartEntries;
        partLimit = maxTransferPartEntries;
        Pool = pool;

        //A non-null local context makes the session remove-aware; reconstructing it now reuses the clock's own
        //validation so a malformed context fails closed at construction, as the snapshot does.
        LocalContext = localContext is null ? null : VectorClock.FromState(localContext);

        //Reject width mismatches and duplicates before copying each item into the encoder.
        Validate(contract, items);

        ListedItemCount = items.Count;
        encoder = new ReconciliationEncoder(contract, ReconciliationInjectivityEnforcement.None, pool,
            new ReconciliationCapacityHint(items: items.Count, cells: symbolCapacityHint));
        try
        {
            foreach(ReadOnlyMemory<byte> item in items)
            {
                encoder.Add(item.Span);
            }

            decoder = CreateDecoder(symbolCapacityHint, pool);
        }
        catch(Exception exception)
        {
            ReleaseAndThrow(exception);
        }
    }


    /// <summary>
    /// Creates a session over the pinned snapshot that <paramref name="enumerate"/> visits, producing every
    /// run of coded symbols in one pass through a <see cref="ReconciliationSnapshotEncoder"/>, so the session
    /// retains the produced cells alone and never the items.
    /// If construction fails after a component was built, that component is released before the failure propagates.
    /// </summary>
    /// <remarks>
    /// Nothing is enumerated at construction; the first pass runs at a responder's first trigger or an
    /// initiator's first absorbed batch. A responder makes one full pass over the snapshot for each trigger,
    /// whatever the number of frames its symbols take, and an initiator one for each inbound frame of symbols. A
    /// large snapshot wants runs of hundreds or thousands of symbols. The source must visit every item of one
    /// pinned snapshot once each, in an order stable across passes, and remain restartable until the session is
    /// disposed; each item must be exactly the contract's item width. The session makes no duplicate check: an
    /// item visited twice cancels out of the symbols silently. A throwing, wrong-width, or cancelled enumeration
    /// faults the session and propagates out of <see cref="RunAsync"/>.
    /// </remarks>
    /// <param name="role">The fixed role this side plays for the session's lifetime.</param>
    /// <param name="contract">The contract both sides must agree on before symbols subtract.</param>
    /// <param name="enumerate">The enumeration of the pinned snapshot this set version reconciles; see <see cref="EnumerateReconciliationItemsDelegate"/>.</param>
    /// <param name="symbolCapacityHint">The number of symbols whose cells the encoder and decoder reserve in advance; at least one. The stores grow past it as needed.</param>
    /// <param name="maxAbsorbedSymbols">The most symbols an initiator absorbs from the peer; at least one. See <see cref="MaxAbsorbedSymbols"/> for how to choose it.</param>
    /// <param name="maxCounterAdvance">The most a peer's counters may advance the local clock in a remove-aware session; at least one. See <see cref="MaxCounterAdvance"/> for how to choose it.</param>
    /// <param name="maxTransferPartEntries">The most entries one part of a transfer this side sends may hold; at least one. See <see cref="MaxTransferPartEntries"/> for how to choose it.</param>
    /// <param name="pool">The pool the session rents from. The session never disposes it.</param>
    /// <param name="localContext">
    /// The local causal context the session exchanges to become remove-aware, typically a dotted projection's
    /// context; <see langword="null"/> for an add-only session, which sends and accepts no context. When non-null
    /// it is reconstructed with <see cref="VectorClock.FromState"/>, so a malformed context fails closed at
    /// construction.
    /// </param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="contract"/>, <paramref name="enumerate"/>, or <paramref name="pool"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="role"/> is not a defined value, or <paramref name="symbolCapacityHint"/>, <paramref name="maxAbsorbedSymbols"/>, <paramref name="maxCounterAdvance"/>, or <paramref name="maxTransferPartEntries"/> is below one.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="localContext"/> is one <see cref="VectorClock.FromState"/> refuses.</exception>
    /// <exception cref="AggregateException">Thrown when construction fails after a component was built and that component's release also fails; both failures are carried.</exception>
    public AntiEntropySession(AntiEntropyRole role, ReconciliationContract contract, EnumerateReconciliationItemsDelegate enumerate, int symbolCapacityHint, int maxAbsorbedSymbols, long maxCounterAdvance, int maxTransferPartEntries, MemoryPool<byte> pool, VectorClockState? localContext = null)
    {
        if(role is not (AntiEntropyRole.Initiator or AntiEntropyRole.Responder))
        {
            throw new ArgumentOutOfRangeException(nameof(role), role, "The role must be a defined value.");
        }

        ArgumentNullException.ThrowIfNull(contract);
        ArgumentNullException.ThrowIfNull(enumerate);
        ArgumentNullException.ThrowIfNull(pool);

        if(symbolCapacityHint < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(symbolCapacityHint), symbolCapacityHint, "The symbol capacity hint must be at least one.");
        }

        if(maxAbsorbedSymbols < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxAbsorbedSymbols), maxAbsorbedSymbols, "The maximum absorbed symbols must be at least one.");
        }

        if(maxCounterAdvance < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxCounterAdvance), maxCounterAdvance, "The maximum counter advance must be at least one.");
        }

        if(maxTransferPartEntries < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxTransferPartEntries), maxTransferPartEntries, "The maximum transfer part entries must be at least one.");
        }

        Role = role;
        Contract = contract;
        MaxAbsorbedSymbols = maxAbsorbedSymbols;
        MaxCounterAdvance = maxCounterAdvance;
        MaxTransferPartEntries = maxTransferPartEntries;
        partLimit = maxTransferPartEntries;
        Pool = pool;
        LocalContext = localContext is null ? null : VectorClock.FromState(localContext);
        snapshotEncoder = new ReconciliationSnapshotEncoder(contract, enumerate, pool, cellCapacityHint: symbolCapacityHint);
        try
        {
            decoder = CreateDecoder(symbolCapacityHint, pool);
        }
        catch(Exception exception)
        {
            ReleaseAndThrow(exception);
        }
    }


    /// <summary>The fixed role this side plays for the session's lifetime.</summary>
    public AntiEntropyRole Role { get; }

    /// <summary>The contract both sides must agree on before their coded streams subtract.</summary>
    public ReconciliationContract Contract { get; }

    /// <summary>
    /// The most symbols an initiator absorbs from the peer before the difference must have decoded. A responder
    /// absorbs none, so there the value has no effect.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A peer whose symbols never decode, hostile or built over the wrong set, would otherwise grow this side's
    /// memory for as long as it streams. Each absorbed symbol costs one local and one decoder cell, each a
    /// contract's item width plus checksum width, and the decoder keeps every item it peels.
    /// The symbol that would pass the limit ends <see cref="RunAsync"/> with
    /// <see cref="PeerProtocolViolation.SymbolLimitExceeded"/>, and the session releases everything it rented.
    /// </para>
    /// <para>
    /// Choose the value from the largest difference the host is willing to reconcile in one session, counting the
    /// items present on one side only, on either side. A large difference decodes in roughly 1.35 to 2 symbols per
    /// differing item, and one of a few items can take more per item, so allow a multiple of that with a floor
    /// of some tens of symbols. A limit set too low refuses honest peers; <c>docs/anti-entropy.md</c> has the
    /// measured figures and a worked example.
    /// </para>
    /// </remarks>
    public int MaxAbsorbedSymbols { get; }

    /// <summary>
    /// The most a peer's counters may advance the largest counter of the local causal context. An add-only
    /// session exchanges no counters of its own, so there the value has no effect.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A host folds the peer's context into its own, and no later merge lowers a counter, so one context naming a
    /// counter near <see cref="long.MaxValue"/> would leave the replica unable to write. The session measures the
    /// peer's context with <see cref="VectorClock.CounterAdvance(VectorClock)"/> against the local context it was
    /// built with. One above the limit ends <see cref="RunAsync"/> with
    /// <see cref="PeerProtocolViolation.CounterAdvanceExceeded"/> before any hook sees it, and the session releases
    /// everything it rented. A received entry's dot is held within that context, and a drop may name only dots this side served.
    /// </para>
    /// <para>
    /// The value must exceed the number of counters the group can take while this replica is out of contact, or
    /// an honest peer is refused. That is the number of operations where each takes one counter, and the number
    /// of entries where a change takes one for each entry. <c>docs/anti-entropy.md</c> has the arithmetic.
    /// </para>
    /// </remarks>
    public long MaxCounterAdvance { get; }

    /// <summary>
    /// The most entries one frame of a transfer this side sends may hold: items in a part of its fetch, entries in a
    /// part of its answer or push, dots in a drop.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A transfer that fits one part is one frame. A larger one is sent part by part, each after the peer has asked
    /// for it, and the session reads the values of one part at a time, so the value bounds what this side holds of its
    /// own values. It does not bound what the peer sends in one frame; the reader's maximum frame length does that.
    /// </para>
    /// <para>
    /// Every part after the first costs one round trip, so choose the largest value whose entries are expected to fit
    /// the channel's maximum frame length. One that turns out too large costs only the failed sends: a part the
    /// channel reports as too large is halved until it fits, and the smaller size holds for the rest of the exchange.
    /// Values that vary in size want an estimate from the large ones.
    /// </para>
    /// </remarks>
    public int MaxTransferPartEntries { get; }

    /// <summary>
    /// The session's advisory lifecycle phase. It is written only by the consumer loop and read here with a
    /// volatile-safe read, so a host may poll it from another thread to pace its triggers without tearing; it
    /// is advisory because it may lag the loop's true position by one dispatched item.
    /// </summary>
    /// <remarks>
    /// A terminal <see cref="AntiEntropySessionState.Completed"/> means the exchange landed, as distinct from
    /// <see cref="AntiEntropySessionState.Refused"/>, where one side refused it, from
    /// <see cref="AntiEntropySessionState.Unanswered"/>, where an initiator was wound down without the serving
    /// end's word, from <see cref="AntiEntropySessionState.Incomplete"/>, where a side was wound down between the
    /// done signal and the completion frame, and from <see cref="AntiEntropySessionState.Interrupted"/>, a wind-down
    /// before the done signal. <see cref="IsConverged"/> is <see langword="true"/> at
    /// <see cref="AntiEntropySessionState.Completed"/> and at no other terminal state.
    /// </remarks>
    public AntiEntropySessionState State => (AntiEntropySessionState)Volatile.Read(ref stateValue);

    /// <summary>
    /// Whether the session converged through the reconciliation path, as distinct from merely terminating.
    /// For an initiator it is set only when the serving end answered the completion frame as landed. For a
    /// responder it is set only when that frame arrived, its count matched the transfers received, and every
    /// transfer and the terminal fold were applied without a refusal. It is set together with the terminal
    /// <see cref="AntiEntropySessionState.Completed"/>, never earlier, and is <see langword="false"/> at every
    /// other terminal state. Written only by the consumer loop
    /// and read with a volatile-safe read, so a host may read it from another thread; a converged session's
    /// difference is exact within the contract's masquerade bound (see <see cref="ReconciliationDecoder"/>).
    /// </summary>
    public bool IsConverged => Volatile.Read(ref convergedValue) != 0;

    /// <summary>
    /// The words the exchange was refused with, or <see langword="null"/> when it was not refused. They are
    /// the words the peer refused with, or this side's own. The words a responder's host refuses with are cut to
    /// <see cref="ReconciliationCompletionAnswer.MaxRefusalLength"/> characters without splitting a surrogate
    /// pair. Written only by the
    /// consumer loop and read with a volatile-safe read, so a host may read it from another thread: once
    /// <see cref="State"/> reads <see cref="AntiEntropySessionState.Refused"/>, the words are present.
    /// </summary>
    public string? Refusal => Volatile.Read(ref refusalValue);

    /// <summary>
    /// The items the initiator decoded as the symmetric difference, forwarding the decoder's list; an empty
    /// list for a responder, which never decodes.
    /// </summary>
    /// <exception cref="ObjectDisposedException">Thrown on an initiator that has been disposed, that passed <see cref="MaxAbsorbedSymbols"/>, or whose peer passed <see cref="MaxCounterAdvance"/>.</exception>
    public IReadOnlyList<ReadOnlyMemory<byte>> DecodedItems
    {
        get
        {
            if(decoder is null)
            {
                return [];
            }

            //A Dispose under a live run leaves the decoder in place until the run ends, so the decoder alone does not
            //tell that the session is disposed.
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposeRequested) != 0, this);

            return decoder.DecodedItems;
        }
    }


    //The local causal context when remove-aware, or null when add-only. Non-null gates every remove-aware
    //behaviour: the context exchange, the order and the dots of a transfer, the drops, and the folds.
    private VectorClock? LocalContext { get; }


    /// <summary>
    /// Runs the single-consumer loop. It sends the offer, then dispatches every inbound work item against the
    /// encoder, decoder, and state machine until the channel completes after <see cref="Complete"/> or, for an
    /// initiator, until the serving end's answer lands it at
    /// <see cref="AntiEntropySessionState.Completed"/> or <see cref="AntiEntropySessionState.Refused"/>. The
    /// drain itself folds no peer context; see <see cref="Complete"/> for the state it leaves.
    /// </summary>
    /// <param name="send">The outbound transport edge; see <see cref="SendReconciliationEnvelopeDelegate{TElement}"/>.</param>
    /// <param name="resolveDifference">The initiator's classification seam; required for an initiator, unused by a responder.</param>
    /// <param name="readEntries">The seam that reads the entries of a part this side is about to send, for an initiator's push and a responder's answer.</param>
    /// <param name="readItemDot">The seam that reads the dot of a held item; required when remove-aware, unused when add-only.</param>
    /// <param name="readElementDot">The seam that reads the dot of an element, received or about to be sent; required when remove-aware, unused when add-only.</param>
    /// <param name="applyElements">The seam that admits received elements and folds the context they account for; required when remove-aware, optional when add-only.</param>
    /// <param name="applyDrops">The seam that drops named dots from the local replica; required when remove-aware, unused when add-only.</param>
    /// <param name="mergeContext">
    /// The seam that folds the peer's whole causal context, called exactly once when this side's incoming transfer is
    /// whole: on an initiator after the last part of its fetch answer, or after the decode when it fetches nothing, and
    /// on a responder at a completion frame whose count agrees. Required when remove-aware, unused when add-only.
    /// </param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes when the loop returns.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="send"/> is <see langword="null"/>, an initiator's <paramref name="resolveDifference"/> is <see langword="null"/>, <paramref name="readEntries"/> is <see langword="null"/>, or a remove-aware session is missing <paramref name="readItemDot"/>, <paramref name="readElementDot"/>, <paramref name="applyElements"/>, <paramref name="applyDrops"/>, or <paramref name="mergeContext"/>.</exception>
    /// <exception cref="PeerProtocolException">Thrown when the peer breaks the protocol; <see cref="PeerProtocolException.Violation"/> names the rule.</exception>
    /// <exception cref="InvalidOperationException">Thrown when this host is at fault: <see cref="RunAsync"/> has already been called, a hook a message needs is missing, or a hook returned what its contract forbids.</exception>
    /// <exception cref="ObjectDisposedException">Thrown when the session was disposed before any run; nothing is sent and no delegate is called.</exception>
    /// <exception cref="AggregateException">Thrown when the run failed and returning storage to the pool at its end failed as well; the run's failure is first. When the run did not fail, the release failure propagates by itself.</exception>
    /// <exception cref="ReconciliationTransferTooLargeException">Thrown when a frame does not fit this host's channel. The peer was sent a refusal, except when the frame was a responder's landed answer.</exception>
    /// <exception cref="ReconciliationRefusedException">Thrown when an initiator's own hook throws it; a responder's is answered to the peer instead.</exception>
    /// <exception cref="OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is signalled.</exception>
    /// <remarks>
    /// A throwing hook propagates out of this method and ends the loop, as does a faulting enumeration on a
    /// session built over one -- the fail-closed posture. Two exceptions do not propagate. A
    /// <see cref="ReconciliationRefusedException"/> from a responder's <paramref name="applyElements"/>,
    /// <paramref name="applyDrops"/>, or <paramref name="mergeContext"/> refuses the exchange and keeps
    /// the loop running. A <see cref="MessageTooLargeException"/> from <paramref name="send"/> for a part of more than
    /// one entry, or for more than one symbol, makes the session send a smaller frame. An initiator's completion frame
    /// is its last send, after its whole push; it then stays <see cref="AntiEntropySessionState.Completing"/> until the
    /// answer arrives. If that send faults once its bytes are already on the wire, this method throws and the initiator
    /// ends faulted at a non-terminal state, which the host recovers as it does any faulted session, while a
    /// responder that received the frame still folds soundly because every transfer preceded it. A responder takes
    /// its terminal state before it sends the answer, so when that send faults this method throws with
    /// <see cref="State"/> already <see cref="AntiEntropySessionState.Completed"/> or
    /// <see cref="AntiEntropySessionState.Refused"/>; a responder returns only after <see cref="Complete"/>. The run
    /// yields to the thread pool after the offer and context sends and before consuming its inbound channel, so the
    /// exchange loop never resumes on the caller's synchronization context and a host that blocks its starting
    /// thread on the returned task cannot deadlock it.
    /// </remarks>
    public async Task RunAsync(
        SendReconciliationEnvelopeDelegate<TElement> send,
        ResolveReconciliationDifferenceDelegate? resolveDifference,
        ReadReconciliationEntriesDelegate<TElement> readEntries,
        ReadReconciliationItemDotDelegate? readItemDot = null,
        ReadReconciliationElementDotDelegate<TElement>? readElementDot = null,
        ApplyReconciliationElementsDelegate<TElement>? applyElements = null,
        ApplyReconciliationDropsDelegate? applyDrops = null,
        MergeReconciliationContextDelegate? mergeContext = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(send);

        if(Role == AntiEntropyRole.Initiator && resolveDifference is null)
        {
            throw new ArgumentNullException(nameof(resolveDifference), "An initiator requires a difference resolver.");
        }

        ArgumentNullException.ThrowIfNull(readEntries);

        //A remove-aware side of either role orders what it sends by dot, checks the dots it receives, and folds, so
        //it needs every hook. An add-only session needs none of these.
        if(LocalContext is not null)
        {
            if(readItemDot is null)
            {
                throw new ArgumentNullException(nameof(readItemDot), "A remove-aware session requires an item dot reader.");
            }

            if(readElementDot is null)
            {
                throw new ArgumentNullException(nameof(readElementDot), "A remove-aware session requires an element dot reader.");
            }

            if(applyElements is null)
            {
                throw new ArgumentNullException(nameof(applyElements), "A remove-aware session requires an elements applier.");
            }

            if(applyDrops is null)
            {
                throw new ArgumentNullException(nameof(applyDrops), "A remove-aware session requires a drop applier.");
            }

            if(mergeContext is null)
            {
                throw new ArgumentNullException(nameof(mergeContext), "A remove-aware session requires a context merger.");
            }
        }

        ExchangeSeams seams = new(send, resolveDifference, readEntries, readItemDot, readElementDot, applyElements, applyDrops, mergeContext);

        //The gate has one winner. A Dispose that wins it releases everything, and no run ever starts. A run that wins it
        //enters the try directly and so always reaches EndRun, and a Dispose that lost it therefore finds the run
        //either live or ended.
        int previous = Interlocked.CompareExchange(ref started, RunStarted, NotStarted);
        ObjectDisposedException.ThrowIf(previous == DisposedBeforeRun, this);
        if(previous == RunStarted)
        {
            throw new InvalidOperationException("RunAsync may only be called once per session.");
        }

        try
        {
            await ExchangeAsync(seams, cancellationToken).ConfigureAwait(false);
        }
        catch(Exception exception)
        {
            if(EndRun() is { } releaseFailure)
            {
                throw new AggregateException(exception, releaseFailure);
            }

            throw;
        }

        if(EndRun() is { } failure)
        {
            ExceptionDispatchInfo.Throw(failure);
        }
    }


    /// <summary>Opens the exchange and consumes the work channel until the exchange or the host's wind-down ends it.</summary>
    /// <param name="seams">The host's delegates.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes when the exchange has ended.</returns>
    private async Task ExchangeAsync(ExchangeSeams seams, CancellationToken cancellationToken)
    {
        //Send the offer that pins the contract, then move to Pinning before consuming any peer work.
        await SendFrameAsync(ReconciliationEnvelope<TElement>.ForOffer(ReconciliationOffer.FromContract(Contract)), 0, seams.Send, cancellationToken).ConfigureAwait(false);
        SetState(AntiEntropySessionState.Pinning);

        //A remove-aware session ships its causal context once, right after the offer and before any symbol, so
        //the ordered point-to-point channel delivers the peer its context ahead of the decode that needs it.
        if(LocalContext is not null)
        {
            VectorClockState localContext = LocalContext.ToState();
            await SendFrameAsync(ReconciliationEnvelope<TElement>.ForContext(new ReconciliationContext(localContext)), localContext.Entries.Length, seams.Send, cancellationToken).ConfigureAwait(false);
        }

        //The run leaves the caller's thread here, before consuming: every await in the loop below then resumes
        //on a pool thread with no synchronization context, whatever shape the host drove the session in -- an
        //envelope pre-queued before this call included -- so a host that blocks its starting thread on the run
        //cannot deadlock it.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);

        await foreach(WorkItem item in work.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            try
            {
                await DispatchAsync(item, seams, cancellationToken).ConfigureAwait(false);
            }
            catch(Exception exception) when(item is AwaitedEnvelopeItem failed)
            {
                failed.Fail(new ChannelClosedException("The session ended because handling the envelope failed.", exception));

                throw;
            }

            (item as AwaitedEnvelopeItem)?.Succeed();

            //An initiator returns promptly once it has the serving end's answer, draining nothing further.
            if(Role == AntiEntropyRole.Initiator && State is AntiEntropySessionState.Completed or AntiEntropySessionState.Refused)
            {
                return;
            }
        }

        //The channel completed through Complete(): the host wound the session down. No side folds the peer's
        //context here. An initiator that reaches this drain either still misses entries or folded before its push,
        //and a responder without the completion frame can never verify the initiator's trailing element and drop
        //frames all arrived, so the fold would risk covering dots of entries never transferred -- which the next
        //session would classify as observed-and-removed, a permanent, cluster-wide false drop.
        //The terminal state below makes a wind-down before a finished exchange observable.
        SetState(DrainState());
    }


    /// <summary>
    /// Submits an inbound envelope received from the peer for the session to handle.
    /// </summary>
    /// <param name="envelope">The envelope to handle.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes once the envelope is enqueued.</returns>
    /// <remarks>To learn when the envelope has been handled, use <see cref="SubmitAndWaitAsync"/>.</remarks>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="envelope"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="envelope"/> does not carry exactly one payload.</exception>
    /// <exception cref="ChannelClosedException">Thrown through the returned task when no further work is accepted: after <see cref="Complete"/> or <see cref="Dispose"/>, or once <see cref="RunAsync"/> has ended for any reason.</exception>
    public ValueTask SubmitAsync(ReconciliationEnvelope<TElement> envelope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        envelope.EnsureSinglePayload(nameof(envelope));

        return work.Writer.WriteAsync(new EnvelopeItem(envelope), cancellationToken);
    }


    /// <summary>
    /// Submits an inbound envelope received from the peer and waits until the session has handled it, so a host can
    /// bound how many frames are outstanding.
    /// </summary>
    /// <param name="envelope">The envelope to handle.</param>
    /// <param name="cancellationToken">
    /// Cancels the enqueue and the wait. It does not cancel the handling: an envelope that is already queued is still
    /// handled after its wait was cancelled.
    /// </param>
    /// <returns>
    /// A task that completes once <see cref="RunAsync"/> has finished handling the envelope, a frame that is ignored
    /// after this side's refusal included.
    /// </returns>
    /// <remarks>
    /// <para>
    /// The task ends only when the session handles the envelope or ends, so an envelope submitted before
    /// <see cref="RunAsync"/> waits for the run, or for <see cref="Dispose"/> when the session never runs. The
    /// caller's continuation never runs on the session's loop.
    /// </para>
    /// <para>
    /// A delegate that <see cref="RunAsync"/> calls must not await this method on the same session, because the loop
    /// that would handle the envelope is waiting for the delegate. The same holds between two sessions wired
    /// directly together in one process: a send delegate that submits to the other session uses
    /// <see cref="SubmitAsync"/>, because each loop would otherwise wait for the other.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="envelope"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="envelope"/> does not carry exactly one payload.</exception>
    /// <exception cref="ChannelClosedException">
    /// Thrown through the returned task when the envelope is not handled to a normal end: no further work is accepted,
    /// the session ended or was disposed while the envelope was queued, or handling it threw. In the last case the
    /// inner exception is the one the handling threw.
    /// </exception>
    /// <exception cref="OperationCanceledException">Thrown through the returned task when <paramref name="cancellationToken"/> is signalled first.</exception>
    public ValueTask SubmitAndWaitAsync(ReconciliationEnvelope<TElement> envelope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        envelope.EnsureSinglePayload(nameof(envelope));

        return EnqueueAndWaitAsync(new AwaitedEnvelopeItem(envelope), cancellationToken);
    }


    /// <summary>
    /// Triggers a run of symbols: the host's pacing signal that the responder should stream the next
    /// <paramref name="symbolCount"/> coded symbols. The library adds no timers, so this heartbeat is the host's policy.
    /// </summary>
    /// <remarks>
    /// Each run has a width of its own, and the initiator needs no notice of it. A run is one frame when it fits the
    /// channel. One the channel reports as too large goes out again in consecutive frames of half the size, halved until
    /// they fit, and the smaller size holds for every later run of the exchange. One symbol that does not fit a frame
    /// ends the exchange with <see cref="ReconciliationTransferTooLargeException"/>. A trigger that is handled once the
    /// done signal has arrived sends nothing.
    /// </remarks>
    /// <param name="symbolCount">The number of symbols in the run; at least one.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes once the trigger is enqueued.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Thrown synchronously when <paramref name="symbolCount"/> is below one.</exception>
    /// <exception cref="InvalidOperationException">Thrown synchronously on an initiator, which never streams symbols.</exception>
    /// <exception cref="ChannelClosedException">Thrown through the returned task when no further work is accepted: after <see cref="Complete"/> or <see cref="Dispose"/>, or once <see cref="RunAsync"/> has ended for any reason.</exception>
    public ValueTask TriggerBatchAsync(int symbolCount, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(symbolCount, 1);

        if(Role == AntiEntropyRole.Initiator)
        {
            throw new InvalidOperationException("Only a responder streams symbol batches; an initiator cannot be triggered.");
        }

        return work.Writer.WriteAsync(new TriggerItem(symbolCount), cancellationToken);
    }


    /// <summary>
    /// Completes the work channel: no further work is accepted, and <see cref="RunAsync"/> drains the queued
    /// items, sets <see cref="State"/> to its terminal value, and returns. The host calls this to wind the
    /// transport down, because a responder's loop does not end by itself and an initiator's waits for an answer
    /// that may never come. Either side wound down after the done signal and before the completion frame ends at
    /// <see cref="AntiEntropySessionState.Incomplete"/>, keeping every part it applied. An initiator whose
    /// completion frame is unanswered ends at <see cref="AntiEntropySessionState.Unanswered"/>. A wind-down in
    /// any earlier phase, on either role, ends at <see cref="AntiEntropySessionState.Interrupted"/>, having
    /// applied nothing and folded no peer context. A host therefore calls this once the connection delivers nothing
    /// more, not on the done signal. A terminal state reached before the wind-down stands. After this call a
    /// <see cref="SubmitAsync"/>, <see cref="SubmitAndWaitAsync"/>, or <see cref="TriggerBatchAsync"/> faults its
    /// returned task with <see cref="ChannelClosedException"/>.
    /// </summary>
    public void Complete()
    {
        work.Writer.TryComplete();
    }


    /// <summary>
    /// Disposes the session: the encoder and decoder it owns release their pooled stores, and the buffer the symbols are
    /// folded in is returned. The call is idempotent and never waits.
    /// </summary>
    /// <remarks>
    /// <para>
    /// On a session that was never run, everything is released before the call returns, and every wait on a queued
    /// envelope faults with <see cref="ChannelClosedException"/>. A later <see cref="RunAsync"/> is refused with
    /// <see cref="ObjectDisposedException"/>. After the run has ended, everything is released before the call returns.
    /// While a run is live, the call releases nothing: the run drains its queue and ends as it does after
    /// <see cref="Complete"/>, and then releases everything itself, before the task of <see cref="RunAsync"/> completes.
    /// In every case no further work is accepted and <see cref="DecodedItems"/> of an initiator throws from the moment
    /// of the call.
    /// </para>
    /// <para>
    /// The injected pool is never disposed here: the session owns its rentals, not the pool, so the host may share one
    /// pool across many sessions. The host disposes the pool once every session is disposed and every run has ended.
    /// </para>
    /// <para>
    /// If a component's release throws, every remaining component is still released and the first failure propagates
    /// afterwards, from this call or, when the run releases, from <see cref="RunAsync"/>.
    /// </para>
    /// </remarks>
    public void Dispose()
    {
        //The request is published with a full fence before the run's end is read, and the run publishes its end the same
        //way before it reads the request. Whichever side writes last therefore sees the other's flag, so at least one
        //side releases. With a read before the write, both could miss the other and nothing would be released.
        if(Interlocked.Exchange(ref disposeRequested, 1) != 0)
        {
            return;
        }

        _ = work.Writer.TryComplete();

        //The channel has one reader. A run that has started drains the queue itself when it ends, so the queue is
        //drained here only when this call wins the gate, after which no run can start.
        if(Interlocked.CompareExchange(ref started, DisposedBeforeRun, NotStarted) == NotStarted)
        {
            DiscardQueuedWork();
        }
        else if(Volatile.Read(ref runEnded) == 0)
        {
            return;
        }

        ReleaseComponents();
    }


    /// <summary>
    /// Ends the run's use of the session: returns the kept fetch, closes and empties the queue, and releases the
    /// components when <see cref="Dispose"/> has been called.
    /// </summary>
    /// <returns>The first failure of a release, or <see langword="null"/> when none failed.</returns>
    private Exception? EndRun()
    {
        Exception? failure = null;
        try
        {
            ReleaseKeptFetch();
        }
        catch(Exception exception)
        {
            failure = exception;
        }

        //Nothing consumes the channel past this point, so it refuses further work and lets go of what is queued,
        //whichever way the run ended.
        _ = work.Writer.TryComplete();
        DiscardQueuedWork();

        //The end is published with a full fence before the request is read, which mirrors the order in Dispose, so a
        //Dispose that found the run live is always seen here. The write comes after the run's last use of the
        //components, because a Dispose that sees it releases them at once.
        _ = Interlocked.Exchange(ref runEnded, 1);
        if(Volatile.Read(ref disposeRequested) != 0)
        {
            try
            {
                ReleaseComponents();
            }
            catch(Exception exception)
            {
                failure ??= exception;
            }
        }

        return failure;
    }


    /// <summary>
    /// Releases the encoder, the decoder, and the symbol buffer; only the first call has an effect. Every component is
    /// released even when one throws, and the first failure propagates afterwards. The kept fetch is not among them,
    /// because the run that keeps it returns it before it ends.
    /// </summary>
    private void ReleaseComponents()
    {
        //Dispose and the run's end can each see the other's flag, and then both arrive here.
        if(Interlocked.Exchange(ref releaseClaimed, 1) != 0)
        {
            return;
        }

        Exception? failure = null;
        try
        {
            encoder?.Dispose();
        }
        catch(Exception exception)
        {
            failure = exception;
        }

        try
        {
            snapshotEncoder?.Dispose();
        }
        catch(Exception exception)
        {
            failure ??= exception;
        }

        try
        {
            decoder?.Dispose();
        }
        catch(Exception exception)
        {
            failure ??= exception;
        }

        if(symbolScratch is not null)
        {
            ReconciliationRental.Release(symbolScratch, Contract.SymbolWidth, ref failure);
        }

        if(failure is not null)
        {
            ExceptionDispatchInfo.Throw(failure);
        }
    }


    /// <summary>
    /// Disposes the session and propagates <paramref name="failure"/>. A failed construction releases what it holds here;
    /// a run releases it when the failure has ended it.
    /// </summary>
    /// <param name="failure">The failure to propagate after disposing the session.</param>
    /// <exception cref="AggregateException">Thrown when a release made here also fails; <paramref name="failure"/> is first.</exception>
    [DoesNotReturn]
    private void ReleaseAndThrow(Exception failure)
    {
        try
        {
            Dispose();
        }
        catch(Exception releaseFailure)
        {
            throw new AggregateException(failure, releaseFailure);
        }

        ExceptionDispatchInfo.Throw(failure);
    }


    /// <summary>Builds an initiator's decoder, or returns <see langword="null"/> for a responder, which never decodes.</summary>
    /// <param name="symbolCapacityHint">The number of symbols to reserve cells for, of which no more than <see cref="MaxAbsorbedSymbols"/> are.</param>
    /// <param name="pool">The pool the decoder rents from.</param>
    private ReconciliationDecoder? CreateDecoder(int symbolCapacityHint, MemoryPool<byte> pool)
    {
        if(Role != AntiEntropyRole.Initiator)
        {
            return null;
        }

        ReconciliationCapacityHint hint = new(items: 0, cells: Math.Min(symbolCapacityHint, MaxAbsorbedSymbols));

        return new ReconciliationDecoder(Contract, MaxAbsorbedSymbols, pool, hint);
    }


    /// <summary>Validates each item's width and rejects byte-equal duplicates without copying the caller's memories.</summary>
    private static void Validate(ReconciliationContract contract, IReadOnlyCollection<ReadOnlyMemory<byte>> items)
    {
        HashSet<ContentAddress> seen = new(items.Count);
        foreach(ReadOnlyMemory<byte> item in items)
        {
            if(item.Length != contract.ItemWidth)
            {
                throw new ArgumentException($"An item must be exactly {contract.ItemWidth} bytes.", nameof(items));
            }

            if(!seen.Add(new ContentAddress(item)))
            {
                throw new ArgumentException("A pinned snapshot cannot carry duplicate items.", nameof(items));
            }
        }
    }


    /// <summary>Enqueues an item and waits until it is resolved or the token is signalled.</summary>
    /// <param name="item">The item to enqueue.</param>
    /// <param name="cancellationToken">Cancels the enqueue and the wait.</param>
    /// <returns>A task that ends as the item does, or cancelled.</returns>
    private async ValueTask EnqueueAndWaitAsync(AwaitedEnvelopeItem item, CancellationToken cancellationToken)
    {
        await work.Writer.WriteAsync(item, cancellationToken).ConfigureAwait(false);
        await item.Handled.WaitAsync(cancellationToken).ConfigureAwait(false);
    }


    /// <summary>
    /// Empties the completed channel and faults every wait on an envelope it still held. The caller is the channel's
    /// only reader.
    /// </summary>
    private void DiscardQueuedWork()
    {
        while(work.Reader.TryRead(out WorkItem? item))
        {
            (item as AwaitedEnvelopeItem)?.Fail(new ChannelClosedException("The session ended before the envelope was handled."));
        }
    }


    /// <summary>Handles one work item.</summary>
    /// <param name="item">The item.</param>
    /// <param name="seams">The host's delegates.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    private async ValueTask DispatchAsync(WorkItem item, ExchangeSeams seams, CancellationToken cancellationToken)
    {
        switch(item)
        {
            case EnvelopeItem envelopeItem:
                await HandleEnvelopeAsync(envelopeItem.Envelope, seams, cancellationToken).ConfigureAwait(false);

                break;

            case AwaitedEnvelopeItem awaitedItem:
                await HandleEnvelopeAsync(awaitedItem.Envelope, seams, cancellationToken).ConfigureAwait(false);

                break;

            case TriggerItem trigger:
                await HandleTriggerAsync(trigger.SymbolCount, seams.Send, cancellationToken).ConfigureAwait(false);

                break;

            default:
                throw new InvalidOperationException($"Unknown work item kind '{item.GetType().Name}'.");
        }
    }


    /// <summary>Handles one inbound envelope by the payload it carries.</summary>
    /// <param name="envelope">The envelope.</param>
    /// <param name="seams">The host's delegates.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    private async ValueTask HandleEnvelopeAsync(ReconciliationEnvelope<TElement> envelope, ExchangeSeams seams, CancellationToken cancellationToken)
    {
        //The initiator may have sent any of these before this side's refusal reached it, so none is a fault then. That
        //includes a refusal of its own, which it owes when one of its frames does not fit its channel. It never sends a
        //landed answer.
        if(hasRefusedTransfer
            && (envelope.Fetch is not null || envelope.Elements is not null || envelope.Drop is not null || envelope.Continue is not null || envelope.Completion is not null
                || envelope.CompletionAnswer is { Refusal: not null }))
        {
            return;
        }

        if(envelope.Offer is { } offer)
        {
            await HandleOfferAsync(offer, seams.Send, cancellationToken).ConfigureAwait(false);

            return;
        }

        if(envelope.Context is { } context)
        {
            HandleContext(context);

            return;
        }

        if(envelope.Symbols is { } symbols)
        {
            await HandleSymbolsAsync(symbols, seams, cancellationToken).ConfigureAwait(false);

            return;
        }

        if(envelope.Done is not null)
        {
            HandleDone();

            return;
        }

        if(envelope.Fetch is { } fetch)
        {
            await HandleFetchAsync(fetch, seams, cancellationToken).ConfigureAwait(false);

            return;
        }

        if(envelope.Elements is { } elements)
        {
            await HandleElementsAsync(elements, seams, cancellationToken).ConfigureAwait(false);

            return;
        }

        if(envelope.Continue is not null)
        {
            await HandleContinueAsync(seams, cancellationToken).ConfigureAwait(false);

            return;
        }

        if(envelope.Drop is { } drop)
        {
            await HandleDropAsync(drop, seams, cancellationToken).ConfigureAwait(false);

            return;
        }

        if(envelope.Completion is { } completion)
        {
            await HandleCompletionAsync(completion, seams, cancellationToken).ConfigureAwait(false);

            return;
        }

        if(envelope.CompletionAnswer is { } completionAnswer)
        {
            HandleCompletionAnswer(completionAnswer);

            return;
        }

        //Both submit methods validate the single-payload invariant before enqueue, so a malformed envelope never
        //reaches here; guard anyway so a future caller bypassing them fails closed.
        throw new InvalidOperationException("A reconciliation envelope must carry exactly one payload.");
    }


    /// <summary>Pins the contract when the peer's offer matches it; a responder answers a mismatched offer with a refusal before it fails.</summary>
    private async ValueTask HandleOfferAsync(ReconciliationOffer offer, SendReconciliationEnvelopeDelegate<TElement> send, CancellationToken cancellationToken)
    {
        if(State != AntiEntropySessionState.Pinning)
        {
            throw new PeerProtocolException(PeerProtocolViolation.OutOfTurn, "An offer is legal only while pinning the contract.");
        }

        if(!offer.Matches(Contract))
        {
            //An initiator reads the mismatch from the responder's own offer, so only the serving end owes words.
            if(Role == AntiEntropyRole.Responder)
            {
                await RefuseExchangeAsync("The offer does not match the serving end's reconciliation contract.", send, cancellationToken).ConfigureAwait(false);
            }

            throw new PeerProtocolException(PeerProtocolViolation.ContractMismatch, "The peer's offer does not match the local contract.");
        }

        SetState(AntiEntropySessionState.Reconciling);
    }


    /// <summary>Captures the peer's causal context once, refusing one that is malformed or further ahead than <see cref="MaxCounterAdvance"/>.</summary>
    private void HandleContext(ReconciliationContext context)
    {
        if(LocalContext is null)
        {
            throw new PeerProtocolException(PeerProtocolViolation.OutOfTurn, "An add-only session must not receive a causal context.");
        }

        AntiEntropySessionState state = State;
        if(state is not (AntiEntropySessionState.Pinning or AntiEntropySessionState.Reconciling))
        {
            throw new PeerProtocolException(PeerProtocolViolation.OutOfTurn, "A causal context is legal only while pinning or reconciling.");
        }

        if(peerContext is not null)
        {
            throw new PeerProtocolException(PeerProtocolViolation.OutOfTurn, "A causal context is exchanged once; a second context is not legal.");
        }

        //Reconstructing the clock reuses its validation, so a malformed peer context fails closed here, before
        //the decode that classifies against it; the ordered channel guarantees this lands before any symbol.
        VectorClock received;
        try
        {
            received = VectorClock.FromState(context.Clock);
        }
        catch(ArgumentException exception)
        {
            throw new PeerProtocolException(PeerProtocolViolation.MalformedContext, "The peer's causal context is not a valid clock.", exception);
        }

        //Every fold hands the host this one context or a part of it, so bounding it here bounds each of them, on both
        //roles. A received drop may name only dots this side served, and a received entry only a dot this context
        //covers.
        try
        {
            LocalContext.EnsureAdvanceWithin(received, MaxCounterAdvance);
        }
        catch(PeerProtocolException exception)
        {
            ReleaseAndThrow(exception);
        }

        peerContext = received;
    }


    /// <summary>Absorbs an ordered symbol batch and resolves the difference when decoding completes.</summary>
    /// <param name="batch">The batch.</param>
    /// <param name="seams">The host's delegates.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    private async ValueTask HandleSymbolsAsync(ReconciliationSymbolBatch batch, ExchangeSeams seams, CancellationToken cancellationToken)
    {
        if(Role != AntiEntropyRole.Initiator)
        {
            throw new PeerProtocolException(PeerProtocolViolation.OutOfTurn, "Only an initiator absorbs symbol batches.");
        }

        AntiEntropySessionState state = State;
        if(state is AntiEntropySessionState.Resolving or AntiEntropySessionState.Completing)
        {
            //Stragglers that raced the done signal are ignored, not absorbed, so AbsorbedCount stays put.

            return;
        }

        if(state != AntiEntropySessionState.Reconciling)
        {
            throw new PeerProtocolException(PeerProtocolViolation.OutOfTurn, "A symbol batch is legal only while reconciling.");
        }

        ReconciliationDecoder localDecoder = decoder!;
        if(batch.StartIndex != localDecoder.AbsorbedCount)
        {
            throw new PeerProtocolException(PeerProtocolViolation.SymbolGap, "A symbol batch must start at the decoder's absorbed count for gap-free, in-order streaming.");
        }

        //A batch's symbols all share the first one's widths, so checking it covers the batch before anything is
        //produced or absorbed.
        ReconciliationSymbol first = batch.Symbols[0];
        if(first.Sum.Length != Contract.ItemWidth || first.Checksum.Length != Contract.ChecksumWidth)
        {
            throw new PeerProtocolException(PeerProtocolViolation.MalformedSymbol, "A symbol's widths differ from the contract's.");
        }

        //Only the symbols the limit leaves room for are produced and absorbed, so a difference that decodes within
        //the limit completes even when its batch reaches past it.
        int absorbable = Math.Min(batch.Symbols.Length, MaxAbsorbedSymbols - localDecoder.AbsorbedCount);
        if(snapshotEncoder is not null && absorbable > 0)
        {
            snapshotEncoder.Produce(absorbable, cancellationToken);
        }

        for(int i = 0; i < absorbable; i++)
        {
            AbsorbDifference(localDecoder, batch.StartIndex + i, batch.Symbols[i]);
            if(localDecoder.IsComplete)
            {
                await CompleteDecodeAsync(localDecoder, seams, cancellationToken).ConfigureAwait(false);

                //Remaining symbols of this batch after completion are not absorbed.

                return;
            }
        }

        if(absorbable < batch.Symbols.Length)
        {
            ReleaseAndThrow(new PeerProtocolException(PeerProtocolViolation.SymbolLimitExceeded, $"The peer's symbol stream passed the maximum of {MaxAbsorbedSymbols} symbols without the difference decoding."));
        }
    }


    /// <summary>
    /// Absorbs the combination of this side's symbol and the peer's at one index. A snapshot encoder has already
    /// produced this side's; an incremental one produces it here.
    /// </summary>
    /// <param name="localDecoder">The decoder that absorbs it.</param>
    /// <param name="index">The symbols' index.</param>
    /// <param name="peerSymbol">The peer's symbol, of the contract's widths.</param>
    private void AbsorbDifference(ReconciliationDecoder localDecoder, int index, ReconciliationSymbol peerSymbol)
    {
        symbolScratch ??= Pool.Rent(Contract.SymbolWidth);
        Span<byte> difference = symbolScratch.Memory.Span[..Contract.SymbolWidth];
        if(snapshotEncoder is not null)
        {
            snapshotEncoder.CopySymbolsTo(index, 1, difference);
        }
        else
        {
            encoder!.Produce(1);
            encoder.CopySymbolsTo(index, 1, difference);
        }

        Span<byte> sum = difference[..Contract.ItemWidth];
        Span<byte> checksum = difference[Contract.ItemWidth..];
        ReconciliationXor.Fold(sum, peerSymbol.Sum.Span);
        ReconciliationXor.Fold(checksum, peerSymbol.Checksum.Span);
        localDecoder.Absorb(sum, checksum);
    }


    /// <summary>
    /// Closes the symbol stream, classifies the decoded difference, applies the local drops, and starts the first
    /// transfer: the fetch when something is missing here, and otherwise the push.
    /// </summary>
    /// <param name="localDecoder">The decoder that has completed.</param>
    /// <param name="seams">The host's delegates.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    private async ValueTask CompleteDecodeAsync(ReconciliationDecoder localDecoder, ExchangeSeams seams, CancellationToken cancellationToken)
    {
        //The ordered channel delivers the peer's context before any symbol, so an honest peer never reaches a
        //remove-aware decode with a null peer context; guard anyway so a missing context fails closed.
        if(LocalContext is not null && peerContext is null)
        {
            throw new PeerProtocolException(PeerProtocolViolation.MissingContext, "A remove-aware decode completed before the peer's causal context arrived.");
        }

        await SendFrameAsync(ReconciliationEnvelope<TElement>.ForDone(new ReconciliationDone(localDecoder.AbsorbedCount)), 0, seams.Send, cancellationToken).ConfigureAwait(false);
        SetState(AntiEntropySessionState.Resolving);

        //Classify the recovered difference against the peer's context (the empty clock's state when add-only),
        //so a held item the peer observed and removed becomes a local drop rather than a push.
        ReconciliationDifferenceResolution resolution = seams.ResolveDifference!(localDecoder.DecodedItems, PeerContextState());
        if(resolution is null)
        {
            throw new InvalidOperationException("A difference resolver must not return null.");
        }

        //An add-only session accepts no context and folds nothing, so it has no ground for removing an entry.
        if(LocalContext is null && !resolution.LocalDrops.IsEmpty)
        {
            throw new InvalidOperationException("An add-only session carries no drop path; a difference resolver must not return local drops for it.");
        }

        PlanPush(resolution.Push, seams);

        //A local drop folds no context: the local context already covers every dot it names, so the removal is
        //sound whatever becomes of the exchange after it.
        if(!resolution.LocalDrops.IsEmpty)
        {
            await seams.ApplyDrops!(resolution.LocalDrops, cancellationToken).ConfigureAwait(false);
        }

        if(resolution.Fetch.IsEmpty)
        {
            await FinishReceivingAsync(seams, cancellationToken).ConfigureAwait(false);

            return;
        }

        plannedFetch = resolution.Fetch;
        foreach(ReadOnlyMemory<byte> item in plannedFetch)
        {
            _ = OutstandingItems.Add(new ContentAddress(item));
        }

        await SendFetchPartAsync(seams.Send, cancellationToken).ConfigureAwait(false);
    }


    /// <summary>Plans the push, in ascending dot order when remove-aware and in the resolution's order when add-only.</summary>
    /// <param name="items">The items to push.</param>
    /// <param name="seams">The host's delegates.</param>
    /// <exception cref="InvalidOperationException">Thrown when the item dot reader finds no dot for an item, a malformed one, or one dot for two items.</exception>
    private void PlanPush(ImmutableArray<ReadOnlyMemory<byte>> items, ExchangeSeams seams)
    {
        foreach(ReadOnlyMemory<byte> item in items)
        {
            DotState? dot = null;
            if(LocalContext is not null)
            {
                dot = seams.ReadItemDot!(item)
                    ?? throw new InvalidOperationException("An item dot reader must return the dot of every item its host resolved to push.");
                EnsureStoredDot(dot, "An item dot reader");
            }

            PlannedEntries.Add(new PlannedEntry(item, dot));
        }

        OrderPlannedEntries();
    }


    /// <summary>Puts the planned entries of a remove-aware session in the ascending dot order its transfers travel in.</summary>
    /// <exception cref="InvalidOperationException">Thrown when two planned entries share a dot.</exception>
    private void OrderPlannedEntries()
    {
        if(LocalContext is null)
        {
            return;
        }

        PlannedEntries.Sort(static (left, right) => DotStateRun.Compare(left.Dot!, right.Dot!));
        for(int i = 1; i < PlannedEntries.Count; i++)
        {
            if(DotStateRun.Compare(PlannedEntries[i - 1].Dot!, PlannedEntries[i].Dot!) == 0)
            {
                throw new InvalidOperationException("An item dot reader must not return one dot for two items.");
            }
        }
    }


    /// <summary>Sends the next part of the fetch and records what the exchange waits for after it.</summary>
    /// <param name="send">The outbound transport edge.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    private async ValueTask SendFetchPartAsync(SendReconciliationEnvelopeDelegate<TElement> send, CancellationToken cancellationToken)
    {
        int remaining = plannedFetch.Length - fetchedCount;
        ImmutableArray<ReadOnlyMemory<byte>> part = plannedFetch.Slice(fetchedCount, Math.Min(partLimit, remaining));
        int sent = await SendPartAsync(
            part,
            part.Length == remaining,
            static (items, isLast) => ReconciliationEnvelope<TElement>.ForFetch(new ReconciliationFetch(items, isLast)),
            send,
            cancellationToken).ConfigureAwait(false);

        fetchedCount += sent;
        phase = sent == remaining ? TransferPhase.AwaitingAnswer : TransferPhase.SendingFetch;
    }


    /// <summary>Reads and sends the next part of the planned entries.</summary>
    /// <param name="seams">The host's delegates.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns><see langword="true"/> when the part was the transfer's last.</returns>
    private async ValueTask<bool> SendEntriesPartAsync(ExchangeSeams seams, CancellationToken cancellationToken)
    {
        int remaining = PlannedEntries.Count - sentEntryCount;
        ImmutableArray<ReconciliationElementEntry<TElement>> part = ReadPart(Math.Min(partLimit, remaining), seams);
        int sent = await SendPartAsync(
            part,
            part.Length == remaining,
            static (entries, isLast) => ReconciliationEnvelope<TElement>.ForElements(new ReconciliationElements<TElement>(entries, isLast)),
            seams.Send,
            cancellationToken).ConfigureAwait(false);

        //A drop may name only what this side showed the peer, so the dots are recorded for the entries that went out
        //and not for the ones a smaller part left behind.
        if(LocalContext is not null && Role == AntiEntropyRole.Responder)
        {
            for(int i = 0; i < sent; i++)
            {
                _ = ServedDots.Add(DotStateRun.KeyOf(PlannedEntries[sentEntryCount + i].Dot!));
            }
        }

        sentEntryCount += sent;

        return sent == remaining;
    }


    /// <summary>Reads the next planned entries from the host and checks that they are the ones asked for.</summary>
    /// <param name="count">The number of entries to read.</param>
    /// <param name="seams">The host's delegates.</param>
    /// <returns>The entries, in the planned order.</returns>
    /// <exception cref="PeerProtocolException">Thrown on an add-only responder when the reader does not hold an item the peer fetched.</exception>
    /// <exception cref="InvalidOperationException">Thrown when the reader otherwise returns anything but one entry for each item in order, or an entry whose element does not carry its item's dot.</exception>
    private ImmutableArray<ReconciliationElementEntry<TElement>> ReadPart(int count, ExchangeSeams seams)
    {
        List<ReadOnlyMemory<byte>> items = new(count);
        for(int i = 0; i < count; i++)
        {
            items.Add(PlannedEntries[sentEntryCount + i].Item);
        }

        IReadOnlyList<ReconciliationElementEntry<TElement>?> read = seams.ReadEntries(items);
        if(read is null)
        {
            throw new InvalidOperationException("An entries reader must not return null.");
        }

        if(read.Count != count)
        {
            throw new InvalidOperationException("An entries reader must return exactly one entry for each item it was asked for.");
        }

        ImmutableArray<ReconciliationElementEntry<TElement>>.Builder part = ImmutableArray.CreateBuilder<ReconciliationElementEntry<TElement>>(count);
        for(int i = 0; i < count; i++)
        {
            ReconciliationElementEntry<TElement>? entry = read[i];
            if(entry is null)
            {
                //Only here has nothing checked the item before: a remove-aware responder's item dot reader has said
                //that this side holds it, and an initiator's host resolved it to push.
                if(Role == AntiEntropyRole.Responder && LocalContext is null)
                {
                    throw new PeerProtocolException(PeerProtocolViolation.FetchNamesUnheldItem, "A fetch names an item this side does not hold.");
                }

                throw new InvalidOperationException("An entries reader must return an entry for every item this side is known to hold.");
            }

            if(!entry.Item.Span.SequenceEqual(items[i].Span))
            {
                throw new InvalidOperationException("An entries reader must return the entries in the order the items were asked for.");
            }

            if(PlannedEntries[sentEntryCount + i].Dot is { } planned)
            {
                DotState carried = seams.ReadElementDot!(entry.Element);
                EnsureStoredDot(carried, "An element dot reader");
                if(DotStateRun.Compare(planned, carried) != 0)
                {
                    throw new InvalidOperationException("An element must carry the dot the item dot reader returned for its item.");
                }
            }

            part.Add(entry);
        }

        return part.MoveToImmutable();
    }


    /// <summary>Refuses a dot from this host that no stored entry can have.</summary>
    /// <param name="dot">The dot the reader returned.</param>
    /// <param name="reader">The words that name the reader.</param>
    /// <exception cref="InvalidOperationException">Thrown when the dot is missing or malformed, or its counter is below one.</exception>
    private static void EnsureStoredDot(DotState? dot, string reader)
    {
        if(dot is null || dot.Replica.IsDefault || dot.Replica.Length != ReplicaId.Size || dot.Counter < 1)
        {
            throw new InvalidOperationException($"{reader} must return a dot with a {ReplicaId.Size}-byte replica and a counter of at least one.");
        }
    }


    /// <summary>
    /// Sends as much of one part of a transfer as a frame carries. A size that had to be made smaller holds for the
    /// rest of the exchange; a part of one that does not fit ends the exchange.
    /// </summary>
    /// <typeparam name="TPart">What the part is made of.</typeparam>
    /// <param name="part">The part to send.</param>
    /// <param name="isLast">Whether the whole of <paramref name="part"/> ends its transfer. A shortened part never does.</param>
    /// <param name="form">Forms the envelope for a part.</param>
    /// <param name="send">The outbound transport edge.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>How many of the part, counted from its start, were sent.</returns>
    /// <exception cref="ReconciliationTransferTooLargeException">Thrown when a part of one does not fit one frame.</exception>
    private async ValueTask<int> SendPartAsync<TPart>(
        ImmutableArray<TPart> part,
        bool isLast,
        FormPartDelegate<TPart> form,
        SendReconciliationEnvelopeDelegate<TElement> send,
        CancellationToken cancellationToken)
    {
        int sent = await SendHalvingAsync(part, isLast, form, send, cancellationToken).ConfigureAwait(false);
        if(sent < part.Length)
        {
            partLimit = sent;
        }

        return sent;
    }


    /// <summary>
    /// Sends one frame from the start of a part, halving what it carries for as long as the channel reports the frame as
    /// too large; a part of one that does not fit ends the exchange.
    /// </summary>
    /// <typeparam name="TPart">What the part is made of.</typeparam>
    /// <param name="part">The part to send.</param>
    /// <param name="isLast">Whether the whole of <paramref name="part"/> ends its transfer. A shortened part never does.</param>
    /// <param name="form">Forms the envelope for a part.</param>
    /// <param name="send">The outbound transport edge.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>How many of the part, counted from its start, were sent.</returns>
    /// <exception cref="ReconciliationTransferTooLargeException">Thrown when a part of one does not fit one frame.</exception>
    private async ValueTask<int> SendHalvingAsync<TPart>(
        ImmutableArray<TPart> part,
        bool isLast,
        FormPartDelegate<TPart> form,
        SendReconciliationEnvelopeDelegate<TElement> send,
        CancellationToken cancellationToken)
    {
        while(part.Length > 1)
        {
            try
            {
                await send(form(part, isLast), cancellationToken).ConfigureAwait(false);

                return part.Length;
            }
            catch(MessageTooLargeException)
            {
                part = part.Slice(0, part.Length / 2);
                isLast = false;
            }
        }

        await SendFrameAsync(form(part, isLast), part.Length, send, cancellationToken).ConfigureAwait(false);

        return part.Length;
    }


    /// <summary>
    /// Ends an initiator's receiving side: folds the peer's whole context, since every entry it covers is here or was
    /// removed here, and goes on to the push.
    /// </summary>
    /// <param name="seams">The host's delegates.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    private async ValueTask FinishReceivingAsync(ExchangeSeams seams, CancellationToken cancellationToken)
    {
        if(LocalContext is not null)
        {
            await seams.MergeContext!(PeerContextState(), cancellationToken).ConfigureAwait(false);
        }

        if(PlannedEntries.Count == 0)
        {
            await SendCompletionAsync(seams.Send, cancellationToken).ConfigureAwait(false);

            return;
        }

        await SendPushPartAsync(seams, cancellationToken).ConfigureAwait(false);
    }


    /// <summary>Sends the next part of the push, and the completion frame directly after the last one.</summary>
    /// <param name="seams">The host's delegates.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    private async ValueTask SendPushPartAsync(ExchangeSeams seams, CancellationToken cancellationToken)
    {
        bool isWhole = await SendEntriesPartAsync(seams, cancellationToken).ConfigureAwait(false);
        initiatorTransferCount++;
        if(isWhole)
        {
            await SendCompletionAsync(seams.Send, cancellationToken).ConfigureAwait(false);

            return;
        }

        phase = TransferPhase.SendingPush;
    }


    /// <summary>Accepts a responder's done signal only after the required reconciliation state and context checks.</summary>
    private void HandleDone()
    {
        if(Role != AntiEntropyRole.Responder)
        {
            throw new PeerProtocolException(PeerProtocolViolation.OutOfTurn, "Only a responder receives the done signal.");
        }

        if(State != AntiEntropySessionState.Reconciling)
        {
            throw new PeerProtocolException(PeerProtocolViolation.OutOfTurn, "A done signal is legal only while reconciling.");
        }

        //The ordered channel delivers a remove-aware peer's context before its done signal, so an honest peer
        //never completes the stream without one; guard so a missing context fails closed here -- mirroring the
        //initiator's decode-completion guard -- instead of the later applies classifying against an empty clock.
        if(LocalContext is not null && peerContext is null)
        {
            throw new PeerProtocolException(PeerProtocolViolation.MissingContext, "A remove-aware responder received the done signal before the peer's causal context arrived.");
        }

        //The done signal attests the decode alone. The transfers that resolve the difference are still to come, and
        //only the completion frame says how many there were, so nothing has converged here.
        SetState(AntiEntropySessionState.Resolving);
    }


    /// <summary>
    /// Keeps a part of the peer's fetch, and asks for the next one or, when the fetch is whole, starts the answer.
    /// </summary>
    /// <param name="fetch">The part.</param>
    /// <param name="seams">The host's delegates.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    private async ValueTask HandleFetchAsync(ReconciliationFetch fetch, ExchangeSeams seams, CancellationToken cancellationToken)
    {
        if(Role != AntiEntropyRole.Responder)
        {
            throw new PeerProtocolException(PeerProtocolViolation.OutOfTurn, "Only a responder serves a fetch.");
        }

        if(State != AntiEntropySessionState.Resolving)
        {
            throw new PeerProtocolException(PeerProtocolViolation.OutOfTurn, "A fetch is legal only while resolving.");
        }

        if(phase is not (TransferPhase.None or TransferPhase.ReceivingFetch))
        {
            throw new PeerProtocolException(PeerProtocolViolation.OutOfTurn, "A fetch is legal only until its last part, and before the push.");
        }

        KeepFetchPart(fetch, seams);
        if(!fetch.IsLast)
        {
            phase = TransferPhase.ReceivingFetch;
            await SendContinueAsync(seams.Send, cancellationToken).ConfigureAwait(false);

            return;
        }

        OrderPlannedEntries();
        await SendAnswerPartAsync(seams, cancellationToken).ConfigureAwait(false);
    }


    /// <summary>
    /// Checks a part of the peer's fetch and copies its items into pooled storage, so none outlives the frame. The
    /// whole part is checked before any of it is kept.
    /// </summary>
    /// <param name="fetch">The part.</param>
    /// <param name="seams">The host's delegates.</param>
    /// <exception cref="InvalidOperationException">Thrown when the item dot reader returns a malformed dot.</exception>
    private void KeepFetchPart(ReconciliationFetch fetch, ExchangeSeams seams)
    {
        //A fetch frame holds distinct items of one width, so its first item speaks for the width of all.
        ImmutableArray<ReadOnlyMemory<byte>> items = fetch.Items;
        if(items[0].Length != Contract.ItemWidth)
        {
            throw new PeerProtocolException(PeerProtocolViolation.FetchNamesUnheldItem, "A fetch names an item of a width the contract does not have.");
        }

        foreach(ReadOnlyMemory<byte> item in items)
        {
            if(KeptItems.Contains(new ContentAddress(item)))
            {
                throw new PeerProtocolException(PeerProtocolViolation.FetchNamesItemTwice, "A fetch names an item that an earlier part of it named.");
            }
        }

        //An honest fetch names a subset of the snapshot, so its size bounds what a peer can make this side keep.
        if((long)KeptItems.Count + items.Length > (snapshotEncoder?.ItemCount ?? ListedItemCount))
        {
            throw new PeerProtocolException(PeerProtocolViolation.FetchNamesUnheldItem, "A fetch names more items than this side holds.");
        }

        List<DotState?> dots = new(items.Length);
        foreach(ReadOnlyMemory<byte> item in items)
        {
            DotState? dot = null;
            if(LocalContext is not null)
            {
                dot = seams.ReadItemDot!(item)
                    ?? throw new PeerProtocolException(PeerProtocolViolation.FetchNamesUnheldItem, "A fetch names an item this side does not hold.");
                EnsureStoredDot(dot, "An item dot reader");
            }

            dots.Add(dot);
        }

        keptFetch ??= new ReconciliationItemArena(Contract.ItemWidth, Pool);
        for(int i = 0; i < items.Length; i++)
        {
            ReadOnlyMemory<byte> kept = keptFetch.Append(items[i].Span);
            _ = KeptItems.Add(new ContentAddress(kept));
            PlannedEntries.Add(new PlannedEntry(kept, dots[i]));
        }
    }


    /// <summary>Sends the next part of the answer to the fetch, and lets go of the fetch once the answer is whole.</summary>
    /// <param name="seams">The host's delegates.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    private async ValueTask SendAnswerPartAsync(ExchangeSeams seams, CancellationToken cancellationToken)
    {
        bool isWhole = await SendEntriesPartAsync(seams, cancellationToken).ConfigureAwait(false);
        phase = isWhole ? TransferPhase.AnswerSent : TransferPhase.SendingAnswer;
        if(isWhole)
        {
            ReleaseKeptFetch();
        }
    }


    /// <summary>Returns the storage of the kept fetch to the pool and drops every view over it; the call is idempotent.</summary>
    private void ReleaseKeptFetch()
    {
        if(keptFetch is not { } released)
        {
            return;
        }

        keptFetch = null;
        KeptItems.Clear();
        PlannedEntries.Clear();
        sentEntryCount = 0;
        released.Dispose();
    }


    /// <summary>Sends the next part of the transfer this side is in the middle of.</summary>
    /// <param name="seams">The host's delegates.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    private async ValueTask HandleContinueAsync(ExchangeSeams seams, CancellationToken cancellationToken)
    {
        TransferPhase waiting = State == AntiEntropySessionState.Resolving ? phase : TransferPhase.None;
        switch(waiting)
        {
            case TransferPhase.SendingFetch:
                await SendFetchPartAsync(seams.Send, cancellationToken).ConfigureAwait(false);

                break;

            case TransferPhase.SendingAnswer:
                await SendAnswerPartAsync(seams, cancellationToken).ConfigureAwait(false);

                break;

            case TransferPhase.SendingPush:
                await SendPushPartAsync(seams, cancellationToken).ConfigureAwait(false);

                break;

            default:
                throw new PeerProtocolException(PeerProtocolViolation.OutOfTurn, "A continue frame is legal only when a part of a transfer waits for it.");
        }
    }


    /// <summary>Asks the peer for the next part of its transfer.</summary>
    /// <param name="send">The outbound transport edge.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    private ValueTask SendContinueAsync(SendReconciliationEnvelopeDelegate<TElement> send, CancellationToken cancellationToken)
    {
        return SendFrameAsync(ReconciliationEnvelope<TElement>.ForContinue(new ReconciliationContinue()), 0, send, cancellationToken);
    }


    /// <summary>
    /// Checks one part of a transfer of entries, hands the additions and the context they account for to the host in
    /// one call, and moves the exchange on.
    /// </summary>
    /// <param name="elements">The part.</param>
    /// <param name="seams">The host's delegates.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    private async ValueTask HandleElementsAsync(ReconciliationElements<TElement> elements, ExchangeSeams seams, CancellationToken cancellationToken)
    {
        if(State != AntiEntropySessionState.Resolving)
        {
            throw new PeerProtocolException(PeerProtocolViolation.OutOfTurn, "An elements message is legal only while resolving.");
        }

        bool isInitiator = Role == AntiEntropyRole.Initiator;
        if(isInitiator && phase != TransferPhase.AwaitingAnswer)
        {
            throw new PeerProtocolException(PeerProtocolViolation.OutOfTurn, "An answer is legal only between the last part of the fetch and the last part of the answer.");
        }

        if(!isInitiator && phase is not (TransferPhase.None or TransferPhase.AnswerSent or TransferPhase.ReceivingPush))
        {
            throw new PeerProtocolException(PeerProtocolViolation.OutOfTurn, "A push is legal only when no fetch is unanswered, and until its last part.");
        }

        if(seams.ApplyElements is null)
        {
            throw new InvalidOperationException("An elements message arrived without an apply hook.");
        }

        if(isInitiator)
        {
            SettleOutstanding(elements);
        }

        ReceivedPart part = LocalContext is null
            ? new ReceivedPart(elements.Entries, [], PeerContextState())
            : ClassifyPart(elements.Entries, LocalContext, seams.ReadElementDot!);

        try
        {
            await seams.ApplyElements(part.Additions, part.FoldContext, cancellationToken).ConfigureAwait(false);
        }
        catch(ReconciliationRefusedException refusal) when(!isInitiator)
        {
            await RefuseTransferAsync(refusal, seams.Send, cancellationToken).ConfigureAwait(false);

            return;
        }

        if(isInitiator)
        {
            await FinishAnswerPartAsync(part.Tombstones, elements.IsLast, seams, cancellationToken).ConfigureAwait(false);

            return;
        }

        responderTransferCount++;
        phase = elements.IsLast ? TransferPhase.PushReceived : TransferPhase.ReceivingPush;
        if(!elements.IsLast)
        {
            await SendContinueAsync(seams.Send, cancellationToken).ConfigureAwait(false);
        }
    }


    /// <summary>
    /// Strikes the items of an answer part off the outstanding ones, refusing an item that is not outstanding and a
    /// last flag that disagrees with what remains.
    /// </summary>
    /// <param name="elements">The answer part.</param>
    private void SettleOutstanding(ReconciliationElements<TElement> elements)
    {
        foreach(ReconciliationElementEntry<TElement> entry in elements.Entries)
        {
            if(!OutstandingItems.Remove(new ContentAddress(entry.Item)))
            {
                throw new PeerProtocolException(PeerProtocolViolation.FetchAnswerMismatch, "A fetch answer carries an item that is not outstanding.");
            }
        }

        if(elements.IsLast != (OutstandingItems.Count == 0))
        {
            throw new PeerProtocolException(PeerProtocolViolation.FetchAnswerMismatch, "A fetch answer's last part must be the one that answers the last outstanding item.");
        }
    }


    /// <summary>
    /// Checks the dots of one part of a remove-aware transfer and separates the additions from the tombstones, which
    /// are the entries an initiator had observed and removed.
    /// </summary>
    /// <param name="entries">The entries as received.</param>
    /// <param name="localContext">The context this side sent the peer.</param>
    /// <param name="readElementDot">The seam that reads an element's dot.</param>
    /// <returns>The additions, the tombstones' dots, and the context the part accounts for.</returns>
    /// <exception cref="InvalidOperationException">Thrown when the dot reader returns no dot, or one whose replica is malformed.</exception>
    private ReceivedPart ClassifyPart(ImmutableArray<ReconciliationElementEntry<TElement>> entries, VectorClock localContext, ReadReconciliationElementDotDelegate<TElement> readElementDot)
    {
        ImmutableArray<ReconciliationElementEntry<TElement>>.Builder additions = ImmutableArray.CreateBuilder<ReconciliationElementEntry<TElement>>(entries.Length);
        ImmutableArray<DotState>.Builder tombstones = ImmutableArray.CreateBuilder<DotState>();
        foreach(ReconciliationElementEntry<TElement> entry in entries)
        {
            DotState dot = readElementDot(entry.Element);
            if(dot is null || dot.Replica.IsDefault || dot.Replica.Length != ReplicaId.Size)
            {
                throw new InvalidOperationException($"An element dot reader must return a dot with a {ReplicaId.Size}-byte replica.");
            }

            ReplicaId replica = ReplicaId.FromSpan(dot.Replica.AsSpan());
            if(dot.Counter < 1 || dot.Counter > peerContext![replica])
            {
                throw new PeerProtocolException(PeerProtocolViolation.ElementDotOutsideContext, "A transfer carries an entry whose dot the peer's own causal context does not cover.");
            }

            if(lastReceivedDot is not null && DotStateRun.Compare(lastReceivedDot, dot) >= 0)
            {
                throw new PeerProtocolException(PeerProtocolViolation.TransferOutOfOrder, "A transfer's entries must ascend strictly by dot.");
            }

            lastReceivedDot = dot;
            if(dot.Counter > localContext[replica])
            {
                additions.Add(entry);
            }
            else if(Role == AntiEntropyRole.Initiator)
            {
                tombstones.Add(dot);
            }
            else
            {
                throw new PeerProtocolException(PeerProtocolViolation.PushCoveredByContext, "A push carries an entry whose dot is covered by the context this side sent.");
            }
        }

        return new ReceivedPart(additions.ToImmutable(), tombstones.ToImmutable(), PrefixContext(lastReceivedDot!));
    }


    /// <summary>
    /// Returns the part of the peer's context that a transfer accounts for once the entry at <paramref name="last"/>
    /// has arrived. The transfer ascends, so nothing of the difference is still to come for a replica below that
    /// entry's, nothing up to its counter for its own, and anything may be for a replica above.
    /// </summary>
    /// <param name="last">The dot of the last entry received, tombstone or not.</param>
    /// <returns>The context to fold with the part.</returns>
    private VectorClockState PrefixContext(DotState last)
    {
        ImmutableArray<ReplicaCounterEntry>.Builder covered = ImmutableArray.CreateBuilder<ReplicaCounterEntry>();
        foreach(ReplicaCounterEntry entry in PeerContextState().Entries)
        {
            int order = entry.Replica.AsSpan().SequenceCompareTo(last.Replica.AsSpan());
            if(order < 0)
            {
                covered.Add(entry);
            }
            else if(order == 0)
            {
                covered.Add(new ReplicaCounterEntry(entry.Replica, last.Counter));
            }
        }

        return new VectorClockState(covered.ToImmutable());
    }


    /// <summary>
    /// Sends the peer the tombstones of an applied answer part, then asks for the next part or, after the last, goes
    /// on to the push.
    /// </summary>
    /// <param name="tombstones">The dots of the part's entries that this side had observed and removed.</param>
    /// <param name="isLast">Whether the part was the answer's last.</param>
    /// <param name="seams">The host's delegates.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    private async ValueTask FinishAnswerPartAsync(ImmutableArray<DotState> tombstones, bool isLast, ExchangeSeams seams, CancellationToken cancellationToken)
    {
        while(!tombstones.IsEmpty)
        {
            int sent = await SendPartAsync(
                tombstones.Slice(0, Math.Min(partLimit, tombstones.Length)),
                isLast: false,
                static (dots, _) => ReconciliationEnvelope<TElement>.ForDrop(new ReconciliationDrop(dots)),
                seams.Send,
                cancellationToken).ConfigureAwait(false);
            initiatorTransferCount++;
            tombstones = tombstones.Slice(sent, tombstones.Length - sent);
        }

        if(isLast)
        {
            await FinishReceivingAsync(seams, cancellationToken).ConfigureAwait(false);

            return;
        }

        await SendContinueAsync(seams.Send, cancellationToken).ConfigureAwait(false);
    }


    /// <summary>Applies received observed removals, refusing a drop that names any dot this side did not serve.</summary>
    /// <param name="drop">The drop.</param>
    /// <param name="seams">The host's delegates.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    private async ValueTask HandleDropAsync(ReconciliationDrop drop, ExchangeSeams seams, CancellationToken cancellationToken)
    {
        if(LocalContext is null)
        {
            throw new PeerProtocolException(PeerProtocolViolation.OutOfTurn, "An add-only session must not receive a drop.");
        }

        if(Role != AntiEntropyRole.Responder)
        {
            throw new PeerProtocolException(PeerProtocolViolation.OutOfTurn, "Only a responder applies a received drop; an initiator finds its own.");
        }

        if(State != AntiEntropySessionState.Resolving)
        {
            throw new PeerProtocolException(PeerProtocolViolation.OutOfTurn, "A drop is legal only while resolving.");
        }

        if(phase is TransferPhase.ReceivingPush or TransferPhase.PushReceived)
        {
            throw new PeerProtocolException(PeerProtocolViolation.OutOfTurn, "A drop is legal only before the first part of the push.");
        }

        //An honest initiator drops only entries it fetched in this exchange and finds covered by its own context,
        //so every dot it names was served here. The whole drop is checked before any of it reaches the host.
        foreach(DotState dot in drop.Dots)
        {
            if(!ServedDots.Contains(DotStateRun.KeyOf(dot)))
            {
                throw new PeerProtocolException(PeerProtocolViolation.DropNamesUnservedEntry, "A drop names a dot of no entry that was served in this exchange.");
            }
        }

        try
        {
            await seams.ApplyDrops!(drop.Dots, cancellationToken).ConfigureAwait(false);
        }
        catch(ReconciliationRefusedException refusal)
        {
            await RefuseTransferAsync(refusal, seams.Send, cancellationToken).ConfigureAwait(false);

            return;
        }

        responderTransferCount++;
    }


    /// <summary>Validates the completion frame, folds the initiator's whole context, and answers.</summary>
    /// <param name="completion">The completion frame.</param>
    /// <param name="seams">The host's delegates.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    private async ValueTask HandleCompletionAsync(ReconciliationCompletion completion, ExchangeSeams seams, CancellationToken cancellationToken)
    {
        //The guards run role, then phase, then the count check, and every one fails closed before the fold, so a
        //rejected frame leaves the local context untouched. Completion travels initiator to responder only, so
        //one arriving on an initiator is a peer violating the exchange order.
        if(Role != AntiEntropyRole.Responder)
        {
            throw new PeerProtocolException(PeerProtocolViolation.OutOfTurn, "Only a responder receives the completion frame; an initiator ends its own exchange.");
        }

        //Legal only while resolving -- the mirror of the done-only-while-reconciling guard. A duplicate completion
        //trips this same guard, because the first one already left resolving for a terminal state.
        if(State != AntiEntropySessionState.Resolving)
        {
            throw new PeerProtocolException(PeerProtocolViolation.OutOfTurn, "A completion frame is legal only while resolving.");
        }

        if(phase is not (TransferPhase.None or TransferPhase.AnswerSent or TransferPhase.PushReceived))
        {
            throw new PeerProtocolException(PeerProtocolViolation.OutOfTurn, "A completion frame is legal only when no transfer is unfinished.");
        }

        //The responder's received-transfer count must equal the count the initiator stamped. A mismatch means the
        //ordered, exactly-once transport lost, truncated, or duplicated a transfer envelope, or the frame is not
        //authentic; folding then would risk covering dots of entries never transferred, so it fails closed with
        //the context unpoisoned.
        if(responderTransferCount != completion.TransferCount)
        {
            throw new PeerProtocolException(PeerProtocolViolation.TransferCountMismatch, "A completion frame's transfer count does not match the applied transfer count; the exchange is incomplete or the frame is not authentic.");
        }

        //Ordered delivery places this frame after every element and drop the initiator sent, and all of them were
        //applied, so folding the initiator's whole context covers nothing untransferred.
        if(LocalContext is not null)
        {
            try
            {
                await seams.MergeContext!(PeerContextState(), cancellationToken).ConfigureAwait(false);
            }
            catch(ReconciliationRefusedException refusal)
            {
                await RefuseTransferAsync(refusal, seams.Send, cancellationToken).ConfigureAwait(false);

                return;
            }
        }

        //The terminal state is set before the answer is sent, so a send that faults leaves the state this side
        //reached standing. The responder keeps consuming after it: any later frame fails closed through the phase
        //guards, none of which accepts a terminal state, and a wind-down preserves the terminal.
        MarkConverged();
        SetState(AntiEntropySessionState.Completed);
        await SendAnswerAsync(ReconciliationCompletionAnswer.Landed, seams.Send, cancellationToken).ConfigureAwait(false);
    }


    /// <summary>
    /// Ends the exchange on this responder's own refusal and tells the initiator at once, so it sends no more of what
    /// would not be applied. The loop goes on until the host winds the session down.
    /// </summary>
    /// <param name="refusal">The refusal the host threw.</param>
    /// <param name="send">The outbound transport edge.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    private async ValueTask RefuseTransferAsync(ReconciliationRefusedException refusal, SendReconciliationEnvelopeDelegate<TElement> send, CancellationToken cancellationToken)
    {
        RecordRefusal(refusal.Message);
        hasRefusedTransfer = true;
        SetState(AntiEntropySessionState.Refused);
        ReleaseKeptFetch();
        await SendAnswerAsync(ReconciliationCompletionAnswer.Refused(Refusal!), send, cancellationToken).ConfigureAwait(false);
    }


    /// <summary>
    /// Ends the exchange on the peer's answer. A refusal is legal on either role in any phase that is not terminal,
    /// because either side may be unable to go on; the landed answer ends only an initiator's completing phase.
    /// </summary>
    private void HandleCompletionAnswer(ReconciliationCompletionAnswer answer)
    {
        if(answer.Refusal is { } words)
        {
            if(State is AntiEntropySessionState.Completed or AntiEntropySessionState.Refused)
            {
                throw new PeerProtocolException(PeerProtocolViolation.OutOfTurn, "A refusal is not legal after the exchange has ended.");
            }

            RecordRefusal(words);
            SetState(AntiEntropySessionState.Refused);

            return;
        }

        if(Role != AntiEntropyRole.Initiator)
        {
            throw new PeerProtocolException(PeerProtocolViolation.OutOfTurn, "Only an initiator receives the landed answer to the completion frame.");
        }

        if(State != AntiEntropySessionState.Completing)
        {
            throw new PeerProtocolException(PeerProtocolViolation.OutOfTurn, "The landed answer to the completion frame is legal only while completing.");
        }

        MarkConverged();
        SetState(AntiEntropySessionState.Completed);
    }


    /// <summary>
    /// Sends one frame of an exchange that is still open. When the channel reports the frame as too large the
    /// exchange is refused to the peer in the same words this side throws.
    /// </summary>
    /// <param name="envelope">The envelope to send.</param>
    /// <param name="itemCount">The number of items, entries, dots, or symbols it carries, or zero for a frame that carries none.</param>
    /// <param name="send">The outbound transport edge.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <exception cref="ReconciliationTransferTooLargeException">Thrown when the envelope does not fit one frame.</exception>
    private async ValueTask SendFrameAsync(
        ReconciliationEnvelope<TElement> envelope,
        int itemCount,
        SendReconciliationEnvelopeDelegate<TElement> send,
        CancellationToken cancellationToken)
    {
        try
        {
            await send(envelope, cancellationToken).ConfigureAwait(false);
        }
        catch(MessageTooLargeException tooLarge)
        {
            ReconciliationTransferTooLargeException failure = new(itemCount, tooLarge);
            await RefuseExchangeAsync(failure.Message, send, cancellationToken).ConfigureAwait(false);

            throw failure;
        }
    }


    /// <summary>
    /// Sends a responder's answer that ends the exchange. The state this side reached stands when the channel
    /// reports the answer as too large: a refusal is then sent once more in the words this side throws, while a
    /// landed exchange is never told as a refusal, so its initiator ends unanswered.
    /// </summary>
    /// <param name="answer">The answer to send.</param>
    /// <param name="send">The outbound transport edge.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <exception cref="ReconciliationTransferTooLargeException">Thrown when the answer does not fit one frame.</exception>
    private static async ValueTask SendAnswerAsync(ReconciliationCompletionAnswer answer, SendReconciliationEnvelopeDelegate<TElement> send, CancellationToken cancellationToken)
    {
        try
        {
            await send(ReconciliationEnvelope<TElement>.ForCompletionAnswer(answer), cancellationToken).ConfigureAwait(false);
        }
        catch(MessageTooLargeException tooLarge)
        {
            ReconciliationTransferTooLargeException failure = new(0, tooLarge);
            if(answer.Refusal is not null)
            {
                await TellRefusalAsync(failure.Message, send, cancellationToken).ConfigureAwait(false);
            }

            throw failure;
        }
    }


    /// <summary>Ends this side refused and tells the peer why. The caller throws its own failure afterwards.</summary>
    /// <param name="words">The words to record and to send.</param>
    /// <param name="send">The outbound transport edge.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    private ValueTask RefuseExchangeAsync(string words, SendReconciliationEnvelopeDelegate<TElement> send, CancellationToken cancellationToken)
    {
        RecordRefusal(words);
        SetState(AntiEntropySessionState.Refused);

        return TellRefusalAsync(words, send, cancellationToken);
    }


    /// <summary>
    /// Sends the peer a refusal ahead of a failure the caller throws, so a send that fails here is not reported: it
    /// would replace the reason the exchange ended.
    /// </summary>
    /// <param name="words">The words to send.</param>
    /// <param name="send">The outbound transport edge.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    private static async ValueTask TellRefusalAsync(string words, SendReconciliationEnvelopeDelegate<TElement> send, CancellationToken cancellationToken)
    {
        try
        {
            await send(ReconciliationEnvelope<TElement>.ForCompletionAnswer(ReconciliationCompletionAnswer.Refused(words)), cancellationToken).ConfigureAwait(false);
        }
        catch(Exception)
        {
            //The peer learns of the end from the connection instead.
        }
    }


    /// <summary>
    /// Produces one run of symbols while the responder is reconciling, and sends it in as many consecutive frames as the
    /// channel needs. The symbols are produced once, whatever the number of frames.
    /// </summary>
    /// <param name="symbolCount">The number of symbols in the run.</param>
    /// <param name="send">The outbound transport edge.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    private async ValueTask HandleTriggerAsync(int symbolCount, SendReconciliationEnvelopeDelegate<TElement> send, CancellationToken cancellationToken)
    {
        //A trigger only streams while reconciling; in any other phase the done signal has already raced past
        //the host's pacing loop, which is normal, so the trigger is a no-op.
        if(State != AntiEntropySessionState.Reconciling)
        {
            return;
        }

        int startIndex;
        ImmutableArray<ReconciliationSymbol>.Builder symbols = ImmutableArray.CreateBuilder<ReconciliationSymbol>(symbolCount);
        if(snapshotEncoder is not null)
        {
            startIndex = snapshotEncoder.ProducedCount;
            snapshotEncoder.Produce(symbolCount, cancellationToken);
            for(int i = 0; i < symbolCount; i++)
            {
                symbols.Add(snapshotEncoder.SymbolAt(startIndex + i));
            }
        }
        else
        {
            startIndex = encoder!.ProducedCount;
            for(int i = 0; i < symbolCount; i++)
            {
                symbols.Add(encoder!.ProduceNext());
            }
        }

        ImmutableArray<ReconciliationSymbol> unsent = symbols.MoveToImmutable();
        while(!unsent.IsEmpty)
        {
            int frameStart = startIndex;
            ImmutableArray<ReconciliationSymbol> frame = unsent.Slice(0, Math.Min(symbolFrameLimit, unsent.Length));
            int sent = await SendHalvingAsync(
                frame,
                isLast: false,
                (part, _) => ReconciliationEnvelope<TElement>.ForSymbols(new ReconciliationSymbolBatch(frameStart, part)),
                send,
                cancellationToken).ConfigureAwait(false);
            if(sent < frame.Length)
            {
                symbolFrameLimit = sent;
            }

            startIndex += sent;
            unsent = unsent.Slice(sent, unsent.Length - sent);
        }
    }


    /// <summary>Sends the completion frame, stamped with the number of transfer envelopes this initiator sent, and waits for its answer.</summary>
    /// <param name="send">The outbound transport edge.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    private async ValueTask SendCompletionAsync(SendReconciliationEnvelopeDelegate<TElement> send, CancellationToken cancellationToken)
    {
        await SendFrameAsync(ReconciliationEnvelope<TElement>.ForCompletion(new ReconciliationCompletion(initiatorTransferCount)), 0, send, cancellationToken).ConfigureAwait(false);
        SetState(AntiEntropySessionState.Completing);
    }


    /// <summary>Returns the peer context, or the empty context for an add-only exchange, rejecting a missing required context.</summary>
    private VectorClockState PeerContextState()
    {
        //The peer's context as state when remove-aware (captured before the decode), or the empty clock's state
        //when add-only, where the hooks ignore it and fold nothing. A remove-aware session reaching here without
        //the peer's context would classify as if the peer had observed nothing, so it fails closed instead; the
        //decode-completion and done-signal guards make this unreachable, and the throw keeps it that way.
        if(peerContext is not null)
        {
            return peerContext.ToState();
        }

        if(LocalContext is not null)
        {
            throw new InvalidOperationException("A remove-aware session has no peer causal context to classify against.");
        }

        return VectorClock.Empty.ToState();
    }


    /// <summary>Returns the terminal state for a drained session according to its progress.</summary>
    private AntiEntropySessionState DrainState()
    {
        //A terminal state the exchange earned is preserved, so the host's wind-down never overwrites it. Past the
        //done signal either side may have applied parts, each with its own fold, so it is not interrupted, and it
        //cannot tell whether every transfer landed, so it is not completed either. An initiator awaiting the answer
        //has done all its own work. Before the done signal nothing was applied and nothing folded.
        AntiEntropySessionState state = State;

        return state switch
        {
            AntiEntropySessionState.Completed or AntiEntropySessionState.Refused => state,
            AntiEntropySessionState.Resolving => AntiEntropySessionState.Incomplete,
            AntiEntropySessionState.Completing => AntiEntropySessionState.Unanswered,
            _ => AntiEntropySessionState.Interrupted
        };
    }


    private void SetState(AntiEntropySessionState state)
    {
        Volatile.Write(ref stateValue, (int)state);
    }


    private void MarkConverged()
    {
        Volatile.Write(ref convergedValue, 1);
    }


    /// <summary>
    /// Publishes the refusal's words, cut to the longest an answer carries. The caller makes any transition to the
    /// refused state afterwards, so a host that reads that state finds the words. A converged session is terminal
    /// and records none.
    /// </summary>
    private void RecordRefusal(string words)
    {
        Volatile.Write(ref refusalValue, CutToMaximum(words));
    }


    /// <summary>Cuts the words to the longest refusal an answer carries without splitting a surrogate pair.</summary>
    private static string CutToMaximum(string words)
    {
        const int Maximum = ReconciliationCompletionAnswer.MaxRefusalLength;
        if(words.Length <= Maximum)
        {
            return words;
        }

        int length = char.IsSurrogatePair(words, Maximum - 1) ? Maximum - 1 : Maximum;

        return words[..length];
    }


    /// <summary>The host's delegates for one run.</summary>
    /// <param name="Send">The outbound transport edge.</param>
    /// <param name="ResolveDifference">The initiator's classification seam, null on a responder.</param>
    /// <param name="ReadEntries">The seam that reads the entries of a part about to be sent.</param>
    /// <param name="ReadItemDot">The seam that reads a held item's dot, present when remove-aware.</param>
    /// <param name="ReadElementDot">The seam that reads an element's dot, present when remove-aware.</param>
    /// <param name="ApplyElements">The seam that admits received elements, present when remove-aware.</param>
    /// <param name="ApplyDrops">The seam that drops named dots, present when remove-aware.</param>
    /// <param name="MergeContext">The seam that folds the peer's whole context, present when remove-aware.</param>
    private sealed record ExchangeSeams(
        SendReconciliationEnvelopeDelegate<TElement> Send,
        ResolveReconciliationDifferenceDelegate? ResolveDifference,
        ReadReconciliationEntriesDelegate<TElement> ReadEntries,
        ReadReconciliationItemDotDelegate? ReadItemDot,
        ReadReconciliationElementDotDelegate<TElement>? ReadElementDot,
        ApplyReconciliationElementsDelegate<TElement>? ApplyElements,
        ApplyReconciliationDropsDelegate? ApplyDrops,
        MergeReconciliationContextDelegate? MergeContext);


    /// <summary>Forms the envelope that carries one part of a transfer or of a run of symbols.</summary>
    /// <typeparam name="TPart">What the part is made of.</typeparam>
    /// <param name="part">The part.</param>
    /// <param name="isLast">Whether the part ends its transfer; false for symbols, whose stream has no last part.</param>
    /// <returns>The envelope.</returns>
    private delegate ReconciliationEnvelope<TElement> FormPartDelegate<TPart>(ImmutableArray<TPart> part, bool isLast);


    /// <summary>An entry this side is to send, named by its item so that its value is read only for the part it travels in.</summary>
    /// <param name="Item">The item.</param>
    /// <param name="Dot">The dot the item is stored under, null when add-only.</param>
    private readonly record struct PlannedEntry(ReadOnlyMemory<byte> Item, DotState? Dot);


    /// <summary>One received part of a transfer after its checks.</summary>
    /// <param name="Additions">The entries the host is to add.</param>
    /// <param name="Tombstones">The dots of the entries this side had observed and removed.</param>
    /// <param name="FoldContext">The context the host is to fold with the additions.</param>
    private readonly record struct ReceivedPart(
        ImmutableArray<ReconciliationElementEntry<TElement>> Additions,
        ImmutableArray<DotState> Tombstones,
        VectorClockState FoldContext);


    /// <summary>Where the transfers after the done signal stand on this side.</summary>
    private enum TransferPhase
    {
        /// <summary>No transfer has begun.</summary>
        None = 0,

        /// <summary>Initiator: a part of the fetch is sent and the next one waits for a continue frame.</summary>
        SendingFetch = 1,

        /// <summary>Initiator: the fetch is whole and items of it are outstanding.</summary>
        AwaitingAnswer = 2,

        /// <summary>Initiator: a part of the push is sent and the next one waits for a continue frame.</summary>
        SendingPush = 3,

        /// <summary>Responder: a part of the fetch is kept and the next one is asked for.</summary>
        ReceivingFetch = 4,

        /// <summary>Responder: a part of the answer is sent and the next one waits for a continue frame.</summary>
        SendingAnswer = 5,

        /// <summary>Responder: the answer is whole and no part of the push has arrived.</summary>
        AnswerSent = 6,

        /// <summary>Responder: a part of the push is applied and the next one is asked for.</summary>
        ReceivingPush = 7,

        /// <summary>Responder: the push is whole.</summary>
        PushReceived = 8
    }


    /// <summary>One item of inbound work.</summary>
    private abstract record WorkItem;


    private sealed record EnvelopeItem(ReconciliationEnvelope<TElement> Envelope): WorkItem;


    /// <summary>An envelope whose submitter waits until it has been handled.</summary>
    private sealed record AwaitedEnvelopeItem(ReconciliationEnvelope<TElement> Envelope): WorkItem
    {
        /// <summary>The source behind <see cref="Handled"/>; its continuations never run on the session's loop.</summary>
        private TaskCompletionSource Source { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>A task that ends when the envelope has been handled or never will be.</summary>
        public Task Handled => Source.Task;


        /// <summary>Completes the wait.</summary>
        public void Succeed()
        {
            Source.SetResult();
        }


        /// <summary>Faults the wait.</summary>
        /// <param name="failure">The failure the submitter observes.</param>
        public void Fail(ChannelClosedException failure)
        {
            Source.SetException(failure);

            //A submitter whose wait was cancelled observes nothing further, so the failure is marked observed here
            //and never surfaces as an unobserved task exception.
            _ = Source.Task.Exception;
        }
    }


    /// <summary>A host's trigger.</summary>
    /// <param name="SymbolCount">The number of symbols to stream.</param>
    private sealed record TriggerItem(int SymbolCount): WorkItem;
}
