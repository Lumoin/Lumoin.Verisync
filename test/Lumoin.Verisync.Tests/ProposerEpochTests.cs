using Lumoin.Verisync.Core;
using System.Buffers.Binary;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// Coverage for <see cref="ProposerEpoch"/>, which tells one register instance of a replica from every other:
/// its order, its default, and a generation that never yields the first epoch.
/// </summary>
[TestClass]
internal sealed class ProposerEpochTests
{
    /// <summary>
    /// The default value is the first epoch and stays a legal one, and no value of the range is refused by the
    /// constructor or by a <c>with</c> expression.
    /// </summary>
    [TestMethod]
    public void TheDefaultIsTheFirstEpochAndEveryValueIsLegal()
    {
        ProposerEpoch epoch = default;

        Assert.AreEqual(ProposerEpoch.First, epoch);
        Assert.AreEqual(0UL, ProposerEpoch.First.Value);
        Assert.AreEqual(ulong.MaxValue, new ProposerEpoch(ulong.MaxValue).Value);
        Assert.AreEqual(ulong.MaxValue, (epoch with { Value = ulong.MaxValue }).Value);
        Assert.AreEqual(ProposerEpoch.First, new ProposerEpoch(5UL) with { Value = 0UL });
    }


    [TestMethod]
    public void EpochsOrderByNumberAcrossTheWholeRange()
    {
        ProposerEpoch lower = new(1UL);

        //The number is unsigned, and this one is negative when read as signed.
        ProposerEpoch upper = new(ulong.MaxValue);

        Assert.IsLessThan(0, lower.CompareTo(upper));
        Assert.IsGreaterThan(0, upper.CompareTo(lower));
        Assert.IsTrue(lower < upper);
        Assert.IsTrue(lower <= upper);
        Assert.IsFalse(lower > upper);
        Assert.IsFalse(lower >= upper);
        Assert.IsTrue(upper > lower);
        Assert.IsTrue(upper >= lower);
        Assert.IsFalse(upper < lower);
        Assert.IsFalse(upper <= lower);
    }


    [TestMethod]
    public void EqualEpochsSatisfyEveryOperatorAtTheComparisonBoundary()
    {
        ProposerEpoch first = new(3UL);
        ProposerEpoch second = new(3UL);

        Assert.AreEqual(0, first.CompareTo(second));
        Assert.IsFalse(first < second);
        Assert.IsTrue(first <= second);
        Assert.IsFalse(first > second);
        Assert.IsTrue(first >= second);
    }


    /// <summary>A null entropy source is refused with an argument-null exception naming the parameter.</summary>
    [TestMethod]
    public void GenerateRefusesANullEntropySource()
    {
        ArgumentNullException refused = Assert.ThrowsExactly<ArgumentNullException>(() => ProposerEpoch.Generate(null!));

        Assert.AreEqual("fillEntropy", refused.ParamName);
    }


    /// <summary>
    /// An entropy source that answers with zeros is asked again, so a minted epoch is never the first one, and
    /// what it answers with next is the epoch.
    /// </summary>
    [TestMethod]
    public void GenerateAsksAgainWhenTheEntropyNamesTheFirstEpoch()
    {
        int calls = 0;
        int handed = 0;
        void ZerosFirst(Span<byte> destination)
        {
            calls++;
            handed = destination.Length;
            BinaryPrimitives.WriteUInt64LittleEndian(destination, calls <= 2 ? 0UL : 0x0102030405060708UL);
        }

        ProposerEpoch epoch = ProposerEpoch.Generate(ZerosFirst);

        Assert.AreEqual(3, calls);
        Assert.AreEqual(sizeof(ulong), handed);
        Assert.AreNotEqual(ProposerEpoch.First, epoch);
        Assert.AreEqual(new ProposerEpoch(0x0102030405060708UL), epoch);
    }


    /// <summary>
    /// The parameterless overload draws from the platform generator, so two epochs minted in a row differ and
    /// neither is the first one.
    /// </summary>
    [TestMethod]
    public void GenerateWithThePlatformGeneratorMintsDistinctEpochs()
    {
        ProposerEpoch first = ProposerEpoch.Generate();
        ProposerEpoch second = ProposerEpoch.Generate();

        Assert.AreNotEqual(first, second);
        Assert.AreNotEqual(ProposerEpoch.First, first);
        Assert.AreNotEqual(ProposerEpoch.First, second);
    }
}
