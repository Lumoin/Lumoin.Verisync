using Lumoin.Verisync.Core;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// The translation result carries its anchor and its kind, and refuses a value that says neither, through the
/// constructor and through a <c>with</c> expression alike.
/// </summary>
[TestClass]
internal sealed class AnchorTranslationTests
{
    /// <summary>The two defined kinds construct and answer whether they are exact.</summary>
    [TestMethod]
    public void TheDefinedKindsAnswerWhetherTheyAreExact()
    {
        var exact = new AnchorTranslation<string>("a", AnchorTranslationKind.Exact);
        AnchorTranslation<string> nearest = exact with { Kind = AnchorTranslationKind.Nearest };

        Assert.IsTrue(exact.IsExact);
        Assert.IsFalse(nearest.IsExact);
        Assert.AreNotEqual(exact, nearest);
        Assert.AreEqual("b", (exact with { Anchor = "b" }).Anchor);
    }


    /// <summary>The zero kind and a value outside the enumeration are refused on both construction paths.</summary>
    /// <param name="kind">The undefined kind.</param>
    [TestMethod]
    [DataRow(AnchorTranslationKind.None)]
    [DataRow((AnchorTranslationKind)3)]
    public void AnUndefinedKindIsRefusedByTheConstructorAndByWith(AnchorTranslationKind kind)
    {
        var valid = new AnchorTranslation<string>("a", AnchorTranslationKind.Exact);

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new AnchorTranslation<string>("a", kind));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => valid with { Kind = kind });
    }


    /// <summary>An absent anchor is refused on both construction paths.</summary>
    [TestMethod]
    public void AnAbsentAnchorIsRefusedByTheConstructorAndByWith()
    {
        var valid = new AnchorTranslation<string>("a", AnchorTranslationKind.Exact);

        Assert.ThrowsExactly<ArgumentNullException>(() => new AnchorTranslation<string>(null!, AnchorTranslationKind.Exact));
        Assert.ThrowsExactly<ArgumentNullException>(() => valid with { Anchor = null! });
    }
}
