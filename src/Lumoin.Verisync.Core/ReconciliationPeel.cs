using System;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Lumoin.Verisync.Core;

/// <summary>
/// Decodes a run of combined symbols in one call, over memory the caller lends. From the combined symbols of two sets a
/// decode recovers what a <see cref="ReconciliationDecoder"/> that absorbed them recovers, barring a checksum collision
/// and given room for the items. It rents nothing and leaves no managed object behind.
/// </summary>
/// <remarks>
/// <para>
/// There are two forms, which differ in how they take the symbols in. <see cref="Decode"/> takes them in by index, ends at
/// the first prefix that is complete, and gives that prefix's length. It is the form for a caller that wants the least
/// number of symbols that sufficed, or whose run may be much longer than the difference needs.
/// <see cref="DecodeWhole"/> takes the whole run in before it examines a symbol. It is the form for a caller that has no
/// use for that number.
/// </para>
/// <para>
/// The masquerade bound of <see cref="ReconciliationDecoder"/> holds here unchanged, with
/// <see cref="ReconciliationPeelResult.PurityCheckCount"/> as its multiplier.
/// <see cref="ReconciliationPeelResult.FalseDecodeProbabilityBound"/> is the bound for the whole decode.
/// </para>
/// </remarks>
public static class ReconciliationPeel
{
    /// <summary>The value of a cell's flag while the cell is on the worklist.</summary>
    private const byte OnWorklist = 1;

    /// <summary>The value of a cell's flag while the cell is not on the worklist.</summary>
    private const byte OffWorklist = 0;

    /// <summary>The value of a table slot that names no item. Any other value is an item's ordinal plus one.</summary>
    private const int EmptySlot = 0;

    /// <summary>The number of bits in a byte.</summary>
    private const int BitsPerByte = 8;


    /// <summary>
    /// Gives the bytes of scratch memory a <see cref="Decode"/> or a <see cref="DecodeWhole"/> of
    /// <paramref name="symbolCount"/> symbols needs. The length depends on the count only, and zero symbols need none.
    /// </summary>
    /// <param name="symbolCount">The number of symbols to decode.</param>
    /// <returns>The length in bytes.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown when <paramref name="symbolCount"/> is negative, or so large that the length would exceed <see cref="int.MaxValue"/>.
    /// </exception>
    public static int ScratchLength(int symbolCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(symbolCount);

        long length = new ScratchLayout(symbolCount).Length;
        if(length > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(symbolCount), symbolCount, $"The scratch of a decode must not exceed {int.MaxValue} bytes.");
        }

        return (int)length;
    }


    /// <summary>
    /// Decodes the difference that a run of combined symbols carries, peeling in place, and writes the decoded items
    /// into <paramref name="items"/>. Every argument is checked before the token is read and before anything is written.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The symbols are taken in one at a time in the order of their indices, and after each one the decode peels until no
    /// cell taken in reveals another item. The decode ends at the first prefix that is complete. It does not examine the
    /// symbols past that prefix, though their bytes may still be written.
    /// </para>
    /// <para>
    /// The item limit is the lesser of the items <paramref name="items"/> has room for and the number of symbols. Barring
    /// a checksum collision a cell yields at most one new item, so a difference stream never decodes more items than it
    /// has symbols. When one more item would decode and the limit is full, the decode stops at once with
    /// <see cref="ReconciliationPeelOutcome.ItemLimitReached"/>, and the decoded count equals the limit.
    /// </para>
    /// <para>
    /// A prefix is complete when it has at least one symbol and cell zero is neutral once no cell of it reveals another
    /// item. The decode is then <see cref="ReconciliationPeelOutcome.Complete"/>. When every symbol is taken in and no
    /// prefix was complete, it is <see cref="ReconciliationPeelOutcome.Incomplete"/>. Zero symbols are incomplete with zero
    /// items, and nothing is read or written for them.
    /// </para>
    /// <para>
    /// The order of the items is not specified. For the combined symbols of two sets, the set of items and the outcome are
    /// determined by the symbols and are what a <see cref="ReconciliationDecoder"/> that absorbed them recovers, barring a
    /// checksum collision and given room for the items. For a run that is not such a stream, which items decode and whether
    /// the outcome is complete depend on the order of the peel and are not specified. Every decoded item still passed its
    /// purity check.
    /// </para>
    /// <para>
    /// Which side holds an item is the caller's to resolve, as with <see cref="ReconciliationDecoder"/>.
    /// </para>
    /// <para>
    /// The three memories must not overlap. The caller keeps to that, and the call does not check it. No managed object
    /// is made, except an exception when one is thrown.
    /// </para>
    /// </remarks>
    /// <param name="contract">The contract the symbols were produced under.</param>
    /// <param name="symbols">
    /// The combined symbols of the indices from zero up, consecutive, each <see cref="ReconciliationContract.SymbolWidth"/>
    /// bytes: the sum and then the checksum. The run is consumed, and what the memory holds after the call is not specified.
    /// </param>
    /// <param name="items">
    /// The room for the decoded items, written consecutively from its start, <see cref="ReconciliationContract.ItemWidth"/>
    /// bytes each. Bytes past the last decoded item are not written.
    /// </param>
    /// <param name="scratch">
    /// Working memory of at least <see cref="ScratchLength"/> bytes for the number of symbols. It need not be cleared
    /// before the call, and what the bytes used hold after it is not specified. Bytes past that length are not written.
    /// </param>
    /// <param name="cancellationToken">
    /// Read before each examination of a cell, so at least once for every symbol taken in. A decode of zero symbols does
    /// not read it.
    /// </param>
    /// <returns>
    /// The number of items decoded, how the decode ended, the number of symbols it took in, the number of purity checks it
    /// made, and the bound on a false decode that follows from them.
    /// </returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="contract"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// Thrown when the length of <paramref name="symbols"/> is not a whole multiple of the contract's symbol width, or when
    /// <paramref name="scratch"/> is too short.
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// Thrown when <paramref name="cancellationToken"/> is signalled and the decode reads it. What the three memories hold
    /// after it is not specified.
    /// </exception>
    public static ReconciliationPeelResult Decode(ReconciliationContract contract, Span<byte> symbols, Span<byte> items, Span<byte> scratch, CancellationToken cancellationToken = default)
    {
        return Peel(contract, symbols, items, scratch, takesWholeRun: false, cancellationToken);
    }


    /// <summary>
    /// Decodes the difference that a run of combined symbols carries as <see cref="Decode"/> does, but takes every symbol
    /// in before it examines any. Every argument is checked before the token is read and before anything is written.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The decode peels until no cell of the run reveals another item, and examines every symbol, also those past a prefix
    /// that is complete. <see cref="ReconciliationPeelResult.AbsorbedCount"/> is the number of symbols given, whatever the
    /// outcome, and says nothing about how many of them the difference needed. <see cref="Decode"/> gives that number.
    /// </para>
    /// <para>
    /// The item limit is that of <see cref="Decode"/>. When one more item would decode and the limit is full, the decode
    /// stops at once with <see cref="ReconciliationPeelOutcome.ItemLimitReached"/>, and the decoded count equals the limit.
    /// </para>
    /// <para>
    /// The decode is <see cref="ReconciliationPeelOutcome.Complete"/> when the run has at least one symbol and cell zero is
    /// neutral once no cell reveals another item, and <see cref="ReconciliationPeelOutcome.Incomplete"/> when it is not.
    /// Zero symbols are incomplete with zero items, and nothing is read or written for them.
    /// </para>
    /// <para>
    /// The order of the items is not specified and need not be that of <see cref="Decode"/>. For the combined symbols of two
    /// sets, the set of items and the outcome are those of <see cref="Decode"/> over the same run, barring a checksum
    /// collision and given room for the items. For a run that is not such a stream, which items decode and whether the
    /// outcome is complete depend on the order of the peel and are not specified. Every decoded item still passed its purity
    /// check.
    /// </para>
    /// <para>
    /// Which side holds an item is the caller's to resolve, as with <see cref="ReconciliationDecoder"/>.
    /// </para>
    /// <para>
    /// The three memories must not overlap. The caller keeps to that, and the call does not check it. No managed object
    /// is made, except an exception when one is thrown.
    /// </para>
    /// </remarks>
    /// <param name="contract">The contract the symbols were produced under.</param>
    /// <param name="symbols">
    /// The combined symbols of the indices from zero up, consecutive, each <see cref="ReconciliationContract.SymbolWidth"/>
    /// bytes: the sum and then the checksum. The run is consumed, and what the memory holds after the call is not specified.
    /// </param>
    /// <param name="items">
    /// The room for the decoded items, written consecutively from its start, <see cref="ReconciliationContract.ItemWidth"/>
    /// bytes each. Bytes past the last decoded item are not written.
    /// </param>
    /// <param name="scratch">
    /// Working memory of at least <see cref="ScratchLength"/> bytes for the number of symbols. It need not be cleared
    /// before the call, and what the bytes used hold after it is not specified. Bytes past that length are not written.
    /// </param>
    /// <param name="cancellationToken">
    /// Read before each examination of a cell. A decode of zero symbols does not read it.
    /// </param>
    /// <returns>
    /// The number of items decoded, how the decode ended, the number of symbols given, the number of purity checks it made,
    /// and the bound on a false decode that follows from them.
    /// </returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="contract"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// Thrown when the length of <paramref name="symbols"/> is not a whole multiple of the contract's symbol width, or when
    /// <paramref name="scratch"/> is too short.
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// Thrown when <paramref name="cancellationToken"/> is signalled and the decode reads it. What the three memories hold
    /// after it is not specified.
    /// </exception>
    public static ReconciliationPeelResult DecodeWhole(ReconciliationContract contract, Span<byte> symbols, Span<byte> items, Span<byte> scratch, CancellationToken cancellationToken = default)
    {
        return Peel(contract, symbols, items, scratch, takesWholeRun: true, cancellationToken);
    }


    /// <summary>
    /// The decode of both forms: checks the arguments, then takes symbols in, peels until no cell taken in reveals another
    /// item and tests for completion, until the decode is complete or every symbol is taken in.
    /// </summary>
    /// <param name="contract">The contract the symbols were produced under.</param>
    /// <param name="symbols">The run of combined symbols, which is consumed.</param>
    /// <param name="items">The room for the decoded items.</param>
    /// <param name="scratch">Working memory of at least <see cref="ScratchLength"/> bytes for the number of symbols.</param>
    /// <param name="takesWholeRun">Whether all symbols are taken in at once, instead of one at a time.</param>
    /// <param name="cancellationToken">The token, read before each examination of a cell.</param>
    /// <returns>The result, whose absorbed count is the number of symbols taken in.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="contract"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// Thrown when the length of <paramref name="symbols"/> is not a whole multiple of the contract's symbol width, or when
    /// <paramref name="scratch"/> is too short.
    /// </exception>
    /// <exception cref="OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is signalled and the decode reads it.</exception>
    private static ReconciliationPeelResult Peel(ReconciliationContract contract, Span<byte> symbols, Span<byte> items, Span<byte> scratch, bool takesWholeRun, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(contract);

        if(symbols.Length % contract.SymbolWidth != 0)
        {
            throw new ArgumentException($"A run of symbols must be a whole multiple of {contract.SymbolWidth} bytes.", nameof(symbols));
        }

        int itemWidth = contract.ItemWidth;
        int symbolWidth = contract.SymbolWidth;
        int symbolCount = symbols.Length / symbolWidth;
        ScratchLayout layout = new(symbolCount);
        if(scratch.Length < layout.Length)
        {
            throw new ArgumentException($"The scratch of a decode of {symbolCount} symbols must hold {layout.Length} bytes.", nameof(scratch));
        }

        //The scratch holds the whole layout, so each region's length and offset fits an int. Each region is sliced to its
        //exact length, so an access outside it throws.
        Span<byte> worklist = scratch[..(int)layout.WorklistLength];
        Span<byte> flags = scratch.Slice(worklist.Length, (int)layout.FlagsLength);
        Span<byte> table = scratch.Slice(worklist.Length + flags.Length, (int)layout.TableLength);

        //The flags need no clearing: a cell's flag is written when the cell is taken in and is not read before that.
        table.Clear();

        int worklistCount = 0;
        int absorbedCount = 0;
        int itemLimit = Math.Min(items.Length / itemWidth, symbolCount);
        int decodedCount = 0;
        long purityCheckCount = 0;
        ulong checksumKeyLow = contract.ChecksumKeyLow;
        ulong checksumKeyHigh = contract.ChecksumKeyHigh;
        ulong checksumMask = ulong.MaxValue >> (BitsPerByte * (sizeof(ulong) - contract.ChecksumWidth));
        Span<byte> decoded = stackalloc byte[symbolWidth];
        while(absorbedCount < symbolCount)
        {
            //A cell stands on the worklist at most once, so the worklist never outgrows its region. The cells of one intake
            //go on by ascending index, so the highest, which the fewest items reach, is examined first.
            int intakeEnd = takesWholeRun ? symbolCount : absorbedCount + 1;
            for(; absorbedCount < intakeEnd; absorbedCount++)
            {
                flags[absorbedCount] = OnWorklist;
                WriteEntry(worklist, worklistCount, absorbedCount);
                worklistCount++;
            }

            while(worklistCount > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();

                worklistCount--;
                int cellIndex = ReadEntry(worklist, worklistCount);
                flags[cellIndex] = OffWorklist;

                //The neutral test comes first, which tells a cleared cell from the cell of the all-zero item, whose sum is
                //zero and whose checksum is not.
                Span<byte> cell = symbols.Slice(cellIndex * symbolWidth, symbolWidth);
                if(ReconciliationXor.IsNeutral(cell))
                {
                    continue;
                }

                purityCheckCount++;
                Span<byte> sum = cell[..itemWidth];
                ulong checksum = ReconciliationChecksum.Compute(checksumKeyLow, checksumKeyHigh, sum);
                if((checksum & checksumMask) != ReadChecksum(cell[itemWidth..]))
                {
                    continue;
                }

                //A pure cell whose sum is already decoded arises only from a corrupted or colliding stream. Dropping it
                //leaves the cell as it is, which is sound.
                int slot = FindSlot(table, items, sum, checksum);
                if(ReadEntry(table, slot) != EmptySlot)
                {
                    continue;
                }

                if(decodedCount == itemLimit)
                {
                    return new ReconciliationPeelResult(decodedCount, ReconciliationPeelOutcome.ItemLimitReached, absorbedCount, purityCheckCount, contract.FalseDecodeProbabilityBound(purityCheckCount));
                }

                //The item and its checksum are copied out before they are folded, because the fold clears the cell they
                //are read from. A pure cell holds both as one run, so one fold takes both out of a cell.
                Span<byte> item = items.Slice(decodedCount * itemWidth, itemWidth);
                sum.CopyTo(item);
                cell.CopyTo(decoded);
                decodedCount++;
                WriteEntry(table, slot, decodedCount);

                worklistCount = FoldOut(decoded, itemWidth, symbols, flags[..absorbedCount], worklist, worklistCount);
            }

            if(ReconciliationXor.IsNeutral(symbols[..symbolWidth]))
            {
                return new ReconciliationPeelResult(decodedCount, ReconciliationPeelOutcome.Complete, absorbedCount, purityCheckCount, contract.FalseDecodeProbabilityBound(purityCheckCount));
            }
        }

        return new ReconciliationPeelResult(decodedCount, ReconciliationPeelOutcome.Incomplete, absorbedCount, purityCheckCount, contract.FalseDecodeProbabilityBound(purityCheckCount));
    }


    /// <summary>
    /// Folds a decoded item out of every cell its walk visits, and puts each cell taken in that it changes on the worklist
    /// unless the cell is there already. The fold reaches every cell of the run, so a cell taken in later already lacks the
    /// items decoded before it.
    /// </summary>
    /// <remarks>
    /// This is the innermost loop of a decode. It is a method of its own, and is not inlined, so that its few values stay
    /// in registers whatever the compiler makes of the decode around it.
    /// </remarks>
    /// <param name="decoded">The item and then its checksum, as long as one symbol.</param>
    /// <param name="itemWidth">The number of bytes of <paramref name="decoded"/> that are the item.</param>
    /// <param name="symbols">The run of cells.</param>
    /// <param name="flags">The flags of the cells taken in, and of no other cell.</param>
    /// <param name="worklist">The worklist.</param>
    /// <param name="worklistCount">The number of cells on the worklist before the fold.</param>
    /// <returns>The number of cells on the worklist after the fold.</returns>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int FoldOut(ReadOnlySpan<byte> decoded, int itemWidth, Span<byte> symbols, Span<byte> flags, Span<byte> worklist, int worklistCount)
    {
        int symbolWidth = decoded.Length;
        int symbolCount = symbols.Length / symbolWidth;
        ReconciliationWalkPosition position = ReconciliationIndexWalk.Start(decoded[..itemWidth]);
        while(position.Index < symbolCount)
        {
            int touchedIndex = (int)position.Index;
            ReconciliationXor.Fold(symbols.Slice(touchedIndex * symbolWidth, symbolWidth), decoded);
            if(touchedIndex < flags.Length && flags[touchedIndex] == OffWorklist)
            {
                flags[touchedIndex] = OnWorklist;
                WriteEntry(worklist, worklistCount, touchedIndex);
                worklistCount++;
            }

            position = ReconciliationIndexWalk.Next(position);
        }

        return worklistCount;
    }


    /// <summary>
    /// Finds the table slot of an item: the slot that names it when it is decoded, and otherwise the empty slot it would take.
    /// </summary>
    /// <param name="table">The table, whose slot count is a power of two.</param>
    /// <param name="items">The items room, which holds the items the table names.</param>
    /// <param name="candidate">The item to find.</param>
    /// <param name="checksum">The 64-bit checksum of <paramref name="candidate"/>, which picks its home slot.</param>
    /// <returns>The slot's index.</returns>
    /// <exception cref="InvalidOperationException">Thrown when every slot names another item.</exception>
    private static int FindSlot(ReadOnlySpan<byte> table, ReadOnlySpan<byte> items, ReadOnlySpan<byte> candidate, ulong checksum)
    {
        int slotCount = table.Length / sizeof(int);
        int slotMask = slotCount - 1;
        int slot = (int)(checksum & (uint)slotMask);
        for(int probe = 0; probe < slotCount; probe++)
        {
            int entry = ReadEntry(table, slot);
            if(entry == EmptySlot || items.Slice((entry - 1) * candidate.Length, candidate.Length).SequenceEqual(candidate))
            {
                return slot;
            }

            slot = (slot + 1) & slotMask;
        }

        //The item limit keeps at least half the slots empty, so a full table means its length is wrong.
        throw new InvalidOperationException("The table of decoded items is full.");
    }


    /// <summary>Reads a cell's checksum, the value whose low bytes <see cref="ReconciliationChecksum.Write"/> wrote.</summary>
    /// <param name="bytes">The checksum's bytes, one through eight.</param>
    /// <returns>The value, with zero in the bits past the checksum's width.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong ReadChecksum(ReadOnlySpan<byte> bytes)
    {
        if(bytes.Length == sizeof(ulong))
        {
            return BinaryPrimitives.ReadUInt64LittleEndian(bytes);
        }

        ulong value = 0;
        for(int i = 0; i < bytes.Length; i++)
        {
            value |= (ulong)bytes[i] << (BitsPerByte * i);
        }

        return value;
    }


    /// <summary>Reads one four-byte entry of a scratch region, which has no alignment.</summary>
    /// <param name="region">The region.</param>
    /// <param name="index">The entry's index.</param>
    /// <returns>The entry's value.</returns>
    private static int ReadEntry(ReadOnlySpan<byte> region, int index)
    {
        return BinaryPrimitives.ReadInt32LittleEndian(region.Slice(index * sizeof(int), sizeof(int)));
    }


    /// <summary>Writes one four-byte entry of a scratch region, which has no alignment.</summary>
    /// <param name="region">The region.</param>
    /// <param name="index">The entry's index.</param>
    /// <param name="value">The value to write.</param>
    private static void WriteEntry(Span<byte> region, int index, int value)
    {
        BinaryPrimitives.WriteInt32LittleEndian(region.Slice(index * sizeof(int), sizeof(int)), value);
    }


    /// <summary>
    /// The lengths in bytes of the regions of the scratch, which lie in the order the properties are declared in. The
    /// layout is private to one call and is part of no format.
    /// </summary>
    /// <param name="SymbolCount">The number of symbols, zero or more.</param>
    private readonly record struct ScratchLayout(int SymbolCount)
    {
        /// <summary>The worklist, one four-byte cell index a cell.</summary>
        public long WorklistLength => (long)SymbolCount * sizeof(int);

        /// <summary>The flags that say whether a cell is on the worklist, one byte a cell.</summary>
        public long FlagsLength => SymbolCount;

        /// <summary>
        /// The table of decoded items, four bytes a slot. The slot count is the least power of two that is at least twice
        /// the number of symbols, and zero for zero symbols.
        /// </summary>
        public long TableLength => (long)BitOperations.RoundUpToPowerOf2(2UL * (uint)SymbolCount) * sizeof(int);

        /// <summary>The regions together.</summary>
        public long Length => WorklistLength + FlagsLength + TableLength;
    }
}
