using Lumoin.Base;
using Lumoin.Verisync.Core;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// One replica's host for a remove-aware (dot-cloud) anti-entropy session: a mutable
/// <see cref="DottedVersionVectorSet{T}"/> projected once into the reconciliation items, with the classifier
/// and the apply, drop, and merge hooks the session drives. It reproduces
/// <see cref="DottedVersionVectorSet{T}.Merge(DottedVersionVectorSet{T})"/> by manipulating the set's state
/// directly and rebuilding with <see cref="DottedVersionVectorSet{T}.FromState"/>, folding with every insert
/// exactly the context the session hands over, so a context that did not dominate an inserted dot would be
/// rejected there. It is shared by the
/// in-process law tests (<see cref="RemoveAwareReconciliationLawTests"/>) and the serialized-socket
/// integration test (<see cref="RemoveAwareReconciliationSocketTests"/>): the host logic is identical, only
/// the transport differs.
/// </summary>
internal sealed class RemoveAwareReconciliationHost
{
    private static ReconciliationContract Contract { get; } = ReconciliationContract.ContentHashDefault;

    private DottedReconciliationProjection<string> Projection { get; }


    public RemoveAwareReconciliationHost(DottedVersionVectorSet<string> start)
    {
        Current = start;
        Projection = new DottedReconciliationProjection<string>(start.ToState(), Contract, Digest, Canonicalize, BaseMemoryPool.Shared);
    }


    /// <summary>
    /// The current converged state, read after the session completes.
    /// </summary>
    public DottedVersionVectorSet<string> Current { get; private set; }

    /// <summary>
    /// The pinned items the session encodes, one per present dotted entry.
    /// </summary>
    public ReadOnlyMemory<byte>[] Items => [.. Projection.Items];

    /// <summary>
    /// The local causal context the session ships once, the projected state's context.
    /// </summary>
    public VectorClockState LocalContext => Projection.Context;


    /// <summary>
    /// The initiator classifier mirroring DottedVersionVectorSet.Merge.
    /// </summary>
    /// <remarks>
    /// A decoded item held here is a present-here, absent-there dot: covered by the peer context means the peer
    /// observed and removed it, so it is a local drop; otherwise it is pushed for the peer to add. A decoded
    /// item not held here is fetched; the fetch answer carries the dot. No value is read here.
    /// </remarks>
    public ReconciliationDifferenceResolution ResolveDifference(IReadOnlyList<ReadOnlyMemory<byte>> decodedItems, VectorClockState peerContext)
    {
        VectorClock peer = VectorClock.FromState(peerContext);

        ImmutableArray<ReadOnlyMemory<byte>>.Builder fetch = ImmutableArray.CreateBuilder<ReadOnlyMemory<byte>>();
        ImmutableArray<ReadOnlyMemory<byte>>.Builder push = ImmutableArray.CreateBuilder<ReadOnlyMemory<byte>>();
        ImmutableArray<DotState>.Builder localDrops = ImmutableArray.CreateBuilder<DotState>();

        foreach(ReadOnlyMemory<byte> item in decodedItems)
        {
            if(Projection.TryResolve(item, out DottedEntry<string>? entry))
            {
                if(ContextCovers(peer, entry))
                {
                    localDrops.Add(new DotState(entry.Replica, entry.Counter));
                }
                else
                {
                    push.Add(item);
                }
            }
            else
            {
                fetch.Add(item);
            }
        }

        return new ReconciliationDifferenceResolution(fetch.ToImmutable(), push.ToImmutable(), localDrops.ToImmutable());
    }


    /// <summary>
    /// Reads the entries of one part of an answer or a push. The session asks only for items this side holds, so each
    /// resolves to its dotted entry.
    /// </summary>
    [SuppressMessage("Performance", "CA1859", Justification = "ReadEntries is a ReadReconciliationEntriesDelegate target, so its return type must be the delegate's IReadOnlyList rather than the concrete List.")]
    public IReadOnlyList<ReconciliationElementEntry<DottedEntry<string>>> ReadEntries(IReadOnlyList<ReadOnlyMemory<byte>> items)
    {
        var entries = new List<ReconciliationElementEntry<DottedEntry<string>>>(items.Count);
        foreach(ReadOnlyMemory<byte> item in items)
        {
            if(!Projection.TryResolve(item, out DottedEntry<string>? entry))
            {
                throw new InvalidOperationException("The host was asked to read an item it does not hold.");
            }

            entries.Add(new ReconciliationElementEntry<DottedEntry<string>>(item, entry));
        }

        return entries;
    }


    /// <summary>Reads the dot of a held item, or null when the projection does not hold it.</summary>
    /// <param name="item">The item.</param>
    /// <returns>The dot of the item's entry, or <see langword="null"/>.</returns>
    public DotState? ReadItemDot(ReadOnlyMemory<byte> item)
    {
        return Projection.TryResolve(item, out DottedEntry<string>? entry) ? ReadDot(entry) : null;
    }


    /// <summary>Reads the dot of an entry.</summary>
    /// <param name="entry">The entry.</param>
    /// <returns>The entry's replica and counter.</returns>
    public static DotState ReadDot(DottedEntry<string> entry)
    {
        return new DotState(entry.Replica, entry.Counter);
    }


    /// <summary>
    /// Adds every entry under its exact dot and folds the context the session computed for them in the same step.
    /// </summary>
    public ValueTask ApplyElements(IReadOnlyList<ReconciliationElementEntry<DottedEntry<string>>> entries, VectorClockState foldContext, CancellationToken cancellationToken)
    {
        Current = RebuildWithAdditions([.. entries.Select(entry => entry.Element)], VectorClock.FromState(foldContext));

        return ValueTask.CompletedTask;
    }


    /// <summary>
    /// Drops each present entry a dot names and keeps the rest. The context stays, and it already covers every dropped
    /// dot, so the removed entry never resurrects.
    /// </summary>
    public ValueTask ApplyDrops(IReadOnlyList<DotState> dots, CancellationToken cancellationToken)
    {
        var toDrop = new HashSet<(string Replica, long Counter)>();
        foreach(DotState dot in dots)
        {
            toDrop.Add((Convert.ToHexString(dot.Replica.AsSpan()), dot.Counter));
        }

        DottedVersionVectorSetState<string> state = Current.ToState();
        ImmutableArray<DottedEntry<string>>.Builder retained = ImmutableArray.CreateBuilder<DottedEntry<string>>();
        foreach(DottedEntry<string> entry in state.Entries)
        {
            if(!toDrop.Contains((Convert.ToHexString(entry.Replica.AsSpan()), entry.Counter)))
            {
                retained.Add(entry);
            }
        }

        Current = DottedVersionVectorSet<string>.FromState(new DottedVersionVectorSetState<string>(state.Context, retained.ToImmutable()));

        return ValueTask.CompletedTask;
    }


    /// <summary>
    /// Folds the peer's whole context: the context advances to the merged context while the entries stay as they are.
    /// </summary>
    public ValueTask MergeContext(VectorClockState peerContext, CancellationToken cancellationToken)
    {
        VectorClock peer = VectorClock.FromState(peerContext);
        VectorClock mergedContext = Current.Context.Merge(peer);
        DottedVersionVectorSetState<string> state = Current.ToState();
        Current = DottedVersionVectorSet<string>.FromState(new DottedVersionVectorSetState<string>(mergedContext.ToState(), state.Entries));

        return ValueTask.CompletedTask;
    }


    /// <summary>
    /// Rebuilds the set with the additions folded in under their exact dots and the context advanced to the
    /// merged context.
    /// </summary>
    /// <remarks>
    /// The folded context dominates the added dots and the local context the retained ones, so the merged context
    /// dominates every dot — the reconstruction invariant FromState enforces.
    /// </remarks>
    private DottedVersionVectorSet<string> RebuildWithAdditions(List<DottedEntry<string>> additions, VectorClock peer)
    {
        DottedVersionVectorSetState<string> state = Current.ToState();
        ImmutableArray<DottedEntry<string>>.Builder entries = ImmutableArray.CreateBuilder<DottedEntry<string>>(state.Entries.Length + additions.Count);
        entries.AddRange(state.Entries);
        entries.AddRange(additions);

        VectorClock mergedContext = Current.Context.Merge(peer);

        return DottedVersionVectorSet<string>.FromState(new DottedVersionVectorSetState<string>(mergedContext.ToState(), entries.ToImmutable()));
    }


    /// <summary>
    /// contextCovers(ctx, dot) = ctx[dot.Replica] >= dot.Counter, the literal Merge rule reading the context
    /// entry for the dot's replica against the dot's counter.
    /// </summary>
    private static bool ContextCovers(VectorClock context, DottedEntry<string> entry)
    {
        return context[ReplicaId.FromSpan(entry.Replica.AsSpan())] >= entry.Counter;
    }


    /// <summary>
    /// The canonical value bytes are the UTF-8 encoding of the string, as the slice-1 projection tests use.
    /// </summary>
    private static ReadOnlyMemory<byte> Canonicalize(string value) => Encoding.UTF8.GetBytes(value);


    /// <summary>
    /// The digest is SHA-256 over the frame, the 32-byte content-hash the default contract expects.
    /// </summary>
    private static ReadOnlyMemory<byte> Digest(ReadOnlyMemory<byte> canonicalBytes) => SHA256.HashData(canonicalBytes.Span);
}
