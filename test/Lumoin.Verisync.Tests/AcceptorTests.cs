using Lumoin.Verisync.Core;
using System.Buffers;
using System.Diagnostics.CodeAnalysis;

namespace Lumoin.Verisync.Tests;

[TestClass]
internal sealed class AcceptorTests
{
    private static ReplicaId R1 { get; } = Replica(1);


    [TestMethod]
    public void InitialHasNoPromiseOrValue()
    {
        Assert.IsNull(Acceptor<string>.Initial.Promise);
        Assert.IsNull(Acceptor<string>.Initial.AcceptedBallot);
    }


    [TestMethod]
    public void PrepareHigherBallotPromises()
    {
        (Acceptor<string> acceptor, PrepareResponse<string> response) = Acceptor<string>.Initial.Prepare(new Ballot(1, R1));

        Assert.IsTrue(response.Promised);
        Assert.IsNull(response.AcceptedBallot);
        Assert.AreEqual(new Ballot(1, R1), acceptor.Promise);
    }


    [TestMethod]
    public void PrepareLowerBallotIsRejected()
    {
        (Acceptor<string> promised, _) = Acceptor<string>.Initial.Prepare(new Ballot(2, R1));

        (Acceptor<string> after, PrepareResponse<string> response) = promised.Prepare(new Ballot(1, R1));

        Assert.IsFalse(response.Promised);
        Assert.AreEqual(new Ballot(2, R1), after.Promise);
    }


    [TestMethod]
    public void AcceptStoresBallotAndValue()
    {
        (Acceptor<string> promised, _) = Acceptor<string>.Initial.Prepare(new Ballot(1, R1));

        (Acceptor<string> accepted, bool ok) = promised.Accept(new Ballot(1, R1), "x");

        Assert.IsTrue(ok);
        Assert.AreEqual(new Ballot(1, R1), accepted.AcceptedBallot);
        Assert.AreEqual("x", accepted.AcceptedValue);
    }


    [TestMethod]
    public void AcceptBelowPromiseIsRejected()
    {
        (Acceptor<string> promised, _) = Acceptor<string>.Initial.Prepare(new Ballot(2, R1));

        (Acceptor<string> after, bool ok) = promised.Accept(new Ballot(1, R1), "x");

        Assert.IsFalse(ok);
        Assert.IsNull(after.AcceptedValue);
    }


    [TestMethod]
    public void PrepareReturnsPreviouslyAcceptedValue()
    {
        (Acceptor<string> promised, _) = Acceptor<string>.Initial.Prepare(new Ballot(1, R1));
        (Acceptor<string> accepted, _) = promised.Accept(new Ballot(1, R1), "x");

        (_, PrepareResponse<string> response) = accepted.Prepare(new Ballot(2, R1));

        Assert.IsTrue(response.Promised);
        Assert.AreEqual(new Ballot(1, R1), response.AcceptedBallot);
        Assert.AreEqual("x", response.AcceptedValue);
    }


    /// <summary>Pins that <see cref="Acceptor{TValue}.Prepare"/> rejects a ballot equal to the currently promised ballot: only a strictly higher ballot may promise.</summary>
    [TestMethod]
    public void PrepareEqualBallotIsRejected()
    {
        (Acceptor<string> promised, _) = Acceptor<string>.Initial.Prepare(new Ballot(2, R1));

        (Acceptor<string> after, PrepareResponse<string> response) = promised.Prepare(new Ballot(2, R1));

        Assert.IsFalse(response.Promised);
        Assert.AreEqual(new Ballot(2, R1), after.Promise);
    }


    /// <summary>A second value at the accepted ballot is refused, and a retransmission of the accepted pair succeeds.</summary>
    [TestMethod]
    public void AcceptOfADifferentValueAtTheAcceptedBallotIsRejected()
    {
        (Acceptor<string> accepted, _) = Acceptor<string>.Initial.Accept(new Ballot(1, R1), "x");

        (Acceptor<string> afterOther, bool otherAccepted) = accepted.Accept(new Ballot(1, R1), "y");

        Assert.IsFalse(otherAccepted);
        Assert.AreEqual("x", afterOther.AcceptedValue);

        (Acceptor<string> afterRetry, bool retryAccepted) = accepted.Accept(new Ballot(1, R1), "x");

        Assert.IsTrue(retryAccepted);
        Assert.AreEqual("x", afterRetry.AcceptedValue);
        Assert.AreEqual(new Ballot(1, R1), afterRetry.AcceptedBallot);
    }


    /// <summary>
    /// The accepted pair is confirmed under a later promise and changes nothing, while a pair the acceptor never
    /// took is refused there.
    /// </summary>
    [TestMethod]
    public void ARetryOfTheAcceptedPairSucceedsUnderALaterPromise()
    {
        (Acceptor<string> accepted, _) = Acceptor<string>.Initial.Accept(new Ballot(2, R1), "x");
        (Acceptor<string> promised, _) = accepted.Prepare(new Ballot(3, R1));

        (Acceptor<string> afterRetry, bool retryAccepted) = promised.Accept(new Ballot(2, R1), "x");

        Assert.IsTrue(retryAccepted);
        Assert.AreSame(promised, afterRetry);
        Assert.AreEqual(new Ballot(3, R1), afterRetry.Promise);

        (Acceptor<string> afterOther, bool otherAccepted) = promised.Accept(new Ballot(2, R1), "y");

        Assert.IsFalse(otherAccepted);
        Assert.AreSame(promised, afterOther);
    }


    /// <summary>The zero ballot is refused by an acceptor that has promised nothing, and round one is promised.</summary>
    [TestMethod]
    public void PrepareOfTheZeroBallotIsRejected()
    {
        (Acceptor<string> after, PrepareResponse<string> refused) = Acceptor<string>.Initial.Prepare(default);

        Assert.IsFalse(refused.Promised);
        Assert.AreSame(Acceptor<string>.Initial, after);

        (_, PrepareResponse<string> promised) = Acceptor<string>.Initial.Prepare(new Ballot(1, default));

        Assert.IsTrue(promised.Promised);
    }


    /// <summary>The zero ballot is refused by an acceptor that has promised nothing, and round one is accepted.</summary>
    [TestMethod]
    public void AcceptOfTheZeroBallotIsRejected()
    {
        (Acceptor<string> after, bool refused) = Acceptor<string>.Initial.Accept(default, "x");

        Assert.IsFalse(refused);
        Assert.AreSame(Acceptor<string>.Initial, after);

        (_, bool accepted) = Acceptor<string>.Initial.Accept(new Ballot(1, default), "x");

        Assert.IsTrue(accepted);
    }


    private static ReplicaId Replica(byte id)
    {
        Span<byte> buffer = stackalloc byte[ReplicaId.Size];
        buffer[0] = id;

        return ReplicaId.FromSpan(buffer);
    }
}
