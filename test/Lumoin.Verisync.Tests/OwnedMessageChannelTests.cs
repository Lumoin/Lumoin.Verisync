using Lumoin.Base;
using Lumoin.Verisync.Core;
using System.Buffers;
using System.IO.Pipelines;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// Tests for <see cref="OwnedMessageChannelReader{TMessage}"/> — the pool-aware companion to
/// <see cref="MessageChannelReader{TMessage}"/> whose deserialized value owns pooled memory. The owned message
/// type here is a bare <see cref="IMemoryOwner{T}"/> of <see cref="byte"/> (the sketch-image shape): the
/// deserializer copies the framed payload into a rental from the supplied pool, an empty payload deserializes
/// to the shared <see cref="EmptyMemoryOwner"/> with no rental, and ownership of every yielded value transfers
/// to the consumer, which disposes it. The framing, padding, and hostile-frame bounds it shares with the plain
/// reader are re-pinned here so the refactor onto <c>FrameReader</c> cannot regress them on this path.
/// </summary>
[TestClass]
internal sealed class OwnedMessageChannelTests
{
    public TestContext TestContext { get; set; } = null!;

    private static SerializeMessageDelegate<byte[]> SerializeBytes { get; } =
        (message, output) => output.Write(message);

    /// <summary>
    /// The pool-aware deserializer: an empty frame is the allocation-free empty owner, anything else is copied
    /// into an exact-size rental from the supplied pool whose ownership the consumer takes.
    /// </summary>
    private static DeserializeOwnedMessageDelegate<IMemoryOwner<byte>> DeserializeOwned { get; } =
        (payload, pool) =>
        {
            if(payload.Length == 0)
            {
                return EmptyMemoryOwner.Instance;
            }

            IMemoryOwner<byte> owner = pool.Rent((int)payload.Length);
            payload.CopyTo(owner.Memory.Span);

            return owner;
        };


    [TestMethod]
    public async Task RoundTripsOwnedPayloadsOverInMemoryPipe()
    {
        byte[][] messages =
        [
            [0x01, 0x02, 0x03],
            [],
            [0xDE, 0xAD, 0xBE, 0xEF, 0x00, 0x11]
        ];

        using BaseMemoryPool pool = new();

        Pipe pipe = new();
        MessageChannelWriter<byte[]> writer = new(pipe.Writer, SerializeBytes, BaseMemoryPool.Shared);
        OwnedMessageChannelReader<IMemoryOwner<byte>> reader = new(pipe.Reader, DeserializeOwned, pool);

        foreach(byte[] message in messages)
        {
            await writer.WriteAsync(message, TestContext.CancellationToken).ConfigureAwait(false);
        }

        await writer.CompleteAsync().ConfigureAwait(false);

        List<byte[]> received = await ReadAllOwned(reader).ConfigureAwait(false);

        string[] expected = [.. messages.Select(Convert.ToHexString)];
        string[] actual = [.. received.Select(Convert.ToHexString)];
        Assert.AreSequenceEqual(expected, actual);
    }


    [TestMethod]
    public async Task EmptyChannelYieldsNoMessages()
    {
        using BaseMemoryPool pool = new();

        Pipe pipe = new();
        MessageChannelWriter<byte[]> writer = new(pipe.Writer, SerializeBytes, BaseMemoryPool.Shared);
        OwnedMessageChannelReader<IMemoryOwner<byte>> reader = new(pipe.Reader, DeserializeOwned, pool);

        await writer.CompleteAsync().ConfigureAwait(false);

        List<byte[]> received = await ReadAllOwned(reader).ConfigureAwait(false);

        Assert.IsEmpty(received);
    }


    [TestMethod]
    public void ConstructorRejectsNullArguments()
    {
        using BaseMemoryPool pool = new();
        Pipe pipe = new();

        Assert.ThrowsExactly<ArgumentNullException>(() => new OwnedMessageChannelReader<IMemoryOwner<byte>>(null!, DeserializeOwned, pool));
        Assert.ThrowsExactly<ArgumentNullException>(() => new OwnedMessageChannelReader<IMemoryOwner<byte>>(pipe.Reader, null!, pool));
        Assert.ThrowsExactly<ArgumentNullException>(() => new OwnedMessageChannelReader<IMemoryOwner<byte>>(pipe.Reader, DeserializeOwned, null!));
    }


    [TestMethod]
    public void ConstructorRejectsNonPositiveFrameLimit()
    {
        using BaseMemoryPool pool = new();
        Pipe pipe = new();

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new OwnedMessageChannelReader<IMemoryOwner<byte>>(pipe.Reader, DeserializeOwned, pool, 0));
    }


    [TestMethod]
    public async Task HostileLengthPrefixFailsTheChannelInsteadOfBuffering()
    {
        //A peer claiming a ~4 GiB frame with a four-byte header must fail the read immediately; the declared
        //length is attacker-controlled and is never trusted past the configured maximum.
        using BaseMemoryPool pool = new();

        Pipe pipe = new();
        OwnedMessageChannelReader<IMemoryOwner<byte>> reader = new(pipe.Reader, DeserializeOwned, pool);

        Memory<byte> header = pipe.Writer.GetMemory(4)[..4];
        header.Span.Fill(0xFF);
        pipe.Writer.Advance(4);
        await pipe.Writer.FlushAsync(TestContext.CancellationToken).ConfigureAwait(false);
        await pipe.Writer.CompleteAsync().ConfigureAwait(false);

        PeerProtocolException exception = await Assert.ThrowsExactlyAsync<PeerProtocolException>(() => ReadAllOwned(reader)).ConfigureAwait(false);
        Assert.AreEqual(PeerProtocolViolation.FrameTooLong, exception.Violation);
    }


    [TestMethod]
    public async Task FrameAboveTheConfiguredMaximumIsRejected()
    {
        using BaseMemoryPool pool = new();

        Pipe pipe = new();
        MessageChannelWriter<byte[]> writer = new(pipe.Writer, SerializeBytes, BaseMemoryPool.Shared);
        OwnedMessageChannelReader<IMemoryOwner<byte>> reader = new(pipe.Reader, DeserializeOwned, pool, maxFrameLength: 8);

        await writer.WriteAsync([0, 1, 2, 3, 4, 5, 6, 7, 8], TestContext.CancellationToken).ConfigureAwait(false);
        await writer.CompleteAsync().ConfigureAwait(false);

        PeerProtocolException exception = await Assert.ThrowsExactlyAsync<PeerProtocolException>(() => ReadAllOwned(reader)).ConfigureAwait(false);
        Assert.AreEqual(PeerProtocolViolation.FrameTooLong, exception.Violation);
    }


    [TestMethod]
    public async Task ChannelEndingMidFrameThrows()
    {
        //The header promises ten payload bytes but the writer completes after three: a protocol violation.
        using BaseMemoryPool pool = new();

        Pipe pipe = new();
        OwnedMessageChannelReader<IMemoryOwner<byte>> reader = new(pipe.Reader, DeserializeOwned, pool);

        Memory<byte> frame = pipe.Writer.GetMemory(7)[..7];
        frame.Span.Clear();
        frame.Span[3] = 10;
        pipe.Writer.Advance(7);
        await pipe.Writer.FlushAsync(TestContext.CancellationToken).ConfigureAwait(false);
        await pipe.Writer.CompleteAsync().ConfigureAwait(false);

        PeerProtocolException exception = await Assert.ThrowsExactlyAsync<PeerProtocolException>(() => ReadAllOwned(reader)).ConfigureAwait(false);
        Assert.AreEqual(PeerProtocolViolation.TornFrame, exception.Violation);
    }


    [TestMethod]
    public async Task PaddedOwnedPayloadsRoundTrip()
    {
        byte[][] messages =
        [
            [0x01],
            [.. Enumerable.Repeat((byte)0x07, 59)],
            [.. Enumerable.Repeat((byte)0x09, 200)]
        ];

        FramePadding padding = FramePadding.PowersOfTwo(64);

        using BaseMemoryPool pool = new();

        Pipe pipe = new();
        MessageChannelWriter<byte[]> writer = new(pipe.Writer, SerializeBytes, BaseMemoryPool.Shared, padding: padding);
        OwnedMessageChannelReader<IMemoryOwner<byte>> reader = new(pipe.Reader, DeserializeOwned, pool, padding: padding);

        foreach(byte[] message in messages)
        {
            await writer.WriteAsync(message, TestContext.CancellationToken).ConfigureAwait(false);
        }

        await writer.CompleteAsync().ConfigureAwait(false);

        List<byte[]> received = await ReadAllOwned(reader).ConfigureAwait(false);

        string[] expected = [.. messages.Select(Convert.ToHexString)];
        string[] actual = [.. received.Select(Convert.ToHexString)];
        Assert.AreSequenceEqual(expected, actual);
    }


    [TestMethod]
    public async Task DeserializerFailureSurfacesAsMessageDeserializationException()
    {
        //A deserializer that fails closed on a sentinel payload must surface its failure through the reader, and
        //the reader must still complete its pipe so the writer side is not left waiting.
        using BaseMemoryPool pool = new();

        Pipe pipe = new();
        MessageChannelWriter<byte[]> writer = new(pipe.Writer, SerializeBytes, BaseMemoryPool.Shared);
        OwnedMessageChannelReader<IMemoryOwner<byte>> reader = new(
            pipe.Reader,
            (payload, _) => throw new MessageDeserializationException("rejected by the test deserializer"),
            pool);

        await writer.WriteAsync([0x01, 0x02], TestContext.CancellationToken).ConfigureAwait(false);
        await writer.CompleteAsync().ConfigureAwait(false);

        await Assert.ThrowsExactlyAsync<MessageDeserializationException>(() => ReadAllOwned(reader)).ConfigureAwait(false);
    }


    [TestMethod]
    [DoNotParallelize]
    public async Task ConsumerDisposalLeavesNoActiveRentals()
    {
        //Every owned payload the reader yields is rented from the pool and disposed by the consumer; once the
        //consumer has disposed them all and the pool is disposed, the rental ledger must balance — a leak here
        //would mean the consumer-disposes-each contract is not actually honoured by the read path.
        byte[][] messages =
        [
            [0x01, 0x02, 0x03],
            [0x04, 0x05, 0x06, 0x07],
            [0x08, 0x09, 0x0A, 0x0B, 0x0C]
        ];

        RentalAccountant accountant = new();
        using(accountant)
        {
            using BaseMemoryPool pool = new();

            Pipe pipe = new();
            MessageChannelWriter<byte[]> writer = new(pipe.Writer, SerializeBytes, BaseMemoryPool.Shared);
            OwnedMessageChannelReader<IMemoryOwner<byte>> reader = new(pipe.Reader, DeserializeOwned, pool);

            foreach(byte[] message in messages)
            {
                await writer.WriteAsync(message, TestContext.CancellationToken).ConfigureAwait(false);
            }

            await writer.CompleteAsync().ConfigureAwait(false);

            List<byte[]> received = await ReadAllOwned(reader).ConfigureAwait(false);
            Assert.HasCount(messages.Length, received);
        }

        Assert.AreEqual(0L, accountant.NetActive);
        Assert.IsGreaterThan(0L, accountant.Rented);
        Assert.AreEqual(accountant.Rented, accountant.Returned);
    }


    [TestMethod]
    [DoNotParallelize]
    public async Task ACanceledPendingReadEndsTheOwnedEnumerationAndLeavesNoActiveRentals()
    {
        //A consumer stopping mid-stream cancels its own pending read: the parked MoveNextAsync completes false
        //within the bound and the enumerator then disposes cleanly. Nothing is rented on the stop, because an
        //owned value rents only at deserialization and the canceled arm never reaches it, so the ledger must
        //balance on the one message the consumer did take.
        RentalAccountant accountant = new();
        using(accountant)
        {
            using BaseMemoryPool pool = new();

            Pipe pipe = new();
            MessageChannelWriter<byte[]> writer = new(pipe.Writer, SerializeBytes, BaseMemoryPool.Shared);
            OwnedMessageChannelReader<IMemoryOwner<byte>> reader = new(pipe.Reader, DeserializeOwned, pool);

            await writer.WriteAsync([0x01, 0x02, 0x03], TestContext.CancellationToken).ConfigureAwait(false);

            IAsyncEnumerator<IMemoryOwner<byte>> messages = reader.ReadAllAsync(TestContext.CancellationToken).GetAsyncEnumerator(TestContext.CancellationToken);

            Assert.IsTrue(await messages.MoveNextAsync().AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false));
            messages.Current.Dispose();

            //Nothing further is written, so this call is parked in the pipe's read when the cancel lands.
            Task<bool> pending = messages.MoveNextAsync().AsTask();
            Assert.IsFalse(pending.IsCompleted, "The read completed against an empty pipe, so no read was in flight to cancel.");

            reader.CancelPendingRead();

            //A frame follows the cancel, so a read that ignored it would deliver this one.
            await writer.WriteAsync([0x04], TestContext.CancellationToken).ConfigureAwait(false);

            Assert.IsFalse(
                await pending.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false),
                "A canceled read yielded an owned value instead of ending the enumeration.");

            await messages.DisposeAsync().AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
        }

        Assert.AreEqual(0L, accountant.NetActive);
        Assert.IsGreaterThan(0L, accountant.Rented);
        Assert.AreEqual(accountant.Rented, accountant.Returned);
    }


    /// <summary>A canceled read is answered with an advance, as the pipe reader's contract asks of every read.</summary>
    [TestMethod]
    public async Task ACancelledReadIsAnsweredWithAnAdvance()
    {
        using BaseMemoryPool pool = new();

        Pipe pipe = new();
        ObservingPipeReader observed = new(pipe.Reader);
        OwnedMessageChannelReader<IMemoryOwner<byte>> reader = new(observed, DeserializeOwned, pool);
        reader.CancelPendingRead();

        List<byte[]> received = await ReadAllOwned(reader).ConfigureAwait(false);

        Assert.IsEmpty(received);
        Assert.AreEqual(1, observed.Reads);
        Assert.AreEqual(1, observed.Advances);
    }


    /// <summary>The enumeration stays pending after the frames in hand while the writer keeps the channel open.</summary>
    [TestMethod]
    public async Task TheEnumerationStaysPendingWhileTheChannelIsOpen()
    {
        using BaseMemoryPool pool = new();

        Pipe pipe = new();
        MessageChannelWriter<byte[]> writer = new(pipe.Writer, SerializeBytes, BaseMemoryPool.Shared);
        OwnedMessageChannelReader<IMemoryOwner<byte>> reader = new(pipe.Reader, DeserializeOwned, pool);
        await writer.WriteAsync([0x01], TestContext.CancellationToken).ConfigureAwait(false);
        IAsyncEnumerator<IMemoryOwner<byte>> messages = reader.ReadAllAsync(TestContext.CancellationToken).GetAsyncEnumerator(TestContext.CancellationToken);
        Assert.IsTrue(await messages.MoveNextAsync().AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false));
        messages.Current.Dispose();

        Task<bool> next = messages.MoveNextAsync().AsTask();

        Assert.IsFalse(next.IsCompleted, "The enumeration ended although the channel is still open.");

        await writer.CompleteAsync().ConfigureAwait(false);
        Assert.IsFalse(await next.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false));
        await messages.DisposeAsync().AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
    }


    /// <summary>The result that carries the end of the channel is the last one read.</summary>
    [TestMethod]
    public async Task NoReadFollowsTheEndOfTheChannel()
    {
        using BaseMemoryPool pool = new();

        Pipe pipe = new();
        MessageChannelWriter<byte[]> writer = new(pipe.Writer, SerializeBytes, BaseMemoryPool.Shared);
        ObservingPipeReader observed = new(pipe.Reader);
        OwnedMessageChannelReader<IMemoryOwner<byte>> reader = new(observed, DeserializeOwned, pool);
        await writer.WriteAsync([0x01], TestContext.CancellationToken).ConfigureAwait(false);
        await writer.CompleteAsync().ConfigureAwait(false);

        List<byte[]> received = await ReadAllOwned(reader).ConfigureAwait(false);

        Assert.HasCount(1, received);
        Assert.AreEqual(1, observed.Reads);
    }


    /// <summary>A completion of the pipe reader that is still pending resumes off the caller's captured context.</summary>
    [TestMethod]
    public async Task ReadAllAsyncDoesNotResumeOnTheCallersContextAfterAPendingCompletion()
    {
        using BaseMemoryPool pool = new();

        Pipe pipe = new();
        TaskCompletionSource completion = new();
        ObservingPipeReader observed = new(pipe.Reader) { PendingCompletion = completion };
        OwnedMessageChannelReader<IMemoryOwner<byte>> reader = new(observed, DeserializeOwned, pool);
        await pipe.Writer.CompleteAsync().ConfigureAwait(false);
        PostCountingSynchronizationContext context = new();
        IAsyncEnumerator<IMemoryOwner<byte>> messages = reader.ReadAllAsync(TestContext.CancellationToken).GetAsyncEnumerator(TestContext.CancellationToken);

        Task<bool> moveNext = context.Start(() => messages.MoveNextAsync().AsTask());

        Assert.IsFalse(moveNext.IsCompleted, "The read had to park on the completion of the pipe reader.");

        completion.SetResult();

        Assert.IsFalse(await moveNext.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false));
        Assert.AreEqual(0, context.Posts);

        await messages.DisposeAsync().AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
    }


    /// <summary>
    /// Drains the reader, copying each owned payload's bytes out and disposing the owner inside the loop — the
    /// per-message release the class documents.
    /// </summary>
    /// <remarks>
    /// The copy is what a consumer that does not retain the payload does.
    /// </remarks>
    private async Task<List<byte[]>> ReadAllOwned(OwnedMessageChannelReader<IMemoryOwner<byte>> reader)
    {
        var received = new List<byte[]>();
        await foreach(IMemoryOwner<byte> owner in reader.ReadAllAsync(TestContext.CancellationToken).ConfigureAwait(false))
        {
            using(owner)
            {
                received.Add(owner.Memory.ToArray());
            }
        }

        return received;
    }


    /// <summary>
    /// Pins that a read genuinely parked mid-flight resumes off the thread pool instead of the caller's
    /// captured context, matching the class's ConfigureAwait(false) on the pipe read.
    /// </summary>
    [TestMethod]
    public async Task ReadAllAsyncDoesNotResumeOnTheCallersContextAfterAPendingRead()
    {
        using BaseMemoryPool pool = new();

        Pipe pipe = new();
        MessageChannelWriter<byte[]> writer = new(pipe.Writer, SerializeBytes, BaseMemoryPool.Shared);
        OwnedMessageChannelReader<IMemoryOwner<byte>> reader = new(pipe.Reader, DeserializeOwned, pool);

        PostCountingSynchronizationContext context = new();
        IAsyncEnumerator<IMemoryOwner<byte>> messages = reader.ReadAllAsync(TestContext.CancellationToken).GetAsyncEnumerator(TestContext.CancellationToken);

        Task<bool> pending = context.Start(() => messages.MoveNextAsync().AsTask());

        //Nothing is written yet, so the read parked genuinely instead of completing synchronously.
        Assert.IsFalse(pending.IsCompleted, "The read completed synchronously, so a captured continuation could not be observed.");

        await writer.WriteAsync([0x01, 0x02, 0x03], TestContext.CancellationToken).ConfigureAwait(false);
        await writer.CompleteAsync().ConfigureAwait(false);

        Assert.IsTrue(await pending.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false));
        messages.Current.Dispose();
        await messages.DisposeAsync().AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(0, context.Posts);
    }


    /// <summary>
    /// Pins that the pipe reader is completed once the enumeration ends by throwing, so a writer flushing
    /// afterward observes the reader having stopped instead of an abandoned pipe.
    /// </summary>
    [TestMethod]
    public async Task ReadAllAsyncCompletesThePipeReaderWhenTheDeserializerThrows()
    {
        using BaseMemoryPool pool = new();

        Pipe pipe = new();
        MessageChannelWriter<byte[]> writer = new(pipe.Writer, SerializeBytes, BaseMemoryPool.Shared);
        OwnedMessageChannelReader<IMemoryOwner<byte>> reader = new(
            pipe.Reader,
            (payload, _) => throw new MessageDeserializationException("rejected by the test deserializer"),
            pool);

        await writer.WriteAsync([0x01, 0x02], TestContext.CancellationToken).ConfigureAwait(false);

        await Assert.ThrowsExactlyAsync<MessageDeserializationException>(() => ReadAllOwned(reader)).ConfigureAwait(false);

        FlushResult flush = await pipe.Writer.FlushAsync(TestContext.CancellationToken).ConfigureAwait(false);

        Assert.IsTrue(flush.IsCompleted, "The pipe reader was not completed, so a writer flushing afterward cannot observe the reader ending.");
    }
}
