using Lumoin.Base;
using Lumoin.Verisync.Cbor;
using Lumoin.Verisync.Core;
using Lumoin.Verisync.Json;
using System.Buffers;
using System.Formats.Cbor;
using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Lumoin.Verisync.Tests;

[TestClass]
internal sealed class ChannelSerializationTests
{
    public TestContext TestContext { get; set; } = null!;

    private static List<SampleMessage> Messages { get; } =
        [new SampleMessage(1, "one"), new SampleMessage(2, ""), new SampleMessage(3, "three with spaces")];


    [TestMethod]
    public async Task JsonRoundTripsOverInMemoryPipe()
    {
        SerializeMessageDelegate<SampleMessage> serialize = JsonChannelSerialization.CreateSerializer(SampleJsonContext.Default.SampleMessage);
        DeserializeMessageDelegate<SampleMessage> deserialize = JsonChannelSerialization.CreateDeserializer(SampleJsonContext.Default.SampleMessage);

        List<SampleMessage> received = await RoundTripOverPipe(serialize, deserialize).ConfigureAwait(false);

        Assert.AreSequenceEqual(Messages, received);
    }


    [TestMethod]
    public async Task CborRoundTripsOverInMemoryPipe()
    {
        SerializeMessageDelegate<SampleMessage> serialize = CborChannelSerialization.CreateSerializer<SampleMessage>(EncodeSample);
        DeserializeMessageDelegate<SampleMessage> deserialize = CborChannelSerialization.CreateDeserializer(DecodeSample);

        List<SampleMessage> received = await RoundTripOverPipe(serialize, deserialize).ConfigureAwait(false);

        Assert.AreSequenceEqual(Messages, received);
    }


    [TestMethod]
    public async Task JsonRoundTripsOverLocalhostSocket()
    {
        SerializeMessageDelegate<SampleMessage> serialize = JsonChannelSerialization.CreateSerializer(SampleJsonContext.Default.SampleMessage);
        DeserializeMessageDelegate<SampleMessage> deserialize = JsonChannelSerialization.CreateDeserializer(SampleJsonContext.Default.SampleMessage);

        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        using TcpClient client = new();
        Task<TcpClient> acceptTask = listener.AcceptTcpClientAsync(TestContext.CancellationToken).AsTask();
        await client.ConnectAsync(IPAddress.Loopback, port, TestContext.CancellationToken).ConfigureAwait(false);
        using TcpClient server = await acceptTask.ConfigureAwait(false);

        MessageChannelWriter<SampleMessage> writer = new(PipeWriter.Create(client.GetStream(), new StreamPipeWriterOptions(leaveOpen: true)), serialize, BaseMemoryPool.Shared);
        MessageChannelReader<SampleMessage> reader = new(PipeReader.Create(server.GetStream()), deserialize);

        Task writeTask = Task.Run(async () =>
        {
            foreach(SampleMessage message in Messages)
            {
                await writer.WriteAsync(message, TestContext.CancellationToken).ConfigureAwait(false);
            }

            //Half-close the send side so the reader observes end-of-stream and completes.
            client.Client.Shutdown(SocketShutdown.Send);
        }, TestContext.CancellationToken);

        var received = new List<SampleMessage>();
        await foreach(SampleMessage message in reader.ReadAllAsync(TestContext.CancellationToken).ConfigureAwait(false))
        {
            received.Add(message);
        }

        await writeTask.ConfigureAwait(false);

        Assert.AreSequenceEqual(Messages, received);
    }


    [TestMethod]
    public async Task ACanceledPendingReadEndsTheEnumerationOverALocalhostSocket()
    {
        //A consumer stopping mid-stream cancels its own pending read rather than completing the pipe. The
        //parked MoveNextAsync then completes false within the bound, and only a call that has completed
        //leaves an enumerator that disposes cleanly, which is what a teardown over a real socket rests on.
        DeserializeMessageDelegate<SampleMessage> deserialize = JsonChannelSerialization.CreateDeserializer(SampleJsonContext.Default.SampleMessage);

        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        using TcpClient client = new();
        Task<TcpClient> acceptTask = listener.AcceptTcpClientAsync(TestContext.CancellationToken).AsTask();
        await client.ConnectAsync(IPAddress.Loopback, port, TestContext.CancellationToken).ConfigureAwait(false);
        using TcpClient server = await acceptTask.ConfigureAwait(false);

        MessageChannelReader<SampleMessage> reader = new(PipeReader.Create(server.GetStream()), deserialize);
        IAsyncEnumerator<SampleMessage> messages = reader.ReadAllAsync(TestContext.CancellationToken).GetAsyncEnumerator(TestContext.CancellationToken);

        //The peer sends nothing, so this call is still parked in the socket read when the cancel lands.
        Task<bool> pending = messages.MoveNextAsync().AsTask();
        Assert.IsFalse(pending.IsCompleted, "The read completed before the peer sent anything, so no read was in flight to cancel.");

        reader.CancelPendingRead();

        Assert.IsFalse(
            await pending.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false),
            "A canceled read delivered a message instead of ending the enumeration.");

        await messages.DisposeAsync().AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
    }


    [TestMethod]
    public void JsonDeserializerRejectsLiteralNullPayload()
    {
        //A channel message is never null. The JSON literal "null" deserializes to a null reference, which
        //the deserializer must reject rather than smuggle through the null-forgiving operator.
        Assert.ThrowsExactly<MessageDeserializationException>(() => DeserializeJson("null"));
    }


    [TestMethod]
    public void JsonDeserializerRejectsTrailingObject()
    {
        //A valid message followed by a second value is two tokens; allowing it would let distinct byte
        //sequences decode to the same message, breaking canonical-bytes assumptions. Reading the trailing
        //token surfaces a JsonReaderException, which the codec wraps as the uniform MessageDeserializationException.
        Assert.Throws<MessageDeserializationException>(() => DeserializeJson("""{"Sequence":1,"Payload":"one"}{"""));
    }


    [TestMethod]
    public void JsonDeserializerRejectsTrailingNumber()
    {
        Assert.Throws<MessageDeserializationException>(() => DeserializeJson("""{"Sequence":1,"Payload":"one"}1"""));
    }


    [TestMethod]
    public void JsonDeserializerRejectsTrailingValueAfterWhitespace()
    {
        Assert.Throws<MessageDeserializationException>(() => DeserializeJson("""{"Sequence":1,"Payload":"one"}   {}"""));
    }


    /// <summary>A payload that repeats a property is refused whether the two values differ or agree.</summary>
    [TestMethod]
    public void JsonDeserializerRejectsARepeatedProperty()
    {
        Assert.AreEqual(new SampleMessage(1, "one"), DeserializeJson("""{"Sequence":1,"Payload":"one"}"""));
        Assert.ThrowsExactly<MessageDeserializationException>(() => DeserializeJson("""{"Sequence":1,"Payload":"one","Sequence":2}"""));
        Assert.ThrowsExactly<MessageDeserializationException>(() => DeserializeJson("""{"Sequence":1,"Payload":"one","Sequence":1}"""));
    }


    /// <summary>A repeated property inside a member the message does not bind is refused as well.</summary>
    [TestMethod]
    public void JsonDeserializerRejectsARepeatedPropertyAtDepth()
    {
        Assert.AreEqual(new SampleMessage(1, "one"), DeserializeJson("""{"Sequence":1,"Payload":"one","Extra":{"A":1,"B":2}}"""));
        Assert.ThrowsExactly<MessageDeserializationException>(() => DeserializeJson("""{"Sequence":1,"Payload":"one","Extra":{"A":1,"A":2}}"""));
    }


    /// <summary>
    /// Options that match names without regard to case would bind two spellings to one member, so the factory
    /// takes them only when they refuse duplicates themselves.
    /// </summary>
    [TestMethod]
    public void JsonDeserializerFactoryRejectsCaseInsensitiveOptionsThatAllowDuplicates()
    {
        SampleJsonContext lenient = new(new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        SampleJsonContext strict = new(new JsonSerializerOptions { PropertyNameCaseInsensitive = true, AllowDuplicateProperties = false });

        Assert.ThrowsExactly<ArgumentException>(() => JsonChannelSerialization.CreateDeserializer(lenient.SampleMessage));

        DeserializeMessageDelegate<SampleMessage> deserialize = JsonChannelSerialization.CreateDeserializer(strict.SampleMessage);
        Assert.AreEqual(new SampleMessage(1, "one"), deserialize(Utf8("""{"sequence":1,"payload":"one"}""")));
        Assert.ThrowsExactly<MessageDeserializationException>(() => deserialize(Utf8("""{"sequence":1,"payload":"one","Sequence":2}""")));
    }


    /// <summary>Encodes <paramref name="json"/> as a payload.</summary>
    private static ReadOnlySequence<byte> Utf8(string json)
    {
        return new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(json));
    }


    [TestMethod]
    public void JsonDeserializerAcceptsTrailingWhitespace()
    {
        //Insignificant whitespace after the value is legal JSON and Utf8JsonReader skips it, so the message
        //still deserializes.
        SampleMessage message = DeserializeJson("""{"Sequence":1,"Payload":"one"}   """ + "\r\n\t");

        Assert.AreEqual(new SampleMessage(1, "one"), message);
    }


    [TestMethod]
    public void CborDeserializerRejectsAWrongMajorTypeAsTheUniformException()
    {
        //A bare integer where the decoder expects an array fails closed as the encoding-agnostic
        //MessageDeserializationException — the same type the JSON path raises — even though the underlying
        //cause is a CBOR reader exception rather than a JsonException.
        byte[] integerPayload = [0x00];

        Assert.ThrowsExactly<MessageDeserializationException>(() => DeserializeCbor(integerPayload));
    }


    [TestMethod]
    public void CborDeserializerRejectsAMalformedPayloadAsTheUniformException()
    {
        //An array header that declares two items but supplies one and then ends is malformed CBOR; it surfaces
        //as the same MessageDeserializationException, proving the failure type is uniform across encodings.
        byte[] truncatedArray = [0x82, 0x01];

        Assert.ThrowsExactly<MessageDeserializationException>(() => DeserializeCbor(truncatedArray));
    }


    [TestMethod]
    public void CborDeserializerRejectsTrailingDataAsTheUniformException()
    {
        //Surplus bytes after a complete message are refused rather than ignored, matching the JSON side.
        //Allowing them would let several distinct byte sequences decode to one message, which is the
        //canonical-bytes assumption the deterministic conformance mode exists to hold. Frames carry their own
        //length, so anything past the message is slack the sender chose to add.
        byte[] message = [0x82, 0x01, 0x63, 0x6F, 0x6E, 0x65];
        byte[] withTrailingByte = [.. message, 0x01];

        Assert.AreEqual(new SampleMessage(1, "one"), DeserializeCbor(message));
        Assert.ThrowsExactly<MessageDeserializationException>(() => DeserializeCbor(withTrailingByte));
    }


    /// <summary>
    /// The source-generated codec factories and the fail-closed wrapper refuse a null argument when the codec
    /// is built, naming the argument.
    /// </summary>
    [TestMethod]
    public void JsonCodecFactoriesRejectNullArguments()
    {
        Assert.AreEqual("typeInfo", Assert.ThrowsExactly<ArgumentNullException>(() => JsonChannelSerialization.CreateSerializer<SampleMessage>(null!)).ParamName);
        Assert.AreEqual("typeInfo", Assert.ThrowsExactly<ArgumentNullException>(() => JsonChannelSerialization.CreateDeserializer<SampleMessage>(null!)).ParamName);
        Assert.AreEqual("deserialize", Assert.ThrowsExactly<ArgumentNullException>(() => JsonMessageGuard.FailClosed<int>(null!)).ParamName);
    }


    private static SampleMessage DeserializeJson(string json)
    {
        DeserializeMessageDelegate<SampleMessage> deserialize = JsonChannelSerialization.CreateDeserializer(SampleJsonContext.Default.SampleMessage);

        return deserialize(new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(json)));
    }


    private static SampleMessage DeserializeCbor(byte[] payload)
    {
        DeserializeMessageDelegate<SampleMessage> deserialize = CborChannelSerialization.CreateDeserializer(DecodeSample);

        return deserialize(new ReadOnlySequence<byte>(payload));
    }


    private async Task<List<SampleMessage>> RoundTripOverPipe(
        SerializeMessageDelegate<SampleMessage> serialize,
        DeserializeMessageDelegate<SampleMessage> deserialize)
    {
        Pipe pipe = new();
        MessageChannelWriter<SampleMessage> writer = new(pipe.Writer, serialize, BaseMemoryPool.Shared);
        MessageChannelReader<SampleMessage> reader = new(pipe.Reader, deserialize);

        foreach(SampleMessage message in Messages)
        {
            await writer.WriteAsync(message, TestContext.CancellationToken).ConfigureAwait(false);
        }

        await writer.CompleteAsync().ConfigureAwait(false);

        var received = new List<SampleMessage>();
        await foreach(SampleMessage message in reader.ReadAllAsync(TestContext.CancellationToken).ConfigureAwait(false))
        {
            received.Add(message);
        }

        return received;
    }


    private static void EncodeSample(CborWriter writer, SampleMessage message)
    {
        writer.WriteStartArray(2);
        writer.WriteInt32(message.Sequence);
        writer.WriteTextString(message.Payload);
        writer.WriteEndArray();
    }


    private static SampleMessage DecodeSample(CborReader reader)
    {
        reader.ReadStartArray();
        int sequence = reader.ReadInt32();
        string payload = reader.ReadTextString();
        reader.ReadEndArray();

        return new SampleMessage(sequence, payload);
    }
}
