using System.Buffers;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// A pool that records the order in which its rentals are released, and that can dispose a chosen object from inside
/// the first release, as an owner of the host's pool is free to do.
/// </summary>
/// <param name="inner">The caller-owned pool that supplies each rental.</param>
internal sealed class ReleaseOrderMemoryPool(MemoryPool<byte> inner): MemoryPool<byte>
{
    /// <summary>The one-based numbers of the released rentals, in the order their releases began.</summary>
    private readonly List<int> releases = [];


    /// <summary>The number of rentals handed out.</summary>
    public int Rented { get; private set; }


    /// <summary>The one-based numbers of the released rentals, in the order their releases began.</summary>
    public IReadOnlyList<int> Releases => releases;


    /// <summary>The object the first release disposes, or <see langword="null"/> when it disposes none.</summary>
    public IDisposable? DisposedByTheFirstRelease { get; set; }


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


    /// <summary>An owner that records its release, then releases its inner owner.</summary>
    /// <param name="pool">The pool that records the release.</param>
    /// <param name="owner">The owner supplying the rental memory.</param>
    /// <param name="number">The one-based number of the rental.</param>
    private sealed class RentalOwner(ReleaseOrderMemoryPool pool, IMemoryOwner<byte> owner, int number): IMemoryOwner<byte>
    {
        /// <summary>The memory supplied by the inner owner.</summary>
        public Memory<byte> Memory => owner.Memory;


        /// <summary>Records the release, disposes the pool's chosen object if this is the first release, and releases the inner owner.</summary>
        public void Dispose()
        {
            pool.releases.Add(number);
            if(pool.releases.Count == 1)
            {
                pool.DisposedByTheFirstRelease?.Dispose();
            }

            owner.Dispose();
        }
    }
}
