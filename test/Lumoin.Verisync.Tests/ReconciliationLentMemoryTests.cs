using Lumoin.Base;
using Lumoin.Verisync.Core;
using System.Buffers;
using System.Buffers.Binary;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// The calls of the coders over memory the caller lends: they carry the same bytes and reach the same decode as the calls
/// that hand out symbols, check their arguments before they write, and make no object for a symbol or an item.
/// </summary>
[TestClass]
internal sealed class ReconciliationLentMemoryTests
{
    /// <summary>The value every lent byte starts with, so that an untouched byte is told from a written one.</summary>
    private const byte Untouched = 0xA5;

    /// <summary>The number of symbols an encoder here has produced when an argument is checked.</summary>
    private const int Produced = 4;

    /// <summary>The contract of the tests that need no other.</summary>
    private static ReconciliationContract Contract { get; } = CreateContract(8, 4);

    /// <summary>The test context supplying cancellation.</summary>
    public TestContext TestContext { get; set; } = null!;


    /// <summary>
    /// Both encoders copy, for every range, the sum and then the checksum of each symbol, one symbol after the other, and
    /// leave the rest of the destination as it was.
    /// </summary>
    /// <param name="itemWidth">The contract's item width.</param>
    /// <param name="checksumWidth">The contract's checksum width.</param>
    /// <param name="itemCount">The number of items encoded.</param>
    [TestMethod]
    [DataRow(8, 8, 0)]
    [DataRow(8, 8, 1)]
    [DataRow(8, 4, 40)]
    [DataRow(5, 7, 17)]
    [DataRow(32, 8, 100)]
    [DataRow(1024, 8, 3)]
    public void ACopiedRangeHoldsTheBytesOfItsSymbols(int itemWidth, int checksumWidth, int itemCount)
    {
        const int produced = 50;
        ReconciliationContract contract = CreateContract(itemWidth, checksumWidth);
        ReadOnlyMemory<byte>[] items = CreateItems(contract, first: 1, itemCount);
        using ReconciliationEncoder encoder = CreateEncoder(contract, items);
        encoder.Produce(produced);
        using ReconciliationSnapshotEncoder snapshotEncoder = CreateSnapshotEncoder(contract, items);
        snapshotEncoder.Produce(produced, TestContext.CancellationToken);

        Assert.AreEqual(itemWidth + checksumWidth, contract.SymbolWidth);
        foreach((int start, int count) in new[] { (0, produced), (0, 1), (produced - 1, 1), (7, 20), (13, 0), (produced, 0) })
        {
            byte[] expected = new byte[(count * contract.SymbolWidth) + 3];
            expected.AsSpan().Fill(Untouched);
            for(int i = 0; i < count; i++)
            {
                ReconciliationSymbol symbol = encoder.SymbolAt(start + i);
                Assert.AreEqual(symbol, snapshotEncoder.SymbolAt(start + i));
                symbol.Sum.CopyTo(expected.AsMemory(i * contract.SymbolWidth));
                symbol.Checksum.CopyTo(expected.AsMemory((i * contract.SymbolWidth) + itemWidth));
            }

            byte[] copied = CreateLent(expected.Length);
            encoder.CopySymbolsTo(start, count, copied);
            Assert.AreSequenceEqual(expected, copied, $"Range {start}, {count} of the encoder.");

            byte[] snapshotCopied = CreateLent(expected.Length);
            snapshotEncoder.CopySymbolsTo(start, count, snapshotCopied);
            Assert.AreSequenceEqual(expected, snapshotCopied, $"Range {start}, {count} of the snapshot encoder.");
        }
    }


    /// <summary>
    /// Producing a number of symbols leaves an encoder where producing them one at a time does, and items added and removed
    /// afterwards change the produced symbols and the later ones alike.
    /// </summary>
    [TestMethod]
    public void ProducingARunEqualsProducingItsSymbolsOneByOne()
    {
        ReadOnlyMemory<byte>[] items = CreateItems(Contract, first: 1, count: 30);
        using ReconciliationEncoder byRun = CreateEncoder(Contract, items);
        using ReconciliationEncoder byOne = CreateEncoder(Contract, items);

        ProduceBoth(1);
        ProduceBoth(37);

        ReadOnlyMemory<byte> late = CreateItems(Contract, first: 500, count: 1)[0];
        byRun.Add(late.Span);
        byOne.Add(late.Span);
        AssertSameSymbols();
        byRun.Remove(items[3].Span);
        byOne.Remove(items[3].Span);
        AssertSameSymbols();
        ProduceBoth(60);

        //The stream is also that of an encoder that held the final set from the start.
        using ReconciliationEncoder fresh = CreateEncoder(Contract, [.. items[..3], .. items[4..], late]);
        for(int index = 0; index < byRun.ProducedCount; index++)
        {
            Assert.AreEqual(fresh.ProduceNext(), byRun.SymbolAt(index));
        }

        void ProduceBoth(int count)
        {
            byRun.Produce(count);
            for(int i = 0; i < count; i++)
            {
                _ = byOne.ProduceNext();
            }

            AssertSameSymbols();
        }

        void AssertSameSymbols()
        {
            Assert.AreEqual(byOne.ProducedCount, byRun.ProducedCount);
            for(int index = 0; index < byOne.ProducedCount; index++)
            {
                Assert.AreEqual(byOne.SymbolAt(index), byRun.SymbolAt(index));
            }
        }
    }


    /// <summary>
    /// Two lent runs folded together decode to the symmetric difference, and after every symbol the decoder stands where
    /// one fed with symbol objects does.
    /// </summary>
    /// <param name="leftOnly">The number of items only the first set holds.</param>
    /// <param name="rightOnly">The number of items only the second set holds.</param>
    [TestMethod]
    [DataRow(0, 0)]
    [DataRow(1, 0)]
    [DataRow(9, 14)]
    [DataRow(70, 50)]
    public void ADecodeFromLentRunsEqualsTheDecodeFromSymbols(int leftOnly, int rightOnly)
    {
        ReadOnlyMemory<byte>[] shared = CreateItems(Contract, first: 1, count: 25);
        ReadOnlyMemory<byte>[] left = CreateItems(Contract, first: 1000, leftOnly);
        ReadOnlyMemory<byte>[] right = CreateItems(Contract, first: 2000, rightOnly);
        using ReconciliationEncoder local = CreateEncoder(Contract, [.. shared, .. left]);
        using ReconciliationEncoder peer = CreateEncoder(Contract, [.. shared, .. right]);
        int symbols = ReconciliationPacing.SymbolsToDecode(Contract, [.. shared, .. left], [.. shared, .. right]) + 5;
        byte[] difference = CopyRun(local, symbols);
        ReconciliationXor.Fold(difference, CopyRun(peer, symbols));

        using ReconciliationDecoder bySpans = CreateDecoder(ReconciliationCapacityHint.None);
        using ReconciliationDecoder bySymbols = CreateDecoder(ReconciliationCapacityHint.None);
        for(int index = 0; index < symbols; index++)
        {
            ReadOnlySpan<byte> symbol = difference.AsSpan(index * Contract.SymbolWidth, Contract.SymbolWidth);
            bySpans.Absorb(symbol[..Contract.ItemWidth], symbol[Contract.ItemWidth..]);
            bySymbols.Absorb(local.SymbolAt(index).Combine(peer.SymbolAt(index)));

            Assert.AreEqual(index + 1, bySpans.AbsorbedCount);
            Assert.AreEqual(bySymbols.IsComplete, bySpans.IsComplete);
            Assert.AreEqual(bySymbols.PurityCheckCount, bySpans.PurityCheckCount);
            Assert.AreEqual(bySymbols.DecodedItems.Count, bySpans.DecodedCount);
        }

        Assert.IsTrue(bySpans.IsComplete);
        string[] expected = [.. left.Concat(right).Select(item => Convert.ToHexString(item.Span)).Order(StringComparer.Ordinal)];
        string[] decoded = CopyDecoded(bySpans);
        Assert.AreSequenceEqual(bySymbols.DecodedItems.Select(item => Convert.ToHexString(item.Span)), decoded);
        Assert.AreSequenceEqual(expected, decoded.Order(StringComparer.Ordinal));
    }


    /// <summary>An encoder produces at least one symbol at a time.</summary>
    /// <param name="count">The number asked for.</param>
    [TestMethod]
    [DataRow(0)]
    [DataRow(-1)]
    public void ProducingLessThanOneSymbolIsRefused(int count)
    {
        using ReconciliationEncoder encoder = CreateEncoder(Contract, []);

        ArgumentOutOfRangeException refused = Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => encoder.Produce(count));

        Assert.AreEqual("count", refused.ParamName);
        Assert.AreEqual(0, encoder.ProducedCount);
    }


    /// <summary>A range outside the produced symbols, and a destination a byte too short, are refused by name with nothing written.</summary>
    /// <param name="isSnapshot">Whether the encoder is the snapshot form.</param>
    /// <param name="startIndex">The index of the first symbol asked for.</param>
    /// <param name="count">The number of symbols asked for.</param>
    /// <param name="length">The length of the destination.</param>
    /// <param name="parameter">The argument the refusal names.</param>
    [TestMethod]
    [DataRow(false, -1, 1, 48, "startIndex")]
    [DataRow(false, Produced + 1, 0, 48, "startIndex")]
    [DataRow(false, 0, -1, 48, "count")]
    [DataRow(false, 2, Produced - 1, 48, "count")]
    [DataRow(false, 1, 2, 23, "destination")]
    [DataRow(true, -1, 1, 48, "startIndex")]
    [DataRow(true, Produced + 1, 0, 48, "startIndex")]
    [DataRow(true, 0, -1, 48, "count")]
    [DataRow(true, 2, Produced - 1, 48, "count")]
    [DataRow(true, 1, 2, 23, "destination")]
    public void ACopyOutsideItsBoundsIsRefusedWithNothingWritten(bool isSnapshot, int startIndex, int count, int length, string parameter)
    {
        ReadOnlyMemory<byte>[] items = CreateItems(Contract, first: 1, count: 3);
        using ReconciliationEncoder encoder = CreateEncoder(Contract, items);
        encoder.Produce(Produced);
        using ReconciliationSnapshotEncoder snapshotEncoder = CreateSnapshotEncoder(Contract, items);
        snapshotEncoder.Produce(Produced, TestContext.CancellationToken);
        byte[] lent = CreateLent(length);
        Action copy = isSnapshot ? () => snapshotEncoder.CopySymbolsTo(startIndex, count, lent) : () => encoder.CopySymbolsTo(startIndex, count, lent);

        ArgumentException refused = parameter == "destination" ? Assert.ThrowsExactly<ArgumentException>(copy) : Assert.ThrowsExactly<ArgumentOutOfRangeException>(copy);

        Assert.AreEqual(parameter, refused.ParamName);
        Assert.AreSequenceEqual(CreateLent(length), lent);
    }


    /// <summary>A disposed encoder of either form neither copies nor produces.</summary>
    [TestMethod]
    public void ADisposedEncoderRefusesTheLentCalls()
    {
        ReconciliationEncoder encoder = CreateEncoder(Contract, []);
        encoder.Produce(1);
        encoder.Dispose();
        ReconciliationSnapshotEncoder snapshotEncoder = CreateSnapshotEncoder(Contract, []);
        snapshotEncoder.Produce(1, TestContext.CancellationToken);
        snapshotEncoder.Dispose();
        byte[] lent = CreateLent(Contract.SymbolWidth);

        AssertDisposed(nameof(ReconciliationEncoder), () => encoder.Produce(1));
        AssertDisposed(nameof(ReconciliationEncoder), () => encoder.CopySymbolsTo(0, 1, lent));
        AssertDisposed(nameof(ReconciliationSnapshotEncoder), () => snapshotEncoder.CopySymbolsTo(0, 1, lent));
    }


    /// <summary>A snapshot encoder copies nothing while a pass is running, nor after one has failed.</summary>
    [TestMethod]
    public void ASnapshotEncoderCopiesNothingDuringAPassOrAfterAFailedOne()
    {
        byte[] lent = CreateLent(Contract.SymbolWidth);
        ReconciliationSnapshotEncoder? running = null;
        InvalidOperationException? duringPass = null;
        using ReconciliationSnapshotEncoder snapshotEncoder = new(
            Contract,
            (_, _) =>
            {
                duringPass = Assert.ThrowsExactly<InvalidOperationException>(() => running!.CopySymbolsTo(0, 1, lent));

                throw new IOException("The store is unavailable.");
            },
            BaseMemoryPool.Shared,
            cellCapacityHint: 0);
        running = snapshotEncoder;

        _ = Assert.ThrowsExactly<IOException>(() => snapshotEncoder.Produce(1, TestContext.CancellationToken));
        InvalidOperationException afterFault = Assert.ThrowsExactly<InvalidOperationException>(() => snapshotEncoder.CopySymbolsTo(0, 1, lent));

        Assert.AreEqual("A snapshot encoder cannot read its symbols while a pass is running.", duringPass?.Message);
        Assert.AreEqual("A snapshot encoder whose pass faulted cannot read its symbols.", afterFault.Message);
        Assert.AreSequenceEqual(CreateLent(lent.Length), lent);
    }


    /// <summary>A field of another width than the contract's is refused by name and absorbs nothing.</summary>
    /// <param name="sumLength">The length of the sum.</param>
    /// <param name="checksumLength">The length of the checksum.</param>
    /// <param name="parameter">The argument the refusal names.</param>
    [TestMethod]
    [DataRow(7, 4, "sum")]
    [DataRow(9, 4, "sum")]
    [DataRow(8, 3, "checksum")]
    [DataRow(8, 5, "checksum")]
    public void AFieldOfAnotherWidthIsNotAbsorbed(int sumLength, int checksumLength, string parameter)
    {
        using ReconciliationDecoder decoder = CreateDecoder(ReconciliationCapacityHint.None);

        ArgumentException refused = Assert.ThrowsExactly<ArgumentException>(() => decoder.Absorb(new byte[sumLength], new byte[checksumLength]));

        Assert.AreEqual(parameter, refused.ParamName);
        Assert.AreEqual(0, decoder.AbsorbedCount);
    }


    /// <summary>A decoder at its limit refuses the next symbol from spans and is left as it was.</summary>
    [TestMethod]
    public void ASymbolPastTheLimitIsNotAbsorbedFromSpans()
    {
        using ReconciliationDecoder decoder = new(Contract, maxAbsorbedSymbols: 1, BaseMemoryPool.Shared, ReconciliationCapacityHint.None);
        decoder.Absorb(new byte[8], new byte[4]);

        InvalidOperationException refused = Assert.ThrowsExactly<InvalidOperationException>(() => decoder.Absorb(new byte[8], new byte[4]));

        Assert.AreEqual("The decoder has absorbed its maximum of 1 symbols.", refused.Message);
        Assert.AreEqual(1, decoder.AbsorbedCount);
    }


    /// <summary>A decoded item is copied only from an index in range and into a destination that holds it.</summary>
    /// <param name="index">The index asked for, of the one item decoded.</param>
    /// <param name="length">The length of the destination.</param>
    /// <param name="parameter">The argument the refusal names.</param>
    /// <param name="words">The words the refusal opens with, which tell it from one of the collection's or the span's own.</param>
    [TestMethod]
    [DataRow(-1, 8, "index", "The item index must be within the recovered items.")]
    [DataRow(1, 8, "index", "The item index must be within the recovered items.")]
    [DataRow(0, 7, "destination", "The destination must hold an item of 8 bytes.")]
    public void ADecodedItemOutsideItsBoundsIsNotCopied(int index, int length, string parameter, string words)
    {
        using ReconciliationDecoder decoder = CreateDecoderOfOneItem();
        byte[] lent = CreateLent(length);
        Action copy = () => decoder.CopyDecodedItemTo(index, lent);

        ArgumentException refused = parameter == "destination" ? Assert.ThrowsExactly<ArgumentException>(copy) : Assert.ThrowsExactly<ArgumentOutOfRangeException>(copy);

        Assert.AreEqual(parameter, refused.ParamName);
        Assert.StartsWith(words, refused.Message);
        Assert.AreSequenceEqual(CreateLent(length), lent);
    }


    /// <summary>A destination of exactly the item width takes a decoded item.</summary>
    [TestMethod]
    public void ADecodedItemIsCopiedIntoADestinationOfExactlyItsWidth()
    {
        using ReconciliationDecoder decoder = CreateDecoderOfOneItem();
        byte[] lent = CreateLent(Contract.ItemWidth);

        decoder.CopyDecodedItemTo(0, lent);

        Assert.AreSequenceEqual(decoder.DecodedItems[0].ToArray(), lent);
    }


    /// <summary>
    /// Disposing a decoder empties and trims the storage of its pending cursors and decoded keys, which allocates what
    /// trimming two emptied collections of those kinds allocates and nothing that grows with the items decoded. The
    /// comparison tells apart a disposal that leaves out the emptying or the trimming of either collection.
    /// </summary>
    [TestMethod]
    public void DisposingADecoderReleasesItsCursorAndKeyStorage()
    {
        const int decodedCount = 40;

        //The owners of this pool release without allocating.
        using DirtyMemoryPool pool = new();
        ReadOnlyMemory<byte>[] items = CreateItems(Contract, first: 1, decodedCount);

        //The first disposal and the first control run what a method does only once.
        ReconciliationDecoder first = CreateDecoderOf(items, pool);
        first.Dispose();
        _ = MeasureTrimming(items);

        ReconciliationDecoder decoder = CreateDecoderOf(items, pool);
        long control = MeasureTrimming(items);
        long before = GC.GetAllocatedBytesForCurrentThread();
        decoder.Dispose();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.AreEqual(control, allocated);
    }


    /// <summary>A disposed decoder absorbs nothing from spans and copies no item.</summary>
    [TestMethod]
    public void ADisposedDecoderRefusesTheLentCalls()
    {
        ReconciliationDecoder decoder = CreateDecoderOfOneItem();
        decoder.Dispose();
        byte[] lent = CreateLent(Contract.ItemWidth);

        AssertDisposed(nameof(ReconciliationDecoder), () => decoder.Absorb(new byte[8], new byte[4]));
        AssertDisposed(nameof(ReconciliationDecoder), () => decoder.CopyDecodedItemTo(0, lent));
        Assert.AreSequenceEqual(CreateLent(lent.Length), lent);
    }


    /// <summary>Copying symbols out of either encoder, and items out of a decoder, allocates nothing.</summary>
    [TestMethod]
    public void CopyingOutAllocatesNothing()
    {
        const int produced = 64;
        ReadOnlyMemory<byte>[] items = CreateItems(Contract, first: 1, count: 20);
        using ReconciliationEncoder encoder = CreateEncoder(Contract, items);
        encoder.Produce(produced);
        using ReconciliationSnapshotEncoder snapshotEncoder = CreateSnapshotEncoder(Contract, items);
        snapshotEncoder.Produce(produced, TestContext.CancellationToken);
        using ReconciliationDecoder decoder = CreateDecoderOfOneItem();
        byte[] lent = CreateLent(4 * Contract.SymbolWidth);

        //The first pass runs what a method does only once.
        CopyAll();
        long before = GC.GetAllocatedBytesForCurrentThread();
        CopyAll();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.AreEqual(0L, allocated);

        void CopyAll()
        {
            for(int start = 0; start < produced; start += 4)
            {
                encoder.CopySymbolsTo(start, 4, lent);
                snapshotEncoder.CopySymbolsTo(start, 4, lent);
                decoder.CopyDecodedItemTo(0, lent);
            }
        }
    }


    /// <summary>
    /// Absorbing symbols from spans allocates nothing when no storage grows: the hint reserves the cells and the item
    /// bytes, and the difference has decoded, so each symbol folds every decoded item it holds and adds none.
    /// </summary>
    [TestMethod]
    public void AbsorbingFromSpansAllocatesNothingWhenNothingGrows()
    {
        const int symbols = 400;
        const int differenceSize = 30;
        ReadOnlyMemory<byte>[] items = CreateItems(Contract, first: 1, differenceSize);
        using ReconciliationEncoder encoder = CreateEncoder(Contract, items);
        byte[] run = CopyRun(encoder, symbols);
        using ReconciliationDecoder decoder = CreateDecoder(new ReconciliationCapacityHint(items: differenceSize, cells: symbols));

        Absorb(0, symbols / 2);
        Assert.IsTrue(decoder.IsComplete);
        Assert.AreEqual(differenceSize, decoder.DecodedCount);
        long before = GC.GetAllocatedBytesForCurrentThread();
        Absorb(symbols / 2, symbols);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.AreEqual(0L, allocated);
        Assert.AreEqual(symbols, decoder.AbsorbedCount);

        void Absorb(int start, int end)
        {
            for(int index = start; index < end; index++)
            {
                ReadOnlySpan<byte> symbol = run.AsSpan(index * Contract.SymbolWidth, Contract.SymbolWidth);
                decoder.Absorb(symbol[..Contract.ItemWidth], symbol[Contract.ItemWidth..]);
            }
        }
    }


    /// <summary>Asserts that a call on a disposed object of the named type is refused as such.</summary>
    private static void AssertDisposed(string typeName, Action call)
    {
        ObjectDisposedException refused = Assert.ThrowsExactly<ObjectDisposedException>(call);
        Assert.AreEqual($"Lumoin.Verisync.Core.{typeName}", refused.ObjectName);
    }


    /// <summary>Produces the first symbols of an encoder and copies them out in one run.</summary>
    private static byte[] CopyRun(ReconciliationEncoder encoder, int count)
    {
        byte[] run = new byte[count * encoder.Contract.SymbolWidth];
        encoder.Produce(count);
        encoder.CopySymbolsTo(0, count, run);

        return run;
    }


    /// <summary>Copies the decoded items out one by one and writes each in hexadecimal, in peel order.</summary>
    private static string[] CopyDecoded(ReconciliationDecoder decoder)
    {
        string[] decoded = new string[decoder.DecodedCount];
        byte[] lent = CreateLent(decoder.Contract.ItemWidth + 1);
        for(int index = 0; index < decoded.Length; index++)
        {
            decoder.CopyDecodedItemTo(index, lent);
            Assert.AreEqual(Untouched, lent[^1]);
            decoded[index] = Convert.ToHexString(lent.AsSpan(0, decoder.Contract.ItemWidth));
        }

        return decoded;
    }


    /// <summary>Creates a decoder that has decoded a difference of one item.</summary>
    private static ReconciliationDecoder CreateDecoderOfOneItem()
    {
        using ReconciliationEncoder encoder = CreateEncoder(Contract, CreateItems(Contract, first: 1, count: 1));
        ReconciliationDecoder decoder = CreateDecoder(ReconciliationCapacityHint.None);
        decoder.Absorb(encoder.ProduceNext());
        Assert.AreEqual(1, decoder.DecodedCount);

        return decoder;
    }


    /// <summary>Creates a decoder over a pool that has decoded every one of the items.</summary>
    private static ReconciliationDecoder CreateDecoderOf(ReadOnlyMemory<byte>[] items, MemoryPool<byte> pool)
    {
        using ReconciliationEncoder encoder = CreateEncoder(Contract, items);
        ReconciliationDecoder decoder = new(Contract, ReconciliationTestLimits.MaxAbsorbedSymbols, pool, ReconciliationCapacityHint.None);
        do
        {
            decoder.Absorb(encoder.ProduceNext());
        }
        while(!decoder.IsComplete && decoder.AbsorbedCount < 20 * items.Length);

        Assert.AreEqual(items.Length, decoder.DecodedCount);

        return decoder;
    }


    /// <summary>The bytes that emptying and trimming a filled priority queue and key set allocate.</summary>
    private static long MeasureTrimming(ReadOnlyMemory<byte>[] items)
    {
        PriorityQueue<long, long> queue = new();
        HashSet<ContentAddress> keys = [];
        foreach(ReadOnlyMemory<byte> item in items)
        {
            queue.Enqueue(0, 0);
            _ = keys.Add(new ContentAddress(item));
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        queue.Clear();
        queue.TrimExcess();
        keys.Clear();
        keys.TrimExcess();

        return GC.GetAllocatedBytesForCurrentThread() - before;
    }


    /// <summary>Creates a decoder over the test contract.</summary>
    private static ReconciliationDecoder CreateDecoder(ReconciliationCapacityHint hint)
    {
        return new ReconciliationDecoder(Contract, ReconciliationTestLimits.MaxAbsorbedSymbols, BaseMemoryPool.Shared, hint);
    }


    /// <summary>Creates an encoder over the items.</summary>
    private static ReconciliationEncoder CreateEncoder(ReconciliationContract contract, ReadOnlyMemory<byte>[] items)
    {
        ReconciliationEncoder encoder = new(contract, ReconciliationInjectivityEnforcement.None, BaseMemoryPool.Shared, ReconciliationCapacityHint.None);
        foreach(ReadOnlyMemory<byte> item in items)
        {
            encoder.Add(item.Span);
        }

        return encoder;
    }


    /// <summary>Creates a snapshot encoder over the items.</summary>
    private static ReconciliationSnapshotEncoder CreateSnapshotEncoder(ReconciliationContract contract, ReadOnlyMemory<byte>[] items)
    {
        return new ReconciliationSnapshotEncoder(
            contract,
            (visit, _) =>
            {
                foreach(ReadOnlyMemory<byte> item in items)
                {
                    visit(item.Span);
                }
            },
            BaseMemoryPool.Shared,
            cellCapacityHint: 0);
    }


    /// <summary>Creates a structural contract of the given widths.</summary>
    private static ReconciliationContract CreateContract(int itemWidth, int checksumWidth)
    {
        return new ReconciliationContract(ReconciliationItemDomain.Structural, itemWidth, checksumWidth, ReconciliationContract.WellKnownChecksumKeyLow, ReconciliationContract.WellKnownChecksumKeyHigh);
    }


    /// <summary>Creates distinct items of the contract's width, numbered from the given one.</summary>
    private static ReadOnlyMemory<byte>[] CreateItems(ReconciliationContract contract, int first, int count)
    {
        ReadOnlyMemory<byte>[] items = new ReadOnlyMemory<byte>[count];
        for(int index = 0; index < count; index++)
        {
            byte[] item = new byte[contract.ItemWidth];
            for(int position = 4; position < item.Length; position++)
            {
                item[position] = (byte)((first + index) * (position + 3));
            }

            BinaryPrimitives.WriteInt32BigEndian(item, first + index);
            items[index] = item;
        }

        return items;
    }


    /// <summary>Creates memory to lend, filled with <see cref="Untouched"/>.</summary>
    private static byte[] CreateLent(int length)
    {
        byte[] lent = new byte[length];
        lent.AsSpan().Fill(Untouched);

        return lent;
    }
}
