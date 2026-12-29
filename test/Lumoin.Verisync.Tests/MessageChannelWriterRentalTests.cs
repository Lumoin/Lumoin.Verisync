using Lumoin.Base;
using Lumoin.Verisync.Core;
using System.Buffers;
using System.IO.Pipelines;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// The memory and the pipe calls behind a framed write: every rental is returned cleared on every path out of
/// <see cref="MessageChannelWriter{TMessage}.WriteAsync"/>, and one frame costs one copy and one flush.
/// </summary>
[TestClass]
internal sealed class MessageChannelWriterRentalTests
{
    /// <summary>Copies the payload in one request that names its whole length, and asks for no space when it is empty.</summary>
    private static SerializeMessageDelegate<ReadOnlyMemory<byte>> Serialize { get; } = (message, output) =>
    {
        if(!message.IsEmpty)
        {
            message.Span.CopyTo(output.GetSpan(message.Length));
            output.Advance(message.Length);
        }
    };

    /// <summary>Copies the payload one hundred bytes at a time, so a long one outgrows its first rental.</summary>
    private static SerializeMessageDelegate<ReadOnlyMemory<byte>> SerializeInChunks { get; } = (message, output) =>
    {
        const int chunk = 100;
        for(int start = 0; start < message.Length; start += chunk)
        {
            ReadOnlySpan<byte> part = message.Span.Slice(start, Math.Min(chunk, message.Length - start));
            part.CopyTo(output.GetSpan(part.Length));
            output.Advance(part.Length);
        }
    };

    /// <summary>The test context supplying cancellation.</summary>
    public TestContext TestContext { get; set; } = null!;


    /// <summary>
    /// A frame is copied into the pipe once and flushed once from one rental, which is back in the pool before the
    /// flush begins; an empty message rents nothing.
    /// </summary>
    [TestMethod]
    [DataRow(0, 0)]
    [DataRow(5, 1)]
    [DataRow(4096, 1)]
    public async Task AFrameCostsOneCopyOneFlushAndAtMostOneRental(int length, int rentals)
    {
        using ReturnObservingMemoryPool pool = new(BaseMemoryPool.Shared);
        CountingPipeWriter pipe = new(pool);
        MessageChannelWriter<ReadOnlyMemory<byte>> writer = new(pipe, Serialize, pool);
        byte[] payload = CreatePayload(length);

        await writer.WriteAsync(payload, TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(1, pipe.Flushes);
        Assert.AreEqual(4 + length, pipe.Committed);
        Assert.IsTrue(pipe.WrittenSpan[4..].SequenceEqual(payload));
        Assert.AreEqual(rentals, pool.Rented);
        Assert.AreEqual(rentals, pipe.ReturnedAtFlush, "The rental was still held when the flush began.");
        AssertBalanced(pool);
    }


    /// <summary>
    /// A write of a large message allocates less than the message is long, so no copy of the payload lives outside
    /// the pool.
    /// </summary>
    [TestMethod]
    public void AWriteKeepsNoCopyOfThePayloadOutsideThePool()
    {
        const int length = 48 * 1024;
        CountingPipeWriter pipe = new(null);
        MessageChannelWriter<ReadOnlyMemory<byte>> writer = new(pipe, Serialize, BaseMemoryPool.Shared);
        byte[] payload = CreatePayload(length);

        //The first write lets the pool create the memory the measured one reuses.
        Assert.IsTrue(writer.WriteAsync(payload, TestContext.CancellationToken).AsTask().IsCompletedSuccessfully);

        long before = GC.GetAllocatedBytesForCurrentThread();
        Task<FlushResult> measured = writer.WriteAsync(payload, TestContext.CancellationToken).AsTask();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.IsTrue(measured.IsCompletedSuccessfully,"The write had to finish on this thread for its allocations to be counted.");
        Assert.IsLessThan((long)length, allocated);
    }


    /// <summary>A message that outgrows its rental moves to a larger one, and both come back cleared.</summary>
    [TestMethod]
    public async Task AMessageThatOutgrowsItsRentalReturnsBoth()
    {
        using DirtyMemoryPool dirty = new();
        using ReturnObservingMemoryPool pool = new(dirty);
        CountingPipeWriter pipe = new(pool);
        MessageChannelWriter<ReadOnlyMemory<byte>> writer = new(pipe, SerializeInChunks, pool);
        byte[] payload = CreatePayload(500);

        await writer.WriteAsync(payload, TestContext.CancellationToken).ConfigureAwait(false);

        Assert.IsTrue(pipe.WrittenSpan[4..].SequenceEqual(payload));
        Assert.AreEqual(2, pool.Rented);
        AssertBalanced(pool);
    }


    /// <summary>A write that ends before its first byte returns its rental and leaves the pipe untouched.</summary>
    [TestMethod]
    [DataRow("serializer")]
    [DataRow("too large")]
    [DataRow("cancelled")]
    public async Task AWriteThatCommitsNothingReturnsItsRental(string failure)
    {
        using ReturnObservingMemoryPool pool = new(BaseMemoryPool.Shared);
        CountingPipeWriter pipe = new(pool);
        SerializeMessageDelegate<ReadOnlyMemory<byte>> serialize = failure == "serializer"
            ? (message, output) =>
            {
                output.Write(message.Span);

                throw new FormatException("The message does not serialize.");
            }
            : Serialize;
        MessageChannelWriter<ReadOnlyMemory<byte>> writer = new(pipe, serialize, pool, maxFrameLength: failure == "too large" ? 4 : 5);

        Exception? caught = await CatchAsync(writer, CreatePayload(5), new CancellationToken(canceled: failure == "cancelled")).ConfigureAwait(false);

        Type expected = failure switch
        {
            "serializer" => typeof(FormatException),
            "too large" => typeof(MessageTooLargeException),
            _ => typeof(OperationCanceledException)
        };
        Assert.AreEqual(expected, caught?.GetType());
        Assert.AreEqual(0, pipe.Committed);
        Assert.AreEqual(0, pipe.Flushes);
        Assert.AreEqual(1, pool.Rented);
        AssertBalanced(pool);
    }


    /// <summary>
    /// A pipe that fails while the payload is being committed ends the channel, and the rental still comes back. A
    /// refused later write rents nothing.
    /// </summary>
    [TestMethod]
    public async Task AWriteThatFaultsTheChannelReturnsItsRental()
    {
        using ReturnObservingMemoryPool pool = new(BaseMemoryPool.Shared);
        CountingPipeWriter pipe = new(pool) { FaultingAdvance = 2 };
        MessageChannelWriter<ReadOnlyMemory<byte>> writer = new(pipe, Serialize, pool);

        Exception? first = await CatchAsync(writer, CreatePayload(5), TestContext.CancellationToken).ConfigureAwait(false);
        Exception? second = await CatchAsync(writer, CreatePayload(5), TestContext.CancellationToken).ConfigureAwait(false);

        Assert.IsInstanceOfType<IOException>(first);
        Assert.IsInstanceOfType<MessageChannelFaultedException>(second);
        Assert.AreSame(first, second.InnerException);
        Assert.AreEqual(0, pipe.Flushes);
        Assert.AreEqual(1, pool.Rented);
        AssertBalanced(pool);
    }


    /// <summary>A flush parked on a slow peer holds no rental, and cancelling it leaves the ledger balanced.</summary>
    [TestMethod]
    public async Task AFlushCancelledWhileParkedHoldsNoRental()
    {
        using ReturnObservingMemoryPool pool = new(BaseMemoryPool.Shared);
        Pipe pipe = new(new PipeOptions(pauseWriterThreshold: 16, resumeWriterThreshold: 8));
        MessageChannelWriter<ReadOnlyMemory<byte>> writer = new(pipe.Writer, Serialize, pool);
        using CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);

        Task<FlushResult> parked = writer.WriteAsync(CreatePayload(32), cancellation.Token).AsTask();
        Assert.IsFalse(parked.IsCompleted, "The flush had to park for the ledger to be read while it waits.");
        Assert.AreEqual(1, pool.Rented);
        AssertBalanced(pool);

        await cancellation.CancelAsync().ConfigureAwait(false);
        await Assert.ThrowsAsync<OperationCanceledException>(() => parked).ConfigureAwait(false);
        Assert.AreEqual(1, pool.Rented);
        AssertBalanced(pool);
    }


    /// <summary>A pool that refuses the larger rental fails the write before its first byte, and the smaller rental comes back.</summary>
    [TestMethod]
    public async Task ARefusedGrowthReturnsTheRentalInHand()
    {
        using RefusingRentMemoryPool pool = new(BaseMemoryPool.Shared, refusedRent: 2);
        CountingPipeWriter pipe = new(null);
        MessageChannelWriter<ReadOnlyMemory<byte>> writer = new(pipe, SerializeInChunks, pool);

        Exception? refused = await CatchAsync(writer, CreatePayload(500), TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual("The rental cannot be made.", refused?.Message);
        Assert.AreEqual(0, pipe.Committed);
        Assert.AreEqual(1, pool.RefusedRents);
        Assert.AreEqual(1, pool.Rented);
        Assert.AreEqual(1, pool.Returned);
    }


    /// <summary>
    /// A serializer is stopped at the write that takes the message past the maximum, so an oversized message is
    /// neither serialized whole nor held whole. A message of exactly the maximum goes out.
    /// </summary>
    /// <param name="excess">The number of bytes the message is longer than the maximum.</param>
    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(1024 * 1024)]
    public async Task AMessageStopsSerializingWhereItPassesTheMaximum(int excess)
    {
        const int maxFrameLength = 1000;
        const int chunk = 100;
        using ReturnObservingMemoryPool pool = new(BaseMemoryPool.Shared);
        CountingPipeWriter pipe = new(pool);
        int written = 0;
        MessageChannelWriter<ReadOnlyMemory<byte>> writer = new(pipe, (message, output) =>
        {
            for(int start = 0; start < message.Length; start += chunk)
            {
                written++;
                output.Write(message.Span.Slice(start, Math.Min(chunk, message.Length - start)));
            }
        }, pool, maxFrameLength);

        Exception? refused = await CatchAsync(writer, CreatePayload(maxFrameLength + excess), TestContext.CancellationToken).ConfigureAwait(false);

        AssertBalanced(pool);
        Assert.AreEqual(excess == 0 ? 10 : 11, written, "The serializer ran on after the message had passed the maximum.");
        if(excess == 0)
        {
            Assert.IsNull(refused);
            Assert.AreEqual(4 + maxFrameLength, pipe.Committed);

            return;
        }

        Assert.IsInstanceOfType<MessageTooLargeException>(refused);
        Assert.IsInRange(maxFrameLength + 1, maxFrameLength + Math.Min(excess, chunk), ((MessageTooLargeException)refused).Length);
        Assert.AreEqual(maxFrameLength, ((MessageTooLargeException)refused).MaxFrameLength);
        Assert.AreEqual(0, pipe.Committed);
    }


    /// <summary>
    /// A rental the pool refuses is a message too large when the space asked for passes the maximum, and the pool's
    /// own failure when it does not.
    /// </summary>
    /// <param name="hint">The space the serializer asks for.</param>
    /// <param name="isTooLarge">Whether the space passes the maximum.</param>
    [TestMethod]
    [DataRow(1001, true)]
    [DataRow(1000, false)]
    public async Task ARefusedRentalIsATooLargeMessageOnlyPastTheMaximum(int hint, bool isTooLarge)
    {
        using RefusingRentMemoryPool pool = new(BaseMemoryPool.Shared, refusedRent: 1);
        CountingPipeWriter pipe = new(null);
        MessageChannelWriter<ReadOnlyMemory<byte>> writer = new(pipe, (_, output) => _ = output.GetMemory(hint), pool, maxFrameLength: 1000);

        Exception? refused = await CatchAsync(writer, [], TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(isTooLarge ? typeof(MessageTooLargeException) : typeof(InvalidOperationException), refused?.GetType());
        Assert.AreEqual("The rental cannot be made.", isTooLarge ? refused?.InnerException?.Message : refused?.Message);
        Assert.AreEqual(isTooLarge ? (int?)hint : null, (refused as MessageTooLargeException)?.Length);
        Assert.AreEqual(0, pipe.Committed);
    }


    /// <summary>
    /// The maximum bounds the bucket, so the largest payload is the one that fills the largest bucket within it. The
    /// next byte is refused with the length of the bucket it would need.
    /// </summary>
    /// <param name="doubles">Whether the buckets double or step by a fixed size.</param>
    /// <param name="maxFrameLength">The maximum, which lies between two buckets.</param>
    /// <param name="largest">The longest payload that fits.</param>
    /// <param name="next">The bucket one byte more would need.</param>
    [TestMethod]
    [DataRow(true, 200, 124, 256)]
    [DataRow(false, 200, 188, 256)]
    public async Task APaddedMessageIsBoundedByTheLargestBucketWithinTheMaximum(bool doubles, int maxFrameLength, int largest, int next)
    {
        FramePadding padding = doubles ? FramePadding.PowersOfTwo(64) : FramePadding.FixedBuckets(64);
        CountingPipeWriter pipe = new(null);
        MessageChannelWriter<ReadOnlyMemory<byte>> writer = new(pipe, Serialize, BaseMemoryPool.Shared, maxFrameLength, padding);

        Assert.IsNull(await CatchAsync(writer, CreatePayload(largest), TestContext.CancellationToken).ConfigureAwait(false));

        int committed = pipe.Committed;

        Assert.AreEqual(4 + padding.PaddedLength(largest), committed);

        Exception? refused = await CatchAsync(writer, CreatePayload(largest + 1), TestContext.CancellationToken).ConfigureAwait(false);

        Assert.IsInstanceOfType<MessageTooLargeException>(refused);
        Assert.AreEqual(next, ((MessageTooLargeException)refused).Length);
        Assert.AreEqual(committed, pipe.Committed);
    }


    /// <summary>
    /// A payload whose bucket is longer than any frame is a message too large, whatever the maximum. The pool
    /// refuses the rental here, so the test holds no such memory.
    /// </summary>
    [TestMethod]
    public async Task APayloadWhoseBucketPassesAnyFrameIsATooLargeMessage()
    {
        using RefusingRentMemoryPool pool = new(BaseMemoryPool.Shared, refusedRent: 1);
        CountingPipeWriter pipe = new(null);
        MessageChannelWriter<ReadOnlyMemory<byte>> writer = new(pipe, (_, output) => _ = output.GetMemory(1 << 30), pool, int.MaxValue, FramePadding.PowersOfTwo(8));

        Exception? refused = await CatchAsync(writer, [], TestContext.CancellationToken).ConfigureAwait(false);

        Assert.IsInstanceOfType<MessageTooLargeException>(refused);
        Assert.AreEqual(int.MaxValue, ((MessageTooLargeException)refused).Length);
        Assert.AreEqual(Array.MaxLength, ((MessageTooLargeException)refused).MaxFrameLength);
    }


    /// <summary>
    /// A serializer that claims more bytes than it was given, or asks for a negative amount, is refused by the buffer
    /// before the frame starts. One that asks for more than any rental holds is refused as a message too large.
    /// </summary>
    [TestMethod]
    [DataRow("advance past the space", typeof(ArgumentOutOfRangeException))]
    [DataRow("advance backwards", typeof(ArgumentOutOfRangeException))]
    [DataRow("negative hint", typeof(ArgumentOutOfRangeException))]
    [DataRow("impossible hint", typeof(MessageTooLargeException))]
    public async Task ASerializerThatMisusesItsOutputIsRefused(string misuse, Type expected)
    {
        using ReturnObservingMemoryPool pool = new(BaseMemoryPool.Shared);
        CountingPipeWriter pipe = new(pool);
        MessageChannelWriter<ReadOnlyMemory<byte>> writer = new(pipe, (message, output) =>
        {
            int space = output.GetSpan().Length;
            output.Advance(space);
            switch(misuse)
            {
                case "advance past the space":
                    output.Advance(1);

                    break;

                case "advance backwards":
                    output.Advance(-1);

                    break;

                case "negative hint":
                    _ = output.GetSpan(-1);

                    break;

                default:
                    _ = output.GetMemory(int.MaxValue);

                    break;
            }
        }, pool);

        Exception? refused = await CatchAsync(writer, CreatePayload(5), TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(expected, refused?.GetType());
        Assert.AreEqual(0, pipe.Committed);
        Assert.AreEqual(1, pool.Rented);
        AssertBalanced(pool);
    }


    /// <summary>An output kept past the serializer's return hands out no memory, because its rental is back in the pool.</summary>
    [TestMethod]
    public async Task AnOutputKeptPastTheWriteIsDisposed()
    {
        IBufferWriter<byte>? kept = null;
        CountingPipeWriter pipe = new(null);
        MessageChannelWriter<ReadOnlyMemory<byte>> writer = new(pipe, (message, output) =>
        {
            kept = output;
            output.Write(message.Span);
        }, BaseMemoryPool.Shared);

        await writer.WriteAsync(CreatePayload(5), TestContext.CancellationToken).ConfigureAwait(false);

        Assert.IsNotNull(kept);
        Assert.ThrowsExactly<ObjectDisposedException>(() => kept.GetMemory());
        Assert.ThrowsExactly<ObjectDisposedException>(() => kept.Advance(0));
    }


    /// <summary>A payload that fills its bucket leaves no fill, so the pipe is asked to commit nothing further.</summary>
    [TestMethod]
    public async Task APayloadThatFillsItsBucketCommitsNoEmptyFill()
    {
        CountingPipeWriter pipe = new(null);
        MessageChannelWriter<ReadOnlyMemory<byte>> writer = new(pipe, Serialize, BaseMemoryPool.Shared, padding: FramePadding.FixedBuckets(64));

        await writer.WriteAsync(CreatePayload(60), TestContext.CancellationToken).ConfigureAwait(false);

        //The frame is the outer prefix, the inner prefix and the payload, each committed once.
        Assert.AreEqual(4 + 64, pipe.Committed);
        Assert.AreEqual(3, pipe.Advances);
    }


    /// <summary>A disposed buffer hands out no written bytes, because its rental is back in the pool.</summary>
    [TestMethod]
    public void ADisposedBufferHandsOutNoWrittenBytes()
    {
        PooledPayloadBuffer buffer = new(BaseMemoryPool.Shared, 1000, null);
        buffer.GetSpan(1)[0] = 1;
        buffer.Advance(1);

        buffer.Dispose();

        Assert.ThrowsExactly<ObjectDisposedException>(() => _ = buffer.WrittenSpan.Length);
    }


    /// <summary>
    /// An empty message whose smallest bucket passes the maximum is too large, although its serializer wrote and
    /// advanced nothing.
    /// </summary>
    [TestMethod]
    public async Task AnEmptyMessageWhoseSmallestBucketPassesTheMaximumIsTooLarge()
    {
        CountingPipeWriter pipe = new(null);
        MessageChannelWriter<ReadOnlyMemory<byte>> writer = new(pipe, Serialize, BaseMemoryPool.Shared, 32, FramePadding.FixedBuckets(64));

        Exception? refused = await CatchAsync(writer, [], TestContext.CancellationToken).ConfigureAwait(false);

        Assert.IsInstanceOfType<MessageTooLargeException>(refused);
        Assert.AreEqual(64, ((MessageTooLargeException)refused).Length);
        Assert.AreEqual(32, ((MessageTooLargeException)refused).MaxFrameLength);
        Assert.AreEqual(0, pipe.Committed);
    }


    /// <summary>An advance past the maximum is refused at once and counts no byte.</summary>
    [TestMethod]
    public void AnAdvancePastTheMaximumIsRefusedAtOnce()
    {
        using PooledPayloadBuffer buffer = new(BaseMemoryPool.Shared, 4, null);
        _ = buffer.GetSpan(5);

        MessageTooLargeException refused = Assert.ThrowsExactly<MessageTooLargeException>(() => buffer.Advance(5));

        Assert.AreEqual(5, refused.Length);
        Assert.AreEqual(4, refused.MaxFrameLength);
        Assert.AreEqual(0, buffer.WrittenCount);
    }


    /// <summary>A release that fails propagates, and a second disposal leaves that rental alone.</summary>
    [TestMethod]
    public void AFailedReleasePropagatesAndIsNotRepeated()
    {
        using ThrowingOwnerMemoryPool pool = new(BaseMemoryPool.Shared, throwingRent: 1);
        PooledPayloadBuffer buffer = new(pool, 1000, null);
        Memory<byte> lent = buffer.GetMemory();

        Assert.ThrowsExactly<InvalidOperationException>(buffer.Dispose);

        lent.Span[0] = 7;
        buffer.Dispose();

        Assert.AreEqual((byte)7, lent.Span[0]);
    }


    /// <summary>A request that exactly fills the rental in hand rents nothing further.</summary>
    [TestMethod]
    public void ARequestThatExactlyFillsTheRentalRentsNothingMore()
    {
        using ReturnObservingMemoryPool pool = new(BaseMemoryPool.Shared);
        using PooledPayloadBuffer buffer = new(pool, 1000, null);
        _ = buffer.GetSpan(1);

        _ = buffer.GetSpan(256);

        Assert.AreEqual(1, pool.Rented);
    }


    /// <summary>A long message moves through rentals that double, so it is rented for a few times only.</summary>
    [TestMethod]
    public async Task ALongMessageGrowsByDoubling()
    {
        using ReturnObservingMemoryPool pool = new(BaseMemoryPool.Shared);
        CountingPipeWriter pipe = new(pool);
        MessageChannelWriter<ReadOnlyMemory<byte>> writer = new(pipe, SerializeInChunks, pool);

        await writer.WriteAsync(CreatePayload(16000), TestContext.CancellationToken).ConfigureAwait(false);

        //The rentals are 256 bytes and each double of it up to 16384.
        Assert.AreEqual(7, pool.Rented);
        AssertBalanced(pool);
    }


    /// <summary>A request whose length passes an int is refused without asking the pool for it.</summary>
    [TestMethod]
    public void ARequestPastAnIntIsRefusedWithoutAskingThePool()
    {
        using RefusingRentMemoryPool pool = new(BaseMemoryPool.Shared, refusedRent: 2);
        using PooledPayloadBuffer buffer = new(pool, 1000, null);
        _ = buffer.GetSpan();
        buffer.Advance(1);

        MessageTooLargeException refused = Assert.ThrowsExactly<MessageTooLargeException>(() => _ = buffer.GetMemory(int.MaxValue));

        Assert.IsInstanceOfType<OverflowException>(refused.InnerException);
        Assert.AreEqual(0, pool.RefusedRents);
    }


    /// <summary>Asserts that every rental came back, and came back cleared.</summary>
    private static void AssertBalanced(ReturnObservingMemoryPool pool)
    {
        Assert.AreEqual(pool.Rented, pool.Returned);
        Assert.AreEqual(0, pool.DirtyReturns);
    }


    /// <summary>Creates a payload without a zero byte, so an uncleared rental is observable.</summary>
    private static byte[] CreatePayload(int length)
    {
        byte[] payload = new byte[length];
        for(int index = 0; index < length; index++)
        {
            payload[index] = (byte)(1 + (index % 255));
        }

        return payload;
    }


    /// <summary>Writes one message and returns the exception it ended with, or null.</summary>
    private static async Task<Exception?> CatchAsync(MessageChannelWriter<ReadOnlyMemory<byte>> writer, byte[] payload, CancellationToken cancellationToken)
    {
        Task write = writer.WriteAsync(payload, cancellationToken).AsTask();
        await write.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        return write.IsCanceled ? new OperationCanceledException() : write.Exception?.InnerException;
    }


    /// <summary>
    /// A pipe writer over one fixed buffer that counts the bytes committed and the flushes, and reads the pool's
    /// ledger when a flush begins.
    /// </summary>
    /// <param name="pool">The pool to read at a flush, or null when the test does not look.</param>
    private sealed class CountingPipeWriter(ReturnObservingMemoryPool? pool): PipeWriter
    {
        /// <summary>The memory behind every committed byte.</summary>
        private byte[] Buffer { get; } = new byte[128 * 1024];

        /// <summary>The number of advances attempted.</summary>
        public int Advances { get; private set; }

        /// <summary>The one-based advance that fails, or zero for none.</summary>
        public int FaultingAdvance { get; init; }

        /// <summary>The number of bytes committed.</summary>
        public int Committed { get; private set; }

        /// <summary>The number of flushes begun.</summary>
        public int Flushes { get; private set; }

        /// <summary>The number of rentals that were back in the pool when the last flush began.</summary>
        public int ReturnedAtFlush { get; private set; }

        /// <summary>The bytes committed.</summary>
        public ReadOnlySpan<byte> WrittenSpan => Buffer.AsSpan(0, Committed);


        /// <inheritdoc/>
        public override void Advance(int bytes)
        {
            Advances++;
            if(Advances == FaultingAdvance)
            {
                throw new IOException("The pipe is broken.");
            }

            Committed += bytes;
        }


        /// <inheritdoc/>
        public override Memory<byte> GetMemory(int sizeHint = 0) => Buffer.AsMemory(Committed);


        /// <inheritdoc/>
        public override Span<byte> GetSpan(int sizeHint = 0) => Buffer.AsSpan(Committed);


        /// <inheritdoc/>
        public override void CancelPendingFlush()
        {
        }


        /// <inheritdoc/>
        public override void Complete(Exception? exception = null)
        {
        }


        /// <inheritdoc/>
        public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default)
        {
            Flushes++;
            ReturnedAtFlush = pool?.Returned ?? 0;

            return new ValueTask<FlushResult>(new FlushResult(isCanceled: false, isCompleted: false));
        }
    }
}
