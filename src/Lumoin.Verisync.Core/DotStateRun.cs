using System;
using System.Collections.Generic;
using System.Collections.Immutable;

namespace Lumoin.Verisync.Core;

/// <summary>
/// Validates and compares the runs of dots that reconciliation records carry, in time linear in the run.
/// </summary>
/// <remarks>
/// A dot is keyed by its replica's bytes and its counter, never by the array that holds the bytes.
/// </remarks>
internal static class DotStateRun
{
    /// <summary>Validates that every dot of <paramref name="dots"/> is well-formed and that none repeats.</summary>
    /// <param name="dots">The dots, which must not be a default array.</param>
    /// <param name="label">The words that name one dot in a failure, such as "A drop dot".</param>
    /// <param name="paramName">The caller's parameter the failure names.</param>
    /// <exception cref="ArgumentException">
    /// Thrown when a dot is <see langword="null"/>, when its replica is default or not <see cref="ReplicaId.Size"/>
    /// bytes, when its counter is below one, or when two dots share a replica and a counter.
    /// </exception>
    public static void Validate(ImmutableArray<DotState> dots, string label, string paramName)
    {
        HashSet<(ContentAddress Replica, long Counter)> seen = new(dots.Length);
        foreach(DotState dot in dots)
        {
            if(dot is null)
            {
                throw new ArgumentException($"{label} cannot be null.", paramName);
            }

            if(dot.Replica.IsDefault || dot.Replica.Length != ReplicaId.Size)
            {
                throw new ArgumentException($"{label}'s replica must be {ReplicaId.Size} bytes.", paramName);
            }

            if(dot.Counter < 1)
            {
                throw new ArgumentException($"{label}'s counter must be at least one.", paramName);
            }

            if(!seen.Add(KeyOf(dot)))
            {
                throw new ArgumentException($"{label} cannot repeat.", paramName);
            }
        }
    }


    /// <summary>Determines whether two validated runs carry the same dots in any order.</summary>
    /// <param name="left">A run <see cref="Validate"/> accepted.</param>
    /// <param name="right">Another run <see cref="Validate"/> accepted.</param>
    /// <returns><see langword="true"/> when the runs are equal as sets.</returns>
    public static bool SetEquals(ImmutableArray<DotState> left, ImmutableArray<DotState> right)
    {
        //Neither run repeats a dot, so equal lengths and containment in one direction are equality.
        if(left.Length != right.Length)
        {
            return false;
        }

        HashSet<(ContentAddress Replica, long Counter)> keys = new(right.Length);
        foreach(DotState dot in right)
        {
            _ = keys.Add(KeyOf(dot));
        }

        foreach(DotState dot in left)
        {
            if(!keys.Contains(KeyOf(dot)))
            {
                return false;
            }
        }

        return true;
    }


    /// <summary>Returns the value a dot is keyed by.</summary>
    /// <param name="dot">A dot whose replica is not a default array.</param>
    /// <returns>The replica's bytes and the counter, equal for equal dots whichever arrays hold the bytes.</returns>
    public static (ContentAddress Replica, long Counter) KeyOf(DotState dot)
    {
        return (new ContentAddress(dot.Replica.AsMemory()), dot.Counter);
    }


    /// <summary>
    /// Compares two dots in the ascending order a remove-aware transfer travels in: the replica bytes, unsigned and
    /// from the first byte on, and then the counter.
    /// </summary>
    /// <param name="left">A dot whose replica is not a default array.</param>
    /// <param name="right">A dot whose replica is not a default array.</param>
    /// <returns>A negative number, zero, or a positive number as <paramref name="left"/> orders before, equal to, or after <paramref name="right"/>.</returns>
    public static int Compare(DotState left, DotState right)
    {
        int replica = left.Replica.AsSpan().SequenceCompareTo(right.Replica.AsSpan());

        return replica != 0 ? replica : left.Counter.CompareTo(right.Counter);
    }
}
