using Lumoin.Verisync.Core;
using System.Buffers.Binary;
using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// The contract <see cref="ReplicaId"/>, <see cref="ClusterId"/> and <see cref="StoreIncarnation"/> share as fixed-width
/// values: a value is exactly its bytes in memory order, every byte takes part in equality, the order is that of the bytes
/// where the type has one, and a value finds itself as a key in the collections the library keeps identities in.
/// </summary>
[TestClass]
internal sealed class IdentityLayoutTests
{
    /// <summary>The number of leading bytes the hash code is read from.</summary>
    private const int HashedByteCount = sizeof(int);

    /// <summary>The number of keys that is past the size up to which a frozen dictionary scans its keys.</summary>
    private const int ManyKeyCount = 24;

    /// <summary>Builds a value from its bytes.</summary>
    /// <typeparam name="T">The identity type.</typeparam>
    /// <param name="source">The bytes.</param>
    /// <returns>The value.</returns>
    private delegate T FromSpanDelegate<T>(ReadOnlySpan<byte> source);

    /// <summary>Reads a value's bytes into a new array.</summary>
    /// <typeparam name="T">The identity type.</typeparam>
    /// <param name="value">The value.</param>
    /// <returns>The bytes.</returns>
    private delegate byte[] ReadBytesDelegate<T>(T value);


    /// <summary>A value is as wide as its bytes, and every read returns the bytes it was built from.</summary>
    [TestMethod]
    public void AValueIsExactlyItsBytes()
    {
        AssertHoldsItsBytes(ReplicaId.Size, ReplicaId.FromSpan,
            value => value.AsSpan().ToArray(), value => value.ToArray(), value => Copied(ReplicaId.Size, value.CopyTo));
        AssertHoldsItsBytes(ClusterId.Size, ClusterId.FromSpan,
            value => value.AsSpan().ToArray(), value => value.ToArray(), value => Copied(ClusterId.Size, value.CopyTo));
        AssertHoldsItsBytes(StoreIncarnation.Size, StoreIncarnation.FromSpan,
            value => value.AsSpan().ToArray(), value => value.ToArray(), value => Copied(StoreIncarnation.Size, value.CopyTo));
    }


    /// <summary>The entropy source is handed every byte of the value, and the value holds the bytes it wrote.</summary>
    [TestMethod]
    public void AGeneratedValueHoldsEveryByteTheEntropySourceWrote()
    {
        Assert.AreSequenceEqual(Sequential(ReplicaId.Size), ReplicaId.Generate(FillSequential).ToArray());
        Assert.AreSequenceEqual(Sequential(StoreIncarnation.Size), StoreIncarnation.Generate(FillSequential).ToArray());
    }


    /// <summary>Two values that differ in one byte are unequal, wherever the byte is.</summary>
    [TestMethod]
    public void EveryByteTakesPartInEquality()
    {
        AssertEveryByteTakesPartInEquality(ReplicaId.Size, ReplicaId.FromSpan);
        AssertEveryByteTakesPartInEquality(ClusterId.Size, ClusterId.FromSpan);
        AssertEveryByteTakesPartInEquality(StoreIncarnation.Size, StoreIncarnation.FromSpan);
    }


    /// <summary>The hash code is the leading four bytes read as a little-endian integer, so a difference in any of them changes it.</summary>
    [TestMethod]
    public void TheHashCodeIsTheLeadingBytes()
    {
        AssertHashesItsLeadingBytes(ReplicaId.Size, ReplicaId.FromSpan);
        AssertHashesItsLeadingBytes(ClusterId.Size, ClusterId.FromSpan);
        AssertHashesItsLeadingBytes(StoreIncarnation.Size, StoreIncarnation.FromSpan);
    }


    /// <summary>
    /// The first differing byte decides the order, whatever follows it. The later bytes are set against it, so reading a
    /// word as a little-endian number gives the opposite answer.
    /// </summary>
    [TestMethod]
    public void TheOrderIsThatOfTheFirstDifferingByte()
    {
        AssertFirstDifferingByteDecides(ReplicaId.Size, ReplicaId.FromSpan);
        AssertFirstDifferingByteDecides(ClusterId.Size, ClusterId.FromSpan);
    }


    /// <summary>A value built apart from the key finds the key in every collection, and a value that differs in the last byte does not.</summary>
    /// <param name="keyCount">The number of keys the collections hold.</param>
    [TestMethod]
    [DataRow(1)]
    [DataRow(ManyKeyCount)]
    public void AValueFindsItselfAsAKey(int keyCount)
    {
        AssertFindsItselfAsAKey(ReplicaId.Size, ReplicaId.FromSpan, keyCount);
        AssertFindsItselfAsAKey(ClusterId.Size, ClusterId.FromSpan, keyCount);
        AssertFindsItselfAsAKey(StoreIncarnation.Size, StoreIncarnation.FromSpan, keyCount);
    }


    /// <summary>Asserts the width of a value and what each of its reads returns.</summary>
    /// <typeparam name="T">The identity type.</typeparam>
    /// <param name="size">The width in bytes.</param>
    /// <param name="fromSpan">Builds a value.</param>
    /// <param name="reads">The reads of a value's bytes.</param>
    private static void AssertHoldsItsBytes<T>(int size, FromSpanDelegate<T> fromSpan, params ReadBytesDelegate<T>[] reads) where T: struct
    {
        byte[] bytes = Sequential(size);
        T value = fromSpan(bytes);

        Assert.AreEqual(size, Unsafe.SizeOf<T>(), typeof(T).Name);
        foreach(ReadBytesDelegate<T> read in reads)
        {
            Assert.AreSequenceEqual(bytes, read(value), typeof(T).Name);
        }
    }


    /// <summary>Asserts that a change of each byte alone makes a value unequal, and that equal bytes make it equal.</summary>
    /// <typeparam name="T">The identity type.</typeparam>
    /// <param name="size">The width in bytes.</param>
    /// <param name="fromSpan">Builds a value.</param>
    private static void AssertEveryByteTakesPartInEquality<T>(int size, FromSpanDelegate<T> fromSpan) where T: struct, IEquatable<T>
    {
        T value = fromSpan(Sequential(size));
        T same = fromSpan(Sequential(size));

        Assert.IsTrue(value.Equals(same), typeof(T).Name);
        Assert.IsTrue(value.Equals((object)same), typeof(T).Name);
        for(int index = 0; index < size; index++)
        {
            T other = fromSpan(SequentialExcept(size, index));

            Assert.IsFalse(value.Equals(other), $"{typeof(T).Name} byte {index}.");
            Assert.IsFalse(value.Equals((object)other), $"{typeof(T).Name} byte {index}.");
        }
    }


    /// <summary>Asserts the value of the hash code and that it changes with each of the bytes it is read from.</summary>
    /// <typeparam name="T">The identity type.</typeparam>
    /// <param name="size">The width in bytes.</param>
    /// <param name="fromSpan">Builds a value.</param>
    private static void AssertHashesItsLeadingBytes<T>(int size, FromSpanDelegate<T> fromSpan) where T: struct
    {
        byte[] bytes = Sequential(size);
        int hash = fromSpan(bytes).GetHashCode();

        Assert.AreEqual(BinaryPrimitives.ReadInt32LittleEndian(bytes), hash, typeof(T).Name);
        for(int index = 0; index < HashedByteCount; index++)
        {
            Assert.AreNotEqual(hash, fromSpan(SequentialExcept(size, index)).GetHashCode(), $"{typeof(T).Name} byte {index}.");
        }
    }


    /// <summary>Asserts for each byte that it decides the order when it is the first that differs.</summary>
    /// <typeparam name="T">The identity type.</typeparam>
    /// <param name="size">The width in bytes.</param>
    /// <param name="fromSpan">Builds a value.</param>
    private static void AssertFirstDifferingByteDecides<T>(int size, FromSpanDelegate<T> fromSpan) where T: struct, IComparable<T>
    {
        for(int index = 0; index < size; index++)
        {
            byte[] lower = new byte[size];
            byte[] higher = new byte[size];
            lower[index] = 1;
            higher[index] = 2;
            lower.AsSpan(index + 1).Fill(0xFF);

            Assert.IsLessThan(0, fromSpan(lower).CompareTo(fromSpan(higher)), $"{typeof(T).Name} byte {index}.");
            Assert.IsGreaterThan(0, fromSpan(higher).CompareTo(fromSpan(lower)), $"{typeof(T).Name} byte {index}.");
        }
    }


    /// <summary>Asserts that each key is found by an equal value, and that a value which is no key is not found.</summary>
    /// <typeparam name="T">The identity type.</typeparam>
    /// <param name="size">The width in bytes.</param>
    /// <param name="fromSpan">Builds a value.</param>
    /// <param name="keyCount">The number of keys.</param>
    private static void AssertFindsItselfAsAKey<T>(int size, FromSpanDelegate<T> fromSpan, int keyCount) where T: struct, IEquatable<T>
    {
        ImmutableArray<T> keys = [.. Enumerable.Range(1, keyCount).Select(number => fromSpan(Numbered(size, number)))];
        Dictionary<T, int> dictionary = keys.Select((key, index) => (key, index)).ToDictionary(pair => pair.key, pair => pair.index);
        FrozenDictionary<T, int> frozen = dictionary.ToFrozenDictionary();
        HashSet<T> set = new(frozen.Keys);

        Assert.HasCount(keyCount, set);
        for(int number = 1; number <= keyCount; number++)
        {
            T key = fromSpan(Numbered(size, number));

            Assert.AreEqual(number - 1, dictionary[key], typeof(T).Name);
            Assert.AreEqual(number - 1, frozen[key], typeof(T).Name);
            Assert.Contains(key, set, typeof(T).Name);
            bool isInArray = keys.Contains(key);
            Assert.IsTrue(isInArray, typeof(T).Name);
        }

        //The absent value has the bytes of a key except the last one, so it has that key's hash code.
        byte[] absentBytes = Numbered(size, 1);
        absentBytes[^1] ^= 0xFF;
        T absent = fromSpan(absentBytes);

        Assert.IsFalse(dictionary.ContainsKey(absent), typeof(T).Name);
        Assert.IsFalse(frozen.ContainsKey(absent), typeof(T).Name);
        Assert.DoesNotContain(absent, set, typeof(T).Name);
        bool isAbsentInArray = keys.Contains(absent);
        Assert.IsFalse(isAbsentInArray, typeof(T).Name);
    }


    /// <summary>Reads a value's bytes by copying them into a caller's buffer.</summary>
    /// <param name="size">The width in bytes.</param>
    /// <param name="copyTo">The copy.</param>
    /// <returns>The buffer after the copy.</returns>
    private static byte[] Copied(int size, FillEntropyDelegate copyTo)
    {
        byte[] destination = new byte[size];
        copyTo(destination);

        return destination;
    }


    /// <summary>Fills a buffer with bytes that count up from one.</summary>
    /// <param name="destination">The buffer.</param>
    private static void FillSequential(Span<byte> destination)
    {
        for(int index = 0; index < destination.Length; index++)
        {
            destination[index] = (byte)(index + 1);
        }
    }


    /// <summary>Creates bytes that count up from one, so that none is zero and no two are alike.</summary>
    /// <param name="size">The number of bytes.</param>
    /// <returns>The bytes.</returns>
    private static byte[] Sequential(int size)
    {
        byte[] bytes = new byte[size];
        FillSequential(bytes);

        return bytes;
    }


    /// <summary>Creates the bytes of <see cref="Sequential"/> with one of them changed.</summary>
    /// <param name="size">The number of bytes.</param>
    /// <param name="index">The index of the changed byte.</param>
    /// <returns>The bytes.</returns>
    private static byte[] SequentialExcept(int size, int index)
    {
        byte[] bytes = Sequential(size);
        bytes[index] ^= 0x80;

        return bytes;
    }


    /// <summary>Creates the bytes of <see cref="Sequential"/> with the first one replaced by a number.</summary>
    /// <param name="size">The number of bytes.</param>
    /// <param name="number">The number, below 256.</param>
    /// <returns>The bytes.</returns>
    private static byte[] Numbered(int size, int number)
    {
        byte[] bytes = Sequential(size);
        bytes[0] = (byte)number;

        return bytes;
    }
}
