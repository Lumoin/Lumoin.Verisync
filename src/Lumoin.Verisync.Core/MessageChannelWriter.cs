using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO.Pipelines;
using System.Threading;
using System.Threading.Tasks;

namespace Lumoin.Verisync.Core;

/// <summary>
/// Writes messages to a <see cref="PipeWriter"/> as length-prefixed frames, serializing each through an
/// injected <see cref="SerializeMessageDelegate{TMessage}"/>. The pipe may be backed by a socket, an
/// in-memory <see cref="Pipe"/>, or any duplex stream — the writer is channel-agnostic.
/// </summary>
/// <typeparam name="TMessage">The message type.</typeparam>
/// <remarks>
/// <para>
/// Without padding, each frame is a four-byte big-endian length prefix followed by the serialized payload.
/// This is the push side of the seam: callers push messages in with
/// <see cref="WriteAsync(TMessage, CancellationToken)"/>.
/// </para>
/// <para>
/// With a <see cref="FramePadding"/> policy, the outer four-byte prefix instead declares the <em>padded</em>
/// length (a bucket size), and the padded payload is a four-byte big-endian <em>real</em> length prefix, the
/// real payload bytes, then zero fill to the bucket. This quantizes the wire length so an observer cannot
/// distinguish message types by frame size; see <see cref="FramePadding"/> for the full wire format. The
/// reading peer must be configured with the same policy, exactly as it must share
/// <c>maxFrameLength</c>: a mismatch yields a deserialization failure, not a clean error.
/// </para>
/// <para>
/// A message is serialized into memory rented from the supplied <see cref="MemoryPool{T}"/> and copied into the
/// pipe once. The rental is cleared and returned before the write flushes, and on every path that does not reach
/// the flush, so a serializer must not keep the buffer it is handed. The buffer refuses the byte that would take
/// the frame past its maximum with a <see cref="MessageTooLargeException"/>, which a serializer lets through.
/// </para>
/// <para>
/// One write runs at a time. A caller awaits each write before it starts the next, and a write that starts while
/// another has not finished is refused rather than queued, because a queue here would hide how far a slow peer is
/// behind. A host with several senders on one connection gives them one queue or lock of its own.
/// </para>
/// </remarks>
public sealed class MessageChannelWriter<TMessage>
{
    private const int FrameHeaderLength = 4;

    /// <summary>
    /// One while a write is in progress and zero otherwise. A field, because the interlocked claim takes a
    /// reference to it.
    /// </summary>
    private int isWriting;

    private PipeWriter Writer { get; }
    private SerializeMessageDelegate<TMessage> Serialize { get; }
    private MemoryPool<byte> Pool { get; }
    private int MaxFrameLength { get; }
    private FramePadding? Padding { get; }

    /// <summary>The failure that ended the channel, or <see langword="null"/> while the writer is usable.</summary>
    private Exception? Fault { get; set; }


    /// <summary>
    /// Initializes a new writer over <paramref name="writer"/>, serializing with <paramref name="serialize"/>.
    /// </summary>
    /// <param name="writer">The destination pipe writer.</param>
    /// <param name="serialize">The serializer for each message.</param>
    /// <param name="pool">
    /// The pool each message's serialization buffer is rented from. Required and non-null, so memory provenance is
    /// explicit at every writer. The writer never disposes it.
    /// </param>
    /// <param name="maxFrameLength">
    /// The largest frame payload produced, in bytes. Defaults to
    /// <see cref="MessageChannel.DefaultMaxFrameLength"/>. Match the reading peer's limit: a compliant reader fails
    /// the connection on an oversized frame, so failing here is the friendlier error. When
    /// <paramref name="padding"/> is supplied this bounds the padded length, not the real payload. A value above
    /// <see cref="Array.MaxLength"/> acts as that length.
    /// </param>
    /// <param name="padding">
    /// An optional padding policy that quantizes the wire length to size buckets to hide message types from a
    /// network observer. When <see langword="null"/> the wire format is exactly the unpadded format, byte for byte.
    /// The reading peer must be configured with the same policy.
    /// </param>
    /// <exception cref="ArgumentNullException">
    /// Thrown if <paramref name="writer"/>, <paramref name="serialize"/>, or <paramref name="pool"/> is
    /// <see langword="null"/>.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">Thrown if <paramref name="maxFrameLength"/> is less than one.</exception>
    public MessageChannelWriter(PipeWriter writer, SerializeMessageDelegate<TMessage> serialize, MemoryPool<byte> pool, int maxFrameLength = MessageChannel.DefaultMaxFrameLength, FramePadding? padding = null)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(serialize);
        ArgumentNullException.ThrowIfNull(pool);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxFrameLength, 1);
        Writer = writer;
        Serialize = serialize;
        Pool = pool;
        MaxFrameLength = maxFrameLength;
        Padding = padding;
    }


    /// <summary>
    /// Serializes <paramref name="message"/> and writes it as one framed message, flushing the pipe.
    /// </summary>
    /// <param name="message">The message to write.</param>
    /// <param name="cancellationToken">
    /// The cancellation token. Cancelling it once the frame is on its way ends the channel, not just this write.
    /// </param>
    /// <returns>
    /// The flush's own result. <see cref="FlushResult.IsCompleted"/> means the reading side has completed and will
    /// read nothing further. <see cref="FlushResult.IsCanceled"/> is never set, because a cancelled flush throws.
    /// </returns>
    /// <remarks>
    /// <para>
    /// A write that fails before any byte of its frame is committed leaves the writer usable: a message that does
    /// not serialize, one that is too large, and a token already cancelled when the frame is ready.
    /// </para>
    /// <para>
    /// A write that is cancelled or fails after that may have put part of a frame on the wire, and no later frame
    /// could be told apart from the rest of it. The writer is faulted: every later write throws
    /// <see cref="MessageChannelFaultedException"/> carrying the first failure, and nothing more is written. Pass
    /// a token that is cancelled only when the connection is to end.
    /// </para>
    /// </remarks>
    /// <exception cref="MessageTooLargeException">
    /// Thrown if the frame — the serialized payload, or its padded length when a <see cref="FramePadding"/> policy
    /// is configured — is longer than the configured maximum frame length. Nothing was written.
    /// </exception>
    /// <exception cref="MessageChannelFaultedException">
    /// Thrown if an earlier write ended after part of its frame was committed. Nothing was written.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// Thrown if another write on this writer has not finished. That write is not affected, nothing of this one was
    /// written, and the writer stays usable.
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// Thrown if <paramref name="cancellationToken"/> is cancelled, or the flush is cancelled through
    /// <see cref="PipeWriter.CancelPendingFlush"/>, before the flush finishes.
    /// </exception>
    public async ValueTask<FlushResult> WriteAsync(TMessage message, CancellationToken cancellationToken = default)
    {
        if(Interlocked.Exchange(ref isWriting, 1) != 0)
        {
            throw new InvalidOperationException("Another write is in progress on this writer. Its frame may be half committed, so writes run one at a time: await each before starting the next.");
        }

        bool isCommitting = false;
        try
        {
            if(Fault is not null)
            {
                throw new MessageChannelFaultedException($"An earlier write ended the channel, so nothing more is written: {Fault.Message}", Fault);
            }

            //The rental is held only until the payload stands in the pipe, so a flush parked on a slow peer holds
            //none of it.
            using(PooledPayloadBuffer payload = new(Pool, MaxFrameLength, Padding))
            {
                Serialize(message, payload);
                int frameLength = payload.MeasureFrame();

                //The last point at which a cancelled write leaves the channel whole.
                cancellationToken.ThrowIfCancellationRequested();

                //The outer prefix declares the frame length, the only quantity a network observer can measure.
                BinaryPrimitives.WriteUInt32BigEndian(Writer.GetSpan(FrameHeaderLength), (uint)frameLength);

                isCommitting = true;
                Writer.Advance(FrameHeaderLength);
                CommitPayload(payload.WrittenSpan, frameLength);
            }

            FlushResult result = await Writer.FlushAsync(cancellationToken).ConfigureAwait(false);
            if(result.IsCanceled)
            {
                throw new OperationCanceledException("The flush of a frame was cancelled.");
            }

            return result;
        }
        catch(Exception failure) when(isCommitting)
        {
            Fault = failure;

            throw;
        }
        finally
        {
            Volatile.Write(ref isWriting, 0);
        }
    }


    /// <summary>
    /// Signals that no more messages will be written, completing the underlying pipe so a reader's
    /// enumeration ends. On a faulted writer the pipe is completed with the failure, so the torn frame is never
    /// followed by a clean end.
    /// </summary>
    /// <returns>A task that completes when the pipe writer has been completed.</returns>
    public ValueTask CompleteAsync() => Writer.CompleteAsync(Fault);


    /// <summary>Commits the frame's payload to the pipe: the bytes alone, or a padded bucket holding them.</summary>
    /// <param name="payload">The serialized message.</param>
    /// <param name="frameLength">The frame length the outer prefix declares.</param>
    private void CommitPayload(ReadOnlySpan<byte> payload, int frameLength)
    {
        if(Padding is null)
        {
            Writer.Write(payload);

            return;
        }

        //Inside the bucket: the real length, the real payload, then zero fill to the bucket boundary.
        BinaryPrimitives.WriteUInt32BigEndian(Writer.GetSpan(FrameHeaderLength), (uint)payload.Length);
        Writer.Advance(FrameHeaderLength);
        Writer.Write(payload);

        int fillLength = frameLength - FrameHeaderLength - payload.Length;
        if(fillLength > 0)
        {
            Span<byte> fill = Writer.GetSpan(fillLength)[..fillLength];
            fill.Clear();
            Writer.Advance(fillLength);
        }
    }
}
