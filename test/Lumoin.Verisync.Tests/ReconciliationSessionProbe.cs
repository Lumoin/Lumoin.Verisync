using Lumoin.Base;
using Lumoin.Verisync.Core;
using System.Buffers;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// One session with observable hooks: it records every frame the session sends and every call that reaches a hook, and
/// lets a test choose the difference resolution, the dot readers, and the exception each hook throws.
/// </summary>
/// <remarks>
/// <para>
/// An item names its own dot: its first byte is the seed of the replica and its second the counter. The element an
/// item stands for is the item in hexadecimal, so either gives the dot without a lookup.
/// </para>
/// <para>
/// The session's single-consumer loop writes the records, so a test reads them only after the run has ended or
/// from inside a send.
/// </para>
/// </remarks>
internal sealed class ReconciliationSessionProbe: IDisposable
{
    /// <summary>The symbols every probed session reserves cells for, and the width of each run the probe triggers.</summary>
    public const int BatchSize = 4;

    /// <summary>The contract every probed session pins.</summary>
    public static ReconciliationContract Contract { get; } =
        new(ReconciliationItemDomain.Structural, 8, 8, ReconciliationContract.WellKnownChecksumKeyLow, ReconciliationContract.WellKnownChecksumKeyHigh);

    /// <summary>An item both sides hold.</summary>
    public static ReadOnlyMemory<byte> SharedItem { get; } = ItemOf(1, 1);

    /// <summary>An item only the initiator holds.</summary>
    public static ReadOnlyMemory<byte> InitiatorItem { get; } = ItemOf(2, 1);

    /// <summary>An item only the responder holds.</summary>
    public static ReadOnlyMemory<byte> ResponderItem { get; } = ItemOf(3, 1);

    /// <summary>A causal context that covers the three sample items.</summary>
    public static VectorClockState Context { get; } = ContextOf([SharedItem, InitiatorItem, ResponderItem]);

    /// <summary>The dot of the item both sides hold.</summary>
    public static DotState Dot { get; } = DotOf(SharedItem);


    /// <summary>Creates a probed session over a snapshot of items, with a part limit above any transfer.</summary>
    /// <param name="role">The session's role.</param>
    /// <param name="isRemoveAware">Whether the session exchanges causal contexts and drops.</param>
    /// <param name="items">The items the session holds.</param>
    public ReconciliationSessionProbe(AntiEntropyRole role, bool isRemoveAware, params ReadOnlyMemory<byte>[] items)
        : this(role, isRemoveAware, items, removed: [], ReconciliationTestLimits.MaxTransferPartEntries, BaseMemoryPool.Shared)
    {
    }


    /// <summary>Creates a probed session over a snapshot of items.</summary>
    /// <param name="role">The session's role.</param>
    /// <param name="isRemoveAware">Whether the session exchanges causal contexts and drops.</param>
    /// <param name="items">The items the session holds.</param>
    /// <param name="removed">The items a remove-aware session has observed and removed, which its context covers.</param>
    /// <param name="maxTransferPartEntries">The most entries in one part.</param>
    /// <param name="pool">The pool the session rents from.</param>
    public ReconciliationSessionProbe(AntiEntropyRole role, bool isRemoveAware, ReadOnlyMemory<byte>[] items, ReadOnlyMemory<byte>[] removed, int maxTransferPartEntries, MemoryPool<byte> pool)
    {
        IsRemoveAware = isRemoveAware;
        Items = items;
        LocalContext = ContextOf([.. items, .. removed]);
        Session = new AntiEntropySession<string>(
            role,
            Contract,
            items,
            BatchSize,
            ReconciliationTestLimits.MaxAbsorbedSymbols,
            ReconciliationTestLimits.MaxCounterAdvance,
            maxTransferPartEntries,
            pool,
            localContext: isRemoveAware ? LocalContext : null);
        //Only an add-only responder asks its reader for items nothing has checked, so only its reader looks them up.
        bool isLookingUp = role == AntiEntropyRole.Responder && !isRemoveAware;
        EntriesReader = requested => [.. requested.Select(item => isLookingUp && !IsHeld(item) ? null : EntryOf(item))];
        ItemDotReader = item => IsHeld(item) ? DotOf(item) : null;
        ElementDotReader = element => DotOf(Convert.FromHexString(element));
    }


    /// <summary>The probed session.</summary>
    public AntiEntropySession<string> Session { get; }

    /// <summary>The snapshot the session pinned.</summary>
    public ReadOnlyMemory<byte>[] Items { get; }

    /// <summary>Whether the session exchanges causal contexts and drops.</summary>
    public bool IsRemoveAware { get; }

    /// <summary>The causal context a remove-aware session was built with, which covers what it holds and what it removed.</summary>
    public VectorClockState LocalContext { get; }

    /// <summary>The causal context <see cref="SubmitOpeningAsync"/> opens with for the peer.</summary>
    public VectorClockState PeerContext { get; set; } = Context;

    /// <summary>The frames handed to the send delegate, in order, the ones it refused included.</summary>
    public List<ReconciliationEnvelope<string>> Sent { get; } = [];

    /// <summary>The transport behind the recorded send; the frames go nowhere when it is not set.</summary>
    public SendReconciliationEnvelopeDelegate<string> Transport { get; set; } = (_, _) => ValueTask.CompletedTask;

    /// <summary>
    /// The resolution an initiator's resolver returns, or none to classify the decoded items against the peer's context
    /// as a host does.
    /// </summary>
    public ReconciliationDifferenceResolution? Resolution { get; set; }

    /// <summary>The seam that reads a part's entries; by default an add-only responder's returns null for an item it does not hold, and any other answers every item.</summary>
    public ReadReconciliationEntriesDelegate<string> EntriesReader { get; set; }

    /// <summary>The seam that reads an item's dot; it knows the held items by default.</summary>
    public ReadReconciliationItemDotDelegate ItemDotReader { get; set; }

    /// <summary>The seam that reads an element's dot.</summary>
    public ReadReconciliationElementDotDelegate<string> ElementDotReader { get; set; }

    /// <summary>The exception the elements hook throws, or none.</summary>
    public Exception? ElementsFault { get; set; }

    /// <summary>The exception the drop hook throws, or none.</summary>
    public Exception? DropsFault { get; set; }

    /// <summary>The exception the merge hook throws, or none.</summary>
    public Exception? MergeFault { get; set; }

    /// <summary>What the resolver runs before it returns, or nothing.</summary>
    public Action? ResolverEntry { get; set; }

    /// <summary>What answers the elements hook after it recorded the call, or none for a finished call.</summary>
    public ApplyReconciliationElementsDelegate<string>? ElementsHook { get; set; }

    /// <summary>What answers the drop hook after it recorded the call, or none for a finished call.</summary>
    public ApplyReconciliationDropsDelegate? DropsHook { get; set; }

    /// <summary>What answers the merge hook after it recorded the call, or none for a finished call.</summary>
    public MergeReconciliationContextDelegate? MergeHook { get; set; }

    /// <summary>The calls that reached the elements hook, throwing ones included.</summary>
    public int ElementsCalls => Applied.Count;

    /// <summary>The parts that reached the elements hook, each with its fold context, throwing calls included.</summary>
    public List<AppliedPart> Applied { get; } = [];

    /// <summary>The items of each call to the entries reader.</summary>
    public List<ReadOnlyMemory<byte>[]> Reads { get; } = [];

    /// <summary>The dots of each call to the drop hook, throwing ones included.</summary>
    public List<IReadOnlyList<DotState>> Drops { get; } = [];

    /// <summary>The contexts that reached the merge hook, throwing calls included.</summary>
    public List<VectorClockState> Merges { get; } = [];

    /// <summary>The names of the hooks that change the host, in the order they were called: apply, drop, and merge.</summary>
    public List<string> Calls { get; } = [];

    /// <summary>
    /// The dots of what the host holds after every call so far, in order and as <see cref="Text(DotState)"/> writes them:
    /// its items, less the dropped ones, plus the applied ones.
    /// </summary>
    public string[] Held => [.. Items.Select(item => Text(DotOf(item)))
        .Except(Drops.SelectMany(dots => dots.Select(Text)))
        .Concat(Applied.SelectMany(part => part.Dots))
        .Order(StringComparer.Ordinal)];

    /// <summary>The calls that reached the hook that reads an element's dot.</summary>
    public int DotReads { get; private set; }

    /// <summary>The calls that reached the drop hook, throwing ones included.</summary>
    public int DropsCalls => Drops.Count;

    /// <summary>The calls that reached the merge hook, throwing ones included.</summary>
    public int MergeCalls => Merges.Count;

    /// <summary>The completion frames sent.</summary>
    public IReadOnlyList<ReconciliationCompletion> Completions => [.. Sent.Select(envelope => envelope.Completion).OfType<ReconciliationCompletion>()];

    /// <summary>The answers to a completion frame sent.</summary>
    public IReadOnlyList<ReconciliationCompletionAnswer> Answers => [.. Sent.Select(envelope => envelope.CompletionAnswer).OfType<ReconciliationCompletionAnswer>()];


    /// <summary>The value of the sent elements frames, in order, one array for each frame.</summary>
    public string[][] SentElements => [.. Sent.Where(envelope => envelope.Elements is not null).Select(envelope => envelope.Elements!.Entries.Select(entry => entry.Element).ToArray())];


    /// <summary>Returns the item whose dot has the given replica seed and counter.</summary>
    /// <param name="replica">The seed of the replica id.</param>
    /// <param name="counter">The counter.</param>
    /// <returns>An item of the contract's width.</returns>
    public static ReadOnlyMemory<byte> ItemOf(byte replica, byte counter)
    {
        return new byte[] { replica, counter, 0x13, 0x14, 0x15, 0x16, 0x17, 0x18 };
    }


    /// <summary>Returns the dot an item names.</summary>
    /// <param name="item">The item.</param>
    /// <returns>The dot, over a fresh array.</returns>
    public static DotState DotOf(ReadOnlyMemory<byte> item)
    {
        return new DotState([.. Replica(item.Span[0]).AsSpan()], item.Span[1]);
    }


    /// <summary>Returns the element an item stands for.</summary>
    /// <param name="item">The item.</param>
    /// <returns>The item in hexadecimal.</returns>
    public static string ElementOf(ReadOnlyMemory<byte> item)
    {
        return Convert.ToHexString(item.Span);
    }


    /// <summary>Returns the entry of an item and its element.</summary>
    /// <param name="item">The item.</param>
    /// <returns>The entry.</returns>
    public static ReconciliationElementEntry<string> EntryOf(ReadOnlyMemory<byte> item)
    {
        return new ReconciliationElementEntry<string>(item, ElementOf(item));
    }


    /// <summary>Returns the smallest causal context that covers the dots of the items.</summary>
    /// <param name="items">The items.</param>
    /// <returns>The context's state.</returns>
    public static VectorClockState ContextOf(params ReadOnlyMemory<byte>[] items)
    {
        return VectorClock.FromState(new VectorClockState([.. items
            .GroupBy(item => item.Span[0])
            .Select(group => new ReplicaCounterEntry([.. Replica(group.Key).AsSpan()], group.Max(item => item.Span[1])))])).ToState();
    }


    /// <summary>Writes a dot as its replica's seed and its counter.</summary>
    /// <param name="dot">The dot.</param>
    /// <returns>Text such as <c>3.1</c>.</returns>
    public static string Text(DotState dot)
    {
        return $"{dot.Replica[0]}.{dot.Counter}";
    }


    /// <summary>Writes a causal context as its replicas' seeds and counters, ascending by replica.</summary>
    /// <param name="context">The context.</param>
    /// <returns>Text such as <c>1:4 3:2</c>, empty for the empty context.</returns>
    public static string Text(VectorClockState context)
    {
        return string.Join(' ', context.Entries.OrderBy(entry => entry.Replica[0]).Select(entry => $"{entry.Replica[0]}:{entry.Count}"));
    }


    /// <summary>Starts the session's loop over the probe's hooks.</summary>
    public Task RunAsync(CancellationToken cancellationToken)
    {
        return Session.RunAsync(
            SendAsync,
            Resolve,
            ReadEntries,
            IsRemoveAware ? item => ItemDotReader(item) : null,
            IsRemoveAware ? ReadElementDot : null,
            ApplyElementsAsync,
            IsRemoveAware ? ApplyDropsAsync : null,
            IsRemoveAware ? MergeContextAsync : null,
            cancellationToken);
    }


    /// <summary>Submits a frame to the session.</summary>
    public ValueTask SubmitAsync(ReconciliationEnvelope<string> envelope, CancellationToken cancellationToken)
    {
        return Session.SubmitAsync(envelope, cancellationToken);
    }


    /// <summary>Submits the peer's offer and, for a remove-aware session, its causal context.</summary>
    public async Task SubmitOpeningAsync(CancellationToken cancellationToken)
    {
        await SubmitAsync(ReconciliationEnvelope<string>.ForOffer(ReconciliationOffer.FromContract(Contract)), cancellationToken).ConfigureAwait(false);
        if(IsRemoveAware)
        {
            await SubmitAsync(ReconciliationEnvelope<string>.ForContext(new ReconciliationContext(PeerContext)), cancellationToken).ConfigureAwait(false);
        }
    }


    /// <summary>
    /// Submits a peer's opening and the one coded symbol that completes the decode of an initiator whose peer
    /// holds the same items.
    /// </summary>
    public Task SubmitDecodeAsync(CancellationToken cancellationToken)
    {
        return SubmitDecodeAsync(Items, cancellationToken);
    }


    /// <summary>Submits a peer's opening and exactly the coded symbols that complete this initiator's decode.</summary>
    /// <param name="peerItems">The items the peer holds.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public async Task SubmitDecodeAsync(ReadOnlyMemory<byte>[] peerItems, CancellationToken cancellationToken)
    {
        await SubmitOpeningAsync(cancellationToken).ConfigureAwait(false);
        await ReconciliationPacing.SubmitSymbolsToDecodeAsync(Session, Contract, Items, peerItems, cancellationToken).ConfigureAwait(false);
    }


    /// <summary>Submits an initiator's opening and its done signal, which leaves a responder resolving.</summary>
    public async Task SubmitDoneAsync(CancellationToken cancellationToken)
    {
        await SubmitOpeningAsync(cancellationToken).ConfigureAwait(false);
        await SubmitAsync(ReconciliationEnvelope<string>.ForDone(new ReconciliationDone(1)), cancellationToken).ConfigureAwait(false);
    }


    /// <summary>Submits a whole transfer of one entry.</summary>
    /// <param name="item">The entry's item.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public ValueTask SubmitElementsAsync(ReadOnlyMemory<byte> item, CancellationToken cancellationToken)
    {
        return SubmitElementsAsync(isLast: true, cancellationToken, item);
    }


    /// <summary>Submits one part of a transfer.</summary>
    /// <param name="isLast">Whether the part is the transfer's last.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="items">The items of the part's entries.</param>
    public ValueTask SubmitElementsAsync(bool isLast, CancellationToken cancellationToken, params ReadOnlyMemory<byte>[] items)
    {
        return SubmitAsync(ReconciliationEnvelope<string>.ForElements(new ReconciliationElements<string>([.. items.Select(EntryOf)], isLast)), cancellationToken);
    }


    /// <summary>Submits a whole fetch of one item.</summary>
    /// <param name="item">The item.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public ValueTask SubmitFetchAsync(ReadOnlyMemory<byte> item, CancellationToken cancellationToken)
    {
        return SubmitFetchAsync(isLast: true, cancellationToken, item);
    }


    /// <summary>Submits one part of a fetch.</summary>
    /// <param name="isLast">Whether the part is the fetch's last.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="items">The items of the part.</param>
    public ValueTask SubmitFetchAsync(bool isLast, CancellationToken cancellationToken, params ReadOnlyMemory<byte>[] items)
    {
        return SubmitAsync(ReconciliationEnvelope<string>.ForFetch(new ReconciliationFetch([.. items], isLast)), cancellationToken);
    }


    /// <summary>Submits a continue frame.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    public ValueTask SubmitContinueAsync(CancellationToken cancellationToken)
    {
        return SubmitAsync(ReconciliationEnvelope<string>.ForContinue(new ReconciliationContinue()), cancellationToken);
    }


    /// <summary>Submits a drop frame that carries the sample dot.</summary>
    public ValueTask SubmitDropAsync(CancellationToken cancellationToken)
    {
        return SubmitAsync(ReconciliationEnvelope<string>.ForDrop(new ReconciliationDrop([Dot])), cancellationToken);
    }


    /// <summary>Submits a completion frame stamped with a transfer count.</summary>
    public ValueTask SubmitCompletionAsync(int transferCount, CancellationToken cancellationToken)
    {
        return SubmitAsync(ReconciliationEnvelope<string>.ForCompletion(new ReconciliationCompletion(transferCount)), cancellationToken);
    }


    /// <summary>Submits an answer to the completion frame.</summary>
    public ValueTask SubmitAnswerAsync(ReconciliationCompletionAnswer answer, CancellationToken cancellationToken)
    {
        return SubmitAsync(ReconciliationEnvelope<string>.ForCompletionAnswer(answer), cancellationToken);
    }


    /// <summary>
    /// Triggers the batches an initiator needs to decode this responder's snapshot. The initiator's offer must
    /// already be queued, because a responder streams nothing before it.
    /// </summary>
    public async Task TriggerDecodeAsync(IReadOnlyList<ReadOnlyMemory<byte>> initiatorItems, CancellationToken cancellationToken)
    {
        int symbols = 0;
        using(ReconciliationEncoder local = CreateEncoder(initiatorItems))
        using(ReconciliationEncoder remote = CreateEncoder(Items))
        using(ReconciliationDecoder mirror = new(Contract, ReconciliationTestLimits.MaxAbsorbedSymbols, BaseMemoryPool.Shared, ReconciliationCapacityHint.None))
        {
            while(!mirror.IsComplete)
            {
                mirror.Absorb(local.ProduceNext().Combine(remote.ProduceNext()));
                symbols++;
            }
        }

        for(int streamed = 0; streamed < symbols; streamed += BatchSize)
        {
            await Session.TriggerBatchAsync(BatchSize, cancellationToken).ConfigureAwait(false);
        }
    }


    /// <summary>
    /// Creates a pair whose initiator pushes one item and fetches another, which it has observed and removed when it is
    /// remove-aware, so that it answers with a drop.
    /// </summary>
    public static (ReconciliationSessionProbe Initiator, ReconciliationSessionProbe Responder) CreatePair(bool isRemoveAware)
    {
        return CreatePair(isRemoveAware, [SharedItem, InitiatorItem], [ResponderItem], [SharedItem, ResponderItem], [], ReconciliationTestLimits.MaxTransferPartEntries);
    }


    /// <summary>Creates a pair over the given sets.</summary>
    /// <param name="isRemoveAware">Whether the pair exchanges causal contexts and drops.</param>
    /// <param name="initiatorItems">The items the initiator holds.</param>
    /// <param name="initiatorRemoved">The items the initiator has observed and removed.</param>
    /// <param name="responderItems">The items the responder holds.</param>
    /// <param name="responderRemoved">The items the responder has observed and removed.</param>
    /// <param name="maxTransferPartEntries">The most entries in one part, on both sides.</param>
    /// <returns>The pair, which is not connected yet.</returns>
    public static (ReconciliationSessionProbe Initiator, ReconciliationSessionProbe Responder) CreatePair(
        bool isRemoveAware,
        ReadOnlyMemory<byte>[] initiatorItems,
        ReadOnlyMemory<byte>[] initiatorRemoved,
        ReadOnlyMemory<byte>[] responderItems,
        ReadOnlyMemory<byte>[] responderRemoved,
        int maxTransferPartEntries)
    {
        ReconciliationSessionProbe initiator = new(AntiEntropyRole.Initiator, isRemoveAware, initiatorItems, initiatorRemoved, maxTransferPartEntries, BaseMemoryPool.Shared);
        ReconciliationSessionProbe responder = new(AntiEntropyRole.Responder, isRemoveAware, responderItems, responderRemoved, maxTransferPartEntries, BaseMemoryPool.Shared);

        return (initiator, responder);
    }


    /// <summary>
    /// Connects a pair whose transports are not set and runs it to its end: the initiator returns by itself and the
    /// responder is then wound down. A transport a test has set runs before the frame is handed to the peer.
    /// </summary>
    /// <param name="initiator">The initiator.</param>
    /// <param name="responder">The responder.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public static Task RunPairAsync(ReconciliationSessionProbe initiator, ReconciliationSessionProbe responder, CancellationToken cancellationToken)
    {
        int batches = ReconciliationPacing.BatchesToDecode(Contract, initiator.Items, responder.Items, BatchSize);

        return RunPairAsync(initiator, responder, [.. Enumerable.Repeat(BatchSize, batches)], cancellationToken);
    }


    /// <summary>Connects and runs a pair as the other overload does, over runs of symbols of the given widths.</summary>
    /// <param name="initiator">The initiator.</param>
    /// <param name="responder">The responder.</param>
    /// <param name="runs">The width of each run the responder is triggered for, in order.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public static async Task RunPairAsync(ReconciliationSessionProbe initiator, ReconciliationSessionProbe responder, int[] runs, CancellationToken cancellationToken)
    {
        SendReconciliationEnvelopeDelegate<string> fromInitiator = initiator.Transport;
        SendReconciliationEnvelopeDelegate<string> fromResponder = responder.Transport;
        initiator.Transport = async (envelope, token) =>
        {
            await fromInitiator(envelope, token).ConfigureAwait(false);
            await responder.SubmitAsync(envelope, token).ConfigureAwait(false);
        };
        responder.Transport = async (envelope, token) =>
        {
            await fromResponder(envelope, token).ConfigureAwait(false);
            await initiator.SubmitAsync(envelope, token).ConfigureAwait(false);
        };

        //Each run sends its opening before it returns its task, so the triggers queue behind the initiator's offer.
        Task responderRun = responder.RunAsync(cancellationToken);
        Task initiatorRun = initiator.RunAsync(cancellationToken);
        foreach(int width in runs)
        {
            await responder.Session.TriggerBatchAsync(width, cancellationToken).ConfigureAwait(false);
        }

        await ReconciliationPacing.EndInitiatorAsync(initiator.Session, initiatorRun, responderRun).ConfigureAwait(false);
        responder.Session.Complete();
        await responderRun.ConfigureAwait(false);
    }


    /// <inheritdoc/>
    public void Dispose()
    {
        Session.Dispose();
    }


    /// <summary>Creates an encoder over the items.</summary>
    private static ReconciliationEncoder CreateEncoder(IReadOnlyList<ReadOnlyMemory<byte>> items)
    {
        ReconciliationEncoder encoder = new(Contract, ReconciliationInjectivityEnforcement.None, BaseMemoryPool.Shared, ReconciliationCapacityHint.None);
        foreach(ReadOnlyMemory<byte> item in items)
        {
            encoder.Add(item.Span);
        }

        return encoder;
    }


    /// <summary>Records a frame and hands it to the transport.</summary>
    private ValueTask SendAsync(ReconciliationEnvelope<string> envelope, CancellationToken cancellationToken)
    {
        Sent.Add(envelope);

        return Transport(envelope, cancellationToken);
    }


    /// <summary>Returns the resolution the test chose, or classifies each decoded item as a host does.</summary>
    private ReconciliationDifferenceResolution Resolve(IReadOnlyList<ReadOnlyMemory<byte>> decodedItems, VectorClockState peerContext)
    {
        ResolverEntry?.Invoke();
        if(Resolution is not null)
        {
            return Resolution;
        }

        VectorClock peer = VectorClock.FromState(peerContext);
        ILookup<bool, ReadOnlyMemory<byte>> held = decodedItems.ToLookup(item => Array.Exists(Items, own => own.Span.SequenceEqual(item.Span)));
        ILookup<bool, ReadOnlyMemory<byte>> covered = held[true].ToLookup(item => peer[Replica(item.Span[0])] >= item.Span[1]);

        return new ReconciliationDifferenceResolution([.. held[false]], [.. covered[false]], [.. covered[true].Select(DotOf)]);
    }


    /// <summary>Whether the pinned snapshot holds an item.</summary>
    private bool IsHeld(ReadOnlyMemory<byte> item)
    {
        return Array.Exists(Items, held => held.Span.SequenceEqual(item.Span));
    }


    /// <summary>Records a read of a part's entries and answers it.</summary>
    private IReadOnlyList<ReconciliationElementEntry<string>?> ReadEntries(IReadOnlyList<ReadOnlyMemory<byte>> items)
    {
        Reads.Add([.. items.Select(item => (ReadOnlyMemory<byte>)item.ToArray())]);

        return EntriesReader(items);
    }


    /// <summary>Counts a read of an element's dot and answers it.</summary>
    private DotState ReadElementDot(string element)
    {
        DotReads++;

        return ElementDotReader(element);
    }


    /// <summary>Records an elements call and throws what the test chose.</summary>
    private ValueTask ApplyElementsAsync(IReadOnlyList<ReconciliationElementEntry<string>> entries, VectorClockState foldContext, CancellationToken cancellationToken)
    {
        Calls.Add("apply");
        Applied.Add(new AppliedPart([.. entries.Select(entry => entry.Element)], foldContext));

        return ElementsFault is null ? ElementsHook?.Invoke(entries, foldContext, cancellationToken) ?? ValueTask.CompletedTask : throw ElementsFault;
    }


    /// <summary>Records a drop call and throws what the test chose.</summary>
    private ValueTask ApplyDropsAsync(IReadOnlyList<DotState> dots, CancellationToken cancellationToken)
    {
        Calls.Add("drop");
        Drops.Add(dots);

        return DropsFault is null ? DropsHook?.Invoke(dots, cancellationToken) ?? ValueTask.CompletedTask : throw DropsFault;
    }


    /// <summary>Records a merge call and throws what the test chose.</summary>
    private ValueTask MergeContextAsync(VectorClockState peerContext, CancellationToken cancellationToken)
    {
        Calls.Add("merge");
        Merges.Add(peerContext);

        return MergeFault is null ? MergeHook?.Invoke(peerContext, cancellationToken) ?? ValueTask.CompletedTask : throw MergeFault;
    }


    /// <summary>Creates a replica id whose first byte is the seed.</summary>
    private static ReplicaId Replica(byte seed)
    {
        Span<byte> buffer = stackalloc byte[ReplicaId.Size];
        buffer[0] = seed;

        return ReplicaId.FromSpan(buffer);
    }


    /// <summary>One call to the elements hook.</summary>
    /// <param name="Elements">The elements to add, in order.</param>
    /// <param name="FoldContext">The context to fold with them.</param>
    internal sealed record AppliedPart(string[] Elements, VectorClockState FoldContext)
    {
        /// <summary>The dots of the elements to add, in order.</summary>
        public string[] Dots => [.. Elements.Select(element => Text(DotOf(Convert.FromHexString(element))))];
    }
}
