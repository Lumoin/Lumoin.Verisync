using Lumoin.Base;
using Lumoin.Verisync.Core;
using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;

namespace Lumoin.Verisync.Tests;

/// <summary>The framed channel's failure behaviour over a loopback TCP connection.</summary>
[TestClass]
internal sealed class MessageChannelSocketTests
{
    /// <summary>A payload far larger than the socket buffers of the connection, so its flush cannot finish unread.</summary>
    private const int LargePayload = 32 * 1024 * 1024;

    /// <summary>The byte every payload is made of, which tells a payload from the header of a later frame.</summary>
    private const byte Filler = 0xAB;

    /// <summary>The test context supplying cancellation.</summary>
    public TestContext TestContext { get; set; } = null!;


    /// <summary>
    /// A write cancelled while part of its frame is on the wire ends the channel: the next write is refused with the
    /// first failure, and the peer reads a prefix of the one frame and nothing after it.
    /// </summary>
    [TestMethod]
    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "Both ends are disposed in the finally block.")]
    public async Task AWriteCancelledMidFlushEndsTheChannelOverASocket()
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Server.ReceiveBufferSize = 8192;
        listener.Start();
        TcpClient client = new() { SendBufferSize = 8192 };
        TcpClient? server = null;

        try
        {
            await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, cancellationToken).ConfigureAwait(false);
            server = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            MessageChannelWriter<int> writer = new(PipeWriter.Create(client.GetStream(), new StreamPipeWriterOptions(leaveOpen: true)), SerializeFiller, BaseMemoryPool.Shared, LargePayload);

            using CancellationTokenSource writeSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task<FlushResult> write = writer.WriteAsync(LargePayload, writeSource.Token).AsTask();

            //The header's arrival is what shows that the frame is on its way when the write is cancelled.
            byte[] received = new byte[64 * 1024];
            await server.GetStream().ReadExactlyAsync(received.AsMemory(0, 4), cancellationToken).ConfigureAwait(false);
            Assert.AreEqual(LargePayload, BinaryPrimitives.ReadInt32BigEndian(received));
            await writeSource.CancelAsync().ConfigureAwait(false);
            OperationCanceledException first = await Assert.ThrowsAsync<OperationCanceledException>(() => write).ConfigureAwait(false);

            MessageChannelFaultedException refused = await Assert.ThrowsExactlyAsync<MessageChannelFaultedException>(
                () => writer.WriteAsync(1, cancellationToken).AsTask()).ConfigureAwait(false);
            Assert.AreSame(first, refused.InnerException);

            client.Client.Shutdown(SocketShutdown.Send);
            long payloadBytes = 0;
            int read;
            while((read = await server.GetStream().ReadAsync(received, cancellationToken).ConfigureAwait(false)) > 0)
            {
                Assert.IsFalse(received.AsSpan(0, read).ContainsAnyExcept(Filler), "Only the first frame's filler may follow its header.");
                payloadBytes += read;
            }

            Assert.IsLessThan((long)LargePayload, payloadBytes);
        }
        finally
        {
            client.Dispose();
            server?.Dispose();
        }
    }


    /// <summary>Serializes a message as that many filler bytes.</summary>
    private static void SerializeFiller(int message, IBufferWriter<byte> output)
    {
        output.GetSpan(message)[..message].Fill(Filler);
        output.Advance(message);
    }
}
