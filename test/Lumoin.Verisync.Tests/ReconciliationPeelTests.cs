using Lumoin.Base;
using Lumoin.Verisync.Core;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// The decode of a run of combined symbols over lent memory: it recovers what a decoder fed the same symbols recovers,
/// stops at its item limit or at a signalled token, checks its arguments before it writes, keeps to the memory it needs
/// and allocates nothing. The prefix form ends at the first complete prefix, and the whole form examines every symbol.
/// </summary>
[TestClass]
internal sealed class ReconciliationPeelTests
{
    /// <summary>The value lent bytes start with, so that an untouched byte is told from a written one.</summary>
    private const byte Untouched = 0xA5;

    /// <summary>The contract of the tests that need no other.</summary>
    private static ReconciliationContract Contract { get; } = CreateContract(8, 4, isKeyed: false);

    /// <summary>Gets or sets the test context, whose token the decodes take unless the test gives another.</summary>
    public TestContext TestContext { get; set; } = null!;


    /// <summary>
    /// For every prefix of a difference stream, from no symbols to past the point where the difference has decoded, the
    /// decode writes the items a decoder holds after the same symbols, each once, and is complete exactly when the decoder is.
    /// Every item takes a purity check of its own.
    /// </summary>
    /// <param name="itemWidth">The contract's item width.</param>
    /// <param name="checksumWidth">The contract's checksum width.</param>
    /// <param name="isKeyed">Whether the contract has a checksum key of its own.</param>
    /// <param name="leftOnly">The number of items only the first set holds.</param>
    /// <param name="rightOnly">The number of items only the second set holds.</param>
    [TestMethod]
    [DataRow(8, 4, false, 0, 0)]
    [DataRow(8, 8, true, 1, 0)]
    [DataRow(1, 8, false, 3, 2)]
    [DataRow(5, 4, true, 9, 14)]
    [DataRow(16, 6, true, 12, 9)]
    [DataRow(32, 8, false, 40, 0)]
    [DataRow(32, 4, true, 70, 50)]
    [DataRow(1024, 8, true, 6, 7)]
    [DataRow(8, 8, false, 160, 140)]
    [DataRow(8, 4, true, 100, 200)]
    public void EveryPrefixDecodesToWhatADecoderHolds(int itemWidth, int checksumWidth, bool isKeyed, int leftOnly, int rightOnly)
    {
        const int sharedCount = 20;
        ReconciliationContract contract = CreateContract(itemWidth, checksumWidth, isKeyed);
        ReadOnlyMemory<byte>[] all = CreateItems(itemWidth, sharedCount + leftOnly + rightOnly, seed: 101 + itemWidth + leftOnly);
        ReadOnlyMemory<byte>[] left = all[..(sharedCount + leftOnly)];
        ReadOnlyMemory<byte>[] right = [.. all[..sharedCount], .. all[(sharedCount + leftOnly)..]];
        int symbolCount = ReconciliationPacing.SymbolsToDecode(contract, left, right) + 8;
        byte[] run = CopyRun(contract, left, symbolCount);
        ReconciliationXor.Fold(run, CopyRun(contract, right, symbolCount));

        using ReconciliationDecoder decoder = CreateDecoder(contract);
        HashSet<string> held = new(StringComparer.Ordinal);
        for(int count = 0; count <= symbolCount; count++)
        {
            if(count > 0)
            {
                AbsorbInto(decoder, run, count - 1);
                AddDecoded(decoder, held);
            }

            (ReconciliationPeelResult result, byte[] items) = Decode(contract, run.AsSpan(0, count * contract.SymbolWidth), itemCapacity: count);

            Assert.AreEqual(decoder.DecodedCount, result.DecodedCount, $"The number of items after {count} symbols.");
            Assert.IsTrue(held.SetEquals(Split(items, result.DecodedCount, itemWidth)), $"The items after {count} symbols.");
            Assert.AreEqual(decoder.IsComplete ? ReconciliationPeelOutcome.Complete : ReconciliationPeelOutcome.Incomplete, result.Outcome, $"The outcome after {count} symbols.");
            Assert.IsGreaterThanOrEqualTo(result.DecodedCount, result.PurityCheckCount, $"The purity checks after {count} symbols.");
        }

        Assert.IsTrue(decoder.IsComplete);
        Assert.IsTrue(held.SetEquals(all[sharedCount..].Select(item => Convert.ToHexString(item.Span))));
    }


    /// <summary>The symbols of two equal sets are complete with no items, for the prefix form from the first symbol on, and no symbols are incomplete.</summary>
    /// <param name="takesWholeRun">Whether the whole run is taken in at once.</param>
    /// <param name="symbolCount">The number of symbols.</param>
    /// <param name="expected">The outcome.</param>
    [TestMethod]
    [DataRow(false, 0, ReconciliationPeelOutcome.Incomplete)]
    [DataRow(false, 1, ReconciliationPeelOutcome.Complete)]
    [DataRow(false, 2, ReconciliationPeelOutcome.Complete)]
    [DataRow(false, 33, ReconciliationPeelOutcome.Complete)]
    [DataRow(true, 0, ReconciliationPeelOutcome.Incomplete)]
    [DataRow(true, 1, ReconciliationPeelOutcome.Complete)]
    [DataRow(true, 2, ReconciliationPeelOutcome.Complete)]
    [DataRow(true, 33, ReconciliationPeelOutcome.Complete)]
    public void NeutralCellsDecodeToNoItemsWithoutAPurityCheck(bool takesWholeRun, int symbolCount, ReconciliationPeelOutcome expected)
    {
        ReadOnlyMemory<byte>[] items = CreateItems(Contract.ItemWidth, count: 12, seed: 7);
        byte[] run = CopyRun(Contract, items, symbolCount);
        ReconciliationXor.Fold(run, CopyRun(Contract, items, symbolCount));

        (ReconciliationPeelResult result, _) = Decode(Contract, run, itemCapacity: 4, takesWholeRun);

        Assert.AreEqual(new ReconciliationPeelResult(0, expected, takesWholeRun ? symbolCount : Math.Min(symbolCount, 1), 0, 0.0), result);
    }


    /// <summary>A decode of no symbols writes to neither the items room nor the scratch.</summary>
    /// <param name="takesWholeRun">Whether the whole run is taken in at once.</param>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ADecodeOfNoSymbolsWritesNothing(bool takesWholeRun)
    {
        byte[] items = CreateLent(16, Untouched);
        byte[] scratch = CreateLent(16, Untouched);

        _ = DecodeBy(takesWholeRun, Contract, [], items, scratch, TestContext.CancellationToken);

        Assert.AreSequenceEqual(CreateLent(16, Untouched), items);
        Assert.AreSequenceEqual(CreateLent(16, Untouched), scratch);
    }


    /// <summary>A single pure cell takes one purity check: peeled, it is neutral, and a neutral cell is not checked.</summary>
    [TestMethod]
    public void ASinglePureCellTakesOnePurityCheck()
    {
        ReadOnlyMemory<byte>[] items = CreateItems(Contract.ItemWidth, count: 1, seed: 8);

        (ReconciliationPeelResult result, byte[] decoded) = Decode(Contract, CopyRun(Contract, items, count: 1), itemCapacity: 1);

        Assert.AreEqual(new ReconciliationPeelResult(1, ReconciliationPeelOutcome.Complete, 1, 1, Math.ScaleB(1.0, -32)), result);
        Assert.AreSequenceEqual(items[0].ToArray(), decoded);
    }


    /// <summary>Cells that are neither neutral nor pure take one purity check each and decode to nothing.</summary>
    /// <param name="symbolCount">The number of cells.</param>
    [TestMethod]
    [DataRow(2)]
    [DataRow(7)]
    [DataRow(64)]
    public void CellsThatAreNotPureTakeOnePurityCheckEach(int symbolCount)
    {
        (ReconciliationPeelResult result, byte[] decoded) = Decode(Contract, CreateImpureRun(Contract, symbolCount), symbolCount);

        Assert.AreEqual(new ReconciliationPeelResult(0, ReconciliationPeelOutcome.Incomplete, symbolCount, symbolCount, Math.ScaleB((double)symbolCount, -32)), result);
        Assert.AreSequenceEqual(CreateLent(decoded.Length, Untouched), decoded);
    }


    /// <summary>The item of only zero bytes decodes, alone and among others.</summary>
    /// <param name="otherCount">The number of other items in the difference.</param>
    [TestMethod]
    [DataRow(0)]
    [DataRow(6)]
    public void TheAllZeroItemDecodes(int otherCount)
    {
        ReadOnlyMemory<byte>[] items = [new byte[Contract.ItemWidth], .. CreateItems(Contract.ItemWidth, otherCount, seed: 9)];
        int symbolCount = ReconciliationPacing.SymbolsToDecode(Contract, items, []);

        (ReconciliationPeelResult result, byte[] decoded) = Decode(Contract, CopyRun(Contract, items, symbolCount), symbolCount);

        Assert.AreEqual(ReconciliationPeelOutcome.Complete, result.Outcome);
        AssertSameItems(items, decoded, result.DecodedCount);
    }


    /// <summary>
    /// A cell that comes down to an item decoded before it was taken in adds nothing: wherever it stands before the end of
    /// the decode, every item is written once and the decode agrees with a decoder fed the same run.
    /// </summary>
    [TestMethod]
    public void ACellThatRepeatsADecodedItemIsDropped()
    {
        ReadOnlyMemory<byte>[] difference = CreateItems(Contract.ItemWidth, count: 200, seed: 10);
        (int Index, int HeldBefore, byte[] Run)[] repeats = CreateRunsWithARepeatedItem(difference);
        foreach((int index, _, byte[] run) in repeats)
        {
            int symbolCount = run.Length / Contract.SymbolWidth;
            using ReconciliationDecoder decoder = CreateDecoder(Contract);
            for(int absorbed = 0; absorbed < symbolCount; absorbed++)
            {
                AbsorbInto(decoder, run, absorbed);
            }

            (ReconciliationPeelResult result, byte[] decoded) = Decode(Contract, run, symbolCount);

            Assert.AreEqual(difference.Length, decoder.DecodedCount);
            Assert.IsTrue(decoder.IsComplete);
            Assert.AreEqual(ReconciliationPeelOutcome.Complete, result.Outcome, $"The outcome with an item repeated in cell {index}.");
            Assert.AreEqual(symbolCount, result.AbsorbedCount);
            AssertSameItems(difference, decoded, result.DecodedCount);
        }

        Assert.IsGreaterThan(5, repeats.Length);
    }


    /// <summary>
    /// A repeated item is dropped also when it is not the first item the decode wrote: every item of the difference is
    /// written once.
    /// </summary>
    [TestMethod]
    public void ARepeatOfALaterDecodedItemIsDropped()
    {
        ReadOnlyMemory<byte>[] difference = CreateItems(Contract.ItemWidth, count: 200, seed: 10);
        (int Index, int HeldBefore, byte[] Run)[] repeats = CreateRunsWithARepeatedItem(difference, repeatsTheLatest: true);
        foreach((int index, _, byte[] run) in repeats)
        {
            (ReconciliationPeelResult result, byte[] decoded) = Decode(Contract, run, run.Length / Contract.SymbolWidth);

            Assert.AreEqual(ReconciliationPeelOutcome.Complete, result.Outcome, $"The outcome with an item repeated in cell {index}.");
            AssertSameItems(difference, decoded, result.DecodedCount);
        }

        Assert.IsGreaterThan(5, repeats.Length);
    }


    /// <summary>A repeated item is dropped also when the items room is full, so it does not count as one item too many.</summary>
    [TestMethod]
    public void ARepeatedItemDoesNotReachTheItemLimit()
    {
        (int Index, int HeldBefore, byte[] Run)[] repeats = CreateRunsWithARepeatedItem(CreateItems(Contract.ItemWidth, count: 200, seed: 10));
        foreach((int index, int heldBefore, byte[] run) in repeats)
        {
            //The run ends with the cell that repeats an item, and the room holds just the items decoded before that cell.
            int symbolCount = index + 1;

            (ReconciliationPeelResult result, _) = Decode(Contract, run.AsSpan(0, symbolCount * Contract.SymbolWidth), heldBefore);

            Assert.AreEqual(ReconciliationPeelOutcome.Incomplete, result.Outcome, $"The outcome with an item repeated in cell {index}.");
            Assert.AreEqual(heldBefore, result.DecodedCount);
            Assert.AreEqual(symbolCount, result.AbsorbedCount);
        }

        Assert.IsGreaterThan(5, repeats.Length);
    }

    /// <summary>
    /// A room for fewer items than the difference has stops the decode when the room is full, with the bytes after the
    /// room's whole items untouched. A room for exactly the difference completes.
    /// </summary>
    /// <param name="takesWholeRun">Whether the whole run is taken in at once.</param>
    /// <param name="capacity">The number of whole items the room holds.</param>
    /// <param name="expected">The outcome.</param>
    [TestMethod]
    [DataRow(false, 0, ReconciliationPeelOutcome.ItemLimitReached)]
    [DataRow(false, 1, ReconciliationPeelOutcome.ItemLimitReached)]
    [DataRow(false, 7, ReconciliationPeelOutcome.ItemLimitReached)]
    [DataRow(false, 29, ReconciliationPeelOutcome.ItemLimitReached)]
    [DataRow(false, 30, ReconciliationPeelOutcome.Complete)]
    [DataRow(true, 0, ReconciliationPeelOutcome.ItemLimitReached)]
    [DataRow(true, 1, ReconciliationPeelOutcome.ItemLimitReached)]
    [DataRow(true, 7, ReconciliationPeelOutcome.ItemLimitReached)]
    [DataRow(true, 29, ReconciliationPeelOutcome.ItemLimitReached)]
    [DataRow(true, 30, ReconciliationPeelOutcome.Complete)]
    public void ADecodeStopsWhenTheItemsRoomIsFull(bool takesWholeRun, int capacity, ReconciliationPeelOutcome expected)
    {
        ReadOnlyMemory<byte>[] difference = CreateItems(Contract.ItemWidth, count: 30, seed: 11);
        int symbolCount = ReconciliationPacing.SymbolsToDecode(Contract, difference, []);
        byte[] run = CopyRun(Contract, difference, symbolCount);
        int wholeLength = capacity * Contract.ItemWidth;
        byte[] items = CreateLent(wholeLength + Contract.ItemWidth - 1, Untouched);

        ReconciliationPeelResult result = DecodeBy(takesWholeRun, Contract, run, items, CreateScratch(symbolCount), TestContext.CancellationToken);

        Assert.AreEqual(expected, result.Outcome);
        Assert.AreEqual(capacity, result.DecodedCount);
        Assert.AreSequenceEqual(CreateLent(Contract.ItemWidth - 1, Untouched), items[wholeLength..]);
        string[] written = Split(items, capacity, Contract.ItemWidth);
        Assert.HasCount(capacity, written.Distinct(StringComparer.Ordinal));
        Assert.IsEmpty(written.Except(difference.Select(item => Convert.ToHexString(item.Span)), StringComparer.Ordinal));
    }


    /// <summary>An items room of no bytes stops the decode at the first pure cell.</summary>
    [TestMethod]
    public void AnEmptyItemsRoomStopsAtTheFirstPureCell()
    {
        byte[] run = CopyRun(Contract, CreateItems(Contract.ItemWidth, count: 1, seed: 18), count: 1);

        ReconciliationPeelResult result = ReconciliationPeel.Decode(Contract, run, [], CreateScratch(symbolCount: 1), TestContext.CancellationToken);

        Assert.AreEqual(new ReconciliationPeelResult(0, ReconciliationPeelOutcome.ItemLimitReached, 1, 1, Math.ScaleB(1.0, -32)), result);
    }


    /// <summary>
    /// When a checksum collision makes a run yield more items than it has symbols, the decode stops at the number of symbols
    /// although the room holds more. A one-byte checksum makes the collision common enough to find among seeded items.
    /// </summary>
    [TestMethod]
    public void ADecodeStopsAtTheNumberOfSymbolsWhenTheRoomIsLarger()
    {
        const int symbolCount = 4;
        const int capacity = symbolCount + 2;
        ReconciliationContract contract = ReconciliationContract.ForAdversarialTesting(ReconciliationItemDomain.Structural, 8, 1, ReconciliationContract.WellKnownChecksumKeyLow, ReconciliationContract.WellKnownChecksumKeyHigh);
        ReadOnlyMemory<byte>[] candidates = CreateItems(contract.ItemWidth, count: 5000, seed: 12);

        //The first item is given in cell one, which its walk does not visit, so the cell still holds it once it is decoded.
        //The walk of the second visits cell one, and the two together pass there for a third item.
        ReadOnlyMemory<byte> first = candidates.First(item => ReconciliationXor.IsNeutral(CellOf(item, 1)));
        ReadOnlyMemory<byte> second = candidates.First(item => !ReconciliationXor.IsNeutral(CellOf(item, 1)) && CellOf(Combine(first, item), 0).SequenceEqual(Combine(CellOf(first, 0), CellOf(item, 0)).Span));
        ReadOnlyMemory<byte> third = Combine(first, second);
        ReadOnlyMemory<byte> fourth = candidates[^2];
        ReadOnlyMemory<byte> fifth = candidates[^1];

        //Each cell holds the item it gives and what the items decoded before it is taken in add to it. Cell zero gives its
        //item last.
        byte[] run = [.. CellOf(fifth, 0), .. CellOf(first, 0), .. CellOf(second, 0), .. CellOf(fourth, 0)];
        FoldInto(0, first, second, third, fourth);
        FoldInto(2, first);
        FoldInto(3, first, second, third);
        using ReconciliationDecoder decoder = CreateDecoder(contract);
        for(int index = 0; index < symbolCount; index++)
        {
            AbsorbInto(decoder, run, index);
        }

        (ReconciliationPeelResult result, byte[] items) = Decode(contract, run, capacity);

        Assert.AreEqual(symbolCount + 1, decoder.DecodedCount);
        Assert.AreEqual(ReconciliationPeelOutcome.ItemLimitReached, result.Outcome);
        Assert.AreEqual(symbolCount, result.DecodedCount);
        Assert.AreSequenceEqual(CreateLent((capacity - symbolCount) * contract.ItemWidth, Untouched), items[(symbolCount * contract.ItemWidth)..]);

        byte[] CellOf(ReadOnlyMemory<byte> item, int index)
        {
            return CopyRun(contract, [item], index + 1)[(index * contract.SymbolWidth)..];
        }

        void FoldInto(int index, params ReadOnlyMemory<byte>[] decoded)
        {
            foreach(ReadOnlyMemory<byte> item in decoded)
            {
                ReconciliationXor.Fold(run.AsSpan(index * contract.SymbolWidth, contract.SymbolWidth), CellOf(item, index));
            }
        }

        static ReadOnlyMemory<byte> Combine(ReadOnlyMemory<byte> left, ReadOnlyMemory<byte> right)
        {
            byte[] combined = left.ToArray();
            ReconciliationXor.Fold(combined, right.Span);

            return combined;
        }
    }

    /// <summary>A missing contract, a run that is not whole symbols and a scratch a byte short are refused by name with nothing written.</summary>
    /// <param name="takesWholeRun">Whether the whole run is taken in at once.</param>
    /// <param name="hasContract">Whether a contract is given.</param>
    /// <param name="wholeSymbols">The number of whole symbols in the run.</param>
    /// <param name="extraSymbolBytes">The bytes the run has past its whole symbols.</param>
    /// <param name="missingScratchBytes">The bytes the scratch is short of what the decode needs.</param>
    /// <param name="parameter">The argument the refusal names.</param>
    [TestMethod]
    [DataRow(false, false, 5, 0, 0, "contract")]
    [DataRow(false, true, 5, 1, 0, "symbols")]
    [DataRow(false, true, 5, 11, 0, "symbols")]
    [DataRow(false, true, 0, 3, 0, "symbols")]
    [DataRow(false, true, 5, 0, 1, "scratch")]
    [DataRow(true, false, 5, 0, 0, "contract")]
    [DataRow(true, true, 5, 1, 0, "symbols")]
    [DataRow(true, true, 5, 11, 0, "symbols")]
    [DataRow(true, true, 0, 3, 0, "symbols")]
    [DataRow(true, true, 5, 0, 1, "scratch")]
    public void AnInvalidArgumentIsRefusedWithNothingWritten(bool takesWholeRun, bool hasContract, int wholeSymbols, int extraSymbolBytes, int missingScratchBytes, string parameter)
    {
        const int symbolCount = 5;
        byte[] run = [.. CopyRun(Contract, CreateItems(Contract.ItemWidth, count: 2, seed: 13), wholeSymbols), .. new byte[extraSymbolBytes]];
        byte[] symbols = [.. run];
        byte[] items = CreateLent(symbolCount * Contract.ItemWidth, Untouched);
        byte[] scratch = CreateLent(ReconciliationPeel.ScratchLength(symbolCount) - missingScratchBytes, Untouched);
        Action decode = () => DecodeBy(takesWholeRun, hasContract ? Contract : null!, symbols, items, scratch, TestContext.CancellationToken);

        ArgumentException refused = hasContract ? Assert.ThrowsExactly<ArgumentException>(decode) : Assert.ThrowsExactly<ArgumentNullException>(decode);

        Assert.AreEqual(parameter, refused.ParamName);
        Assert.AreSequenceEqual(run, symbols);
        Assert.AreSequenceEqual(CreateLent(items.Length, Untouched), items);
        Assert.AreSequenceEqual(CreateLent(scratch.Length, Untouched), scratch);
    }


    /// <summary>A negative number of symbols, and one whose scratch would not fit an <see langword="int"/>, are refused by name.</summary>
    /// <param name="symbolCount">The number of symbols.</param>
    [TestMethod]
    [DataRow(-1)]
    [DataRow(int.MinValue)]
    [DataRow((1 << 27) + 1)]
    [DataRow(int.MaxValue)]
    public void AScratchLengthOutsideItsBoundsIsRefused(int symbolCount)
    {
        ArgumentOutOfRangeException refused = Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => ReconciliationPeel.ScratchLength(symbolCount));

        Assert.AreEqual("symbolCount", refused.ParamName);
        Assert.AreEqual(symbolCount, refused.ActualValue);
    }


    /// <summary>
    /// The scratch is five bytes a symbol and four bytes for each slot of a table of the least power of two that is at
    /// least twice the number of symbols, up to the largest number of symbols whose scratch fits an <see langword="int"/>.
    /// </summary>
    /// <param name="symbolCount">The number of symbols.</param>
    /// <param name="expected">The length in bytes.</param>
    [TestMethod]
    [DataRow(0, 0)]
    [DataRow(1, 13)]
    [DataRow(3, 47)]
    [DataRow(4, 52)]
    [DataRow(5, 89)]
    [DataRow(1 << 27, 1_744_830_464)]
    public void TheScratchLengthFollowsFromTheNumberOfSymbols(int symbolCount, int expected)
    {
        Assert.AreEqual(expected, ReconciliationPeel.ScratchLength(symbolCount));
    }


    /// <summary>
    /// What the scratch and the items room hold before a decode does not change its result, and the scratch past the
    /// needed length and the room past the decoded items stay as they were.
    /// </summary>
    /// <param name="takesWholeRun">Whether the whole run is taken in at once.</param>
    /// <param name="fill">The value every byte of both memories starts with.</param>
    /// <param name="isWhole">Whether the run has the symbols the difference takes, instead of half of them.</param>
    [TestMethod]
    [DataRow(false, (byte)0xFF, true)]
    [DataRow(false, (byte)0xFF, false)]
    [DataRow(false, (byte)0x01, true)]
    [DataRow(false, (byte)0x01, false)]
    [DataRow(true, (byte)0xFF, true)]
    [DataRow(true, (byte)0xFF, false)]
    [DataRow(true, (byte)0x01, true)]
    [DataRow(true, (byte)0x01, false)]
    public void WhatTheLentMemoryHeldBeforeDoesNotMatter(bool takesWholeRun, byte fill, bool isWhole)
    {
        const int spare = 19;
        ReadOnlyMemory<byte>[] difference = CreateItems(Contract.ItemWidth, count: 50, seed: 14);
        int needed = ReconciliationPacing.SymbolsToDecode(Contract, difference, []);
        int symbolCount = isWhole ? needed : needed / 2;
        byte[] run = CopyRun(Contract, difference, symbolCount);
        int scratchLength = ReconciliationPeel.ScratchLength(symbolCount);
        byte[] cleanItems = new byte[(symbolCount * Contract.ItemWidth) + spare];
        byte[] filledItems = CreateLent(cleanItems.Length, fill);
        byte[] cleanScratch = new byte[scratchLength + spare];
        byte[] filledScratch = CreateLent(cleanScratch.Length, fill);

        ReconciliationPeelResult clean = DecodeBy(takesWholeRun, Contract, [.. run], cleanItems, cleanScratch, TestContext.CancellationToken);
        ReconciliationPeelResult filled = DecodeBy(takesWholeRun, Contract, [.. run], filledItems, filledScratch, TestContext.CancellationToken);

        Assert.AreEqual(isWhole ? ReconciliationPeelOutcome.Complete : ReconciliationPeelOutcome.Incomplete, clean.Outcome);
        Assert.AreEqual(clean, filled);
        int decodedLength = clean.DecodedCount * Contract.ItemWidth;
        Assert.AreSequenceEqual(cleanItems[..decodedLength], filledItems[..decodedLength]);
        Assert.AreSequenceEqual(new byte[cleanItems.Length - decodedLength], cleanItems[decodedLength..]);
        Assert.AreSequenceEqual(CreateLent(filledItems.Length - decodedLength, fill), filledItems[decodedLength..]);
        Assert.AreSequenceEqual(new byte[spare], cleanScratch[scratchLength..]);
        Assert.AreSequenceEqual(CreateLent(spare, fill), filledScratch[scratchLength..]);
    }


    /// <summary>
    /// For every number of symbols in a range, a scratch of exactly the needed length and a room of exactly that many items
    /// decode the largest difference that the symbols suffice for.
    /// </summary>
    [TestMethod]
    public void AnExactScratchAndRoomDecodeEveryNumberOfSymbols()
    {
        const int maxSymbols = 300;
        ReadOnlyMemory<byte>[] items = CreateItems(Contract.ItemWidth, maxSymbols, seed: 15);
        int[] largest = new int[maxSymbols + 1];
        for(int size = 1; size <= maxSymbols; size++)
        {
            int needed = ReconciliationPacing.SymbolsToDecode(Contract, items[..size], []);
            for(int symbolCount = needed; symbolCount <= maxSymbols; symbolCount++)
            {
                largest[symbolCount] = size;
            }
        }

        for(int symbolCount = 1; symbolCount <= maxSymbols; symbolCount++)
        {
            ReadOnlyMemory<byte>[] difference = items[..largest[symbolCount]];

            (ReconciliationPeelResult result, byte[] decoded) = Decode(Contract, CopyRun(Contract, difference, symbolCount), symbolCount);

            Assert.IsNotEmpty(difference);
            Assert.AreEqual(ReconciliationPeelOutcome.Complete, result.Outcome, $"The outcome of {symbolCount} symbols.");
            AssertSameItems(difference, decoded, result.DecodedCount);
        }
    }


    /// <summary>Neither a decode, of some symbols or of none, nor the scratch length allocates.</summary>
    /// <param name="takesWholeRun">Whether the whole run is taken in at once.</param>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ADecodeAllocatesNothing(bool takesWholeRun)
    {
        const int symbolCount = 400;
        ReadOnlyMemory<byte>[] difference = CreateItems(Contract.ItemWidth, count: 200, seed: 16);
        byte[] run = CopyRun(Contract, difference, symbolCount);
        byte[] symbols = new byte[run.Length];
        byte[] items = new byte[symbolCount * Contract.ItemWidth];
        byte[] scratch = CreateScratch(symbolCount);

        CancellationToken cancellationToken = TestContext.CancellationToken;

        //The first call runs what a method does only once.
        _ = DecodeOnce();
        long before = GC.GetAllocatedBytesForCurrentThread();
        ReconciliationPeelResult result = DecodeOnce();
        long allocatedByDecode = GC.GetAllocatedBytesForCurrentThread() - before;
        before = GC.GetAllocatedBytesForCurrentThread();
        _ = DecodeBy(takesWholeRun, Contract, [], items, scratch, cancellationToken);
        long allocatedByEmptyDecode = GC.GetAllocatedBytesForCurrentThread() - before;
        before = GC.GetAllocatedBytesForCurrentThread();
        _ = ReconciliationPeel.ScratchLength(symbolCount);
        long allocatedByLength = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.AreEqual(0L, allocatedByDecode);
        Assert.AreEqual(0L, allocatedByEmptyDecode);
        Assert.AreEqual(0L, allocatedByLength);
        Assert.AreEqual(ReconciliationPeelOutcome.Complete, result.Outcome);
        Assert.AreEqual(difference.Length, result.DecodedCount);

        ReconciliationPeelResult DecodeOnce()
        {
            run.CopyTo(symbols, 0);

            return DecodeBy(takesWholeRun, Contract, symbols, items, scratch, cancellationToken);
        }
    }


    /// <summary>
    /// A decode takes in as many symbols as a decoder fed them in order has absorbed when it first turns complete, however
    /// many symbols are lent past that, and recovers the same items.
    /// </summary>
    /// <param name="checksumWidth">The contract's checksum width.</param>
    /// <param name="leftOnly">The number of items only the first set holds.</param>
    /// <param name="rightOnly">The number of items only the second set holds.</param>
    /// <param name="spareSymbols">The number of symbols lent past the least that decode completely.</param>
    [TestMethod]
    [DataRow(4, 0, 0, 0)]
    [DataRow(8, 0, 0, 40)]
    [DataRow(4, 1, 0, 0)]
    [DataRow(8, 0, 1, 25)]
    [DataRow(4, 9, 14, 0)]
    [DataRow(4, 9, 14, 1)]
    [DataRow(8, 60, 0, 90)]
    [DataRow(8, 70, 50, 300)]
    public void ACompleteDecodeTakesInWhatADecoderAbsorbsToCompletion(int checksumWidth, int leftOnly, int rightOnly, int spareSymbols)
    {
        ReconciliationContract contract = CreateContract(8, checksumWidth, isKeyed: false);
        (byte[] run, int symbolCount) = CreateDifferenceRun(contract, leftOnly, rightOnly, spareSymbols);
        using ReconciliationDecoder decoder = CreateDecoder(contract);
        while(!decoder.IsComplete)
        {
            AbsorbInto(decoder, run, decoder.AbsorbedCount);
        }

        (ReconciliationPeelResult result, byte[] items) = Decode(contract, run, symbolCount);

        Assert.AreEqual(ReconciliationPeelOutcome.Complete, result.Outcome);
        Assert.AreEqual(symbolCount - spareSymbols, decoder.AbsorbedCount);
        Assert.AreEqual(decoder.AbsorbedCount, result.AbsorbedCount);
        Assert.AreEqual(leftOnly + rightOnly, result.DecodedCount);
        AssertSameItems([.. decoder.DecodedItems], items, result.DecodedCount);
    }


    /// <summary>
    /// Symbols past the first complete prefix are not examined: with bytes there that are no difference stream, the result
    /// and the items room are the same as over the difference stream.
    /// </summary>
    /// <param name="differenceCount">The number of items in the difference.</param>
    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(23)]
    [DataRow(120)]
    public void SymbolsPastTheFirstCompletePrefixAreNotExamined(int differenceCount)
    {
        const int spareSymbols = 60;
        (byte[] run, int symbolCount) = CreateDifferenceRun(Contract, differenceCount, rightOnly: 0, spareSymbols);
        int neededLength = (symbolCount - spareSymbols) * Contract.SymbolWidth;
        byte[] altered = [.. run[..neededLength], .. CreateLent(run.Length - neededLength, fill: 0xC3)];

        (ReconciliationPeelResult expected, byte[] expectedItems) = Decode(Contract, run, symbolCount);
        (ReconciliationPeelResult result, byte[] items) = Decode(Contract, altered, symbolCount);

        Assert.AreEqual(ReconciliationPeelOutcome.Complete, expected.Outcome);
        Assert.AreEqual(expected, result);
        Assert.AreSequenceEqual(expectedItems, items);
    }


    /// <summary>
    /// The symbol after the first complete prefix is not examined when the scratch lent holds only zero bytes, so bytes
    /// there that are no difference stream add no purity check.
    /// </summary>
    [TestMethod]
    public void TheSymbolAfterTheFirstCompletePrefixIsNotExaminedOverAZeroedScratch()
    {
        const int spareSymbols = 3;
        (byte[] run, int symbolCount) = CreateDifferenceRun(Contract, leftOnly: 1, rightOnly: 0, spareSymbols);
        int neededLength = (symbolCount - spareSymbols) * Contract.SymbolWidth;
        byte[] altered = [.. run[..neededLength], .. CreateLent(run.Length - neededLength, fill: 0xC3)];
        byte[] items = new byte[symbolCount * Contract.ItemWidth];

        ReconciliationPeelResult result = ReconciliationPeel.Decode(Contract, altered, items, new byte[ReconciliationPeel.ScratchLength(symbolCount)], TestContext.CancellationToken);

        Assert.AreEqual(new ReconciliationPeelResult(1, ReconciliationPeelOutcome.Complete, symbolCount - spareSymbols, 1, Math.ScaleB(1.0, -32)), result);
    }


    /// <summary>A run too short to complete is incomplete with every one of its symbols taken in.</summary>
    [TestMethod]
    public void AnIncompleteDecodeTakesInEverySymbol()
    {
        (byte[] run, int needed) = CreateDifferenceRun(Contract, leftOnly: 12, rightOnly: 11, spareSymbols: 0);
        for(int symbolCount = 0; symbolCount < needed; symbolCount++)
        {
            (ReconciliationPeelResult result, _) = Decode(Contract, run.AsSpan(0, symbolCount * Contract.SymbolWidth), symbolCount);

            Assert.AreEqual(ReconciliationPeelOutcome.Incomplete, result.Outcome, $"The outcome of {symbolCount} symbols.");
            Assert.AreEqual(symbolCount, result.AbsorbedCount);
        }
    }


    /// <summary>
    /// A decode that its item limit stops has taken in the least number of symbols after which a decoder fed them in order
    /// holds more items than the room.
    /// </summary>
    /// <param name="capacity">The number of items the room holds.</param>
    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(7)]
    [DataRow(29)]
    public void ADecodeStoppedByItsLimitTakesInWhatADecoderNeedsToPassIt(int capacity)
    {
        (byte[] run, int symbolCount) = CreateDifferenceRun(Contract, leftOnly: 18, rightOnly: 12, spareSymbols: 5);
        using ReconciliationDecoder decoder = CreateDecoder(Contract);
        while(decoder.DecodedCount <= capacity)
        {
            AbsorbInto(decoder, run, decoder.AbsorbedCount);
        }

        (ReconciliationPeelResult result, _) = Decode(Contract, run, capacity);

        Assert.IsLessThan(symbolCount, decoder.AbsorbedCount);
        Assert.AreEqual(ReconciliationPeelOutcome.ItemLimitReached, result.Outcome);
        Assert.AreEqual(capacity, result.DecodedCount);
        Assert.AreEqual(decoder.AbsorbedCount, result.AbsorbedCount);
    }


    /// <summary>The bound of a decode is its purity checks times the chance that one check passes a mixed cell.</summary>
    /// <param name="checksumWidth">The contract's checksum width.</param>
    [TestMethod]
    [DataRow(4)]
    [DataRow(5)]
    [DataRow(8)]
    public void TheBoundFollowsFromThePurityChecksAndTheChecksumWidth(int checksumWidth)
    {
        ReconciliationContract contract = CreateContract(8, checksumWidth, isKeyed: false);
        (byte[] run, int symbolCount) = CreateDifferenceRun(contract, leftOnly: 20, rightOnly: 10, spareSymbols: 0);

        (ReconciliationPeelResult result, _) = Decode(contract, run, symbolCount);

        Assert.IsGreaterThan(0L, result.PurityCheckCount);
        Assert.AreEqual(Math.ScaleB((double)result.PurityCheckCount, -8 * checksumWidth), result.FalseDecodeProbabilityBound);
    }


    /// <summary>The bound of a decode never exceeds one. Under a one-byte checksum 256 purity checks reach it.</summary>
    /// <param name="purityCheckCount">The number of purity checks, one for each cell of the run.</param>
    /// <param name="expected">The bound.</param>
    [TestMethod]
    [DataRow(255, 255.0 / 256.0)]
    [DataRow(256, 1.0)]
    [DataRow(257, 1.0)]
    [DataRow(1000, 1.0)]
    public void TheBoundIsAtMostOne(int purityCheckCount, double expected)
    {
        ReconciliationContract contract = ReconciliationContract.ForAdversarialTesting(ReconciliationItemDomain.Structural, 8, 1, ReconciliationContract.WellKnownChecksumKeyLow, ReconciliationContract.WellKnownChecksumKeyHigh);

        (ReconciliationPeelResult result, _) = Decode(contract, CreateImpureRun(contract, purityCheckCount), itemCapacity: 0);

        Assert.AreEqual((long)purityCheckCount, result.PurityCheckCount);
        Assert.AreEqual(expected, result.FalseDecodeProbabilityBound);
    }


    /// <summary>A token signalled before the call stops a decode of any symbols with that token, before an item is written.</summary>
    /// <param name="takesWholeRun">Whether the whole run is taken in at once.</param>
    /// <param name="symbolCount">The number of symbols.</param>
    [TestMethod]
    [DataRow(false, 1)]
    [DataRow(false, 30)]
    [DataRow(true, 1)]
    [DataRow(true, 30)]
    public void ASignalledTokenStopsTheDecodeBeforeAnItemIsWritten(bool takesWholeRun, int symbolCount)
    {
        byte[] run = CopyRun(Contract, CreateItems(Contract.ItemWidth, count: 1, seed: 19), symbolCount);
        byte[] items = CreateLent(symbolCount * Contract.ItemWidth, Untouched);
        byte[] scratch = CreateScratch(symbolCount);
        using CancellationTokenSource source = new();
        source.Cancel();
        CancellationToken signalled = source.Token;

        OperationCanceledException stopped = Assert.ThrowsExactly<OperationCanceledException>(() => DecodeBy(takesWholeRun, Contract, run, items, scratch, signalled));

        Assert.AreEqual(signalled, stopped.CancellationToken);
        Assert.AreSequenceEqual(CreateLent(items.Length, Untouched), items);
    }


    /// <summary>A token signalled before the call stops a decode whose first cell is neutral.</summary>
    /// <param name="takesWholeRun">Whether the whole run is taken in at once.</param>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ASignalledTokenStopsTheDecodeOfNeutralCells(bool takesWholeRun)
    {
        const int symbolCount = 3;
        byte[] run = new byte[symbolCount * Contract.SymbolWidth];
        byte[] scratch = CreateScratch(symbolCount);
        CancellationToken signalled = new(canceled: true);

        OperationCanceledException stopped = Assert.ThrowsExactly<OperationCanceledException>(() => DecodeBy(takesWholeRun, Contract, run, [], scratch, signalled));

        Assert.AreEqual(signalled, stopped.CancellationToken);
    }


    /// <summary>A decode of no symbols does not read its token.</summary>
    /// <param name="takesWholeRun">Whether the whole run is taken in at once.</param>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ADecodeOfNoSymbolsDoesNotReadTheToken(bool takesWholeRun)
    {
        ReconciliationPeelResult result = DecodeBy(takesWholeRun, Contract, [], [], [], new CancellationToken(canceled: true));

        Assert.AreEqual(new ReconciliationPeelResult(0, ReconciliationPeelOutcome.Incomplete, 0, 0, 0.0), result);
    }


    /// <summary>An invalid argument is refused by name also when the token is signalled.</summary>
    /// <param name="takesWholeRun">Whether the whole run is taken in at once.</param>
    /// <param name="hasContract">Whether a contract is given.</param>
    /// <param name="extraSymbolBytes">The bytes the run has past its whole symbols.</param>
    /// <param name="missingScratchBytes">The bytes the scratch is short of what the decode needs.</param>
    /// <param name="parameter">The argument the refusal names.</param>
    [TestMethod]
    [DataRow(false, false, 0, 0, "contract")]
    [DataRow(false, true, 1, 0, "symbols")]
    [DataRow(false, true, 0, 1, "scratch")]
    [DataRow(true, false, 0, 0, "contract")]
    [DataRow(true, true, 1, 0, "symbols")]
    [DataRow(true, true, 0, 1, "scratch")]
    public void AnInvalidArgumentIsRefusedBeforeTheTokenIsRead(bool takesWholeRun, bool hasContract, int extraSymbolBytes, int missingScratchBytes, string parameter)
    {
        const int symbolCount = 5;
        byte[] symbols = [.. CopyRun(Contract, CreateItems(Contract.ItemWidth, count: 2, seed: 13), symbolCount), .. new byte[extraSymbolBytes]];
        byte[] items = new byte[symbolCount * Contract.ItemWidth];
        byte[] scratch = new byte[ReconciliationPeel.ScratchLength(symbolCount) - missingScratchBytes];
        Action decode = () => DecodeBy(takesWholeRun, hasContract ? Contract : null!, symbols, items, scratch, new CancellationToken(canceled: true));

        ArgumentException refused = hasContract ? Assert.ThrowsExactly<ArgumentException>(decode) : Assert.ThrowsExactly<ArgumentNullException>(decode);

        Assert.AreEqual(parameter, refused.ParamName);
    }


    /// <summary>
    /// For every prefix of a difference stream, from no symbols to well past the point where the difference has decoded,
    /// the whole form writes the items that the prefix form and a decoder recover from the same symbols, each once, with
    /// their outcome, and gives the number of symbols as taken in.
    /// </summary>
    /// <param name="itemWidth">The contract's item width.</param>
    /// <param name="checksumWidth">The contract's checksum width.</param>
    /// <param name="leftOnly">The number of items only the first set holds.</param>
    /// <param name="rightOnly">The number of items only the second set holds.</param>
    [TestMethod]
    [DataRow(8, 4, 0, 0)]
    [DataRow(8, 8, 1, 0)]
    [DataRow(1, 8, 3, 2)]
    [DataRow(5, 4, 9, 14)]
    [DataRow(16, 8, 12, 9)]
    [DataRow(32, 8, 70, 50)]
    [DataRow(8, 8, 160, 140)]
    public void AWholeRunDecodesToWhatItsPrefixFormAndADecoderRecover(int itemWidth, int checksumWidth, int leftOnly, int rightOnly)
    {
        ReconciliationContract contract = CreateContract(itemWidth, checksumWidth, isKeyed: false);
        (byte[] run, int symbolCount) = CreateDifferenceRun(contract, leftOnly, rightOnly, spareSymbols: 60);
        using ReconciliationDecoder decoder = CreateDecoder(contract);
        HashSet<string> held = new(StringComparer.Ordinal);
        for(int count = 0; count <= symbolCount; count++)
        {
            if(count > 0)
            {
                AbsorbInto(decoder, run, count - 1);
                AddDecoded(decoder, held);
            }

            ReadOnlySpan<byte> prefix = run.AsSpan(0, count * contract.SymbolWidth);
            (ReconciliationPeelResult byPrefix, byte[] prefixItems) = Decode(contract, prefix, itemCapacity: count);
            (ReconciliationPeelResult result, byte[] items) = Decode(contract, prefix, itemCapacity: count, takesWholeRun: true);

            Assert.AreEqual(decoder.IsComplete ? ReconciliationPeelOutcome.Complete : ReconciliationPeelOutcome.Incomplete, result.Outcome, $"The outcome after {count} symbols.");
            Assert.AreEqual(byPrefix.Outcome, result.Outcome);
            Assert.AreEqual(count, result.AbsorbedCount);
            Assert.AreEqual(decoder.DecodedCount, result.DecodedCount, $"The number of items after {count} symbols.");
            Assert.IsTrue(held.SetEquals(Split(items, result.DecodedCount, itemWidth)), $"The items after {count} symbols.");
            Assert.IsTrue(held.SetEquals(Split(prefixItems, byPrefix.DecodedCount, itemWidth)));
        }

        Assert.HasCount(leftOnly + rightOnly, held);
    }


    /// <summary>The whole form has taken in every symbol also when its item limit stops it.</summary>
    /// <param name="capacity">The number of items the room holds.</param>
    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(29)]
    public void AWholeRunStoppedByItsLimitIsTakenInWhole(int capacity)
    {
        (byte[] run, int symbolCount) = CreateDifferenceRun(Contract, leftOnly: 18, rightOnly: 12, spareSymbols: 5);

        (ReconciliationPeelResult result, _) = Decode(Contract, run, capacity, takesWholeRun: true);

        Assert.AreEqual(ReconciliationPeelOutcome.ItemLimitReached, result.Outcome);
        Assert.AreEqual(capacity, result.DecodedCount);
        Assert.AreEqual(symbolCount, result.AbsorbedCount);
    }


    /// <summary>
    /// The whole form examines the symbols past a complete prefix: cells there that are not pure take a purity check each,
    /// and the decode is complete all the same. The prefix form over the same run makes none of those checks.
    /// </summary>
    [TestMethod]
    public void AWholeRunExaminesTheSymbolsPastACompletePrefix()
    {
        const int impureCount = 3;
        byte[] run = [.. new byte[Contract.SymbolWidth], .. CreateImpureRun(Contract, impureCount)];

        (ReconciliationPeelResult byPrefix, _) = Decode(Contract, run, itemCapacity: 1);
        (ReconciliationPeelResult result, _) = Decode(Contract, run, itemCapacity: 1, takesWholeRun: true);

        Assert.AreEqual(new ReconciliationPeelResult(0, ReconciliationPeelOutcome.Complete, 1, 0, 0.0), byPrefix);
        Assert.AreEqual(new ReconciliationPeelResult(0, ReconciliationPeelOutcome.Complete, impureCount + 1, impureCount, Math.ScaleB((double)impureCount, -32)), result);
    }


    /// <summary>
    /// The whole form examines the cells of the highest indices first, which few items reach, so over a run with symbols to
    /// spare it makes less than half the purity checks of the prefix form.
    /// </summary>
    [TestMethod]
    public void AWholeRunTakesFewerPurityChecksThanItsPrefixForm()
    {
        (byte[] run, int symbolCount) = CreateDifferenceRun(Contract, leftOnly: 200, rightOnly: 100, spareSymbols: 200);

        (ReconciliationPeelResult byPrefix, _) = Decode(Contract, run, symbolCount);
        (ReconciliationPeelResult result, _) = Decode(Contract, run, symbolCount, takesWholeRun: true);

        Assert.AreEqual(ReconciliationPeelOutcome.Complete, result.Outcome);
        Assert.AreEqual(byPrefix.DecodedCount, result.DecodedCount);
        Assert.IsLessThan(byPrefix.PurityCheckCount, 2 * result.PurityCheckCount);
    }


    /// <summary>
    /// Creates the combined symbols of two sets that share some items: the least number that decode completely, as a
    /// decoder finds it, and a number of spare symbols after them.
    /// </summary>
    private static (byte[] Run, int SymbolCount) CreateDifferenceRun(ReconciliationContract contract, int leftOnly, int rightOnly, int spareSymbols)
    {
        const int sharedCount = 10;
        ReadOnlyMemory<byte>[] all = CreateItems(contract.ItemWidth, sharedCount + leftOnly + rightOnly, seed: 20);
        ReadOnlyMemory<byte>[] left = all[..(sharedCount + leftOnly)];
        ReadOnlyMemory<byte>[] right = [.. all[..sharedCount], .. all[(sharedCount + leftOnly)..]];
        int symbolCount = ReconciliationPacing.SymbolsToDecode(contract, left, right) + spareSymbols;
        byte[] run = CopyRun(contract, left, symbolCount);
        ReconciliationXor.Fold(run, CopyRun(contract, right, symbolCount));

        return (run, symbolCount);
    }


    /// <summary>
    /// Creates runs of the least number of symbols that decode a difference, each with one cell changed. The changed cell
    /// is one that the items decoded before it account for wholly, and one of those items is folded into it once more:
    /// the first a decoder recovered, or the latest it had recovered before the cell.
    /// </summary>
    /// <returns>For each run the index of the changed cell, the number of items decoded before that cell, and the run.</returns>
    private static (int Index, int HeldBefore, byte[] Run)[] CreateRunsWithARepeatedItem(ReadOnlyMemory<byte>[] difference, bool repeatsTheLatest = false)
    {
        int symbolCount = ReconciliationPacing.SymbolsToDecode(Contract, difference, []);
        byte[] clean = CopyRun(Contract, difference, symbolCount);
        List<(int Index, int HeldBefore, byte[] Run)> runs = [];
        using ReconciliationDecoder decoder = CreateDecoder(Contract);
        for(int index = 0; index < symbolCount; index++)
        {
            ReadOnlyMemory<byte>[] held = [.. decoder.DecodedItems];
            Range cell = (index * Contract.SymbolWidth)..((index + 1) * Contract.SymbolWidth);
            if(held.Length > 0 && clean.AsSpan(cell).SequenceEqual(CopyRun(Contract, held, index + 1).AsSpan(cell)))
            {
                byte[] run = [.. clean];
                ReconciliationXor.Fold(run.AsSpan(cell), CopyRun(Contract, [repeatsTheLatest ? held[^1] : held[0]], count: 1));
                runs.Add((index, held.Length, run));
            }

            AbsorbInto(decoder, clean, index);
        }

        return [.. runs];
    }


    /// <summary>Creates a run whose every cell is neither neutral nor pure.</summary>
    private static byte[] CreateImpureRun(ReconciliationContract contract, int symbolCount)
    {
        ReadOnlyMemory<byte>[] sums = CreateItems(contract.ItemWidth, symbolCount, seed: 17);
        byte[] run = new byte[symbolCount * contract.SymbolWidth];
        for(int index = 0; index < symbolCount; index++)
        {
            Assert.IsFalse(ReconciliationXor.IsNeutral(sums[index].Span));
            Span<byte> cell = run.AsSpan(index * contract.SymbolWidth, contract.SymbolWidth);
            sums[index].Span.CopyTo(cell);
            ulong checksum = ReconciliationChecksum.Compute(contract.ChecksumKeyLow, contract.ChecksumKeyHigh, sums[index].Span);
            ReconciliationChecksum.Write(checksum, cell[contract.ItemWidth..]);
            cell[^1] ^= 1;
        }

        return run;
    }


    /// <summary>Decodes a copy of a run in a scratch of exactly the needed length and gives the result with the items room.</summary>
    private (ReconciliationPeelResult Result, byte[] Items) Decode(ReconciliationContract contract, ReadOnlySpan<byte> run, int itemCapacity, bool takesWholeRun = false)
    {
        byte[] items = CreateLent(itemCapacity * contract.ItemWidth, Untouched);
        ReconciliationPeelResult result = DecodeBy(takesWholeRun, contract, run.ToArray(), items, CreateScratch(run.Length / contract.SymbolWidth), TestContext.CancellationToken);

        return (result, items);
    }


    /// <summary>Decodes by the whole form or by the prefix form.</summary>
    private static ReconciliationPeelResult DecodeBy(bool takesWholeRun, ReconciliationContract contract, Span<byte> symbols, Span<byte> items, Span<byte> scratch, CancellationToken cancellationToken)
    {
        return takesWholeRun
            ? ReconciliationPeel.DecodeWhole(contract, symbols, items, scratch, cancellationToken)
            : ReconciliationPeel.Decode(contract, symbols, items, scratch, cancellationToken);
    }


    /// <summary>Asserts that the items written are the expected ones, each once and in any order.</summary>
    private static void AssertSameItems(ReadOnlyMemory<byte>[] expected, byte[] items, int decodedCount)
    {
        Assert.AreSequenceEqual(
            expected.Select(item => Convert.ToHexString(item.Span)).Order(StringComparer.Ordinal),
            Split(items, decodedCount, Contract.ItemWidth).Order(StringComparer.Ordinal));
    }


    /// <summary>Writes each of the first items of an items room in hexadecimal.</summary>
    private static string[] Split(byte[] items, int count, int itemWidth)
    {
        string[] split = new string[count];
        for(int index = 0; index < count; index++)
        {
            split[index] = Convert.ToHexString(items.AsSpan(index * itemWidth, itemWidth));
        }

        return split;
    }


    /// <summary>Absorbs one symbol of a run into a decoder.</summary>
    private static void AbsorbInto(ReconciliationDecoder decoder, byte[] run, int index)
    {
        ReconciliationContract contract = decoder.Contract;
        ReadOnlySpan<byte> symbol = run.AsSpan(index * contract.SymbolWidth, contract.SymbolWidth);
        decoder.Absorb(symbol[..contract.ItemWidth], symbol[contract.ItemWidth..]);
    }


    /// <summary>Adds to the set, in hexadecimal, the items a decoder has recovered since the last call.</summary>
    private static void AddDecoded(ReconciliationDecoder decoder, HashSet<string> held)
    {
        byte[] item = new byte[decoder.Contract.ItemWidth];
        while(held.Count < decoder.DecodedCount)
        {
            decoder.CopyDecodedItemTo(held.Count, item);
            Assert.IsTrue(held.Add(Convert.ToHexString(item)));
        }
    }


    /// <summary>Encodes the items and copies out the first symbols in one run.</summary>
    private static byte[] CopyRun(ReconciliationContract contract, ReadOnlyMemory<byte>[] items, int count)
    {
        byte[] run = new byte[count * contract.SymbolWidth];
        if(count == 0)
        {
            return run;
        }

        using ReconciliationEncoder encoder = new(contract, ReconciliationInjectivityEnforcement.None, BaseMemoryPool.Shared, ReconciliationCapacityHint.None);
        foreach(ReadOnlyMemory<byte> item in items)
        {
            encoder.Add(item.Span);
        }

        encoder.Produce(count);
        encoder.CopySymbolsTo(0, count, run);

        return run;
    }


    /// <summary>Creates a decoder over the contract.</summary>
    private static ReconciliationDecoder CreateDecoder(ReconciliationContract contract)
    {
        return new ReconciliationDecoder(contract, ReconciliationTestLimits.MaxAbsorbedSymbols, BaseMemoryPool.Shared, ReconciliationCapacityHint.None);
    }


    /// <summary>Creates a structural contract of the given widths, under the well-known checksum key or one of its own.</summary>
    private static ReconciliationContract CreateContract(int itemWidth, int checksumWidth, bool isKeyed)
    {
        return new ReconciliationContract(
            ReconciliationItemDomain.Structural,
            itemWidth,
            checksumWidth,
            isKeyed ? 0x0123456789ABCDEFUL : ReconciliationContract.WellKnownChecksumKeyLow,
            isKeyed ? 0xFEDCBA9876543210UL : ReconciliationContract.WellKnownChecksumKeyHigh);
    }


    /// <summary>Creates distinct items of the given width from a seed.</summary>
    private static ReadOnlyMemory<byte>[] CreateItems(int itemWidth, int count, int seed)
    {
        HashSet<string> taken = new(StringComparer.Ordinal);
        ReadOnlyMemory<byte>[] items = new ReadOnlyMemory<byte>[count];
        for(int number = 0; taken.Count < count; number++)
        {
            byte[] item = new byte[itemWidth];
            FillSeeded(item, seed, number);
            int index = taken.Count;
            if(taken.Add(Convert.ToHexString(item)))
            {
                items[index] = item;
            }
        }

        return items;
    }


    /// <summary>Fills memory of at most 2048 bytes with bytes that follow from a seed and a number.</summary>
    private static void FillSeeded(Span<byte> destination, int seed, int number)
    {
        for(int start = 0; start < destination.Length; start += sizeof(ulong))
        {
            ulong word = ReconciliationChecksum.Compute((ulong)seed, (ulong)number, [(byte)(start / sizeof(ulong))]);
            ReconciliationChecksum.Write(word, destination.Slice(start, Math.Min(sizeof(ulong), destination.Length - start)));
        }
    }


    /// <summary>Creates a scratch of exactly the length a decode of the number of symbols needs.</summary>
    private static byte[] CreateScratch(int symbolCount)
    {
        return CreateLent(ReconciliationPeel.ScratchLength(symbolCount), Untouched);
    }


    /// <summary>Creates memory to lend, every byte of the given value.</summary>
    private static byte[] CreateLent(int length, byte fill)
    {
        byte[] lent = new byte[length];
        lent.AsSpan().Fill(fill);

        return lent;
    }
}
