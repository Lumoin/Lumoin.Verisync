using System.Buffers;

namespace Lumoin.Verisync.Tests;

/// <summary>A pool that counts its rentals and returns from any thread and fails a second release of one rental.</summary>
/// <param name="inner">The pool that supplies each rental; it stays under the caller's ownership.</param>
internal sealed class CountingMemoryPool(MemoryPool<byte> inner): MemoryPool<byte>
{
    /// <summary>The number of rentals handed out.</summary>
    private int rented;

    /// <summary>The number of rentals returned, each counted once.</summary>
    private int returned;

    /// <summary>The number of releases of a rental that had been returned already.</summary>
    private int repeatedReleases;


    /// <summary>The number of rentals handed out and not returned.</summary>
    public int Outstanding => Volatile.Read(ref rented) - Volatile.Read(ref returned);

    /// <summary>The number of releases of a rental that had been returned already.</summary>
    public int RepeatedReleases => Volatile.Read(ref repeatedReleases);

    /// <summary>The maximum buffer size supported by the inner pool.</summary>
    public override int MaxBufferSize => inner.MaxBufferSize;


    /// <summary>Rents from the inner pool and counts the rental.</summary>
    /// <param name="minBufferSize">The minimum buffer size forwarded to the inner pool.</param>
    /// <returns>The wrapped rental owner.</returns>
    public override IMemoryOwner<byte> Rent(int minBufferSize = -1)
    {
        IMemoryOwner<byte> owner = inner.Rent(minBufferSize);
        _ = Interlocked.Increment(ref rented);

        return new RentalOwner(this, owner);
    }


    /// <summary>Leaves the inner pool under the caller's ownership.</summary>
    /// <param name="disposing">Whether disposal was requested explicitly.</param>
    protected override void Dispose(bool disposing)
    {
    }


    /// <summary>An owner that returns its rental once and refuses every later release.</summary>
    /// <param name="pool">The pool whose counters are updated.</param>
    /// <param name="owner">The owner supplying the rental memory.</param>
    private sealed class RentalOwner(CountingMemoryPool pool, IMemoryOwner<byte> owner): IMemoryOwner<byte>
    {
        /// <summary>One once the rental has been returned, and zero before.</summary>
        private int isReturned;


        /// <summary>The memory supplied by the inner owner.</summary>
        public Memory<byte> Memory => owner.Memory;


        /// <summary>Returns the rental.</summary>
        /// <exception cref="InvalidOperationException">Thrown when the rental has been returned already.</exception>
        public void Dispose()
        {
            if(Interlocked.Exchange(ref isReturned, 1) != 0)
            {
                _ = Interlocked.Increment(ref pool.repeatedReleases);

                throw new InvalidOperationException("The rental has been returned already.");
            }

            owner.Dispose();
            _ = Interlocked.Increment(ref pool.returned);
        }
    }
}
