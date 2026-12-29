using System;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace Lumoin.Verisync.Core;

/// <summary>
/// The reconciliation XOR fold facade the kernel calls. Each member finds the widest vector backend the host
/// supports — 512, then 256, then 128 — and calls it for a run that fills at least one of its chunks. A shorter run,
/// and every run on a host without vector support, goes to the word backend. The kernel never names a width.
/// </summary>
/// <remarks>
/// The dispatch if-chain folds to one length test at JIT time because each
/// <c>Vector{N}.IsHardwareAccelerated</c> property is a JIT constant on a given host. The facade adds no
/// validation of its own; the chosen backend validates lengths and throws the same exceptions the scalar
/// reference would. Every backend is byte-identical in effect — pinned by the per-tier agreement tests and by
/// the stream-level agreement test — so which one runs is never wire-visible.
/// </remarks>
public static class ReconciliationXor
{
    /// <summary>
    /// Folds <paramref name="source"/> into <paramref name="destination"/> in place, setting
    /// <c>destination[i] ^= source[i]</c> for every index, through the backend the run's length and the host give.
    /// </summary>
    /// <param name="destination">The buffer accumulating the fold; mutated in place.</param>
    /// <param name="source">The bytes to fold in. Its length must equal <paramref name="destination"/>'s.</param>
    /// <exception cref="ArgumentException">Thrown by the chosen backend when the two spans differ in length.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Fold(Span<byte> destination, ReadOnlySpan<byte> source)
    {
        if(ReconciliationXorVector512Backend.IsSupported)
        {
            if(destination.Length >= Vector512<byte>.Count)
            {
                ReconciliationXorVector512Backend.Fold(destination, source);

                return;
            }
        }
        else if(ReconciliationXorVector256Backend.IsSupported)
        {
            if(destination.Length >= Vector256<byte>.Count)
            {
                ReconciliationXorVector256Backend.Fold(destination, source);

                return;
            }
        }
        else if(ReconciliationXorVector128Backend.IsSupported)
        {
            if(destination.Length >= Vector128<byte>.Count)
            {
                ReconciliationXorVector128Backend.Fold(destination, source);

                return;
            }
        }

        ReconciliationXorWordBackend.Fold(destination, source);
    }


    /// <summary>
    /// Writes the element-wise XOR of <paramref name="left"/> and <paramref name="right"/> into
    /// <paramref name="destination"/>, setting <c>destination[i] = left[i] ^ right[i]</c> for every index,
    /// through the backend the run's length and the host give.
    /// </summary>
    /// <param name="left">The first operand.</param>
    /// <param name="right">The second operand. Its length must equal <paramref name="left"/>'s.</param>
    /// <param name="destination">The buffer the result is written into; may alias either input. Its length must equal the operands'.</param>
    /// <exception cref="ArgumentException">Thrown by the chosen backend when the three spans are not all the same length.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Combine(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right, Span<byte> destination)
    {
        if(ReconciliationXorVector512Backend.IsSupported)
        {
            if(destination.Length >= Vector512<byte>.Count)
            {
                ReconciliationXorVector512Backend.Combine(left, right, destination);

                return;
            }
        }
        else if(ReconciliationXorVector256Backend.IsSupported)
        {
            if(destination.Length >= Vector256<byte>.Count)
            {
                ReconciliationXorVector256Backend.Combine(left, right, destination);

                return;
            }
        }
        else if(ReconciliationXorVector128Backend.IsSupported)
        {
            if(destination.Length >= Vector128<byte>.Count)
            {
                ReconciliationXorVector128Backend.Combine(left, right, destination);

                return;
            }
        }

        ReconciliationXorWordBackend.Combine(left, right, destination);
    }


    /// <summary>
    /// Determines whether every byte of <paramref name="bytes"/> is zero, through the backend the run's length and
    /// the host give. An empty span is neutral.
    /// </summary>
    /// <param name="bytes">The bytes to scan.</param>
    /// <returns><see langword="true"/> when no byte is non-zero.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsNeutral(ReadOnlySpan<byte> bytes)
    {
        if(ReconciliationXorVector512Backend.IsSupported)
        {
            if(bytes.Length >= Vector512<byte>.Count)
            {
                return ReconciliationXorVector512Backend.IsNeutral(bytes);
            }
        }
        else if(ReconciliationXorVector256Backend.IsSupported)
        {
            if(bytes.Length >= Vector256<byte>.Count)
            {
                return ReconciliationXorVector256Backend.IsNeutral(bytes);
            }
        }
        else if(ReconciliationXorVector128Backend.IsSupported)
        {
            if(bytes.Length >= Vector128<byte>.Count)
            {
                return ReconciliationXorVector128Backend.IsNeutral(bytes);
            }
        }

        return ReconciliationXorWordBackend.IsNeutral(bytes);
    }
}
