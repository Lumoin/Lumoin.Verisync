using Lumoin.Base;
using Lumoin.Verisync.Core;
using Lumoin.Verisync.Json;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// End-to-end proof that REMOVE-AWARE (dot-cloud) reconciliation converges over a real localhost socket, not
/// only in-process. It is the missing companion to <see cref="AntiEntropySocketTests"/> and
/// <see cref="ReconciliationSocketTests"/> (which prove the add-only path over a socket) and to
/// <see cref="RemoveAwareReconciliationLawTests"/> (which proves the merge law in-process with direct
/// <see cref="AntiEntropySession{TElement}.SubmitAsync"/>, never serializing). Two diverged
/// <see cref="DottedVersionVectorSet{T}"/> snapshots reconcile through the full phase-3 session over a duplex
/// TCP connection, so the new causal-context, drop, and session completion frames — and the per-entry
/// <see cref="DottedEntry{T}"/> element payload — all cross the <see cref="ReconciliationJson"/> codec and the
/// framed transport. Both replicas must reach <see cref="DottedVersionVectorSet{T}.Merge(DottedVersionVectorSet{T})"/>,
/// including the resurrection guard: an entry the initiator observed-and-removed while the responder still holds
/// it must not come back — and both must reach the merged causal context in this single session, since the
/// completion frame lets the responder fold the initiator's exchanged context. A frame census on the send
/// delegates asserts the context, drop, and completion frames actually crossed the wire, so the proof cannot
/// pass through the add-only degeneracy. The classification host is the shared
/// <see cref="RemoveAwareReconciliationHost"/>, identical to the law tests; the difference under test here is
/// the serializing transport.
/// </summary>
[TestClass]
internal sealed class RemoveAwareReconciliationSocketTests
{
    private const int BatchSize = 4;

    private const string ResurrectionProbe = "ghost";

    private static ReconciliationContract Contract { get; } = ReconciliationContract.ContentHashDefault;

    /// <summary>
    /// The element is a dotted entry, so the wire codec ships its replica, counter, and value; the remove-aware
    /// session carries dotted entries (not bare values) precisely because the dot is what the merge classifies.
    /// </summary>
    internal static SerializeMessageDelegate<ReconciliationEnvelope<DottedEntry<string>>> Serialize { get; } =
        ReconciliationJson.CreateEnvelopeSerializer<DottedEntry<string>>(WriteEntry);

    /// <summary>Reads what <see cref="Serialize"/> writes.</summary>
    internal static DeserializeMessageDelegate<ReconciliationEnvelope<DottedEntry<string>>> Deserialize { get; } =
        ReconciliationJson.CreateEnvelopeDeserializer<DottedEntry<string>>(Contract, ReadEntry);

    private static ReplicaId R1 { get; } = Replica(1);

    private static ReplicaId R2 { get; } = Replica(2);

    private static ReplicaId R3 { get; } = Replica(3);

    public TestContext TestContext { get; set; } = null!;


    [TestMethod]
    public async Task MixedRemoveAwareDivergenceConvergesToTheMergeOverASocket()
    {
        //A mixed divergence with the resurrection probe: the responder mints and keeps "ghost" under R3, the
        //initiator observes that exact dot then removes it and adds "delta", and the responder adds "zeta". The
        //causal merge drops the ghost on both sides, so neither replica may resurrect it across the wire.
        DottedVersionVectorSet<string> ancestor = DottedVersionVectorSet<string>.Empty.Add(R1, "alpha").Add(R1, "beta").Add(R1, "gamma");
        DottedVersionVectorSet<string> withProbe = ancestor.Add(R3, ResurrectionProbe);
        DottedVersionVectorSet<string> initiatorStart = withProbe.Add(R2, "delta").RemoveValue(ResurrectionProbe);
        DottedVersionVectorSet<string> responderStart = withProbe.Add(R3, "zeta");

        DottedVersionVectorSet<string> expected = initiatorStart.Merge(responderStart);
        Assert.DoesNotContain(ResurrectionProbe, expected.Values);

        RoundOutcome outcome = await RunRoundAsync(initiatorStart, responderStart).ConfigureAwait(false);

        Assert.AreEqual(expected, outcome.Initiator);
        Assert.AreEqual(expected, outcome.Responder);
        Assert.DoesNotContain(ResurrectionProbe, outcome.Initiator.Values);
        Assert.DoesNotContain(ResurrectionProbe, outcome.Responder.Values);

        //One session converges BOTH contexts over the wire. On this mixed shape the responder's apply-coupled
        //folds already reach the merged context, so this asserts end-state convergence and the frame census
        //below asserts the completion crossed; the fold DIRECTION (only the frame can move a responder that
        //applied nothing) is pinned in-process by the ContextLaw one-session convergence law.
        Assert.AreEqual(expected.Context, outcome.Initiator.Context);
        Assert.AreEqual(expected.Context, outcome.Responder.Context);

        //The remove-aware frames really crossed the serialized socket — this did not collapse to the add-only
        //path: both sides shipped their causal context, at least one drop frame carried a removed dot, and the
        //initiator's completion frame crossed to close the session.
        Assert.IsGreaterThan(0, outcome.ContextFramesCrossed, "No causal-context frame crossed; the session ran add-only.");
        Assert.IsGreaterThan(0, outcome.DropFramesCrossed, "No drop frame crossed; the observed remove never propagated over the wire.");
        Assert.IsGreaterThan(0, outcome.CompletionFramesCrossed, "No completion frame crossed; the responder never received the initiator's verified-complete signal.");
    }


    /// <summary>
    /// Counters above 2^32 cross the socket whole in the context, the fetched and pushed entries, and the drop: both
    /// sides end at the merge and mint their next dots past them.
    /// </summary>
    [TestMethod]
    public async Task CountersAboveThe32BitRangeCrossASocketIntact()
    {
        const long high = (1L << 40) + 1;
        DottedVersionVectorSet<string> ancestor = DottedVersionVectorSet<string>.FromState(new DottedVersionVectorSetState<string>(
            new VectorClockState([new ReplicaCounterEntry(Bytes(R1), high), new ReplicaCounterEntry(Bytes(R3), high)]),
            [new DottedEntry<string>(Bytes(R1), high, "alpha"), new DottedEntry<string>(Bytes(R3), high, ResurrectionProbe)]));
        DottedVersionVectorSet<string> initiatorStart = ancestor.Add(R1, "delta").RemoveValue(ResurrectionProbe);
        DottedVersionVectorSet<string> responderStart = ancestor.Add(R3, "zeta");
        DottedVersionVectorSet<string> expected = initiatorStart.Merge(responderStart);

        RoundOutcome outcome = await RunRoundAsync(initiatorStart, responderStart).ConfigureAwait(false);

        Assert.AreEqual(expected, outcome.Initiator);
        Assert.AreEqual(expected, outcome.Responder);
        Assert.AreEqual(high + 1, outcome.Responder.Context[R1]);
        Assert.AreEqual(high + 1, outcome.Initiator.Context[R3]);
        Assert.Contains(high + 1, outcome.Responder.ToState().Entries.Where(entry => entry.Value == "delta").Select(entry => entry.Counter));
        Assert.Contains(high + 1, outcome.Initiator.ToState().Entries.Where(entry => entry.Value == "zeta").Select(entry => entry.Counter));
        Assert.AreEqual(high + 2, outcome.Responder.Add(R1, "after").Context[R1]);
        Assert.AreEqual(2, outcome.ContextFramesCrossed);
        Assert.IsGreaterThan(0, outcome.DropFramesCrossed, "No drop frame crossed, so no drop counter was carried.");
    }


    /// <summary>
    /// Stands up one fresh duplex loopback connection, runs one full remove-aware initiator/responder session
    /// to convergence with every frame serialized through the codec, and returns both converged sets plus the
    /// context and drop frame counts the send delegates observed.
    /// </summary>
    /// <remarks>
    /// The listener, client, and server are disposed in the finally even when the proof fails mid-flight; the
    /// wind-down mirrors AntiEntropySocketTests exactly.
    /// </remarks>
    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "The listener, client, and server are all disposed in the finally block.")]
    [SuppressMessage("Usage", "CA2025:Ensure tasks using IDisposable instances complete before the instances are disposed", Justification = "The initiator run task is awaited before the finally, and the responder run and both reader tasks are observed through SwallowAsync in the finally; every session-touching task has completed before the sessions and the linked token source are disposed.")]
    private async Task<RoundOutcome> RunRoundAsync(DottedVersionVectorSet<string> initiatorStart, DottedVersionVectorSet<string> responderStart)
    {
        TcpListener listener = new(IPAddress.Loopback, 0);
        TcpClient? client = null;
        TcpClient? server = null;
        Task? initiatorReader = null;
        Task? responderReader = null;
        Task? responderRun = null;
        AntiEntropySession<DottedEntry<string>>? initiatorSession = null;
        AntiEntropySession<DottedEntry<string>>? responderSession = null;

        CancellationToken cancellationToken = TestContext.CancellationToken;

        try
        {
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;

            Task<TcpClient> acceptTask = listener.AcceptTcpClientAsync(cancellationToken).AsTask();
            client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port, cancellationToken).ConfigureAwait(false);
            server = await acceptTask.ConfigureAwait(false);

            NetworkStream clientStream = client.GetStream();
            NetworkStream serverStream = server.GetStream();

            MessageChannelWriter<ReconciliationEnvelope<DottedEntry<string>>> initiatorOut = new(PipeWriter.Create(clientStream, new StreamPipeWriterOptions(leaveOpen: true)), Serialize, BaseMemoryPool.Shared);
            MessageChannelReader<ReconciliationEnvelope<DottedEntry<string>>> initiatorIn = new(PipeReader.Create(clientStream), Deserialize);
            MessageChannelWriter<ReconciliationEnvelope<DottedEntry<string>>> responderOut = new(PipeWriter.Create(serverStream, new StreamPipeWriterOptions(leaveOpen: true)), Serialize, BaseMemoryPool.Shared);
            MessageChannelReader<ReconciliationEnvelope<DottedEntry<string>>> responderIn = new(PipeReader.Create(serverStream), Deserialize);

            RemoveAwareReconciliationHost initiatorHost = new(initiatorStart);
            RemoveAwareReconciliationHost responderHost = new(responderStart);

            //Both sessions are remove-aware: the optional local context pins each replica's causal frontier so the
            //session ships it after the offer and the host can classify decoded dots against the peer's.
            AntiEntropySession<DottedEntry<string>> initiator = new(AntiEntropyRole.Initiator, Contract, initiatorHost.Items, BatchSize, ReconciliationTestLimits.MaxAbsorbedSymbols, ReconciliationTestLimits.MaxCounterAdvance, ReconciliationTestLimits.MaxTransferPartEntries, BaseMemoryPool.Shared, localContext: initiatorHost.LocalContext);
            AntiEntropySession<DottedEntry<string>> responder = new(AntiEntropyRole.Responder, Contract, responderHost.Items, BatchSize, ReconciliationTestLimits.MaxAbsorbedSymbols, ReconciliationTestLimits.MaxCounterAdvance, ReconciliationTestLimits.MaxTransferPartEntries, BaseMemoryPool.Shared, localContext: responderHost.LocalContext);
            initiatorSession = initiator;
            responderSession = responder;

            FrameCensus census = new();
            SendReconciliationEnvelopeDelegate<DottedEntry<string>> initiatorSend = census.Wrap(initiatorOut);
            SendReconciliationEnvelopeDelegate<DottedEntry<string>> responderSend = census.Wrap(responderOut);

            Task initiatorRun = initiator.RunAsync(
                initiatorSend,
                initiatorHost.ResolveDifference,
                initiatorHost.ReadEntries,
                initiatorHost.ReadItemDot,
                RemoveAwareReconciliationHost.ReadDot,
                initiatorHost.ApplyElements,
                applyDrops: initiatorHost.ApplyDrops,
                mergeContext: initiatorHost.MergeContext,
                cancellationToken: cancellationToken);

            responderRun = responder.RunAsync(
                responderSend,
                null,
                responderHost.ReadEntries,
                responderHost.ReadItemDot,
                RemoveAwareReconciliationHost.ReadDot,
                responderHost.ApplyElements,
                applyDrops: responderHost.ApplyDrops,
                mergeContext: responderHost.MergeContext,
                cancellationToken: cancellationToken);

            initiatorReader = ForwardInboundAsync(initiatorIn, initiator, cancellationToken);
            int batches = ReconciliationPacing.BatchesToDecode(Contract, initiatorHost.Items, responderHost.Items, BatchSize);
            responderReader = ForwardInboundAndTriggerAsync(responderIn, responder, batches, cancellationToken);

            await ReconciliationPacing.EndInitiatorAsync(initiator, initiatorRun, responderRun).ConfigureAwait(false);

            await initiatorOut.CompleteAsync().ConfigureAwait(false);
            client.Client.Shutdown(SocketShutdown.Send);
            await responderReader.ConfigureAwait(false);

            responder.Complete();
            await responderRun.ConfigureAwait(false);

            await initiatorReader.ConfigureAwait(false);

            return new RoundOutcome(initiatorHost.Current, responderHost.Current, census.ContextFrames, census.DropFrames, census.CompletionFrames);
        }
        finally
        {
            client?.Dispose();
            server?.Dispose();
            listener.Dispose();

            responderSession?.Complete();
            await SwallowAsync(responderRun).ConfigureAwait(false);
            await SwallowAsync(responderReader).ConfigureAwait(false);
            await SwallowAsync(initiatorReader).ConfigureAwait(false);

            initiatorSession?.Dispose();
            responderSession?.Dispose();
        }
    }


    /// <summary>
    /// Awaits a wind-down task, swallowing the failure shapes that socket disposal and cancellation induce so
    /// the original round failure stays the surfaced cause.
    /// </summary>
    private static async Task SwallowAsync(Task? task)
    {
        if(task is null)
        {
            return;
        }

        try
        {
            await task.ConfigureAwait(false);
        }
        catch(Exception exception) when(exception is OperationCanceledException or InvalidOperationException or PeerProtocolException or IOException or ObjectDisposedException or SocketException or MessageDeserializationException)
        {
        }
    }


    /// <summary>
    /// Reads framed envelopes off one inbound channel and forwards each to the owning session's producer queue;
    /// the loop ends when the peer completes its writer. However it ends, the session is then wound down, because no
    /// further frame reaches it.
    /// </summary>
    private static async Task ForwardInboundAsync(MessageChannelReader<ReconciliationEnvelope<DottedEntry<string>>> inbound, AntiEntropySession<DottedEntry<string>> session, CancellationToken cancellationToken)
    {
        try
        {
            await foreach(ReconciliationEnvelope<DottedEntry<string>> envelope in inbound.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                await session.SubmitAsync(envelope, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            session.Complete();
        }
    }


    /// <summary>
    /// Forwards inbound envelopes to the responder and queues the batches the initiator's decode takes directly
    /// behind its offer.
    /// </summary>
    private static async Task ForwardInboundAndTriggerAsync(MessageChannelReader<ReconciliationEnvelope<DottedEntry<string>>> inbound, AntiEntropySession<DottedEntry<string>> responder, int batches, CancellationToken cancellationToken)
    {
        try
        {
            await foreach(ReconciliationEnvelope<DottedEntry<string>> envelope in inbound.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                await responder.SubmitAsync(envelope, cancellationToken).ConfigureAwait(false);
                if(envelope.Offer is not null)
                {
                    await ReconciliationPacing.TriggerAsync(responder, batches, BatchSize, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            responder.Complete();
        }
    }


    /// <summary>
    /// Writes a dotted entry as its replica hex, counter, and value; the deserializer reads it back and
    /// rebuilds the entry, so the per-entry payload round-trips through the codec exactly as the fetch/elements
    /// frames need.
    /// </summary>
    private static void WriteEntry(Utf8JsonWriter writer, DottedEntry<string> entry)
    {
        writer.WriteStartObject();
        writer.WriteString("replica", Convert.ToHexStringLower(entry.Replica.AsSpan()));
        writer.WriteNumber("counter", entry.Counter);
        writer.WriteString("value", entry.Value);
        writer.WriteEndObject();
    }


    private static DottedEntry<string> ReadEntry(JsonElement element)
    {
        ImmutableArray<byte> replica = ImmutableArray.Create(Convert.FromHexString(element.GetProperty("replica").GetString()!));
        long counter = element.GetProperty("counter").GetInt64();
        string value = element.GetProperty("value").GetString()!;

        return new DottedEntry<string>(replica, counter, value);
    }


    /// <summary>A replica's bytes.</summary>
    private static ImmutableArray<byte> Bytes(ReplicaId replica) => ImmutableArray.Create(replica.AsSpan());


    private static ReplicaId Replica(byte id)
    {
        Span<byte> buffer = stackalloc byte[ReplicaId.Size];
        buffer[0] = id;

        return ReplicaId.FromSpan(buffer);
    }


    private readonly record struct RoundOutcome(DottedVersionVectorSet<string> Initiator, DottedVersionVectorSet<string> Responder, int ContextFramesCrossed, int DropFramesCrossed, int CompletionFramesCrossed);


    /// <summary>
    /// Counts the causal-context and drop frames a wrapped send delegate carries before forwarding to the
    /// channel writer, so the test can prove the remove-aware payloads actually crossed the serialized socket.
    /// </summary>
    /// <remarks>
    /// The session serializes its sends through the single consumer loop, but both sides share one census, so
    /// the counters move under Interlocked.
    /// </remarks>
    private sealed class FrameCensus
    {
        private int contextFrames;
        private int dropFrames;
        private int completionFrames;


        public int ContextFrames => Volatile.Read(ref contextFrames);

        public int DropFrames => Volatile.Read(ref dropFrames);

        public int CompletionFrames => Volatile.Read(ref completionFrames);


        public SendReconciliationEnvelopeDelegate<DottedEntry<string>> Wrap(MessageChannelWriter<ReconciliationEnvelope<DottedEntry<string>>> writer)
        {
            return async (envelope, cancellationToken) =>
            {
                if(envelope.Context is not null)
                {
                    Interlocked.Increment(ref contextFrames);
                }

                if(envelope.Drop is not null)
                {
                    Interlocked.Increment(ref dropFrames);
                }

                if(envelope.Completion is not null)
                {
                    Interlocked.Increment(ref completionFrames);
                }

                await writer.WriteAsync(envelope, cancellationToken).ConfigureAwait(false);
            };
        }
    }
}
