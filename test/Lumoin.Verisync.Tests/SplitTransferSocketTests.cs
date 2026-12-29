using Lumoin.Base;
using Lumoin.Verisync.Core;
using Lumoin.Verisync.Json;
using System.Diagnostics.CodeAnalysis;
using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// Transfers that travel in parts over a loopback TCP connection, through the JSON codec and channels whose frames are
/// small: parts the channel cuts smaller than the session's own limit, an exchange cut off between two parts, and drops
/// that take several frames.
/// </summary>
[TestClass]
internal sealed class SplitTransferSocketTests
{
    /// <summary>The most entries a session here puts in one part.</summary>
    private const int MaxPartEntries = 8;

    /// <summary>A frame length that fits a causal context of five replicas but not eight entries.</summary>
    private const int SmallFrameLength = 900;

    /// <summary>A frame length that fits a symbol but not eight entries of plain values.</summary>
    private const int SmallValueFrameLength = 500;

    /// <summary>The contract of every session here.</summary>
    private static ReconciliationContract Contract { get; } = ReconciliationContract.ContentHashDefault;

    /// <summary>The serializer of an add-only exchange, whose elements are plain values.</summary>
    private static SerializeMessageDelegate<ReconciliationEnvelope<string>> SerializeValue { get; } =
        ReconciliationJson.CreateEnvelopeSerializer<string>((writer, value) => writer.WriteStringValue(value));

    /// <summary>The deserializer of an add-only exchange.</summary>
    private static DeserializeMessageDelegate<ReconciliationEnvelope<string>> DeserializeValue { get; } =
        ReconciliationJson.CreateEnvelopeDeserializer<string>(Contract, element => element.GetString()!);

    /// <summary>The test context supplying cancellation.</summary>
    public TestContext TestContext { get; set; } = null!;


    /// <summary>
    /// A remove-aware pair converges to the merge through channels that cannot carry a part of the configured size, so
    /// the answer and the push are cut smaller than that and each part after the first is asked for.
    /// </summary>
    [TestMethod]
    public async Task ARemoveAwareExchangeConvergesInHalvedPartsOverASocket()
    {
        (DottedVersionVectorSet<string> left, DottedVersionVectorSet<string> right) = CreateDivergedPair();
        DottedVersionVectorSet<string> expected = left.Merge(right);

        RemoveAwareOutcome outcome = await RunRemoveAwareAsync(left, right, SmallFrameLength, SmallFrameLength, answerPartsBeforeCut: null, pushPartsBeforeCut: null).ConfigureAwait(false);

        Assert.AreEqual(AntiEntropySessionState.Completed, outcome.InitiatorState);
        Assert.AreEqual(AntiEntropySessionState.Completed, outcome.ResponderState);
        Assert.AreEqual(expected, outcome.Initiator);
        Assert.AreEqual(expected, outcome.Responder);
        AssertHalvedParts(outcome.Pushed, outcome.Answered);
    }


    /// <summary>An add-only pair converges to the union through the same small channels.</summary>
    [TestMethod]
    public async Task AnAddOnlyExchangeConvergesInHalvedPartsOverASocket()
    {
        AddOnlyHost initiatorHost = new([.. CreateValues("shared", 3), .. CreateValues("left", 9)]);
        AddOnlyHost responderHost = new([.. CreateValues("shared", 3), .. CreateValues("right", 10)]);
        string[] expected = [.. initiatorHost.Values.Union(responderHost.Values).Order(StringComparer.Ordinal)];
        using AntiEntropySession<string> initiator = CreateSession<string>(AntiEntropyRole.Initiator, initiatorHost.Items, localContext: null);
        using AntiEntropySession<string> responder = CreateSession<string>(AntiEntropyRole.Responder, responderHost.Items, localContext: null);
        int batches = ReconciliationPacing.BatchesToDecode(Contract, initiatorHost.Items, responderHost.Items, batchSize: 1);

        SentFrames<string> pushed = new();
        SentFrames<string> answered = new();
        await RunExchangeAsync(
            new Side<string>(
                initiator,
                (send, token) => initiator.RunAsync(send, initiatorHost.ResolveDifference, initiatorHost.ReadEntries, applyElements: initiatorHost.ApplyElements, cancellationToken: token),
                pushed,
                SmallValueFrameLength,
                PartsBeforeCut: null),
            new Side<string>(
                responder,
                (send, token) => responder.RunAsync(send, null, responderHost.ReadEntries, applyElements: responderHost.ApplyElements, cancellationToken: token),
                answered,
                SmallValueFrameLength,
                PartsBeforeCut: null),
            SerializeValue,
            DeserializeValue,
            batches).ConfigureAwait(false);

        Assert.AreEqual(AntiEntropySessionState.Completed, initiator.State);
        Assert.AreEqual(AntiEntropySessionState.Completed, responder.State);
        Assert.AreSequenceEqual(expected, initiatorHost.Values.Order(StringComparer.Ordinal));
        Assert.AreSequenceEqual(expected, responderHost.Values.Order(StringComparer.Ordinal));
        AssertHalvedParts(pushed, answered);
    }


    /// <summary>
    /// An exchange whose connection ends between two parts of the answer leaves two valid sets, and the next exchange
    /// over a new connection reaches the merge without carrying an entry the initiator has already.
    /// </summary>
    /// <param name="parts">The number of answer parts handled before the connection ends.</param>
    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    public async Task AnExchangeCutBetweenAnswerPartsIsFinishedOverANewConnection(int parts)
    {
        (DottedVersionVectorSet<string> left, DottedVersionVectorSet<string> right) = CreateDivergedPair();
        DottedVersionVectorSet<string> expected = left.Merge(right);

        RemoveAwareOutcome first = await RunRemoveAwareAsync(left, right, SmallFrameLength, SmallFrameLength, answerPartsBeforeCut: parts, pushPartsBeforeCut: null).ConfigureAwait(false);

        AssertCut(first);
        string[] applied = [.. DotsOf(first.Initiator).Except(DotsOf(left))];
        Assert.IsNotEmpty(applied);
        Assert.IsNotEmpty(DotsOf(expected).Except(DotsOf(first.Initiator)), "The cut must leave entries of the answer behind.");

        RemoveAwareOutcome second = await RunRemoveAwareAsync(first.Initiator, first.Responder, SmallFrameLength, SmallFrameLength, answerPartsBeforeCut: null, pushPartsBeforeCut: null).ConfigureAwait(false);

        AssertFinished(second, expected);
        Assert.IsEmpty(DotsOf(second.Answered).Intersect(applied), "An entry the initiator had applied was fetched again.");
    }


    /// <summary>
    /// An exchange whose connection ends between two parts of the push leaves two valid sets, and the next exchange over
    /// a new connection reaches the merge without carrying an entry the responder has already.
    /// </summary>
    /// <param name="parts">The number of push parts handled before the connection ends.</param>
    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    public async Task AnExchangeCutBetweenPushPartsIsFinishedOverANewConnection(int parts)
    {
        (DottedVersionVectorSet<string> left, DottedVersionVectorSet<string> right) = CreateDivergedPair();
        DottedVersionVectorSet<string> expected = left.Merge(right);

        RemoveAwareOutcome first = await RunRemoveAwareAsync(left, right, SmallFrameLength, SmallFrameLength, answerPartsBeforeCut: null, pushPartsBeforeCut: parts).ConfigureAwait(false);

        AssertCut(first);
        string[] applied = [.. DotsOf(first.Responder).Except(DotsOf(right))];
        Assert.IsNotEmpty(applied);
        Assert.IsNotEmpty(DotsOf(expected).Except(DotsOf(first.Responder)), "The cut must leave entries of the push behind.");

        RemoveAwareOutcome second = await RunRemoveAwareAsync(first.Initiator, first.Responder, SmallFrameLength, SmallFrameLength, answerPartsBeforeCut: null, pushPartsBeforeCut: null).ConfigureAwait(false);

        AssertFinished(second, expected);
        Assert.IsEmpty(DotsOf(second.Pushed).Intersect(applied), "An entry the responder had applied was pushed again.");
    }


    /// <summary>
    /// Entries of the answer that the initiator had observed and removed go back as drops. The initiator's channel is
    /// too small for the dots of one part, so the drops take more frames than the answer took parts, and the responder's
    /// count of them agrees with the completion frame.
    /// </summary>
    [TestMethod]
    public async Task TombstonesOfAnAnswerAreDroppedInSeveralFramesOverASocket()
    {
        const int DropFrameLength = 500;
        DottedVersionVectorSet<string> ancestor = AddValues(AddValues(DottedVersionVectorSet<string>.Empty, 1, "first", 8), 3, "third", 8);
        string[] removed = [.. CreateValues("first", 7), .. CreateValues("third", 7)];
        DottedVersionVectorSet<string> left = removed.Aggregate(ancestor, (set, value) => set.RemoveValue(value));
        DottedVersionVectorSet<string> right = AddValues(ancestor, 3, "late", 2);
        DottedVersionVectorSet<string> expected = left.Merge(right);

        RemoveAwareOutcome outcome = await RunRemoveAwareAsync(left, right, DropFrameLength, MessageChannel.DefaultMaxFrameLength, answerPartsBeforeCut: null, pushPartsBeforeCut: null).ConfigureAwait(false);

        AssertFinished(outcome, expected);
        Assert.IsEmpty(outcome.Responder.Values.Intersect(removed));
        ReconciliationDrop[] drops = [.. outcome.Pushed.Envelopes.Select(envelope => envelope.Drop).OfType<ReconciliationDrop>()];
        Assert.IsGreaterThan(1, outcome.Answered.Parts.Length);
        Assert.IsGreaterThan(outcome.Answered.Parts.Length, drops.Length, "No part's tombstones took more than one drop frame.");
        Assert.AreEqual(removed.Length, drops.Sum(drop => drop.Dots.Length));
        ReconciliationCompletion completion = Assert.ContainsSingle(outcome.Pushed.Envelopes.Select(envelope => envelope.Completion).OfType<ReconciliationCompletion>());
        Assert.AreEqual(drops.Length, completion.TransferCount);
    }


    /// <summary>
    /// Asserts that both transfers were cut by the channel and not only by the configured size: no part reaches that
    /// size, there are more parts than it accounts for, and each side asked the other to go on.
    /// </summary>
    /// <typeparam name="TElement">The element type.</typeparam>
    /// <param name="pushed">What the initiator sent.</param>
    /// <param name="answered">What the responder sent.</param>
    private static void AssertHalvedParts<TElement>(SentFrames<TElement> pushed, SentFrames<TElement> answered)
    {
        foreach(SentFrames<TElement> sent in new[] { pushed, answered })
        {
            int[] sizes = [.. sent.Parts.Select(part => part.Entries.Length)];
            Assert.IsGreaterThan(MaxPartEntries, sizes.Sum(), "The transfer must exceed one part of the configured size.");
            Assert.IsLessThan(MaxPartEntries, sizes.Max(), "No part may have the size the channel refused.");
            Assert.IsGreaterThan((sizes.Sum() + MaxPartEntries - 1) / MaxPartEntries, sizes.Length);
            Assert.IsNotEmpty(sent.Envelopes.Where(envelope => envelope.Continue is not null));
        }
    }


    /// <summary>Asserts that both sides ended unfinished and hold sets whose contexts cover their entries.</summary>
    /// <param name="outcome">What the cut exchange left behind.</param>
    private static void AssertCut(RemoveAwareOutcome outcome)
    {
        Assert.AreEqual(AntiEntropySessionState.Incomplete, outcome.InitiatorState);
        Assert.AreEqual(AntiEntropySessionState.Incomplete, outcome.ResponderState);
        Assert.AreEqual(outcome.Initiator, DottedVersionVectorSet<string>.FromState(outcome.Initiator.ToState()));
        Assert.AreEqual(outcome.Responder, DottedVersionVectorSet<string>.FromState(outcome.Responder.ToState()));
    }


    /// <summary>Asserts that both sides completed and hold the expected set.</summary>
    /// <param name="outcome">What the exchange left behind.</param>
    /// <param name="expected">The merge of the two original sets.</param>
    private static void AssertFinished(RemoveAwareOutcome outcome, DottedVersionVectorSet<string> expected)
    {
        Assert.AreEqual(AntiEntropySessionState.Completed, outcome.InitiatorState);
        Assert.AreEqual(AntiEntropySessionState.Completed, outcome.ResponderState);
        Assert.AreEqual(expected, outcome.Initiator);
        Assert.AreEqual(expected, outcome.Responder);
    }


    /// <summary>Runs one remove-aware exchange between two sets over a connection of its own.</summary>
    /// <param name="left">The initiator's set.</param>
    /// <param name="right">The responder's set.</param>
    /// <param name="initiatorMaxFrameLength">The largest frame the initiator's channel writes.</param>
    /// <param name="responderMaxFrameLength">The largest frame the responder's channel writes.</param>
    /// <param name="answerPartsBeforeCut">The number of answer parts after which the connection ends, or null to let the exchange finish.</param>
    /// <param name="pushPartsBeforeCut">The number of push parts after which the connection ends, or null to let the exchange finish.</param>
    private async Task<RemoveAwareOutcome> RunRemoveAwareAsync(
        DottedVersionVectorSet<string> left,
        DottedVersionVectorSet<string> right,
        int initiatorMaxFrameLength,
        int responderMaxFrameLength,
        int? answerPartsBeforeCut,
        int? pushPartsBeforeCut)
    {
        RemoveAwareReconciliationHost initiatorHost = new(left);
        RemoveAwareReconciliationHost responderHost = new(right);
        using AntiEntropySession<DottedEntry<string>> initiator = CreateSession<DottedEntry<string>>(AntiEntropyRole.Initiator, initiatorHost.Items, initiatorHost.LocalContext);
        using AntiEntropySession<DottedEntry<string>> responder = CreateSession<DottedEntry<string>>(AntiEntropyRole.Responder, responderHost.Items, responderHost.LocalContext);
        int batches = ReconciliationPacing.BatchesToDecode(Contract, initiatorHost.Items, responderHost.Items, batchSize: 1);
        SentFrames<DottedEntry<string>> pushed = new();
        SentFrames<DottedEntry<string>> answered = new();
        await RunExchangeAsync(
            CreateSide(initiator, initiatorHost, pushed, initiatorMaxFrameLength, answerPartsBeforeCut),
            CreateSide(responder, responderHost, answered, responderMaxFrameLength, pushPartsBeforeCut),
            RemoveAwareReconciliationSocketTests.Serialize,
            RemoveAwareReconciliationSocketTests.Deserialize,
            batches).ConfigureAwait(false);

        return new RemoveAwareOutcome(initiatorHost.Current, responderHost.Current, initiator.State, responder.State, pushed, answered);
    }


    /// <summary>Creates one end of a remove-aware exchange.</summary>
    /// <param name="session">The session.</param>
    /// <param name="host">Its host.</param>
    /// <param name="sent">Records what the session sends.</param>
    /// <param name="maxFrameLength">The largest frame its channel writes.</param>
    /// <param name="partsBeforeCut">The number of received parts after which the connection ends, or null.</param>
    private static Side<DottedEntry<string>> CreateSide(
        AntiEntropySession<DottedEntry<string>> session,
        RemoveAwareReconciliationHost host,
        SentFrames<DottedEntry<string>> sent,
        int maxFrameLength,
        int? partsBeforeCut)
    {
        return new Side<DottedEntry<string>>(
            session,
            (send, token) => session.RunAsync(
                send,
                host.ResolveDifference,
                host.ReadEntries,
                host.ReadItemDot,
                RemoveAwareReconciliationHost.ReadDot,
                host.ApplyElements,
                host.ApplyDrops,
                host.MergeContext,
                token),
            sent,
            maxFrameLength,
            partsBeforeCut);
    }


    /// <summary>Creates a session that puts up to <see cref="MaxPartEntries"/> entries in one part.</summary>
    /// <typeparam name="TElement">The element type.</typeparam>
    /// <param name="role">The session's role.</param>
    /// <param name="items">The items its host holds.</param>
    /// <param name="localContext">The host's context, or null for an add-only session.</param>
    private static AntiEntropySession<TElement> CreateSession<TElement>(AntiEntropyRole role, IReadOnlyCollection<ReadOnlyMemory<byte>> items, VectorClockState? localContext)
    {
        return new AntiEntropySession<TElement>(
            role,
            Contract,
            items,
            symbolCapacityHint: 1,
            ReconciliationTestLimits.MaxAbsorbedSymbols,
            ReconciliationTestLimits.MaxCounterAdvance,
            MaxPartEntries,
            BaseMemoryPool.Shared,
            localContext);
    }


    /// <summary>
    /// Runs one exchange over a new loopback connection until both runs and both readers have ended. A side whose run
    /// ends hangs up, and a side whose connection delivers nothing more winds its session down, so the end of either
    /// side, a failure included, ends the other.
    /// </summary>
    /// <typeparam name="TElement">The element type.</typeparam>
    /// <param name="initiator">The initiator's end.</param>
    /// <param name="responder">The responder's end.</param>
    /// <param name="serialize">The envelope serializer.</param>
    /// <param name="deserialize">The envelope deserializer.</param>
    /// <param name="batches">The number of batches the initiator's decode takes.</param>
    [SuppressMessage("Usage", "CA2025:Ensure tasks using IDisposable instances complete before the instances are disposed", Justification = "All four tasks are awaited before the connection is disposed.")]
    private async Task RunExchangeAsync<TElement>(
        Side<TElement> initiator,
        Side<TElement> responder,
        SerializeMessageDelegate<ReconciliationEnvelope<TElement>> serialize,
        DeserializeMessageDelegate<ReconciliationEnvelope<TElement>> deserialize,
        int batches)
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        using TcpClient client = new();
        await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, cancellationToken).ConfigureAwait(false);
        using TcpClient server = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);

        Task initiatorRun = RunAndHangUpAsync(initiator, client, serialize, cancellationToken);
        Task responderRun = RunAndHangUpAsync(responder, server, serialize, cancellationToken);
        Task initiatorReader = ForwardAsync(initiator, client, deserialize, batches, cancellationToken);
        Task responderReader = ForwardAsync(responder, server, deserialize, batches, cancellationToken);

        await Task.WhenAll(initiatorRun, responderRun, initiatorReader, responderReader).ConfigureAwait(false);
    }


    /// <summary>Runs a side's session over its channel, records each frame the channel took, and hangs up when the run has ended.</summary>
    /// <typeparam name="TElement">The element type.</typeparam>
    /// <param name="side">The side.</param>
    /// <param name="connection">Its end of the connection.</param>
    /// <param name="serialize">The envelope serializer.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    private static async Task RunAndHangUpAsync<TElement>(Side<TElement> side, TcpClient connection, SerializeMessageDelegate<ReconciliationEnvelope<TElement>> serialize, CancellationToken cancellationToken)
    {
        MessageChannelWriter<ReconciliationEnvelope<TElement>> outbound = new(
            PipeWriter.Create(connection.GetStream(), new StreamPipeWriterOptions(leaveOpen: true)),
            serialize,
            BaseMemoryPool.Shared,
            side.MaxFrameLength);
        try
        {
            await side.Run(
                async (envelope, token) =>
                {
                    await outbound.WriteAsync(envelope, token).ConfigureAwait(false);
                    side.Sent.Add(envelope);
                },
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            connection.Client.Shutdown(SocketShutdown.Send);
        }
    }


    /// <summary>
    /// Hands a side's session each frame its connection delivers, waiting until it is handled, and winds the session
    /// down when the peer hangs up or the part to cut after has been handled. A responder's offer from the peer is
    /// followed by the triggers of the batches the decode takes, each of one symbol so that it fits the small frames.
    /// </summary>
    /// <typeparam name="TElement">The element type.</typeparam>
    /// <param name="side">The side.</param>
    /// <param name="connection">Its end of the connection.</param>
    /// <param name="deserialize">The envelope deserializer.</param>
    /// <param name="batches">The number of batches a responder is triggered for.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    private static async Task ForwardAsync<TElement>(Side<TElement> side, TcpClient connection, DeserializeMessageDelegate<ReconciliationEnvelope<TElement>> deserialize, int batches, CancellationToken cancellationToken)
    {
        MessageChannelReader<ReconciliationEnvelope<TElement>> inbound = new(PipeReader.Create(connection.GetStream(), new StreamPipeReaderOptions(leaveOpen: true)), deserialize);
        int parts = 0;
        try
        {
            await foreach(ReconciliationEnvelope<TElement> envelope in inbound.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                await side.Session.SubmitAndWaitAsync(envelope, cancellationToken).ConfigureAwait(false);
                if(envelope.Offer is not null && side.Session.Role == AntiEntropyRole.Responder)
                {
                    await ReconciliationPacing.TriggerAsync(side.Session, batches, batchSize: 1, cancellationToken).ConfigureAwait(false);
                }

                if(envelope.Elements is not null && ++parts == side.PartsBeforeCut)
                {
                    break;
                }
            }
        }
        finally
        {
            side.Session.Complete();
        }
    }


    /// <summary>
    /// Creates two sets that share an ancestor and have diverged: each side added more entries than one part takes, under
    /// replicas that lie between the other side's, and removed an entry of the ancestor.
    /// </summary>
    private static (DottedVersionVectorSet<string> Left, DottedVersionVectorSet<string> Right) CreateDivergedPair()
    {
        DottedVersionVectorSet<string> ancestor = AddValues(AddValues(DottedVersionVectorSet<string>.Empty, 1, "first", 3), 3, "third", 2);
        DottedVersionVectorSet<string> left = AddValues(AddValues(ancestor, 2, "second", 7), 4, "fourth", 7).RemoveValue("third 0");
        DottedVersionVectorSet<string> right = AddValues(AddValues(AddValues(ancestor, 1, "first late", 3), 3, "third late", 4), 5, "fifth", 4).RemoveValue("first 0");

        return (left, right);
    }


    /// <summary>Adds numbered values to a set under one replica.</summary>
    /// <param name="set">The set.</param>
    /// <param name="replica">The first byte of the replica's id.</param>
    /// <param name="prefix">The start of every value.</param>
    /// <param name="count">The number of values.</param>
    private static DottedVersionVectorSet<string> AddValues(DottedVersionVectorSet<string> set, byte replica, string prefix, int count)
    {
        byte[] id = new byte[ReplicaId.Size];
        id[0] = replica;

        return CreateValues(prefix, count).Aggregate(set, (current, value) => current.Add(ReplicaId.FromSpan(id), value));
    }


    /// <summary>Creates numbered values.</summary>
    /// <param name="prefix">The start of every value.</param>
    /// <param name="count">The number of values.</param>
    private static string[] CreateValues(string prefix, int count)
    {
        return [.. Enumerable.Range(0, count).Select(index => $"{prefix} {index}")];
    }


    /// <summary>Writes the dots of a set's entries.</summary>
    private static string[] DotsOf(DottedVersionVectorSet<string> set)
    {
        return [.. set.ToState().Entries.Select(DotText)];
    }


    /// <summary>Writes the dots of the entries a side sent.</summary>
    private static string[] DotsOf(SentFrames<DottedEntry<string>> sent)
    {
        return [.. sent.Parts.SelectMany(part => part.Entries).Select(entry => DotText(entry.Element))];
    }


    /// <summary>Writes the dot of an entry.</summary>
    private static string DotText(DottedEntry<string> entry)
    {
        return $"{entry.Replica[0]}.{entry.Counter}";
    }


    /// <summary>Runs a session whose frames go to the given transport edge.</summary>
    /// <typeparam name="TElement">The element type.</typeparam>
    /// <param name="send">The outbound transport edge.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    private delegate Task RunSessionDelegate<TElement>(SendReconciliationEnvelopeDelegate<TElement> send, CancellationToken cancellationToken);


    /// <summary>One end of an exchange.</summary>
    /// <typeparam name="TElement">The element type.</typeparam>
    /// <param name="Session">The session.</param>
    /// <param name="Run">Runs the session over its host.</param>
    /// <param name="Sent">Records what the session sends.</param>
    /// <param name="MaxFrameLength">The largest frame its channel writes.</param>
    /// <param name="PartsBeforeCut">The number of received parts after which it ends the connection, or null.</param>
    private sealed record Side<TElement>(AntiEntropySession<TElement> Session, RunSessionDelegate<TElement> Run, SentFrames<TElement> Sent, int MaxFrameLength, int? PartsBeforeCut);


    /// <summary>What a remove-aware exchange left behind.</summary>
    /// <param name="Initiator">The initiator's set.</param>
    /// <param name="Responder">The responder's set.</param>
    /// <param name="InitiatorState">The state the initiator's session ended in.</param>
    /// <param name="ResponderState">The state the responder's session ended in.</param>
    /// <param name="Pushed">What the initiator sent.</param>
    /// <param name="Answered">What the responder sent.</param>
    private sealed record RemoveAwareOutcome(
        DottedVersionVectorSet<string> Initiator,
        DottedVersionVectorSet<string> Responder,
        AntiEntropySessionState InitiatorState,
        AntiEntropySessionState ResponderState,
        SentFrames<DottedEntry<string>> Pushed,
        SentFrames<DottedEntry<string>> Answered);


    /// <summary>The frames one side's channel took. Only the session's loop adds to it, and a test reads it after the run.</summary>
    /// <typeparam name="TElement">The element type.</typeparam>
    private sealed class SentFrames<TElement>
    {
        /// <summary>The recorded envelopes.</summary>
        private List<ReconciliationEnvelope<TElement>> Recorded { get; } = [];

        /// <summary>Every envelope sent, in order.</summary>
        public IReadOnlyList<ReconciliationEnvelope<TElement>> Envelopes => Recorded;

        /// <summary>The parts of the side's elements transfer, in order.</summary>
        public ReconciliationElements<TElement>[] Parts => [.. Recorded.Select(envelope => envelope.Elements).OfType<ReconciliationElements<TElement>>()];


        /// <summary>Records an envelope the channel took whole.</summary>
        /// <param name="envelope">The envelope.</param>
        public void Add(ReconciliationEnvelope<TElement> envelope)
        {
            Recorded.Add(envelope);
        }
    }


    /// <summary>The host of an add-only replica: a set of values, each identified by its digest.</summary>
    /// <param name="start">The values it starts with.</param>
    private sealed class AddOnlyHost(IReadOnlyList<string> start)
    {
        /// <summary>The starting values by the text of their item.</summary>
        private Dictionary<string, string> Pinned { get; } = start.ToDictionary(value => Convert.ToHexString(ItemOf(value).Span), StringComparer.Ordinal);

        /// <summary>The values held now.</summary>
        public HashSet<string> Values { get; } = [.. start];

        /// <summary>The items of the starting values.</summary>
        public ReadOnlyMemory<byte>[] Items { get; } = [.. start.Select(ItemOf)];


        /// <summary>Fetches every decoded item this side does not hold and pushes every one it does.</summary>
        /// <param name="decodedItems">The items of the difference.</param>
        /// <param name="peerContext">The empty clock's state.</param>
        public ReconciliationDifferenceResolution ResolveDifference(IReadOnlyList<ReadOnlyMemory<byte>> decodedItems, VectorClockState peerContext)
        {
            ILookup<bool, ReadOnlyMemory<byte>> byHolder = decodedItems.ToLookup(item => Pinned.ContainsKey(Convert.ToHexString(item.Span)));

            return new ReconciliationDifferenceResolution([.. byHolder[false]], [.. byHolder[true]]);
        }


        /// <summary>Reads the values of items, with null in the place of one this side does not hold.</summary>
        /// <param name="items">The items.</param>
        [SuppressMessage("Performance", "CA1859", Justification = "The return type is that of the delegate this method is the target of.")]
        public IReadOnlyList<ReconciliationElementEntry<string>?> ReadEntries(IReadOnlyList<ReadOnlyMemory<byte>> items)
        {
            return [.. items.Select(item => Pinned.TryGetValue(Convert.ToHexString(item.Span), out string? value) ? new ReconciliationElementEntry<string>(item, value) : null)];
        }


        /// <summary>Adds received values.</summary>
        /// <param name="entries">The received entries.</param>
        /// <param name="foldContext">The empty clock's state.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        public ValueTask ApplyElements(IReadOnlyList<ReconciliationElementEntry<string>> entries, VectorClockState foldContext, CancellationToken cancellationToken)
        {
            Values.UnionWith(entries.Select(entry => entry.Element));

            return ValueTask.CompletedTask;
        }


        /// <summary>Returns the item of a value, the digest of its text.</summary>
        /// <param name="value">The value.</param>
        private static ReadOnlyMemory<byte> ItemOf(string value)
        {
            return SHA256.HashData(Encoding.UTF8.GetBytes(value));
        }
    }
}
