using System.Buffers;

namespace Lumoin.Verisync.Tests;

/// <summary>A pool whose selected rentals refuse their release, each with a failure that names the rental.</summary>
/// <param name="inner">The caller-owned pool that supplies each rental.</param>
/// <param name="throwingRents">The one-based rental numbers whose owners refuse release.</param>
internal sealed class NumberedThrowingMemoryPool(MemoryPool<byte> inner, params int[] throwingRents): MemoryPool<byte>
{
    /// <summary>The number of rentals handed out.</summary>
    public int Rented { get; private set; }


    /// <summary>The number of owner releases that raised a failure.</summary>
    public int FaultedReleases { get; private set; }


    /// <summary>The maximum buffer size supported by the inner pool.</summary>
    public override int MaxBufferSize => inner.MaxBufferSize;


    /// <summary>Rents from the inner pool and wraps the owner with its numbered release.</summary>
    /// <param name="minBufferSize">The minimum buffer size forwarded to the inner pool.</param>
    /// <returns>The wrapped rental owner.</returns>
    public override IMemoryOwner<byte> Rent(int minBufferSize = -1)
    {
        IMemoryOwner<byte> owner = inner.Rent(minBufferSize);
        Rented++;

        return new RentalOwner(this, owner, Rented);
    }


    /// <summary>Leaves the inner pool under the caller's ownership.</summary>
    /// <param name="disposing">Whether disposal was requested explicitly.</param>
    protected override void Dispose(bool disposing)
    {
    }


    /// <summary>An owner that releases its inner owner, or throws without releasing it when its number is selected.</summary>
    /// <param name="pool">The pool whose rentals and failures are counted.</param>
    /// <param name="owner">The owner supplying the rental memory.</param>
    /// <param name="number">The one-based number of the rental.</param>
    private sealed class RentalOwner(NumberedThrowingMemoryPool pool, IMemoryOwner<byte> owner, int number): IMemoryOwner<byte>
    {
        /// <summary>The memory supplied by the inner owner.</summary>
        public Memory<byte> Memory => owner.Memory;


        /// <summary>Releases the inner owner, or raises the failure of this rental.</summary>
        /// <exception cref="InvalidOperationException">Thrown for a selected rental.</exception>
        public void Dispose()
        {
            if(pool.IsRefusing(number))
            {
                pool.FaultedReleases++;

                throw new InvalidOperationException($"Rental {number} cannot be released.");
            }

            owner.Dispose();
        }
    }


    /// <summary>Whether the numbered rental refuses its release.</summary>
    private bool IsRefusing(int number) => throwingRents.Contains(number);
}
