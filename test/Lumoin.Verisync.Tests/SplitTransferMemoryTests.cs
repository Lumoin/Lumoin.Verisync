using Lumoin.Base;
using Lumoin.Verisync.Core;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// The storage a responder rents for a fetch that arrives in parts: it goes back to the pool as soon as the answer is
/// whole or this side refuses, and no ending of the session keeps it.
/// </summary>
[TestClass]
[DoNotParallelize]
internal sealed class SplitTransferMemoryTests
{
    /// <summary>The items the responder holds.</summary>
    private static ReadOnlyMemory<byte>[] Items { get; } = [.. Enumerable.Range(1, 3).Select(counter => ReconciliationSessionProbe.ItemOf(1, (byte)counter))];

    /// <summary>The test context supplying cancellation.</summary>
    public TestContext TestContext { get; set; } = null!;


    /// <summary>
    /// The rental is held from the first part of the fetch to the last part of the answer, and is back in the pool by the
    /// time the exchange is answered for, whether it lands or this side refuses in the middle of its answer.
    /// </summary>
    /// <param name="isRefusing">Whether the host refuses a drop between two parts of the answer.</param>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task TheKeptFetchIsReturnedBeforeTheAnswerThatEndsTheExchange(bool isRefusing)
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        List<(string Frame, long Kept)> rentals = [];
        using RentalAccountant accountant = new();
        using BaseMemoryPool pool = new();
        using(ReconciliationSessionProbe responder = CreateResponder(pool))
        {
            long baseline = accountant.NetActive;
            responder.DropsFault = isRefusing ? new ReconciliationRefusedException("The host is full.") : null;
            responder.Transport = (envelope, _) =>
            {
                string? frame = envelope switch
                {
                    { Continue: not null } => "continue",
                    { Elements: not null } => "elements",
                    { CompletionAnswer: not null } => "answer",
                    _ => null
                };
                if(frame is not null)
                {
                    rentals.Add((frame, accountant.NetActive - baseline));
                }

                return ValueTask.CompletedTask;
            };
            await responder.SubmitDoneAsync(cancellationToken).ConfigureAwait(false);
            await responder.SubmitFetchAsync(isLast: false, cancellationToken, Items[0]).ConfigureAwait(false);
            await responder.SubmitFetchAsync(isLast: true, cancellationToken, Items[1]).ConfigureAwait(false);
            await responder.SubmitDropAsync(cancellationToken).ConfigureAwait(false);
            if(!isRefusing)
            {
                await responder.SubmitContinueAsync(cancellationToken).ConfigureAwait(false);
                await responder.SubmitCompletionAsync(1, cancellationToken).ConfigureAwait(false);
            }

            responder.Session.Complete();
            await responder.RunAsync(cancellationToken).ConfigureAwait(false);
            Assert.AreEqual(baseline, accountant.NetActive);
        }

        (string, long)[] expected = isRefusing
            ? [("continue", 1), ("elements", 1), ("answer", 0)]
            : [("continue", 1), ("elements", 1), ("elements", 1), ("answer", 0)];
        Assert.AreSequenceEqual(expected, rentals);
        Assert.AreEqual(0L, accountant.NetActive);
    }


    /// <summary>A session that ends while it keeps a fetch returns it with the end of the run and everything else with its disposal, whatever ended it.</summary>
    /// <param name="ending">What ends the session.</param>
    [TestMethod]
    [DataRow("wind-down in the fetch")]
    [DataRow("wind-down in the answer")]
    [DataRow("peer fault")]
    [DataRow("host fault")]
    [DataRow("send fault")]
    public async Task ASessionThatEndsWithAKeptFetchLeavesNoRentals(string ending)
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        using RentalAccountant accountant = new();
        using BaseMemoryPool pool = new();
        using(ReconciliationSessionProbe responder = CreateResponder(pool))
        {
            long baseline = accountant.NetActive;
            long largest = 0;
            responder.Transport = (envelope, _) =>
            {
                largest = Math.Max(largest, accountant.NetActive - baseline);

                return ending == "send fault" && envelope.Elements is not null ? ValueTask.FromException(new IOException("The peer hung up.")) : ValueTask.CompletedTask;
            };
            if(ending == "host fault")
            {
                responder.EntriesReader = _ => throw new IOException("The store is unavailable.");
            }

            await responder.SubmitDoneAsync(cancellationToken).ConfigureAwait(false);
            await responder.SubmitFetchAsync(isLast: false, cancellationToken, Items[0]).ConfigureAwait(false);
            if(ending != "wind-down in the fetch")
            {
                await responder.SubmitFetchAsync(isLast: true, cancellationToken, Items[ending == "peer fault" ? 0 : 1]).ConfigureAwait(false);
            }

            responder.Session.Complete();
            Task run = responder.RunAsync(cancellationToken);
            await run.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

            Assert.AreEqual(!ending.StartsWith("wind-down", StringComparison.Ordinal), run.IsFaulted);
            Assert.AreEqual(baseline, accountant.NetActive, "The end of the run returns the fetch, before the session is disposed.");
            Assert.AreEqual(1L, largest, "The fetch must have been kept for this test to reach its case.");
        }

        Assert.AreEqual(0L, accountant.NetActive);
        Assert.IsGreaterThan(0L, accountant.Rented);
    }


    /// <summary>Creates a remove-aware responder that sends one entry in a part.</summary>
    /// <param name="pool">The pool it rents from.</param>
    private static ReconciliationSessionProbe CreateResponder(BaseMemoryPool pool)
    {
        return new ReconciliationSessionProbe(AntiEntropyRole.Responder, isRemoveAware: true, Items, [], 1, pool);
    }
}
