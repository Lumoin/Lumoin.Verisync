using Lumoin.Verisync.Core;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// Focused coverage of <see cref="OffsetAnchor"/> equality against a null other anchor.
/// </summary>
[TestClass]
internal sealed class OffsetAnchorTests
{
    /// <summary>Pins that equality against a null other anchor reports false.</summary>
    [TestMethod]
    public void EqualsReturnsFalseAgainstANullOtherAnchor()
    {
        OffsetAnchor anchor = OffsetAnchor.Head;

        Assert.IsFalse(anchor.Equals(NullOfT()));
    }


    /// <summary>An offset address deconstructs into the anchor and the base generation it carries.</summary>
    [TestMethod]
    public void AnOffsetAddressDeconstructsIntoItsAnchorAndGeneration()
    {
        OffsetAnchor carried = OffsetAnchor.AtBase(2);

        (OffsetAnchor anchor, int generation) = new OffsetAddress(carried, 3);

        Assert.AreSame(carried, anchor);
        Assert.AreEqual(3, generation);
    }


    /// <summary>A typed null anchor, so the Equals overload under test is the IEquatable one.</summary>
    private static OffsetAnchor? NullOfT() => null;
}
