using Lumoin.Verisync.Core;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// The constructors of <see cref="LoopEndedException"/>, each of which keeps the inner exception and the failure of the
/// status the same.
/// </summary>
[TestClass]
internal sealed class LoopEndedExceptionTests
{
    /// <summary>An exception that names no loop carries a status with no failure.</summary>
    [TestMethod]
    public void AnExceptionThatNamesNoLoopReadsNotStarted()
    {
        AssertNamesNoLoop(new LoopEndedException());
        AssertNamesNoLoop(new LoopEndedException("The loop ended."));
        AssertNamesNoLoop(new LoopEndedException("The loop ended.", (Exception?)null));

        Assert.AreEqual("The loop ended.", new LoopEndedException("The loop ended.").Message);
    }


    /// <summary>An inner exception is the failure of the status too.</summary>
    [TestMethod]
    public void AnInnerExceptionIsTheFailureOfTheStatus()
    {
        IOException failure = new("The durable store is unavailable.");
        LoopEndedException ended = new("The loop ended.", failure);

        Assert.AreEqual("The loop ended.", ended.Message);
        Assert.AreSame(failure, ended.InnerException);
        Assert.AreEqual(LoopState.Faulted, ended.Status.State);
        Assert.AreSame(failure, ended.Status.Failure);
    }


    /// <summary>A given status is carried as it is, and its failure is the inner exception.</summary>
    [TestMethod]
    public void AGivenStatusIsCarriedWithItsFailureAsTheInnerException()
    {
        IOException failure = new("The durable store is unavailable.");
        LoopStatus status = new LoopEndedException("The source of a status.", failure).Status;

        LoopEndedException ended = new(status, "The loop ended.");

        Assert.AreEqual("The loop ended.", ended.Message);
        Assert.AreSame(status, ended.Status);
        Assert.AreSame(failure, ended.InnerException);
    }


    /// <summary>A missing status is refused by the name of its parameter.</summary>
    [TestMethod]
    public void AMissingStatusIsRefused()
    {
        ArgumentNullException refused = Assert.ThrowsExactly<ArgumentNullException>(() => _ = new LoopEndedException((LoopStatus)null!, "The loop ended."));

        Assert.AreEqual("status", refused.ParamName);
    }


    /// <summary>Asserts that an exception carries neither a loop's end nor a failure.</summary>
    /// <param name="exception">The exception.</param>
    private static void AssertNamesNoLoop(LoopEndedException exception)
    {
        Assert.AreEqual(LoopState.NotStarted, exception.Status.State);
        Assert.IsNull(exception.Status.Failure);
        Assert.IsNull(exception.InnerException);
    }
}
