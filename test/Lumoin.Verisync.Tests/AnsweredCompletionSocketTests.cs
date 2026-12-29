using Lumoin.Base;
using Lumoin.Verisync.Core;
using Lumoin.Verisync.Json;
using System.Diagnostics.CodeAnalysis;
using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// The answered completion over a loopback TCP connection: every frame crosses the JSON codec and the framed
/// channel, and each end's host submits what it reads and winds its session down when its read loop ends.
/// </summary>
[TestClass]
internal sealed class AnsweredCompletionSocketTests
{
    /// <summary>The words a refusing host uses, with characters the codec has to escape or encode.</summary>
    private const string Words = "The write exceeds the \"tenant\" quota \U0001F600.";

    /// <summary>The envelope serializer under test.</summary>
    private static SerializeMessageDelegate<ReconciliationEnvelope<string>> Serialize { get; } =
        ReconciliationJson.CreateEnvelopeSerializer<string>((writer, value) => writer.WriteStringValue(value));

    /// <summary>The envelope deserializer under test.</summary>
    private static DeserializeMessageDelegate<ReconciliationEnvelope<string>> Deserialize { get; } =
        ReconciliationJson.CreateEnvelopeDeserializer<string>(ReconciliationSessionProbe.Contract, element => element.GetString()!);

    /// <summary>The test context supplying cancellation.</summary>
    public TestContext TestContext { get; set; } = null!;


    /// <summary>A landed exchange completes and converges both ends.</summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ALandedExchangeCompletesBothEndsOverASocket(bool isRemoveAware)
    {
        (ReconciliationSessionProbe initiator, ReconciliationSessionProbe responder) = ReconciliationSessionProbe.CreatePair(isRemoveAware);
        using(initiator)
        using(responder)
        {
            await RunExchangeAsync(initiator, responder, answersCompletion: true).ConfigureAwait(false);

            Assert.AreEqual(AntiEntropySessionState.Completed, initiator.Session.State);
            Assert.IsTrue(initiator.Session.IsConverged);
            Assert.IsNull(initiator.Session.Refusal);
            Assert.AreEqual(AntiEntropySessionState.Completed, responder.Session.State);
            Assert.IsTrue(responder.Session.IsConverged);
            Assert.AreEqual(1, responder.ElementsCalls);
            Assert.AreEqual(isRemoveAware ? 1 : 0, responder.DropsCalls);
        }
    }


    /// <summary>A refused push carries the serving host's words to the initiator, which never converges.</summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ARefusedPushReachesTheInitiatorOverASocket(bool isRemoveAware)
    {
        (ReconciliationSessionProbe initiator, ReconciliationSessionProbe responder) = ReconciliationSessionProbe.CreatePair(isRemoveAware);
        using(initiator)
        using(responder)
        {
            responder.ElementsFault = new ReconciliationRefusedException(Words);

            await RunExchangeAsync(initiator, responder, answersCompletion: true).ConfigureAwait(false);

            Assert.AreEqual(AntiEntropySessionState.Refused, initiator.Session.State);
            Assert.IsFalse(initiator.Session.IsConverged);
            Assert.AreEqual(Words, initiator.Session.Refusal);
            Assert.AreEqual(AntiEntropySessionState.Refused, responder.Session.State);
            Assert.IsFalse(responder.Session.IsConverged);
            Assert.AreEqual(0, responder.MergeCalls);
        }
    }


    /// <summary>A serving end that hangs up on the completion frame leaves the initiator unanswered and not converged.</summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AServingEndThatHangsUpLeavesTheInitiatorUnansweredOverASocket(bool isRemoveAware)
    {
        (ReconciliationSessionProbe initiator, ReconciliationSessionProbe responder) = ReconciliationSessionProbe.CreatePair(isRemoveAware);
        using(initiator)
        using(responder)
        {
            await RunExchangeAsync(initiator, responder, answersCompletion: false).ConfigureAwait(false);

            Assert.HasCount(1, initiator.Completions);
            Assert.IsEmpty(responder.Answers);
            Assert.AreEqual(AntiEntropySessionState.Unanswered, initiator.Session.State);
            Assert.IsFalse(initiator.Session.IsConverged);
            Assert.IsNull(initiator.Session.Refusal);
        }
    }


    /// <summary>
    /// Runs one exchange over a fresh loopback connection until both runs and both read loops have ended.
    /// </summary>
    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "The client and server are disposed in the finally block.")]
    [SuppressMessage("Usage", "CA2025:Ensure tasks using IDisposable instances complete before the instances are disposed", Justification = "The finally block observes every task before the token source and the callers' sessions are disposed.")]
    private async Task RunExchangeAsync(ReconciliationSessionProbe initiator, ReconciliationSessionProbe responder, bool answersCompletion)
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        using TcpListener listener = new(IPAddress.Loopback, 0);
        TcpClient client = new();
        TcpClient? server = null;
        List<Task> tasks = [];

        try
        {
            listener.Start();
            Task<TcpClient> acceptTask = listener.AcceptTcpClientAsync(cancellationToken).AsTask();
            await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, cancellationToken).ConfigureAwait(false);
            server = await acceptTask.ConfigureAwait(false);

            MessageChannelWriter<ReconciliationEnvelope<string>> initiatorOut = CreateWriter(client);
            MessageChannelWriter<ReconciliationEnvelope<string>> responderOut = CreateWriter(server);
            initiator.Transport = async (envelope, token) => await initiatorOut.WriteAsync(envelope, token).ConfigureAwait(false);
            responder.Transport = async (envelope, token) => await responderOut.WriteAsync(envelope, token).ConfigureAwait(false);

            Task initiatorRun = initiator.RunAsync(cancellationToken);
            Task responderRun = RunResponderAsync(responder, server, cancellationToken);
            Task initiatorHost = HostInitiatorAsync(CreateReader(client), initiator, cancellationToken);
            Task responderHost = HostResponderAsync(CreateReader(server), responder, initiator.Items, answersCompletion, cancellationToken);
            tasks.AddRange([initiatorRun, responderRun, initiatorHost, responderHost]);

            //The initiator returns on its answer, or once its host winds it down because the connection ended.
            //Ending its side of the connection then ends the responder host's read loop.
            await initiatorRun.ConfigureAwait(false);
            client.Client.Shutdown(SocketShutdown.Send);

            await Task.WhenAll(responderHost, responderRun, initiatorHost).ConfigureAwait(false);
        }
        finally
        {
            client.Dispose();
            server?.Dispose();
            initiator.Session.Complete();
            responder.Session.Complete();
            await Task.WhenAll(tasks).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }


    /// <summary>Submits every frame the initiator's connection delivers and winds the session down when it ends.</summary>
    private static async Task HostInitiatorAsync(MessageChannelReader<ReconciliationEnvelope<string>> inbound, ReconciliationSessionProbe initiator, CancellationToken cancellationToken)
    {
        try
        {
            await foreach(ReconciliationEnvelope<string> envelope in inbound.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                await initiator.SubmitAsync(envelope, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            initiator.Session.Complete();
        }
    }


    /// <summary>Runs the responder and then ends its side of the connection, however the run ended.</summary>
    private static async Task RunResponderAsync(ReconciliationSessionProbe responder, TcpClient connection, CancellationToken cancellationToken)
    {
        try
        {
            await responder.RunAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            connection.Client.Shutdown(SocketShutdown.Send);
        }
    }


    /// <summary>
    /// Submits every frame the responder's connection delivers, streams the symbols once the initiator's offer is
    /// queued, and winds the session down when the connection ends. A host that does not answer the completion
    /// stops at that frame. The run that ends with it then ends the responder's side of the connection.
    /// </summary>
    private static async Task HostResponderAsync(
        MessageChannelReader<ReconciliationEnvelope<string>> inbound,
        ReconciliationSessionProbe responder,
        IReadOnlyList<ReadOnlyMemory<byte>> initiatorItems,
        bool answersCompletion,
        CancellationToken cancellationToken)
    {
        try
        {
            await foreach(ReconciliationEnvelope<string> envelope in inbound.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                if(envelope.Completion is not null && !answersCompletion)
                {
                    break;
                }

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


    /// <summary>Creates a framed writer that leaves the connection open.</summary>
    private static MessageChannelWriter<ReconciliationEnvelope<string>> CreateWriter(TcpClient connection)
    {
        return new MessageChannelWriter<ReconciliationEnvelope<string>>(PipeWriter.Create(connection.GetStream(), new StreamPipeWriterOptions(leaveOpen: true)), Serialize, BaseMemoryPool.Shared);
    }


    /// <summary>Creates a framed reader that leaves the connection open.</summary>
    private static MessageChannelReader<ReconciliationEnvelope<string>> CreateReader(TcpClient connection)
    {
        return new MessageChannelReader<ReconciliationEnvelope<string>>(PipeReader.Create(connection.GetStream(), new StreamPipeReaderOptions(leaveOpen: true)), Deserialize);
    }
}
