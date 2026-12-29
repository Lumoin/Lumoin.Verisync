using Lumoin.Base;
using Lumoin.Verisync.Core;
using Lumoin.Verisync.Json;
using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// Runs of coded symbols over a loopback TCP connection, through the JSON codec and a responder's channel whose frames
/// are too small for a run.
/// </summary>
/// <remarks>
/// The items are wide, so that a frame too small for a run of symbols still carries an offer and the words of a refusal.
/// </remarks>
[TestClass]
internal sealed class SymbolRunSocketTests
{
    /// <summary>The number of symbols of the one run each exchange takes.</summary>
    private const int RunWidth = 16;

    /// <summary>The contract of every session here.</summary>
    private static ReconciliationContract Contract { get; } =
        new(ReconciliationItemDomain.Structural, 256, 8, ReconciliationContract.WellKnownChecksumKeyLow, ReconciliationContract.WellKnownChecksumKeyHigh);

    /// <summary>The initiator's items.</summary>
    private static ReadOnlyMemory<byte>[] InitiatorItems { get; } = [CreateItem(1)];

    /// <summary>The responder's items, a superset of the initiator's.</summary>
    private static ReadOnlyMemory<byte>[] ResponderItems { get; } = [CreateItem(1), CreateItem(2), CreateItem(3), CreateItem(4)];

    /// <summary>The envelope serializer under test.</summary>
    private static SerializeMessageDelegate<ReconciliationEnvelope<string>> Serialize { get; } =
        ReconciliationJson.CreateEnvelopeSerializer<string>((writer, value) => writer.WriteStringValue(value));

    /// <summary>The envelope deserializer under test.</summary>
    private static DeserializeMessageDelegate<ReconciliationEnvelope<string>> Deserialize { get; } =
        ReconciliationJson.CreateEnvelopeDeserializer<string>(Contract, element => element.GetString()!);

    /// <summary>The test context supplying cancellation.</summary>
    public TestContext TestContext { get; set; } = null!;


    /// <summary>A run that takes a frame of three symbols at most arrives in frames of two that leave no gap, and the exchange converges.</summary>
    [TestMethod]
    public async Task ARunTooLargeForAFrameConvergesInHalvedFramesOverASocket()
    {
        using AntiEntropySession<string> initiator = CreateSession(AntiEntropyRole.Initiator, InitiatorItems);
        using AntiEntropySession<string> responder = CreateSession(AntiEntropyRole.Responder, ResponderItems);

        List<ReconciliationSymbolBatch> received = await RunExchangeAsync(initiator, responder, MeasureFrame(symbolCount: 3)).ConfigureAwait(false);

        Assert.AreEqual(AntiEntropySessionState.Completed, initiator.State);
        Assert.AreEqual(AntiEntropySessionState.Completed, responder.State);
        string[] expected = [.. ResponderItems[1..].Select(item => Convert.ToHexString(item.Span))];
        Assert.AreSequenceEqual(expected, initiator.DecodedItems.Select(item => Convert.ToHexString(item.Span)).Order(StringComparer.Ordinal));
        int[] expectedStarts = [0, 2, 4, 6, 8, 10, 12, 14];
        Assert.AreSequenceEqual(expectedStarts, received.Select(batch => batch.StartIndex));
        Assert.IsTrue(received.TrueForAll(batch => batch.Symbols.Length == 2));
    }


    /// <summary>
    /// One symbol a byte larger than the responder's channel carries reaches the initiator as a refusal in the words the
    /// responder reports, over the same codec and connection the symbol would have used.
    /// </summary>
    [TestMethod]
    public async Task OneSymbolTooLargeForAFrameIsRefusedToThePeerOverASocket()
    {
        int symbolLength = MeasureFrame(symbolCount: 1);
        using AntiEntropySession<string> initiator = CreateSession(AntiEntropyRole.Initiator, InitiatorItems);
        using AntiEntropySession<string> responder = CreateSession(AntiEntropyRole.Responder, ResponderItems);

        ReconciliationTransferTooLargeException tooLarge = await Assert.ThrowsExactlyAsync<ReconciliationTransferTooLargeException>(
            () => RunExchangeAsync(initiator, responder, symbolLength - 1)).ConfigureAwait(false);

        Assert.AreEqual(1, tooLarge.ItemCount);
        Assert.AreEqual(symbolLength, tooLarge.Length);
        Assert.AreEqual(symbolLength - 1, tooLarge.MaxFrameLength);
        Assert.AreEqual(AntiEntropySessionState.Refused, responder.State);
        Assert.AreEqual(AntiEntropySessionState.Refused, initiator.State);
        Assert.AreEqual(tooLarge.Message, initiator.Refusal);
    }


    /// <summary>
    /// Runs one exchange of one run of symbols over a new connection until both runs and both readers have ended, and
    /// returns the frames of symbols the initiator received. A side whose run ends hangs up, and a side whose connection
    /// delivers nothing more winds its session down, so the end of either side ends the other.
    /// </summary>
    /// <param name="initiator">The initiator.</param>
    /// <param name="responder">The responder.</param>
    /// <param name="responderMaxFrameLength">The largest frame the responder's channel writes.</param>
    [SuppressMessage("Usage", "CA2025:Ensure tasks using IDisposable instances complete before the instances are disposed", Justification = "All four tasks are awaited before the connection is disposed.")]
    private async Task<List<ReconciliationSymbolBatch>> RunExchangeAsync(AntiEntropySession<string> initiator, AntiEntropySession<string> responder, int responderMaxFrameLength)
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        using TcpClient client = new();
        await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, cancellationToken).ConfigureAwait(false);
        using TcpClient server = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);

        List<ReconciliationSymbolBatch> received = [];
        Task initiatorRun = RunAndHangUpAsync(initiator, client, MessageChannel.DefaultMaxFrameLength, cancellationToken);
        Task responderRun = RunAndHangUpAsync(responder, server, responderMaxFrameLength, cancellationToken);
        Task initiatorReader = ForwardAsync(initiator, client, received, cancellationToken);
        Task responderReader = ForwardAsync(responder, server, received, cancellationToken);
        await Task.WhenAll(initiatorRun, responderRun, initiatorReader, responderReader).ConfigureAwait(false);

        return received;
    }


    /// <summary>Runs a session over its end of the connection and hangs up when the run has ended. The initiator fetches what it lacks.</summary>
    /// <param name="session">The session.</param>
    /// <param name="connection">Its end of the connection.</param>
    /// <param name="maxFrameLength">The largest frame its channel writes.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    private static async Task RunAndHangUpAsync(AntiEntropySession<string> session, TcpClient connection, int maxFrameLength, CancellationToken cancellationToken)
    {
        MessageChannelWriter<ReconciliationEnvelope<string>> outbound = new(
            PipeWriter.Create(connection.GetStream(), new StreamPipeWriterOptions(leaveOpen: true)),
            Serialize,
            BaseMemoryPool.Shared,
            maxFrameLength);
        try
        {
            await session.RunAsync(
                async (envelope, token) => await outbound.WriteAsync(envelope, token).ConfigureAwait(false),
                (decoded, _) => new ReconciliationDifferenceResolution([.. decoded], []),
                items => [.. items.Select(item => new ReconciliationElementEntry<string>(item, "value"))],
                applyElements: (_, _, _) => ValueTask.CompletedTask,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            connection.Client.Shutdown(SocketShutdown.Send);
        }
    }


    /// <summary>
    /// Hands a session each frame its connection delivers and winds it down when the peer hangs up. A responder is
    /// triggered for the run once the peer's offer is queued.
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="connection">Its end of the connection.</param>
    /// <param name="received">Receives the frames of symbols the connection delivers.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    private static async Task ForwardAsync(AntiEntropySession<string> session, TcpClient connection, List<ReconciliationSymbolBatch> received, CancellationToken cancellationToken)
    {
        MessageChannelReader<ReconciliationEnvelope<string>> inbound = new(PipeReader.Create(connection.GetStream(), new StreamPipeReaderOptions(leaveOpen: true)), Deserialize);
        try
        {
            await foreach(ReconciliationEnvelope<string> envelope in inbound.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                if(envelope.Symbols is not null)
                {
                    received.Add(envelope.Symbols);
                }

                await session.SubmitAsync(envelope, cancellationToken).ConfigureAwait(false);
                if(envelope.Offer is not null && session.Role == AntiEntropyRole.Responder)
                {
                    await session.TriggerBatchAsync(RunWidth, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            session.Complete();
        }
    }


    /// <summary>Measures the encoded frame that carries the first symbols of the responder's stream.</summary>
    /// <param name="symbolCount">The number of symbols.</param>
    /// <returns>The length in bytes.</returns>
    private static int MeasureFrame(int symbolCount)
    {
        using ReconciliationEncoder encoder = new(Contract, ReconciliationInjectivityEnforcement.None, BaseMemoryPool.Shared, ReconciliationCapacityHint.None);
        foreach(ReadOnlyMemory<byte> item in ResponderItems)
        {
            encoder.Add(item.Span);
        }

        ReconciliationSymbol[] symbols = new ReconciliationSymbol[symbolCount];
        for(int index = 0; index < symbols.Length; index++)
        {
            symbols[index] = encoder.ProduceNext();
        }

        ArrayBufferWriter<byte> frame = new();
        Serialize(ReconciliationEnvelope<string>.ForSymbols(new ReconciliationSymbolBatch(0, [.. symbols])), frame);

        return frame.WrittenCount;
    }


    /// <summary>Creates an add-only session over the items.</summary>
    private static AntiEntropySession<string> CreateSession(AntiEntropyRole role, ReadOnlyMemory<byte>[] items)
    {
        return new AntiEntropySession<string>(
            role,
            Contract,
            items,
            symbolCapacityHint: RunWidth,
            ReconciliationTestLimits.MaxAbsorbedSymbols,
            ReconciliationTestLimits.MaxCounterAdvance,
            ReconciliationTestLimits.MaxTransferPartEntries,
            BaseMemoryPool.Shared);
    }


    /// <summary>Creates the item with the given number.</summary>
    private static ReadOnlyMemory<byte> CreateItem(byte number)
    {
        byte[] item = new byte[256];
        item[0] = number;

        return item;
    }
}
