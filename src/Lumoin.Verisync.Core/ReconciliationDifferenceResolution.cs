using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;

namespace Lumoin.Verisync.Core;

/// <summary>
/// The initiator's partition of a decoded difference: the items it must fetch from the peer because it lacks
/// them locally, the items it must push to the peer because it holds them and the peer never observed them,
/// and the dots it must drop locally because it holds them and the peer's context proves it observed and
/// removed them. An empty resolution — all three lists empty — is the quiescent outcome of reconciling two
/// equal snapshots.
/// </summary>
/// <remarks>
/// Unlike the wire records an empty resolution is legal, because quiescence is a normal outcome the host must
/// be able to express, and so an empty local-drop list is legal even though an empty <see cref="ReconciliationDrop"/>
/// is not. The items are copied at construction so a caller may reuse its buffers; equality is element-wise over the
/// fetch and push items and order-independent over the local drops, because a drop set has no inherent order. The
/// local drops are produced at decode time; the drops the peer must honour are found later, by the session, in the
/// fetch answer, and so are not a field here.
/// </remarks>
public sealed record ReconciliationDifferenceResolution
{
    /// <summary>
    /// Initializes a resolution from the items to fetch and the items to push, with no local drops, validating
    /// that neither array is default, that no item is empty, that neither list repeats an item, and that each
    /// list shares one item width, and copying every item.
    /// </summary>
    /// <param name="fetch">The fixed-width items the initiator lacks and must request from the peer.</param>
    /// <param name="push">The fixed-width items the initiator holds and must send to the peer.</param>
    /// <exception cref="ArgumentException">
    /// Thrown when either array is default, when an item is empty, when either list carries a duplicate item, or
    /// when a list mixes item widths.
    /// </exception>
    public ReconciliationDifferenceResolution(ImmutableArray<ReadOnlyMemory<byte>> fetch, ImmutableArray<ReadOnlyMemory<byte>> push)
        : this(fetch, push, ImmutableArray<DotState>.Empty)
    {
    }


    /// <summary>
    /// Initializes a resolution from the items to fetch, the items to push, and the dots to drop locally,
    /// validating that neither the fetch nor the push array is default, that no item is empty, that neither
    /// list repeats an item, that each list shares one item width, and that the local drops are not default and
    /// every dot is a well-formed, non-repeating dot — though an empty local-drop list is accepted, as
    /// quiescence — and copying every item.
    /// </summary>
    /// <param name="fetch">The fixed-width items the initiator lacks and must request from the peer.</param>
    /// <param name="push">The fixed-width items the initiator holds and must send to the peer.</param>
    /// <param name="localDrops">The dots the initiator holds that the peer observed and removed, to drop locally.</param>
    /// <exception cref="ArgumentException">
    /// Thrown when the fetch or push array is default, when an item is empty, when either list carries a
    /// duplicate item, when a list mixes item widths, when <paramref name="localDrops"/> is default, when a drop
    /// dot is <see langword="null"/>, when its replica is default or not <see cref="ReplicaId.Size"/> bytes, when
    /// a drop dot's counter is below one, or when two drop dots share a replica and a counter.
    /// </exception>
    public ReconciliationDifferenceResolution(ImmutableArray<ReadOnlyMemory<byte>> fetch, ImmutableArray<ReadOnlyMemory<byte>> push, ImmutableArray<DotState> localDrops)
    {
        if(localDrops.IsDefault)
        {
            throw new ArgumentException("A resolution's local-drop list cannot be default.", nameof(localDrops));
        }

        Fetch = CopyItems(fetch, "fetch", nameof(fetch));
        Push = CopyItems(push, "push", nameof(push));
        DotStateRun.Validate(localDrops, "A local-drop dot", nameof(localDrops));
        LocalDrops = localDrops;
    }


    /// <summary>The fixed-width items the initiator lacks and must request from the peer; empty when none.</summary>
    public ImmutableArray<ReadOnlyMemory<byte>> Fetch { get; }

    /// <summary>The fixed-width items the initiator holds and must send to the peer; empty when none.</summary>
    public ImmutableArray<ReadOnlyMemory<byte>> Push { get; }

    /// <summary>The dots the initiator holds that the peer observed and removed, to drop locally; empty when none.</summary>
    public ImmutableArray<DotState> LocalDrops { get; }


    /// <summary>The quiescent resolution with all three lists empty, shared because it carries no state.</summary>
    public static ReconciliationDifferenceResolution Empty { get; } = new([], [], []);


    /// <summary>Determines whether <paramref name="other"/> carries the same fetch items, push items, and local drops.</summary>
    /// <param name="other">The resolution to compare with.</param>
    /// <returns><see langword="true"/> when the fetch items and the push items are element-wise byte-equal and the local drops match as a set.</returns>
    /// <remarks>
    /// The synthesized record equality is replaced because it would compare the <see cref="ImmutableArray{T}"/>
    /// members by reference identity; resolution equality is byte-sequence equality over the fetch and push items
    /// and order-independent set equality over the local drops.
    /// </remarks>
    public bool Equals([NotNullWhen(true)] ReconciliationDifferenceResolution? other)
    {
        if(other is null)
        {
            return false;
        }

        if(ReferenceEquals(this, other))
        {
            return true;
        }

        return ItemsEqual(Fetch, other.Fetch) && ItemsEqual(Push, other.Push) && DotStateRun.SetEquals(LocalDrops, other.LocalDrops);
    }


    /// <inheritdoc/>
    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach(ReadOnlyMemory<byte> item in Fetch)
        {
            hash.AddBytes(item.Span);
        }

        //The count separates the two lists, so an item moved from one to the other changes the hash.
        hash.Add(Fetch.Length);
        foreach(ReadOnlyMemory<byte> item in Push)
        {
            hash.AddBytes(item.Span);
        }

        //Order-independent over the local drops: each dot contributes the same combined hash regardless of
        //position, so a reorder of the same set hashes identically. The replica's bytes feed the hash, not its
        //array identity.
        int dropsHash = 0;
        foreach(DotState dot in LocalDrops)
        {
            var perDot = new HashCode();
            perDot.AddBytes(dot.Replica.AsSpan());
            perDot.Add(dot.Counter);
            dropsHash ^= perDot.ToHashCode();
        }

        hash.Add(dropsHash);

        return hash.ToHashCode();
    }


    /// <summary>Determines whether two lists carry byte-equal items in the same order.</summary>
    /// <param name="left">One list.</param>
    /// <param name="right">The other list.</param>
    /// <returns><see langword="true"/> when the lists have one length and are byte-equal at every position.</returns>
    private static bool ItemsEqual(ImmutableArray<ReadOnlyMemory<byte>> left, ImmutableArray<ReadOnlyMemory<byte>> right)
    {
        if(left.Length != right.Length)
        {
            return false;
        }

        for(int i = 0; i < left.Length; i++)
        {
            if(!left[i].Span.SequenceEqual(right[i].Span))
            {
                return false;
            }
        }

        return true;
    }


    /// <summary>Validates one list of items and copies every item.</summary>
    /// <param name="items">The items.</param>
    /// <param name="label">The word that names the list in a failure.</param>
    /// <param name="paramName">The caller's parameter the failure names.</param>
    /// <returns>The copied items in the same order.</returns>
    /// <exception cref="ArgumentException">Thrown when the array is default, or an item is empty, repeats, or differs in width from the first.</exception>
    private static ImmutableArray<ReadOnlyMemory<byte>> CopyItems(ImmutableArray<ReadOnlyMemory<byte>> items, string label, string paramName)
    {
        if(items.IsDefault)
        {
            throw new ArgumentException($"A resolution's {label} list cannot be default.", paramName);
        }

        if(items.IsEmpty)
        {
            return [];
        }

        int itemLength = items[0].Length;
        if(itemLength == 0)
        {
            throw new ArgumentException($"A {label} item cannot be empty.", paramName);
        }

        HashSet<ContentAddress> seen = new(items.Length);
        ImmutableArray<ReadOnlyMemory<byte>>.Builder copies = ImmutableArray.CreateBuilder<ReadOnlyMemory<byte>>(items.Length);
        foreach(ReadOnlyMemory<byte> item in items)
        {
            if(item.Length != itemLength)
            {
                throw new ArgumentException($"Every {label} item must share the first item's width.", paramName);
            }

            if(!seen.Add(new ContentAddress(item)))
            {
                throw new ArgumentException($"A resolution cannot carry duplicate {label} items.", paramName);
            }

            copies.Add(item.ToArray());
        }

        return copies.MoveToImmutable();
    }
}
