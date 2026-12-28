using System;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace Lumoin.Verisync.Core;

/// <summary>
/// The eight-byte word backend for the reconciliation XOR fold. Whole words are XORed in one operation each and the
/// trailing bytes fall through to <see cref="ReconciliationXorScalarBackend"/>, so the result is byte-identical to the
/// scalar reference. It serves runs too short to fill a vector, and the bytes a vector tier has left after its last
/// full chunk.
/// </summary>
/// <remarks>
/// The operations need no vector support, so <see cref="IsSupported"/> is always <see langword="true"/>. An operation
/// that writes validates the lengths before it writes anything.
/// </remarks>
public static class ReconciliationXorWordBackend
{
    /// <summary>Whether this backend can run on the current host. The word backend is always supported.</summary>
    public static bool IsSupported => true;


    /// <summary>
    /// Folds <paramref name="source"/> into <paramref name="destination"/> in place, setting
    /// <c>destination[i] ^= source[i]</c> for every index.
    /// </summary>
    /// <param name="destination">The buffer accumulating the fold; mutated in place.</param>
    /// <param name="source">The bytes to fold in. Its length must equal <paramref name="destination"/>'s.</param>
    /// <exception cref="ArgumentException">Thrown when the two spans differ in length.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Fold(Span<byte> destination, ReadOnlySpan<byte> source)
    {
        if(destination.Length != source.Length)
        {
            throw new ArgumentException("A fold requires the destination and source to have equal length.", nameof(source));
        }

        while(destination.Length >= sizeof(ulong))
        {
            ulong word = BinaryPrimitives.ReadUInt64LittleEndian(destination) ^ BinaryPrimitives.ReadUInt64LittleEndian(source);
            BinaryPrimitives.WriteUInt64LittleEndian(destination, word);

            destination = destination[sizeof(ulong)..];
            source = source[sizeof(ulong)..];
        }

        ReconciliationXorScalarBackend.Fold(destination, source);
    }


    /// <summary>
    /// Writes the element-wise XOR of <paramref name="left"/> and <paramref name="right"/> into
    /// <paramref name="destination"/>, setting <c>destination[i] = left[i] ^ right[i]</c> for every index.
    /// </summary>
    /// <param name="left">The first operand.</param>
    /// <param name="right">The second operand. Its length must equal <paramref name="left"/>'s.</param>
    /// <param name="destination">The buffer the result is written into; may alias either input. Its length must equal the operands'.</param>
    /// <exception cref="ArgumentException">Thrown when the three spans are not all the same length.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Combine(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right, Span<byte> destination)
    {
        if(left.Length != right.Length || left.Length != destination.Length)
        {
            throw new ArgumentException("A combine requires the left, right, and destination spans to have equal length.", nameof(right));
        }

        while(destination.Length >= sizeof(ulong))
        {
            ulong word = BinaryPrimitives.ReadUInt64LittleEndian(left) ^ BinaryPrimitives.ReadUInt64LittleEndian(right);
            BinaryPrimitives.WriteUInt64LittleEndian(destination, word);

            left = left[sizeof(ulong)..];
            right = right[sizeof(ulong)..];
            destination = destination[sizeof(ulong)..];
        }

        ReconciliationXorScalarBackend.Combine(left, right, destination);
    }


    /// <summary>
    /// Determines whether every byte of <paramref name="bytes"/> is zero. An empty span is neutral.
    /// </summary>
    /// <param name="bytes">The bytes to scan.</param>
    /// <returns><see langword="true"/> when no byte is non-zero.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsNeutral(ReadOnlySpan<byte> bytes)
    {
        while(bytes.Length >= sizeof(ulong))
        {
            if(BinaryPrimitives.ReadUInt64LittleEndian(bytes) != 0)
            {
                return false;
            }

            bytes = bytes[sizeof(ulong)..];
        }

        return ReconciliationXorScalarBackend.IsNeutral(bytes);
    }
}
