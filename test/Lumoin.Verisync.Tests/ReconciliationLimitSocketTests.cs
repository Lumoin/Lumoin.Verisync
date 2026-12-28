using Lumoin.Base;
using Lumoin.Verisync.Core;
using Lumoin.Verisync.Json;
using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// The limits a session and its channel hold a peer to, over a loopback TCP connection: a symbol stream that never
/// decodes, a counter further ahead than the limit, an offer of another contract, and a transfer too large for one frame.
/// </summary>
[TestClass]
internal sealed class ReconciliationLimitSocketTests
{
    /// <summary>The envelope serializer under test.</summary>
    private static SerializeMessageDelegate<ReconciliationEnvelope<string>> Serialize { get; } =
        ReconciliationJson.CreateEnvelopeSerializer<string>((writer, value) => writer.WriteStringValue(value));

    /// <summary>The envelope deserializer under test.</summary>
    private static DeserializeMessageDelegate<ReconciliationEnvelope<string>> Deserialize { get; } =
        ReconciliationJson.CreateEnvelopeDeserializer<string>(ReconciliationSessionProbe.Contract, element => element.GetString()!);

    /// <summary>The test context supplying cancellation.</summary>
    public TestContext TestContext { get; set; } = null!;


    /// <summary>A responder that streams well-formed symbols which never decode is cut off at the initiator's limit.</summary>
    [TestMethod]
    [SuppressMessage("Usage", "CA2025:Ensure tasks using IDisposable instances complete before the instances are disposed", Justification = "The finally block observes every task before the session and the token source are disposed.")]
    public async Task AnEndlessSymbolStreamIsCutOffAtTheLimitOverASocket()
    {
        const int maxAbsorbedSymbols = 50;
        CancellationToken cancellationToken = TestContext.CancellationToken;
        (TcpClient client, TcpClient server) = await ConnectAsync(cancellationToken).ConfigureAwait(false);
        using AntiEntropySession<string> initiator = new(
            AntiEntropyRole.Initiator,
            ReconciliationSessionProbe.Contract,
            [ReconciliationSessionProbe.SharedItem],
            ReconciliationSessionProbe.BatchSize,
            maxAbsorbedSymbols,
            ReconciliationTestLimits.MaxCounterAdvance,
            ReconciliationTestLimits.MaxTransferPartEntries,
            BaseMemoryPool.Shared);
        List<Task> tasks = [];

        try
        {
            MessageChannelWriter<ReconciliationEnvelope<string>> outbound = CreateWriter(client);
            SendReconciliationEnvelopeDelegate<string> send = async (envelope, token) =>
            {
                await outbound.WriteAsync(envelope, token).ConfigureAwait(false);
                if(envelope.Done is not null)
                {
                    //A stream that decodes was not cut off, and the peer answers nothing after it.
                    initiator.Complete();
                }
            };
            Task run = initiator.RunAsync(send, (_, _) => ReconciliationDifferenceResolution.Empty, _ => [], cancellationToken: cancellationToken);
            Task host = SubmitAllAsync(CreateReader(client), initiator, cancellationToken);

            //The stream's writes may all complete synchronously while the peer keeps reading, so it gets a thread of
            //its own instead of holding this one.
            MessageChannelWriter<ReconciliationEnvelope<string>> hostileOut = CreateWriter(server);
            Task hostile = Task.Run(() => StreamEndlesslyAsync(hostileOut, cancellationToken), cancellationToken);
            tasks.AddRange([run, host, hostile]);

            PeerProtocolException cutOff = await Assert.ThrowsExactlyAsync<PeerProtocolException>(() => run).ConfigureAwait(false);
            Assert.AreEqual(PeerProtocolViolation.SymbolLimitExceeded, cutOff.Violation);
            Assert.AreEqual("The peer's symbol stream passed the maximum of 50 symbols without the difference decoding.", cutOff.Message);
            Assert.IsFalse(initiator.IsConverged);
            Assert.ThrowsExactly<ObjectDisposedException>(() => initiator.DecodedItems);
        }
        finally
        {
            //Closing the connection is what ends the hostile stream and the read loop.
            client.Dispose();
            server.Dispose();
            await Task.WhenAll(tasks).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }


    /// <summary>
    /// A peer runs a whole exchange. Its context with a counter at the limit is accepted by either role and reaches
    /// the merge hook, and the same exchange with a counter past it ends the run before any hook sees it.
    /// </summary>
    /// <param name="role">The role of the session under test.</param>
    /// <param name="excess">How far past the limit the peer's counter stands.</param>
    [TestMethod]
    [DataRow(AntiEntropyRole.Initiator, 0L)]
    [DataRow(AntiEntropyRole.Initiator, 1L)]
    [DataRow(AntiEntropyRole.Responder, 0L)]
    [DataRow(AntiEntropyRole.Responder, 1L)]
    [SuppressMessage("Usage", "CA2025:Ensure tasks using IDisposable instances complete before the instances are disposed", Justification = "The finally block observes every task before the session and the token source are disposed.")]
    public async Task ACounterAdvanceIsHeldToTheLimitOverASocket(AntiEntropyRole role, long excess)
    {
        const long localCounter = 1;
        CancellationToken cancellationToken = TestContext.CancellationToken;
        (TcpClient client, TcpClient server) = await ConnectAsync(cancellationToken).ConfigureAwait(false);
        using ReconciliationSessionProbe probe = new(role, isRemoveAware: true, ReconciliationSessionProbe.SharedItem);
        List<Task> tasks = [];

        try
        {
            MessageChannelWriter<ReconciliationEnvelope<string>> outbound = CreateWriter(server);
            probe.Transport = async (envelope, token) => await outbound.WriteAsync(envelope, token).ConfigureAwait(false);
            Task run = probe.RunAsync(cancellationToken);
            Task host = SubmitAllAsync(CreateReader(server), probe.Session, cancellationToken);
            tasks.AddRange([run, host]);

            //The peer's context names a replica the probe does not know. The frames after it are the peer's side of
            //an exchange over equal sets.
            byte[] unknown = new byte[ReplicaId.Size];
            unknown[0] = 9;
            VectorClockState context = new([new ReplicaCounterEntry([.. unknown], localCounter + ReconciliationTestLimits.MaxCounterAdvance + excess)]);
            MessageChannelWriter<ReconciliationEnvelope<string>> peer = CreateWriter(client);
            await peer.WriteAsync(ReconciliationEnvelope<string>.ForOffer(ReconciliationOffer.FromContract(ReconciliationSessionProbe.Contract)), cancellationToken).ConfigureAwait(false);
            await peer.WriteAsync(ReconciliationEnvelope<string>.ForContext(new ReconciliationContext(context)), cancellationToken).ConfigureAwait(false);
            foreach(ReconciliationEnvelope<string> envelope in RestOfTheExchange(role))
            {
                await peer.WriteAsync(envelope, cancellationToken).ConfigureAwait(false);
            }

            client.Client.Shutdown(SocketShutdown.Send);

            if(excess == 0)
            {
                await run.ConfigureAwait(false);
                Assert.AreEqual(AntiEntropySessionState.Completed, probe.Session.State);
                Assert.IsTrue(probe.Session.IsConverged);
            }
            else
            {
                PeerProtocolException refused = await Assert.ThrowsExactlyAsync<PeerProtocolException>(() => run).ConfigureAwait(false);
                Assert.AreEqual(PeerProtocolViolation.CounterAdvanceExceeded, refused.Violation);
                Assert.AreEqual("The peer's clock advances the largest counter by 1048577, above the maximum of 1048576.", refused.Message);
                Assert.IsFalse(probe.Session.IsConverged);
            }

            Assert.AreEqual(excess == 0 ? 1 : 0, probe.MergeCalls);
            Assert.AreEqual(0, probe.ElementsCalls + probe.DropsCalls);
        }
        finally
        {
            client.Dispose();
            server.Dispose();
            probe.Session.Complete();
            await Task.WhenAll(tasks).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }


    /// <summary>
    /// A connection that ends after the done signal leaves the responder without the initiator's completion, so it
    /// ends incomplete and not converged although nothing was refused. The same exchange with the completion frame
    /// on the wire completes.
    /// </summary>
    /// <param name="isCompleting">Whether the completion frame crosses before the connection ends.</param>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    [SuppressMessage("Usage", "CA2025:Ensure tasks using IDisposable instances complete before the instances are disposed", Justification = "The finally block observes every task before the session and the token source are disposed.")]
    public async Task AConnectionDroppedAfterTheDoneSignalLeavesTheResponderIncomplete(bool isCompleting)
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        (TcpClient client, TcpClient server) = await ConnectAsync(cancellationToken).ConfigureAwait(false);
        using ReconciliationSessionProbe responder = new(AntiEntropyRole.Responder, isRemoveAware: true, ReconciliationSessionProbe.SharedItem);
        List<Task> tasks = [];

        try
        {
            MessageChannelWriter<ReconciliationEnvelope<string>> outbound = CreateWriter(server);
            responder.Transport = async (envelope, token) => await outbound.WriteAsync(envelope, token).ConfigureAwait(false);
            Task run = responder.RunAsync(cancellationToken);
            Task host = SubmitAllAsync(CreateReader(server), responder.Session, cancellationToken);
            tasks.AddRange([run, host]);

            MessageChannelWriter<ReconciliationEnvelope<string>> peer = CreateWriter(client);
            await peer.WriteAsync(ReconciliationEnvelope<string>.ForOffer(ReconciliationOffer.FromContract(ReconciliationSessionProbe.Contract)), cancellationToken).ConfigureAwait(false);
            await peer.WriteAsync(ReconciliationEnvelope<string>.ForContext(new ReconciliationContext(ReconciliationSessionProbe.Context)), cancellationToken).ConfigureAwait(false);
            foreach(ReconciliationEnvelope<string> envelope in RestOfTheExchange(AntiEntropyRole.Responder).Where(envelope => isCompleting || envelope.Completion is null))
            {
                await peer.WriteAsync(envelope, cancellationToken).ConfigureAwait(false);
            }

            client.Client.Shutdown(SocketShutdown.Send);
            await Task.WhenAll(host, run).ConfigureAwait(false);

            Assert.AreEqual(isCompleting ? AntiEntropySessionState.Completed : AntiEntropySessionState.Incomplete, responder.Session.State);
            Assert.AreEqual(isCompleting, responder.Session.IsConverged);
            Assert.IsNull(responder.Session.Refusal);
            Assert.AreEqual(isCompleting ? 1 : 0, responder.MergeCalls);
        }
        finally
        {
            client.Dispose();
            server.Dispose();
            responder.Session.Complete();
            await Task.WhenAll(tasks).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }


    /// <summary>
    /// The frames a peer sends after its opening in an exchange over equal sets, when the session under test has the
    /// given role.
    /// </summary>
    private static IReadOnlyList<ReconciliationEnvelope<string>> RestOfTheExchange(AntiEntropyRole role)
    {
        if(role == AntiEntropyRole.Responder)
        {
            return
            [
                ReconciliationEnvelope<string>.ForDone(new ReconciliationDone(1)),
                ReconciliationEnvelope<string>.ForCompletion(new ReconciliationCompletion(0))
            ];
        }

        using ReconciliationEncoder encoder = new(ReconciliationSessionProbe.Contract, ReconciliationInjectivityEnforcement.None, BaseMemoryPool.Shared, ReconciliationCapacityHint.None);
        encoder.Add(ReconciliationSessionProbe.SharedItem.Span);

        return
        [
            ReconciliationEnvelope<string>.ForSymbols(new ReconciliationSymbolBatch(0, [encoder.ProduceNext()])),
            ReconciliationEnvelope<string>.ForCompletionAnswer(ReconciliationCompletionAnswer.Landed)
        ];
    }


    /// <summary>A well-formed offer of another contract crosses the codec, and the serving end answers it with words before it hangs up.</summary>
    [TestMethod]
    [SuppressMessage("Usage", "CA2025:Ensure tasks using IDisposable instances complete before the instances are disposed", Justification = "The finally block observes every task before the session and the token source are disposed.")]
    public async Task AMismatchedOfferIsAnsweredWithWordsOverASocket()
    {
        ReconciliationContract otherContract = new(ReconciliationItemDomain.Structural, 8, 8, ReconciliationContract.WellKnownChecksumKeyLow, ReconciliationContract.WellKnownChecksumKeyHigh ^ 1UL);
        CancellationToken cancellationToken = TestContext.CancellationToken;
        (TcpClient client, TcpClient server) = await ConnectAsync(cancellationToken).ConfigureAwait(false);
        using ReconciliationSessionProbe responder = new(AntiEntropyRole.Responder, isRemoveAware: false, ReconciliationSessionProbe.SharedItem);
        List<Task> tasks = [];

        try
        {
            MessageChannelWriter<ReconciliationEnvelope<string>> outbound = CreateWriter(server);
            responder.Transport = async (envelope, token) => await outbound.WriteAsync(envelope, token).ConfigureAwait(false);
            Task run = responder.RunAsync(cancellationToken);
            Task host = SubmitAllAsync(CreateReader(server), responder.Session, cancellationToken);
            tasks.AddRange([run, host]);

            MessageChannelReader<ReconciliationEnvelope<string>> inbound = CreateReader(client);
            await CreateWriter(client).WriteAsync(ReconciliationEnvelope<string>.ForOffer(ReconciliationOffer.FromContract(otherContract)), cancellationToken).ConfigureAwait(false);
            client.Client.Shutdown(SocketShutdown.Send);
            await host.ConfigureAwait(false);

            PeerProtocolException mismatch = await Assert.ThrowsExactlyAsync<PeerProtocolException>(() => run).ConfigureAwait(false);
            Assert.AreEqual(PeerProtocolViolation.ContractMismatch, mismatch.Violation);
            server.Client.Shutdown(SocketShutdown.Send);

            List<ReconciliationEnvelope<string>> received = [];
            await foreach(ReconciliationEnvelope<string> envelope in inbound.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                received.Add(envelope);
            }

            Assert.HasCount(2, received);
            Assert.IsNotNull(received[0].Offer);
            Assert.AreEqual("The offer does not match the serving end's reconciliation contract.", received[1].CompletionAnswer?.Refusal);
        }
        finally
        {
            client.Dispose();
            server.Dispose();
            responder.Session.Complete();
            await Task.WhenAll(tasks).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }


    /// <summary>
    /// A pushed entry one byte larger than the initiator's channel carries ends both ends refused, the peer holding the
    /// words the initiator reports, and with that one byte allowed the same exchange lands.
    /// </summary>
    [TestMethod]
    public async Task AnEntryTooLargeForAFrameIsRefusedToThePeerOverASocket()
    {
        ReconciliationElementEntry<string> entry = new(ReconciliationSessionProbe.InitiatorItem, new string('x', 2000));
        ArrayBufferWriter<byte> frame = new();
        Serialize(ReconciliationEnvelope<string>.ForElements(new ReconciliationElements<string>([entry], isLast: true)), frame);
        int entryLength = frame.WrittenCount;

        using(ReconciliationSessionProbe initiator = CreatePushingInitiator(entry))
        using(ReconciliationSessionProbe responder = new(AntiEntropyRole.Responder, isRemoveAware: false, ReconciliationSessionProbe.SharedItem))
        {
            ReconciliationTransferTooLargeException tooLarge = await Assert.ThrowsExactlyAsync<ReconciliationTransferTooLargeException>(
                () => RunExchangeAsync(initiator, responder, entryLength - 1)).ConfigureAwait(false);

            Assert.AreEqual(1, tooLarge.ItemCount);
            Assert.AreEqual(entryLength, tooLarge.Length);
            Assert.AreEqual(entryLength - 1, tooLarge.MaxFrameLength);
            Assert.AreEqual(AntiEntropySessionState.Refused, initiator.Session.State);
            Assert.AreEqual(AntiEntropySessionState.Refused, responder.Session.State);
            Assert.AreEqual(tooLarge.Message, responder.Session.Refusal);
            Assert.IsFalse(responder.Session.IsConverged);
            Assert.AreEqual(0, responder.ElementsCalls);
        }

        using(ReconciliationSessionProbe initiator = CreatePushingInitiator(entry))
        using(ReconciliationSessionProbe responder = new(AntiEntropyRole.Responder, isRemoveAware: false, ReconciliationSessionProbe.SharedItem))
        {
            await RunExchangeAsync(initiator, responder, entryLength).ConfigureAwait(false);

            Assert.AreEqual(AntiEntropySessionState.Completed, initiator.Session.State);
            Assert.AreEqual(AntiEntropySessionState.Completed, responder.Session.State);
            Assert.AreEqual(1, responder.ElementsCalls);
        }
    }


    /// <summary>
    /// Runs one exchange over a fresh connection whose initiator writes frames up to a limit, until both runs have
    /// ended, and rethrows the initiator's failure once the responder has read everything it sent.
    /// </summary>
    [SuppressMessage("Usage", "CA2025:Ensure tasks using IDisposable instances complete before the instances are disposed", Justification = "The finally block observes every task before the token source and the callers' sessions are disposed.")]
    private async Task RunExchangeAsync(ReconciliationSessionProbe initiator, ReconciliationSessionProbe responder, int initiatorMaxFrameLength)
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        (TcpClient client, TcpClient server) = await ConnectAsync(cancellationToken).ConfigureAwait(false);
        List<Task> tasks = [];

        try
        {
            MessageChannelWriter<ReconciliationEnvelope<string>> initiatorOut = CreateWriter(client, initiatorMaxFrameLength);
            MessageChannelWriter<ReconciliationEnvelope<string>> responderOut = CreateWriter(server);
            initiator.Transport = async (envelope, token) => await initiatorOut.WriteAsync(envelope, token).ConfigureAwait(false);
            responder.Transport = async (envelope, token) => await responderOut.WriteAsync(envelope, token).ConfigureAwait(false);

            Task initiatorRun = initiator.RunAsync(cancellationToken);
            Task responderRun = responder.RunAsync(cancellationToken);
            Task initiatorHost = SubmitAllAsync(CreateReader(client), initiator.Session, cancellationToken);
            Task responderHost = ServeAsync(CreateReader(server), responder, initiator.Items, cancellationToken);
            tasks.AddRange([initiatorRun, responderRun, initiatorHost, responderHost]);

            await ReconciliationPacing.EndInitiatorAsync(initiator.Session, initiatorRun, responderRun).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            client.Client.Shutdown(SocketShutdown.Send);
            await Task.WhenAll(responderHost, responderRun).ConfigureAwait(false);
            await initiatorRun.ConfigureAwait(false);
        }
        finally
        {
            client.Dispose();
            server.Dispose();
            initiator.Session.Complete();
            responder.Session.Complete();
            await Task.WhenAll(tasks).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }


    /// <summary>Opens with a matching offer, then streams the symbols of a set far larger than the limit covers until the connection ends.</summary>
    private static async Task StreamEndlesslyAsync(MessageChannelWriter<ReconciliationEnvelope<string>> outbound, CancellationToken cancellationToken)
    {
        using ReconciliationEncoder encoder = new(ReconciliationSessionProbe.Contract, ReconciliationInjectivityEnforcement.None, BaseMemoryPool.Shared, ReconciliationCapacityHint.None);
        for(int number = 1; number <= 2000; number++)
        {
            encoder.Add(CreateItem(number).Span);
        }

        await outbound.WriteAsync(ReconciliationEnvelope<string>.ForOffer(ReconciliationOffer.FromContract(ReconciliationSessionProbe.Contract)), cancellationToken).ConfigureAwait(false);
        for(int start = 0; ; start += ReconciliationSessionProbe.BatchSize)
        {
            ReconciliationSymbol[] symbols = new ReconciliationSymbol[ReconciliationSessionProbe.BatchSize];
            for(int index = 0; index < symbols.Length; index++)
            {
                symbols[index] = encoder.ProduceNext();
            }

            await outbound.WriteAsync(ReconciliationEnvelope<string>.ForSymbols(new ReconciliationSymbolBatch(start, [.. symbols])), cancellationToken).ConfigureAwait(false);
        }
    }


    /// <summary>Submits every frame a connection delivers and winds the session down when it ends.</summary>
    private static async Task SubmitAllAsync(MessageChannelReader<ReconciliationEnvelope<string>> inbound, AntiEntropySession<string> session, CancellationToken cancellationToken)
    {
        try
        {
            await foreach(ReconciliationEnvelope<string> envelope in inbound.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                await session.SubmitAsync(envelope, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            session.Complete();
        }
    }


    /// <summary>Submits every frame to the responder and queues the batches the initiator needs once its offer is queued.</summary>
    private static async Task ServeAsync(MessageChannelReader<ReconciliationEnvelope<string>> inbound, ReconciliationSessionProbe responder, IReadOnlyList<ReadOnlyMemory<byte>> initiatorItems, CancellationToken cancellationToken)
    {
        try
        {
            await foreach(ReconciliationEnvelope<string> envelope in inbound.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                await responder.SubmitAsync(envelope, cancellationToken).ConfigureAwait(false);
                if(envelope.Offer is not null)
                {
                    await responder.TriggerDecodeAsync(initiatorItems, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            responder.Session.Complete();
        }
    }


    /// <summary>Creates an initiator that resolves its difference by pushing the given entry.</summary>
    private static ReconciliationSessionProbe CreatePushingInitiator(ReconciliationElementEntry<string> entry)
    {
        return new ReconciliationSessionProbe(AntiEntropyRole.Initiator, isRemoveAware: false, ReconciliationSessionProbe.SharedItem)
        {
            Resolution = new ReconciliationDifferenceResolution([], [entry.Item]),
            EntriesReader = _ => [entry]
        };
    }


    /// <summary>Creates the item with the given number.</summary>
    private static ReadOnlyMemory<byte> CreateItem(int number)
    {
        byte[] item = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(item, number);

        return item;
    }


    /// <summary>Opens a loopback connection.</summary>
    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "The caller disposes both ends.")]
    private static async Task<(TcpClient Client, TcpClient Server)> ConnectAsync(CancellationToken cancellationToken)
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        TcpClient client = new();
        await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, cancellationToken).ConfigureAwait(false);
        TcpClient server = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);

        return (client, server);
    }


    /// <summary>Creates a framed writer that leaves the connection open.</summary>
    private static MessageChannelWriter<ReconciliationEnvelope<string>> CreateWriter(TcpClient connection, int maxFrameLength = MessageChannel.DefaultMaxFrameLength)
    {
        return new MessageChannelWriter<ReconciliationEnvelope<string>>(PipeWriter.Create(connection.GetStream(), new StreamPipeWriterOptions(leaveOpen: true)), Serialize, BaseMemoryPool.Shared, maxFrameLength);
    }


    /// <summary>Creates a framed reader that leaves the connection open.</summary>
    private static MessageChannelReader<ReconciliationEnvelope<string>> CreateReader(TcpClient connection)
    {
        return new MessageChannelReader<ReconciliationEnvelope<string>>(PipeReader.Create(connection.GetStream(), new StreamPipeReaderOptions(leaveOpen: true)), Deserialize);
    }
}
