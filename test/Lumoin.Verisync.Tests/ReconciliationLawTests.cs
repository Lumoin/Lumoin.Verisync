using CsCheck;
using Lumoin.Base;
using Lumoin.Verisync.Core;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// The reconciliation kernel's algebraic laws as CsCheck properties over randomly constructed
/// symmetric differences: the GF(2) homomorphism, history erasure, decode completeness and exactness,
/// quiescence, monotone knowledge, soundness under bit-flips, and the index-walk invariants. The
/// default contract is structural, width 8, well-known key.
/// </summary>
[TestClass]
internal sealed class ReconciliationLawTests
{
    private const int K = 16;

    private static ReconciliationContract Contract { get; } =
        new(ReconciliationItemDomain.Structural, 8, 8, ReconciliationContract.WellKnownChecksumKeyLow, ReconciliationContract.WellKnownChecksumKeyHigh);

    /// <summary>
    /// Disjoint seed ranges per bucket guarantee the three item lists are pairwise disjoint by construction;
    /// items are the 8 little-endian bytes of each seed, distinct within a bucket (dedupe by seed).
    /// </summary>
    private static Gen<(byte[][] Shared, byte[][] LeftOnly, byte[][] RightOnly)> GenDifference { get; } =
        Gen.Select(
            GenBucket(1L),
            GenBucket(1_000_001L),
            GenBucket(2_000_001L),
            static (shared, leftOnly, rightOnly) => (shared, leftOnly, rightOnly));

    /// <summary>Contracts over the eight-byte items of every production checksum width, under any checksum key.</summary>
    private static Gen<ReconciliationContract> GenContract { get; } =
        Gen.Select(
            Gen.Int[ReconciliationContract.MinimumProductionChecksumWidth, 8],
            Gen.ULong,
            Gen.ULong,
            static (checksumWidth, keyLow, keyHigh) => new ReconciliationContract(ReconciliationItemDomain.Structural, 8, checksumWidth, keyLow, keyHigh));


    [TestMethod]
    public void CombineOfEncodersEqualsEncoderOfTheDifference()
    {
        GenDifference.Sample(difference =>
        {
            ReconciliationEncoder left = Encoder([.. difference.Shared, .. difference.LeftOnly]);
            ReconciliationEncoder right = Encoder([.. difference.Shared, .. difference.RightOnly]);
            ReconciliationEncoder symmetric = Encoder([.. difference.LeftOnly, .. difference.RightOnly]);

            for(int n = 0; n < K; n++)
            {
                Assert.AreEqual(symmetric.ProduceNext(), left.ProduceNext().Combine(right.ProduceNext()));
            }
        });
    }


    /// <summary>The symbol-wise combination of the streams of two sets that share no item is the stream of their union.</summary>
    [TestMethod]
    public void CombineOfDisjointStreamsEqualsTheStreamOfTheUnion()
    {
        GenDifference.Sample(sets =>
        {
            using ReconciliationEncoder left = Encoder(sets.LeftOnly);
            using ReconciliationEncoder right = Encoder(sets.RightOnly);
            using ReconciliationEncoder union = Encoder([.. sets.LeftOnly, .. sets.RightOnly]);

            for(int n = 0; n < K; n++)
            {
                ReconciliationSymbol combined = left.ProduceNext().Combine(right.ProduceNext());
                ReconciliationSymbol expected = union.ProduceNext();

                Assert.AreSequenceEqual(expected.Sum.ToArray(), combined.Sum.ToArray(), $"The sum of symbol {n} is not the union's.");
                Assert.AreSequenceEqual(expected.Checksum.ToArray(), combined.Checksum.ToArray(), $"The checksum of symbol {n} is not the union's.");
            }
        });
    }


    /// <summary>
    /// Cells a host keeps with the public walk, checksum and fold are the symbols of an encoder over the same set
    /// at every index below the prefix, and stay so when the host folds a removed and an added item into them.
    /// </summary>
    [TestMethod]
    public void CellsKeptByHandAreTheSymbolsOfAnEncoder()
    {
        Gen.Select(GenContract, GenBucket(1L), Gen.Int[0, 999], Gen.Int[1, 64], static (contract, others, offset, prefix) => (contract, others, offset, prefix)).Sample(input =>
        {
            byte[] removed = ItemOf(1_000_001L + input.offset);
            byte[] added = ItemOf(2_000_001L + input.offset);
            byte[] sums = new byte[input.prefix * input.contract.ItemWidth];
            byte[] checksums = new byte[input.prefix * input.contract.ChecksumWidth];

            byte[][] before = [.. input.others, removed];
            foreach(byte[] item in before)
            {
                FoldByHand(input.contract, input.prefix, sums, checksums, item);
            }

            AssertCellsAreTheSymbolsOf(input.contract, input.prefix, before, sums, checksums, "before the update");

            FoldByHand(input.contract, input.prefix, sums, checksums, removed);
            FoldByHand(input.contract, input.prefix, sums, checksums, added);

            AssertCellsAreTheSymbolsOf(input.contract, input.prefix, [.. input.others, added], sums, checksums, "after the update");
        });
    }


    /// <summary>Equivalent sets produce identical streams regardless of their construction history.</summary>
    [TestMethod]
    public void HistoryIsErasedRegardlessOfConstruction()
    {
        Gen.Select(GenDifference, Gen.Int[0, 1_000_000], static (difference, noise) => (difference, noise)).Sample(input =>
        {
            byte[][] netItems = [.. input.difference.Shared, .. input.difference.LeftOnly];

            //Transient items added then removed, net items added by odd repetition (add, remove, add), and
            //ProduceNext calls interleaved at points driven by the case seed.
            ReconciliationEncoder encoder = new(Contract, ReconciliationInjectivityEnforcement.None, BaseMemoryPool.Shared, ReconciliationCapacityHint.None);
            byte[] transient = ItemOf(3_000_001L + (input.noise % 1000));
            int produced = 0;

            encoder.Add(transient);
            for(int i = 0; i < netItems.Length; i++)
            {
                encoder.Add(netItems[i]);
                if(((input.noise >> i) & 1) == 1 && produced < K)
                {
                    _ = encoder.ProduceNext();
                    produced++;
                }
            }

            encoder.Remove(transient);
            if(netItems.Length > 0)
            {
                //Odd repetition keeps the first net item present: remove then add again.
                encoder.Remove(netItems[0]);
                encoder.Add(netItems[0]);
            }

            while(produced < K)
            {
                _ = encoder.ProduceNext();
                produced++;
            }

            ReconciliationEncoder fresh = Encoder(netItems);
            for(int i = 0; i < K; i++)
            {
                Assert.AreEqual(fresh.ProduceNext(), encoder.SymbolAt(i));
            }
        });
    }


    /// <summary>Decoding completes within the symbol cap and recovers exactly the symmetric difference.</summary>
    [TestMethod]
    public void DecodeCompletesWithinTheCapAndIsExact()
    {
        GenDifference.Sample(difference =>
        {
            ReconciliationEncoder left = Encoder([.. difference.Shared, .. difference.LeftOnly]);
            ReconciliationEncoder right = Encoder([.. difference.Shared, .. difference.RightOnly]);

            int d = difference.LeftOnly.Length + difference.RightOnly.Length;
            int cap = 100 + (20 * d);

            ReconciliationDecoder decoder = new(Contract, ReconciliationTestLimits.MaxAbsorbedSymbols, BaseMemoryPool.Shared, ReconciliationCapacityHint.None);
            int absorbed = 0;
            while(!decoder.IsComplete && absorbed < cap)
            {
                decoder.Absorb(left.ProduceNext().Combine(right.ProduceNext()));
                absorbed++;
            }

            Assert.IsTrue(decoder.IsComplete);

            //A zero-size difference completes on the very first symbol with nothing decoded.
            if(d == 0)
            {
                Assert.AreEqual(1, absorbed);
                Assert.IsEmpty(decoder.DecodedItems);
            }

            string[] expected = [.. HexSet([.. difference.LeftOnly, .. difference.RightOnly])];
            string[] decoded = [.. decoder.DecodedItems.Select(item => Convert.ToHexString(item.Span)).Order()];
            Assert.AreSequenceEqual(expected, decoded);
        });
    }


    /// <summary>Equal sets reconcile after one symbol with no decoded items.</summary>
    [TestMethod]
    public void EqualSetsAreQuiescentAfterOneSymbol()
    {
        GenDifference.Sample(difference =>
        {
            byte[][] items = [.. difference.Shared, .. difference.LeftOnly];
            ReconciliationEncoder left = Encoder(items);
            ReconciliationEncoder right = Encoder(items);

            ReconciliationDecoder decoder = new(Contract, ReconciliationTestLimits.MaxAbsorbedSymbols, BaseMemoryPool.Shared, ReconciliationCapacityHint.None);
            decoder.Absorb(left.ProduceNext().Combine(right.ProduceNext()));

            Assert.IsTrue(decoder.IsComplete);
            Assert.IsEmpty(decoder.DecodedItems);
        });
    }


    /// <summary>Additional symbols preserve decoded knowledge after completion.</summary>
    [TestMethod]
    public void KnowledgeIsMonotoneAfterCompletion()
    {
        GenDifference.Sample(difference =>
        {
            ReconciliationEncoder left = Encoder([.. difference.Shared, .. difference.LeftOnly]);
            ReconciliationEncoder right = Encoder([.. difference.Shared, .. difference.RightOnly]);

            int d = difference.LeftOnly.Length + difference.RightOnly.Length;
            int cap = 100 + (20 * d);

            ReconciliationDecoder decoder = new(Contract, ReconciliationTestLimits.MaxAbsorbedSymbols, BaseMemoryPool.Shared, ReconciliationCapacityHint.None);
            int absorbed = 0;
            while(!decoder.IsComplete && absorbed < cap)
            {
                decoder.Absorb(left.ProduceNext().Combine(right.ProduceNext()));
                absorbed++;
            }

            Assert.IsTrue(decoder.IsComplete);

            string[] before = [.. decoder.DecodedItems.Select(item => Convert.ToHexString(item.Span)).Order()];
            for(int i = 0; i < 5; i++)
            {
                decoder.Absorb(left.ProduceNext().Combine(right.ProduceNext()));
            }

            Assert.IsTrue(decoder.IsComplete);
            string[] after = [.. decoder.DecodedItems.Select(item => Convert.ToHexString(item.Span)).Order()];
            Assert.AreSequenceEqual(before, after);
        });
    }


    /// <summary>A one-bit corruption cannot produce an accepted incorrect difference in the tested vectors.</summary>
    [TestMethod]
    public void FlippingOneBitNeverYieldsAWrongSet()
    {
        Gen.Select(
            GenDifference,
            Gen.Int[0, 1_000_000],
            Gen.Int[0, 1],
            static (difference, position, field) => (difference, position, field)).Sample(input =>
        {
            ReconciliationEncoder left = Encoder([.. input.difference.Shared, .. input.difference.LeftOnly]);
            ReconciliationEncoder right = Encoder([.. input.difference.Shared, .. input.difference.RightOnly]);

            int d = input.difference.LeftOnly.Length + input.difference.RightOnly.Length;
            int cap = 100 + (20 * d);

            int corruptIndex = input.position % cap;
            int fieldWidth = input.field == 0 ? Contract.ItemWidth : Contract.ChecksumWidth;
            int corruptByte = (input.position / cap) % fieldWidth;
            int corruptBit = input.position % 8;

            ReconciliationDecoder decoder = new(Contract, ReconciliationTestLimits.MaxAbsorbedSymbols, BaseMemoryPool.Shared, ReconciliationCapacityHint.None);
            int absorbed = 0;
            while(!decoder.IsComplete && absorbed < cap)
            {
                ReconciliationSymbol symbol = left.ProduceNext().Combine(right.ProduceNext());
                if(absorbed == corruptIndex)
                {
                    symbol = Flip(symbol, input.field, corruptByte, corruptBit);
                }

                decoder.Absorb(symbol);
                absorbed++;
            }

            //Soundness: either it never completes, or it completes with exactly the true difference.
            if(decoder.IsComplete)
            {
                string[] expected = [.. HexSet([.. input.difference.LeftOnly, .. input.difference.RightOnly])];
                string[] decoded = [.. decoder.DecodedItems.Select(item => Convert.ToHexString(item.Span)).Order()];
                Assert.AreSequenceEqual(expected, decoded);
            }
        });
    }


    [TestMethod]
    public void WalkStartsAtZeroIncreasesAndIsPure()
    {
        Gen.Select(Gen.Int[1, 64], Gen.Int[0, int.MaxValue], static (width, seed) => (width, seed)).Sample(input =>
        {
            byte[] item = new byte[input.width];
            ulong fill = (ulong)input.seed;
            for(int i = 0; i < item.Length; i++)
            {
                fill = unchecked((fill * 6364136223846793005UL) + 1442695040888963407UL);
                item[i] = (byte)(fill >> 56);
            }

            ReconciliationWalkPosition start = ReconciliationIndexWalk.Start(item);
            Assert.AreEqual(0L, start.Index);

            long[] first = WalkIndices(item, 12);
            for(int i = 1; i < first.Length; i++)
            {
                Assert.IsGreaterThan(first[i - 1], first[i]);
            }

            //Restarting from the same bytes reproduces the identical sequence (pure function of item bytes).
            long[] second = WalkIndices(item, 12);
            Assert.AreSequenceEqual(first, second);
        });
    }


    private static long[] WalkIndices(byte[] item, int count)
    {
        long[] indices = new long[count];
        ReconciliationWalkPosition position = ReconciliationIndexWalk.Start(item);
        indices[0] = position.Index;
        for(int i = 1; i < count; i++)
        {
            position = ReconciliationIndexWalk.Next(position);
            indices[i] = position.Index;
        }

        return indices;
    }


    private static ReconciliationSymbol Flip(ReconciliationSymbol symbol, int field, int byteIndex, int bit)
    {
        byte[] sum = symbol.Sum.ToArray();
        byte[] checksum = symbol.Checksum.ToArray();
        if(field == 0)
        {
            sum[byteIndex] ^= (byte)(1 << bit);
        }
        else
        {
            checksum[byteIndex] ^= (byte)(1 << bit);
        }

        return new ReconciliationSymbol(sum, checksum);
    }


    /// <summary>Folds one item's contribution into the cells below a prefix length, through public members only.</summary>
    /// <param name="contract">The contract the cells are kept under.</param>
    /// <param name="prefix">The number of cells.</param>
    /// <param name="sums">The sum fields of the cells, one after another.</param>
    /// <param name="checksums">The checksum fields of the cells, one after another.</param>
    /// <param name="item">The item to add when the set lacks it and to remove when the set holds it.</param>
    private static void FoldByHand(ReconciliationContract contract, int prefix, Span<byte> sums, Span<byte> checksums, ReadOnlySpan<byte> item)
    {
        Span<byte> checksum = stackalloc byte[contract.ChecksumWidth];
        ReconciliationChecksum.Write(ReconciliationChecksum.Compute(contract.ChecksumKeyLow, contract.ChecksumKeyHigh, item), checksum);

        for(ReconciliationWalkPosition position = ReconciliationIndexWalk.Start(item); position.Index < prefix; position = ReconciliationIndexWalk.Next(position))
        {
            int index = (int)position.Index;
            ReconciliationXor.Fold(sums.Slice(index * contract.ItemWidth, contract.ItemWidth), item);
            ReconciliationXor.Fold(checksums.Slice(index * contract.ChecksumWidth, contract.ChecksumWidth), checksum);
        }
    }


    /// <summary>Asserts that every cell holds the fields of the symbol a fresh encoder has at its index.</summary>
    /// <param name="contract">The contract the cells are kept under.</param>
    /// <param name="prefix">The number of cells.</param>
    /// <param name="items">The set the encoder is over.</param>
    /// <param name="sums">The sum fields of the cells, one after another.</param>
    /// <param name="checksums">The checksum fields of the cells, one after another.</param>
    /// <param name="moment">When the cells are compared, for the message.</param>
    private static void AssertCellsAreTheSymbolsOf(ReconciliationContract contract, int prefix, byte[][] items, byte[] sums, byte[] checksums, string moment)
    {
        using ReconciliationEncoder encoder = Encoder(items, contract);
        for(int n = 0; n < prefix; n++)
        {
            _ = encoder.ProduceNext();
        }

        for(int n = 0; n < prefix; n++)
        {
            ReconciliationSymbol expected = encoder.SymbolAt(n);

            Assert.AreSequenceEqual(expected.Sum.ToArray(), sums.AsSpan(n * contract.ItemWidth, contract.ItemWidth).ToArray(), $"The sum of cell {n} is not the encoder's {moment}.");
            Assert.AreSequenceEqual(expected.Checksum.ToArray(), checksums.AsSpan(n * contract.ChecksumWidth, contract.ChecksumWidth).ToArray(), $"The checksum of cell {n} is not the encoder's {moment}.");
        }
    }


    /// <summary>Creates an encoder under the default contract seeded with the supplied items.</summary>
    private static ReconciliationEncoder Encoder(byte[][] items) => Encoder(items, Contract);


    /// <summary>Creates an encoder under the supplied contract seeded with the supplied items.</summary>
    private static ReconciliationEncoder Encoder(byte[][] items, ReconciliationContract contract)
    {
        ReconciliationEncoder encoder = new(contract, ReconciliationInjectivityEnforcement.None, BaseMemoryPool.Shared, ReconciliationCapacityHint.None);
        foreach(byte[] item in items)
        {
            encoder.Add(item);
        }

        return encoder;
    }


    /// <summary>Returns sorted hexadecimal representations of the supplied items.</summary>
    private static IEnumerable<string> HexSet(byte[][] items)
    {
        return items.Select(Convert.ToHexString).Order();
    }


    private static byte[] ItemOf(long seed) => BitConverter.GetBytes(seed);


    /// <summary>Generates a bucket of distinct deterministic items from the supplied base seed.</summary>
    private static Gen<byte[][]> GenBucket(long baseSeed)
    {
        return Gen.Int[0, 999].Array[0, 8].Select(offsets =>
        {
            long[] seeds = [.. offsets.Select(offset => baseSeed + offset).Distinct()];

            return seeds.Select(ItemOf).ToArray();
        });
    }
}
