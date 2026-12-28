using System;
using System.Buffers;
using System.Runtime.ExceptionServices;

namespace Lumoin.Verisync.Core;

/// <summary>
/// A growing buffer writer over one rental from a <see cref="MemoryPool{T}"/>, holding a message while it is
/// serialized for one frame. It rents on the first request for space, so a serializer that asks for none rents
/// nothing, and it refuses the byte that would pass the frame's maximum, so an oversized message stops there.
/// </summary>
/// <remarks>
/// <para>
/// The buffer owns its rental and returns it cleared, on growth and on <see cref="Dispose"/>; it never disposes
/// the pool. A pool may return more than was asked for, and the buffer uses the length it asked for alone. It is
/// not safe for concurrent calls, and a span or memory it handed out is valid only until the next request for
/// space or <see cref="Dispose"/>.
/// </para>
/// <para>
/// Only bytes written count toward the maximum. A serializer may ask for more space than it goes on to fill, so a
/// request that reaches past the maximum is served, and a rental is at most the maximum plus the larger of that
/// request and <see cref="GrowthSlack"/>.
/// </para>
/// </remarks>
internal sealed class PooledPayloadBuffer: IBufferWriter<byte>, IDisposable
{
    /// <summary>The smallest rental, which holds most protocol messages without growing.</summary>
    private const int MinCapacity = 256;

    /// <summary>
    /// The space growth leaves past the maximum, so a serializer that asks for a working block near the end of a
    /// message of exactly the maximum causes no further rental.
    /// </summary>
    private const int GrowthSlack = 4096;


    /// <summary>Creates an empty buffer that rents from <paramref name="pool"/>.</summary>
    /// <param name="pool">The pool to rent from.</param>
    /// <param name="maxFrameLength">
    /// The largest frame payload, in bytes, padding included. A value above <see cref="Array.MaxLength"/> acts as
    /// that length, because one rental holds the payload.
    /// </param>
    /// <param name="padding">The policy that pads the payload to a bucket, or <see langword="null"/> for none.</param>
    public PooledPayloadBuffer(MemoryPool<byte> pool, int maxFrameLength, FramePadding? padding)
    {
        Pool = pool;
        MaxFrameLength = Math.Min(maxFrameLength, Array.MaxLength);
        Padding = padding;
        MaxPayloadLength = padding?.MaxPayloadLength(MaxFrameLength) ?? MaxFrameLength;
    }


    /// <summary>The number of bytes written.</summary>
    public int WrittenCount { get; private set; }

    /// <summary>The bytes written.</summary>
    /// <exception cref="ObjectDisposedException">Thrown when the buffer has been disposed.</exception>
    public ReadOnlySpan<byte> WrittenSpan
    {
        get
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);

            return Owner is null ? [] : Owner.Memory.Span[..WrittenCount];
        }
    }

    private MemoryPool<byte> Pool { get; }

    /// <summary>The largest frame payload, in bytes, padding included.</summary>
    private int MaxFrameLength { get; }

    private FramePadding? Padding { get; }

    /// <summary>The most bytes the frame carries before padding, or -1 when the padding leaves room for none.</summary>
    private int MaxPayloadLength { get; }

    /// <summary>The current rental, or <see langword="null"/> before the first request and after disposal.</summary>
    private IMemoryOwner<byte>? Owner { get; set; }

    /// <summary>The length asked of the pool for the current rental.</summary>
    private int Capacity { get; set; }

    private bool IsDisposed { get; set; }


    /// <summary>The length of the frame that holds the bytes written, padding included.</summary>
    /// <returns>The frame payload length in bytes.</returns>
    /// <exception cref="MessageTooLargeException">
    /// Thrown when the frame would pass the maximum, which an empty payload does when the smallest bucket does.
    /// </exception>
    public int MeasureFrame()
    {
        if(WrittenCount > MaxPayloadLength)
        {
            throw TooLarge(WrittenCount, null);
        }

        return (int)FrameLength(WrittenCount);
    }


    /// <inheritdoc/>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="count"/> is negative or passes the space the buffer holds.</exception>
    /// <exception cref="MessageTooLargeException">Thrown when the bytes would pass the frame's maximum.</exception>
    /// <exception cref="ObjectDisposedException">Thrown when the buffer has been disposed.</exception>
    public void Advance(int count)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, Capacity - WrittenCount);
        if(WrittenCount + count > MaxPayloadLength)
        {
            throw TooLarge(WrittenCount + count, null);
        }

        WrittenCount += count;
    }


    /// <inheritdoc/>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="sizeHint"/> is negative.</exception>
    /// <exception cref="MessageTooLargeException">
    /// Thrown when the space asked for passes the frame's maximum and cannot be rented.
    /// </exception>
    /// <exception cref="ObjectDisposedException">Thrown when the buffer has been disposed.</exception>
    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        return Reserve(sizeHint).Memory[WrittenCount..Capacity];
    }


    /// <inheritdoc/>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="sizeHint"/> is negative.</exception>
    /// <exception cref="MessageTooLargeException">
    /// Thrown when the space asked for passes the frame's maximum and cannot be rented.
    /// </exception>
    /// <exception cref="ObjectDisposedException">Thrown when the buffer has been disposed.</exception>
    public Span<byte> GetSpan(int sizeHint = 0)
    {
        return Reserve(sizeHint).Memory.Span[WrittenCount..Capacity];
    }


    /// <summary>Clears the rental and returns it to the pool. The call is idempotent.</summary>
    public void Dispose()
    {
        if(IsDisposed)
        {
            return;
        }

        IsDisposed = true;
        Release(Owner, Capacity);
        Owner = null;
    }


    /// <summary>Ensures the rental holds at least the hinted number of bytes, and at least one, past those written.</summary>
    /// <param name="sizeHint">The number of further bytes asked for.</param>
    /// <returns>The rental that holds them.</returns>
    private IMemoryOwner<byte> Reserve(int sizeHint)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        ArgumentOutOfRangeException.ThrowIfNegative(sizeHint);

        //The sum is taken in 64 bits, so a hint near the largest int is refused below rather than wrapping.
        long required = (long)WrittenCount + Math.Max(sizeHint, 1);
        if(Owner is { } current && required <= Capacity)
        {
            return current;
        }

        IMemoryOwner<byte> grown = Rent(required, out int capacity);
        IMemoryOwner<byte>? retired = Owner;
        int retiredCapacity = Capacity;
        retired?.Memory.Span[..WrittenCount].CopyTo(grown.Memory.Span);

        //The grown rental is installed before the retired one is released, so a failing release leaks nothing.
        Owner = grown;
        Capacity = capacity;
        Release(retired, retiredCapacity);

        return grown;
    }


    /// <summary>Rents at least the required length, doubling the current capacity up to what the frame can use.</summary>
    /// <param name="required">The least length to rent.</param>
    /// <param name="capacity">The length asked of the pool.</param>
    /// <returns>The rental.</returns>
    /// <exception cref="MessageTooLargeException">
    /// Thrown when the length passes the frame's maximum and cannot be rented. A pool's failure within the maximum
    /// is its own.
    /// </exception>
    private IMemoryOwner<byte> Rent(long required, out int capacity)
    {
        long usable = Math.Max(MaxPayloadLength, 0) + (long)GrowthSlack;
        long grown = Math.Max(required, Math.Min(Math.Max((long)Capacity * 2, MinCapacity), usable));
        try
        {
            //A length no array holds is left for the pool to refuse, or for the narrowing when it passes an int.
            capacity = checked((int)Math.Max(required, Math.Min(grown, Array.MaxLength)));

            return Pool.Rent(capacity);
        }
        catch(Exception failure) when(required > MaxPayloadLength)
        {
            throw TooLarge(required, failure);
        }
    }


    /// <summary>The length of the frame that holds a payload, padding included.</summary>
    /// <param name="payloadLength">The payload length in bytes.</param>
    /// <returns>The frame payload length in bytes.</returns>
    private long FrameLength(long payloadLength)
    {
        return Padding?.BucketLength(payloadLength) ?? payloadLength;
    }


    /// <summary>Creates the refusal of a payload that has reached a length past the maximum.</summary>
    /// <param name="payloadLength">The payload length in bytes, before padding.</param>
    /// <param name="cause">The failure behind it, or <see langword="null"/>.</param>
    /// <returns>The exception to throw.</returns>
    private MessageTooLargeException TooLarge(long payloadLength, Exception? cause)
    {
        return new MessageTooLargeException((int)Math.Min(FrameLength(payloadLength), int.MaxValue), MaxFrameLength, cause);
    }


    /// <summary>Clears and returns a rental, if there is one, and propagates the first failure.</summary>
    /// <param name="owner">The rental to return.</param>
    /// <param name="capacity">The number of bytes the buffer could have handed out from it.</param>
    private static void Release(IMemoryOwner<byte>? owner, int capacity)
    {
        if(owner is null)
        {
            return;
        }

        Exception? failure = null;
        ReconciliationRental.Release(owner, capacity, ref failure);
        if(failure is not null)
        {
            ExceptionDispatchInfo.Throw(failure);
        }
    }
}
