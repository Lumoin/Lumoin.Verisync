using Lumoin.Base;
using Lumoin.Verisync.Core;
using System.Buffers;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// A session disposed while its run is live releases nothing under the run, and the run releases everything once when it
/// ends. A session disposed before any run never runs.
/// </summary>
[TestClass]
internal sealed class AntiEntropySessionDisposalTests
{
    /// <summary>The test context supplying cancellation.</summary>
    public TestContext TestContext { get; set; } = null!;


    /// <summary>
    /// A run parked in its send keeps every rental across the disposal, goes on with them when the send returns or
    /// faults, and has returned them all when it has ended.
    /// </summary>
    /// <param name="parkedAt">The frame whose send the run is parked in.</param>
    /// <param name="rentedByRun">The rentals the run has added to those of the construction by then.</param>
    /// <param name="isFaulting">Whether the parked send faults.</param>
    /// <param name="expected">The state the session ends in.</param>
    [TestMethod]
    [DataRow("done", 2, false, AntiEntropySessionState.Incomplete)]
    [DataRow("done", 2, true, AntiEntropySessionState.Reconciling)]
    [DataRow("symbols", 0, false, AntiEntropySessionState.Interrupted)]
    [DataRow("symbols", 0, true, AntiEntropySessionState.Reconciling)]
    [DataRow("answer", 1, false, AntiEntropySessionState.Incomplete)]
    [DataRow("answer", 1, true, AntiEntropySessionState.Resolving)]
    public async Task ADisposalUnderAParkedRunLeavesTheRentalsToItsEnd(string parkedAt, int rentedByRun, bool isFaulting, AntiEntropySessionState expected)
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        using BaseMemoryPool inner = new();
        using CountingMemoryPool pool = new(inner);
        using ReconciliationSessionProbe probe = parkedAt == "done" ? CreateInitiator(pool) : CreateResponder(pool);
        int constructed = pool.Outstanding;
        ParkedSend parked = new(probe, envelope => parkedAt switch
        {
            "done" => envelope.Done is not null,
            "symbols" => envelope.Symbols is not null,
            _ => envelope.Elements is not null
        });
        if(parkedAt == "done")
        {
            await probe.SubmitDecodeAsync([ReconciliationSessionProbe.SharedItem, ReconciliationSessionProbe.ResponderItem], cancellationToken).ConfigureAwait(false);
        }
        else if(parkedAt == "symbols")
        {
            await probe.SubmitOpeningAsync(cancellationToken).ConfigureAwait(false);
            await probe.Session.TriggerBatchAsync(ReconciliationSessionProbe.BatchSize, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await probe.SubmitDoneAsync(cancellationToken).ConfigureAwait(false);
            await probe.SubmitFetchAsync(ReconciliationSessionProbe.ResponderItem, cancellationToken).ConfigureAwait(false);
        }

        Task run = probe.RunAsync(cancellationToken);
        await RunEnds.SignalledAsync(parked.Reached, run, cancellationToken).ConfigureAwait(false);
        int held = pool.Outstanding;
        Assert.AreEqual(constructed + rentedByRun, held, "The run has to hold its own rentals where it is parked.");

        RunEnds.Dispose(probe.Session, cancellationToken);

        Assert.AreEqual(held, pool.Outstanding, "A disposal under a live run must not release anything.");
        Assert.IsFalse(run.IsCompleted);

        IOException fault = new("The connection is gone.");
        parked.Release(isFaulting ? fault : null);
        await run.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        Assert.AreEqual(isFaulting ? TaskStatus.Faulted : TaskStatus.RanToCompletion, run.Status);
        Assert.AreSame(isFaulting ? fault : null, run.Exception?.InnerException);
        Assert.AreEqual(expected, probe.Session.State);
        Assert.AreEqual(0, pool.Outstanding, "The ended run has to return every rental.");
        Assert.AreEqual(0, pool.RepeatedReleases);
    }


    /// <summary>A run with nothing left to handle ends by itself on the disposal and has returned every rental then.</summary>
    /// <param name="role">The session's role.</param>
    /// <param name="rentedByRun">The rentals the run has added to those of the construction before the disposal.</param>
    /// <param name="expected">The state the session ends in.</param>
    [TestMethod]
    [DataRow(AntiEntropyRole.Initiator, 1, AntiEntropySessionState.Interrupted)]
    [DataRow(AntiEntropyRole.Responder, 1, AntiEntropySessionState.Incomplete)]
    public async Task ADisposalEndsARunThatWaitsOnItsQueue(AntiEntropyRole role, int rentedByRun, AntiEntropySessionState expected)
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        using BaseMemoryPool inner = new();
        using CountingMemoryPool pool = new(inner);
        using ReconciliationSessionProbe probe = role == AntiEntropyRole.Initiator ? CreateInitiator(pool) : CreateResponder(pool);
        int constructed = pool.Outstanding;
        ReconciliationEnvelope<string> last;
        if(role == AntiEntropyRole.Initiator)
        {
            //A sum whose checksum does not match reveals no item, so the initiator goes on waiting for symbols.
            await probe.SubmitOpeningAsync(cancellationToken).ConfigureAwait(false);
            last = ReconciliationEnvelope<string>.ForSymbols(new ReconciliationSymbolBatch(0, [new ReconciliationSymbol(ReconciliationSessionProbe.ResponderItem, new byte[8])]));
        }
        else
        {
            //The answer takes two parts of one entry, so the responder keeps the fetch and waits for a continue frame.
            await probe.SubmitDoneAsync(cancellationToken).ConfigureAwait(false);
            last = ReconciliationEnvelope<string>.ForFetch(new ReconciliationFetch([ReconciliationSessionProbe.SharedItem, ReconciliationSessionProbe.ResponderItem], isLast: true));
        }

        Task handled = probe.Session.SubmitAndWaitAsync(last, cancellationToken).AsTask();
        Task run = probe.RunAsync(cancellationToken);
        await RunEnds.SignalledAsync(handled, run, cancellationToken).ConfigureAwait(false);
        Assert.AreEqual(constructed + rentedByRun, pool.Outstanding, "The run has to hold its own rental while it waits.");

        RunEnds.Dispose(probe.Session, cancellationToken);
        await run.ConfigureAwait(false);

        Assert.AreEqual(expected, probe.Session.State);
        Assert.AreEqual(0, pool.Outstanding);
        Assert.AreEqual(0, pool.RepeatedReleases);
    }


    /// <summary>Repeated disposals, under the run and after it, neither throw nor release anything a second time.</summary>
    [TestMethod]
    public async Task RepeatedDisposalsReleaseEveryRentalOnce()
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        using BaseMemoryPool inner = new();
        using CountingMemoryPool pool = new(inner);
        using ReconciliationSessionProbe initiator = CreateInitiator(pool);
        ParkedSend parked = new(initiator, envelope => envelope.Done is not null);
        await initiator.SubmitDecodeAsync(cancellationToken).ConfigureAwait(false);
        Task run = initiator.RunAsync(cancellationToken);
        await RunEnds.SignalledAsync(parked.Reached, run, cancellationToken).ConfigureAwait(false);
        int held = pool.Outstanding;

        RunEnds.Dispose(initiator.Session, cancellationToken);
        initiator.Session.Dispose();
        Assert.AreEqual(held, pool.Outstanding);

        parked.Release(fault: null);
        await run.ConfigureAwait(false);
        Assert.AreEqual(AntiEntropySessionState.Unanswered, initiator.Session.State);
        Assert.AreEqual(0, pool.Outstanding);

        initiator.Session.Dispose();

        Assert.AreEqual(0, pool.Outstanding);
        Assert.AreEqual(0, pool.RepeatedReleases);
    }


    /// <summary>The decoded items of an initiator are refused from the moment of the disposal, while its run still uses them.</summary>
    [TestMethod]
    public async Task TheDecodedItemsAreRefusedOnceTheSessionIsDisposedUnderItsRun()
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        using BaseMemoryPool inner = new();
        using CountingMemoryPool pool = new(inner);
        using ReconciliationSessionProbe initiator = CreateInitiator(pool);
        ParkedSend parked = new(initiator, envelope => envelope.Done is not null);
        await initiator.SubmitDecodeAsync([ReconciliationSessionProbe.SharedItem, ReconciliationSessionProbe.ResponderItem], cancellationToken).ConfigureAwait(false);
        Task run = initiator.RunAsync(cancellationToken);
        await RunEnds.SignalledAsync(parked.Reached, run, cancellationToken).ConfigureAwait(false);
        Assert.HasCount(1, initiator.Session.DecodedItems);

        RunEnds.Dispose(initiator.Session, cancellationToken);

        _ = Assert.ThrowsExactly<ObjectDisposedException>(() => _ = initiator.Session.DecodedItems);
        Assert.IsFalse(run.IsCompleted);

        parked.Release(fault: null);
        await run.ConfigureAwait(false);

        //The run fetches the item it decoded, so the refusal reached the host alone.
        ReconciliationFetch fetch = Assert.ContainsSingle(initiator.Sent.Select(envelope => envelope.Fetch).OfType<ReconciliationFetch>());
        Assert.AreSequenceEqual(ReconciliationSessionProbe.ResponderItem.ToArray(), Assert.ContainsSingle(fetch.Items).ToArray());
        Assert.AreEqual(AntiEntropySessionState.Incomplete, initiator.Session.State);
    }


    /// <summary>
    /// A release that fails at the run's end propagates from the run, beside and after the failure that ended the run
    /// when there is one, and every other rental is returned.
    /// </summary>
    /// <param name="isFaulting">Whether the parked send faults and ends the run.</param>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AFailedReleaseAtTheRunsEndPropagatesFromTheRun(bool isFaulting)
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        using BaseMemoryPool inner = new();
        using ThrowingOwnerMemoryPool pool = new(inner, throwingRent: 1);
        using ReconciliationSessionProbe initiator = CreateInitiator(pool);
        ParkedSend parked = new(initiator, envelope => envelope.Done is not null);
        await initiator.SubmitDecodeAsync(cancellationToken).ConfigureAwait(false);
        Task run = initiator.RunAsync(cancellationToken);
        await RunEnds.SignalledAsync(parked.Reached, run, cancellationToken).ConfigureAwait(false);

        RunEnds.Dispose(initiator.Session, cancellationToken);
        Assert.AreEqual(0, pool.FaultedReleases);

        IOException fault = new("The connection is gone.");
        parked.Release(isFaulting ? fault : null);
        await run.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        Exception? thrown = run.Exception?.InnerException;
        if(isFaulting)
        {
            AggregateException both = Assert.IsExactInstanceOfType<AggregateException>(thrown);
            Assert.HasCount(2, both.InnerExceptions);
            Assert.AreSame(fault, both.InnerExceptions[0]);
            thrown = both.InnerExceptions[1];
        }

        InvalidOperationException release = Assert.IsExactInstanceOfType<InvalidOperationException>(thrown);
        Assert.AreEqual("The rental cannot be released.", release.Message);
        Assert.AreEqual(1, pool.FaultedReleases);
        Assert.AreEqual(pool.Rented - 1, pool.Returned);
    }


    /// <summary>A release of the kept fetch that fails at the end of a run that needed no disposal propagates from the run.</summary>
    [TestMethod]
    public async Task AFailedReleaseOfTheKeptFetchPropagatesFromTheRun()
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        using BaseMemoryPool inner = new();
        using RefusingReleaseMemoryPool pool = new(inner);
        using ReconciliationSessionProbe responder = CreateResponder(pool);
        responder.Transport = (envelope, _) =>
        {
            pool.IsRefusing = envelope.Continue is not null;

            return ValueTask.CompletedTask;
        };
        await responder.SubmitDoneAsync(cancellationToken).ConfigureAwait(false);
        await responder.SubmitFetchAsync(isLast: false, cancellationToken, ReconciliationSessionProbe.SharedItem).ConfigureAwait(false);
        responder.Session.Complete();

        Task run = responder.RunAsync(cancellationToken);
        await run.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        //The pool stops refusing before anything is asserted, so the disposal that follows cannot replace a failed assertion.
        pool.IsRefusing = false;

        Assert.AreSame(Assert.ContainsSingle(pool.Faults), run.Exception?.InnerException);
    }


    /// <summary>When the kept fetch and the components both fail to release at a run's end, the run reports the fetch's failure, which came first.</summary>
    [TestMethod]
    public async Task ARunsEndReportsTheFirstReleaseThatFailed()
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        using BaseMemoryPool inner = new();
        using RefusingReleaseMemoryPool pool = new(inner);
        using ReconciliationSessionProbe responder = CreateResponder(pool);
        int rentedByConstruction = pool.Rented;
        ParkedSend parked = new(responder, envelope => envelope.Continue is not null);
        await responder.SubmitDoneAsync(cancellationToken).ConfigureAwait(false);
        await responder.SubmitFetchAsync(isLast: false, cancellationToken, ReconciliationSessionProbe.SharedItem).ConfigureAwait(false);
        Task run = responder.RunAsync(cancellationToken);
        await RunEnds.SignalledAsync(parked.Reached, run, cancellationToken).ConfigureAwait(false);
        RunEnds.Dispose(responder.Session, cancellationToken);
        pool.IsRefusing = true;

        parked.Release(fault: null);
        await run.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        //The pool stops refusing before anything is asserted, so the disposal that follows cannot replace a failed assertion.
        pool.IsRefusing = false;

        //The components rent at construction and the run rents the kept fetch after it.
        Assert.Contains(rental => rental > rentedByConstruction, pool.FaultedRentals, "The release of the kept fetch has to fail for this test to reach its case.");
        Assert.Contains(rental => rental <= rentedByConstruction, pool.FaultedRentals, "A release of the components has to fail for this test to reach its case.");
        Assert.AreSame(pool.Faults[0], run.Exception?.InnerException);
    }


    /// <summary>A disposal whose encoder and decoder both fail to release reports the failure that came first.</summary>
    [TestMethod]
    public void ADisposalReportsTheFirstReleaseThatFailed()
    {
        using BaseMemoryPool inner = new();
        using RefusingReleaseMemoryPool pool = new(inner);
        using ReconciliationSessionProbe initiator = CreateInitiator(pool);
        pool.IsRefusing = true;

        Exception? thrown = null;
        try
        {
            initiator.Session.Dispose();
        }
        catch(InvalidOperationException release)
        {
            thrown = release;
        }

        //The pool stops refusing before anything is asserted, so the disposal that follows cannot replace a failed assertion.
        pool.IsRefusing = false;

        //The encoder rents first and the decoder rents last.
        Assert.Contains(1, pool.FaultedRentals, "A release of the encoder has to fail for this test to reach its case.");
        Assert.Contains(pool.Rented, pool.FaultedRentals, "A release of the decoder has to fail for this test to reach its case.");
        Assert.AreSame(pool.Faults[0], thrown);
    }

    /// <summary>
    /// A disposal beside the end of a run that needs no disposal to end releases every rental once, whichever of the two
    /// comes first and also when each sees the other.
    /// </summary>
    [TestMethod]
    public async Task ADisposalBesideTheRunsEndReleasesEveryRentalOnce()
    {
        const int Rounds = 4000;
        const int MostSteps = 400;

        using BaseMemoryPool inner = new();
        using CountingMemoryPool pool = new(inner);
        for(int round = 0; round < Rounds; round++)
        {
            await DisposeBesideTheRunsEndAsync(pool, round % MostSteps, TestContext.CancellationToken).ConfigureAwait(false);
        }
    }


    /// <summary>
    /// Lets a run take its last steps to a converged end while another thread disposes the session. The number of steps
    /// moves the disposal over those of the run, and no outcome depends on the order the two get.
    /// </summary>
    /// <param name="pool">The pool the session rents from, with nothing outstanding.</param>
    /// <param name="steps">The most reads of the session's state before the disposal, which comes sooner once the run has converged.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    private static async Task DisposeBesideTheRunsEndAsync(CountingMemoryPool pool, int steps, CancellationToken cancellationToken)
    {
        using ReconciliationSessionProbe initiator = CreateInitiator(pool);
        ParkedSend parked = new(initiator, envelope => envelope.Completion is not null);
        await initiator.SubmitDecodeAsync(cancellationToken).ConfigureAwait(false);
        await initiator.SubmitAnswerAsync(ReconciliationCompletionAnswer.Landed, cancellationToken).ConfigureAwait(false);
        Task run = initiator.RunAsync(cancellationToken);
        await RunEnds.SignalledAsync(parked.Reached, run, cancellationToken).ConfigureAwait(false);

        AntiEntropySession<string> session = initiator.Session;
        Task disposal = Task.Run(() =>
        {
            for(int step = 0; step < steps && session.State != AntiEntropySessionState.Completed; step++)
            {
            }

            session.Dispose();
        }, cancellationToken);
        parked.Release(fault: null);
        await disposal.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await run.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        //A second release makes the side that attempts it throw, so the count speaks before the outcomes do.
        Assert.AreEqual(0, pool.RepeatedReleases, "Both sides released the session's rentals.");
        Assert.AreEqual(0, pool.Outstanding, "Neither side released the session's rentals.");
        Assert.AreEqual(TaskStatus.RanToCompletion, disposal.Status);
        Assert.AreEqual(TaskStatus.RanToCompletion, run.Status);
        Assert.AreEqual(AntiEntropySessionState.Completed, session.State);
    }

    /// <summary>
    /// A session disposed before any run refuses every later run without sending anything or calling a delegate, and
    /// holds no rental.
    /// </summary>
    /// <param name="role">The session's role.</param>
    [TestMethod]
    [DataRow(AntiEntropyRole.Initiator)]
    [DataRow(AntiEntropyRole.Responder)]
    public async Task ASessionDisposedBeforeAnyRunRefusesToRun(AntiEntropyRole role)
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        using BaseMemoryPool inner = new();
        using CountingMemoryPool pool = new(inner);
        using ReconciliationSessionProbe probe = role == AntiEntropyRole.Initiator ? CreateInitiator(pool) : CreateResponder(pool);
        await probe.SubmitOpeningAsync(cancellationToken).ConfigureAwait(false);
        RunEnds.Dispose(probe.Session, cancellationToken);
        Assert.AreEqual(0, pool.Outstanding);

        //The refusal itself must not turn the session into one that was run.
        for(int attempt = 0; attempt < 2; attempt++)
        {
            _ = await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() => probe.RunAsync(cancellationToken)).ConfigureAwait(false);
        }

        Assert.IsEmpty(probe.Sent);
        Assert.IsEmpty(probe.Reads);
        Assert.IsEmpty(probe.Calls);
        Assert.AreEqual(0, pool.Outstanding);
        Assert.AreEqual(0, pool.RepeatedReleases);
    }


    /// <summary>
    /// A disposal beside the first run either refuses the run whole or lets it end ordinarily, and every rental is
    /// released once in both cases.
    /// </summary>
    [TestMethod]
    public async Task ADisposalBesideTheRunsStartRefusesTheRunOrLetsItEnd()
    {
        const int Rounds = 2000;
        const int MostSteps = 400;

        using BaseMemoryPool inner = new();
        using CountingMemoryPool pool = new(inner);
        int refused = 0;
        for(int round = 0; round < Rounds; round++)
        {
            if(await DisposeBesideTheRunsStartAsync(pool, round % MostSteps, TestContext.CancellationToken).ConfigureAwait(false))
            {
                refused++;
            }
        }

        TestContext.WriteLine($"Refused runs: {refused} of {Rounds}.");
    }


    /// <summary>
    /// Starts a run over a filled queue while another thread disposes the session. The number of steps moves the start
    /// over the disposal, and no assertion depends on the order the two get.
    /// </summary>
    /// <param name="pool">The pool the session rents from, with nothing outstanding.</param>
    /// <param name="steps">The most looks at the disposal before the run, which starts sooner once the disposal is over.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>Whether the run was refused.</returns>
    private static async Task<bool> DisposeBesideTheRunsStartAsync(CountingMemoryPool pool, int steps, CancellationToken cancellationToken)
    {
        using ReconciliationSessionProbe initiator = CreateInitiator(pool);
        ReconciliationSymbol mixed = new(ReconciliationSessionProbe.ResponderItem, new byte[8]);
        await initiator.SubmitOpeningAsync(cancellationToken).ConfigureAwait(false);
        await initiator.SubmitAsync(ReconciliationEnvelope<string>.ForSymbols(new ReconciliationSymbolBatch(0, [mixed])), cancellationToken).ConfigureAwait(false);

        AntiEntropySession<string> session = initiator.Session;
        Task disposal = Task.Run(session.Dispose, cancellationToken);
        for(int step = 0; step < steps && !disposal.IsCompleted; step++)
        {
        }

        //The disposal completes the queue whichever side comes first, so the run ends by itself.
        Task run = initiator.RunAsync(cancellationToken);
        await disposal.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await run.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        Assert.AreEqual(0, pool.RepeatedReleases);
        Assert.AreEqual(0, pool.Outstanding);
        Assert.AreEqual(TaskStatus.RanToCompletion, disposal.Status);
        if(run.IsFaulted)
        {
            _ = Assert.IsExactInstanceOfType<ObjectDisposedException>(run.Exception.InnerException);
            Assert.IsEmpty(initiator.Sent, "A refused run must not send anything.");

            return true;
        }

        Assert.AreEqual(TaskStatus.RanToCompletion, run.Status);
        Assert.AreEqual(AntiEntropySessionState.Interrupted, session.State);

        return false;
    }


    /// <summary>Creates an add-only initiator that holds the shared item.</summary>
    /// <param name="pool">The pool the session rents from.</param>
    /// <returns>The probe.</returns>
    private static ReconciliationSessionProbe CreateInitiator(MemoryPool<byte> pool)
    {
        return new ReconciliationSessionProbe(AntiEntropyRole.Initiator, isRemoveAware: false, [ReconciliationSessionProbe.SharedItem], [], maxTransferPartEntries: 1, pool);
    }


    /// <summary>Creates an add-only responder that holds two items and answers a fetch one entry at a time.</summary>
    /// <param name="pool">The pool the session rents from.</param>
    /// <returns>The probe.</returns>
    private static ReconciliationSessionProbe CreateResponder(MemoryPool<byte> pool)
    {
        return new ReconciliationSessionProbe(AntiEntropyRole.Responder, isRemoveAware: false, [ReconciliationSessionProbe.SharedItem, ReconciliationSessionProbe.ResponderItem], [], maxTransferPartEntries: 1, pool);
    }


    /// <summary>A probe's transport that parks the run in the send of the first frame a test selects.</summary>
    private sealed class ParkedSend
    {
        /// <summary>Installs the transport on a probe whose run has not started.</summary>
        /// <param name="probe">The probe.</param>
        /// <param name="isSelected">Tells the frame to park at.</param>
        public ParkedSend(ReconciliationSessionProbe probe, Predicate<ReconciliationEnvelope<string>> isSelected)
        {
            probe.Transport = (envelope, _) =>
            {
                if(!isSelected(envelope))
                {
                    return ValueTask.CompletedTask;
                }

                Arrival.TrySetResult();

                return new ValueTask(Departure.Task);
            };
        }


        /// <summary>Completes when the run has entered the selected send.</summary>
        public Task Reached => Arrival.Task;

        /// <summary>The source of <see cref="Reached"/>.</summary>
        private TaskCompletionSource Arrival { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>The source of the task the parked send returned.</summary>
        private TaskCompletionSource Departure { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);


        /// <summary>Lets the send return, or fault.</summary>
        /// <param name="fault">What the send faults with, or <see langword="null"/> to let it return.</param>
        public void Release(Exception? fault)
        {
            if(fault is null)
            {
                Departure.SetResult();

                return;
            }

            Departure.SetException(fault);
        }
    }

    /// <summary>A pool whose releases fail while it is refusing, each with a failure of its own that it records.</summary>
    private sealed class RefusingReleaseMemoryPool(MemoryPool<byte> inner): MemoryPool<byte>
    {
        /// <summary>Whether a release fails now.</summary>
        public bool IsRefusing { get; set; }

        /// <summary>The failures raised, in order.</summary>
        public List<Exception> Faults { get; } = [];

        /// <summary>The one-based numbers of the rentals whose release failed, in the order of the failures.</summary>
        public List<int> FaultedRentals { get; } = [];

        /// <summary>The number of rentals handed out.</summary>
        public int Rented { get; private set; }

        /// <inheritdoc/>
        public override int MaxBufferSize => inner.MaxBufferSize;


        /// <inheritdoc/>
        public override IMemoryOwner<byte> Rent(int minBufferSize = -1)
        {
            IMemoryOwner<byte> owner = inner.Rent(minBufferSize);
            Rented++;

            return new Owner(this, owner, Rented);
        }


        /// <inheritdoc/>
        protected override void Dispose(bool disposing)
        {
        }


        /// <summary>An owner that returns its rental, and raises a recorded failure after it while the pool is refusing.</summary>
        private sealed class Owner(RefusingReleaseMemoryPool pool, IMemoryOwner<byte> owner, int number): IMemoryOwner<byte>
        {
            /// <inheritdoc/>
            public Memory<byte> Memory => owner.Memory;


            /// <inheritdoc/>
            public void Dispose()
            {
                owner.Dispose();
                if(pool.IsRefusing)
                {
                    InvalidOperationException fault = new($"Release {pool.Faults.Count + 1} cannot be made.");
                    pool.Faults.Add(fault);
                    pool.FaultedRentals.Add(number);

                    throw fault;
                }
            }
        }
    }
}
