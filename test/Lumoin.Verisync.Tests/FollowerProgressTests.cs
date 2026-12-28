using Lumoin.Verisync.Core;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// The leader-side replication position's unit suite.
/// </summary>
[TestClass]
internal sealed class FollowerProgressTests
{
    /// <summary>
    /// A NextIndex below LogIndex.First is refused on construction, because the empty prefix is a position every
    /// log matches rather than one a leader can send from.
    /// </summary>
    [TestMethod]
    public void ANextIndexBelowFirstIsRefusedOnConstruction()
    {
        ArgumentOutOfRangeException thrown = Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => _ = new FollowerProgress(LogIndex.BeforeFirst, LogIndex.BeforeFirst));

        Assert.AreEqual("NextIndex", thrown.ParamName);
    }


    /// <summary>
    /// The retreat stops at LogIndex.First: the empty prefix below it is a position every log matches, not a
    /// send-from point, so retreating from the first index holds there rather than stepping below it.
    /// </summary>
    [TestMethod]
    public void RetreatingFromTheFirstIndexFloorsThereRatherThanSteppingBelowIt()
    {
        FollowerProgress progress = new(LogIndex.First, LogIndex.BeforeFirst);

        FollowerProgress retreated = progress.Retreated();

        Assert.AreEqual(LogIndex.First, retreated.NextIndex);
    }


    /// <summary>
    /// The divergence mark keeps both positions, survives a retreat, takes part in equality, and is cleared by a
    /// confirmation.
    /// </summary>
    [TestMethod]
    public void TheDivergenceMarkSurvivesARetreatAndEndsAtAConfirmation()
    {
        FollowerProgress progress = new(new LogIndex(3), LogIndex.First);

        FollowerProgress diverged = progress.Diverged();

        Assert.IsTrue(diverged.HasDiverged);
        Assert.AreEqual(progress.NextIndex, diverged.NextIndex);
        Assert.AreEqual(progress.MatchIndex, diverged.MatchIndex);
        Assert.AreNotEqual(progress, diverged);
        Assert.IsTrue(diverged.Retreated().HasDiverged);
        Assert.IsFalse(diverged.Confirmed(new LogIndex(3)).HasDiverged);
    }
}
