using Lumoin.Base;
using Lumoin.Verisync.Core;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// What a session keeps in memory: its queue costs what a single-reader queue costs, a session that is over holds
/// nothing it did not handle, an answered fetch leaves no view over its storage, and the symbol limit reserves nothing.
/// </summary>
[TestClass]
[DoNotParallelize]
internal sealed class AntiEntropySessionRetentionTests
{
    /// <summary>The offer that matches every probed session's contract.</summary>
    private static ReconciliationEnvelope<string> Offer { get; } = ReconciliationEnvelope<string>.ForOffer(ReconciliationOffer.FromContract(ReconciliationSessionProbe.Contract));

    /// <summary>The test context supplying cancellation.</summary>
    public TestContext TestContext { get; set; } = null!;


    /// <summary>
    /// Queuing envelopes costs no more than queuing as many records of one reference on a single-reader queue, within a
    /// bound that a multi-reader queue of the same records exceeds.
    /// </summary>
    [TestMethod]
    public async Task QueuedEnvelopesCostWhatASingleReaderQueueCosts()
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        const int count = 4096;

        //The first round runs what each path does only once.
        _ = await QueueOnASessionAsync(count, cancellationToken).ConfigureAwait(false);
        _ = await QueueOnAChannelAsync(count, isSingleReader: true, cancellationToken).ConfigureAwait(false);
        _ = await QueueOnAChannelAsync(count, isSingleReader: false, cancellationToken).ConfigureAwait(false);
        long onSession = await QueueOnASessionAsync(count, cancellationToken).ConfigureAwait(false);
        long onSingleReader = await QueueOnAChannelAsync(count, isSingleReader: true, cancellationToken).ConfigureAwait(false);
        long onMultiReader = await QueueOnAChannelAsync(count, isSingleReader: false, cancellationToken).ConfigureAwait(false);
        long bound = onSingleReader + (4 * count);

        //The control: the bound tells the two kinds of queue apart only while a multi-reader one costs more than it.
        Assert.IsGreaterThan(bound, onMultiReader);
        Assert.IsLessThan(bound, onSession);
    }


    /// <summary>A session that was disposed unrun, or whose run has ended, holds no envelope it did not handle.</summary>
    /// <param name="ending">How the session came to be over.</param>
    /// <remarks>
    /// The test rests on two behaviours of the runtime that are observed and not promised: a collection scans the stacks
    /// precisely, so no stale stack slot keeps an envelope alive, and a queue clears the slot it has dequeued.
    /// </remarks>
    [TestMethod]
    [DataRow("disposed without a run")]
    [DataRow("run ended")]
    public async Task ASessionThatIsOverHoldsNoUnhandledEnvelope(string ending)
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        using ReconciliationSessionProbe initiator = new(AntiEntropyRole.Initiator, isRemoveAware: false, ReconciliationSessionProbe.SharedItem);
        if(ending == "run ended")
        {
            await initiator.SubmitDecodeAsync(cancellationToken).ConfigureAwait(false);
            await initiator.SubmitAnswerAsync(ReconciliationCompletionAnswer.Landed, cancellationToken).ConfigureAwait(false);
        }

        WeakReference first = SubmitTracked(initiator.Session, cancellationToken);
        WeakReference second = SubmitTracked(initiator.Session, cancellationToken);
        if(ending == "run ended")
        {
            await initiator.RunAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            initiator.Session.Dispose();
        }

        Collect();

        Assert.IsFalse(first.IsAlive);
        Assert.IsFalse(second.IsAlive);
        GC.KeepAlive(initiator);
    }


    /// <summary>Once a fetch is answered in whole the session holds no view over the storage it rented to keep it.</summary>
    /// <remarks>
    /// The test rests on two behaviours of the runtime that are observed and not promised: a collection scans the stacks
    /// precisely, so no stale stack slot keeps an array alive, and a queue clears the slot it has dequeued.
    /// </remarks>
    [TestMethod]
    public async Task AnAnsweredFetchLeavesNoViewOverItsStorage()
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        using UnpooledMemoryPool pool = new();
        using ReconciliationSessionProbe responder = new(AntiEntropyRole.Responder, isRemoveAware: false, [ReconciliationSessionProbe.SharedItem], [], 1, pool)
        {
            EntriesReader = requested => [.. requested.Select(item => ReconciliationSessionProbe.EntryOf(item.ToArray()))]
        };
        int rentedToBuild = pool.Rented.Count;
        await responder.SubmitDoneAsync(cancellationToken).ConfigureAwait(false);
        await responder.SubmitFetchAsync(ReconciliationSessionProbe.SharedItem, cancellationToken).ConfigureAwait(false);
        responder.Session.Complete();
        await responder.RunAsync(cancellationToken).ConfigureAwait(false);

        Collect();

        Assert.HasCount(1, responder.SentElements);
        Assert.IsGreaterThan(rentedToBuild, pool.Rented.Count, "The fetch must have been kept for this test to reach its case.");
        Assert.IsEmpty(pool.Rented.Skip(rentedToBuild).Where(array => array.IsAlive));
        GC.KeepAlive(responder);
    }


    /// <summary>An initiator reserves the same memory at construction whatever its symbol limit is past its capacity hint.</summary>
    [TestMethod]
    public void TheSymbolLimitDoesNotSizeTheReservation()
    {
        ReadOnlyMemory<byte>[] items = [ReconciliationSessionProbe.SharedItem];
        using UnpooledMemoryPool tight = new();
        using UnpooledMemoryPool roomy = new();

        using(AntiEntropySession<string> session = new(AntiEntropyRole.Initiator, ReconciliationSessionProbe.Contract, items, 1, 1, ReconciliationTestLimits.MaxCounterAdvance, ReconciliationTestLimits.MaxTransferPartEntries, tight))
        {
        }

        using(AntiEntropySession<string> session = new(AntiEntropyRole.Initiator, ReconciliationSessionProbe.Contract, items, 1, 4096, ReconciliationTestLimits.MaxCounterAdvance, ReconciliationTestLimits.MaxTransferPartEntries, roomy))
        {
        }

        Assert.AreSequenceEqual(tight.Requests, roomy.Requests);
    }


    /// <summary>Returns the bytes this thread allocates to queue envelopes on a session that is not running.</summary>
    private static async Task<long> QueueOnASessionAsync(int count, CancellationToken cancellationToken)
    {
        using ReconciliationSessionProbe responder = new(AntiEntropyRole.Responder, isRemoveAware: false, ReconciliationSessionProbe.SharedItem);
        ReconciliationEnvelope<string> offer = Offer;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for(int i = 0; i < count; i++)
        {
            //A write to an unbounded queue is finished when it returns, so the loop stays on its thread.
            await responder.Session.SubmitAsync(offer, cancellationToken).ConfigureAwait(false);
        }

        return GC.GetAllocatedBytesForCurrentThread() - before;
    }


    /// <summary>Returns the bytes this thread allocates to queue as many records on a channel of the given kind.</summary>
    private static async Task<long> QueueOnAChannelAsync(int count, bool isSingleReader, CancellationToken cancellationToken)
    {
        Channel<object> channel = Channel.CreateUnbounded<object>(new UnboundedChannelOptions { SingleReader = isSingleReader });
        ReconciliationEnvelope<string> offer = Offer;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for(int i = 0; i < count; i++)
        {
            await channel.Writer.WriteAsync(new Queued(offer), cancellationToken).ConfigureAwait(false);
        }

        return GC.GetAllocatedBytesForCurrentThread() - before;
    }


    /// <summary>Submits an envelope nothing else refers to and returns a weak reference to it.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference SubmitTracked(AntiEntropySession<string> session, CancellationToken cancellationToken)
    {
        ReconciliationEnvelope<string> envelope = ReconciliationEnvelope<string>.ForContinue(new ReconciliationContinue());
        ValueTask submitted = session.SubmitAsync(envelope, cancellationToken);
        Assert.IsTrue(submitted.IsCompletedSuccessfully);

        return new WeakReference(envelope);
    }


    /// <summary>Collects everything that nothing refers to.</summary>
    private static void Collect()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }


    /// <summary>A record of one reference, the size of what a session queues for an envelope.</summary>
    private sealed record Queued(object Envelope);


    /// <summary>
    /// A pool that gives each rental an array of its own and lets go of it on release, so that only a view kept over the
    /// rental keeps its array alive.
    /// </summary>
    private sealed class UnpooledMemoryPool: MemoryPool<byte>
    {
        /// <summary>The array of each rental, in the order they were made.</summary>
        public List<WeakReference> Rented { get; } = [];

        /// <summary>The size each rental asked for, in the order they were made.</summary>
        public List<int> Requests { get; } = [];

        /// <inheritdoc/>
        public override int MaxBufferSize => BaseMemoryPool.Shared.MaxBufferSize;


        /// <inheritdoc/>
        public override IMemoryOwner<byte> Rent(int minBufferSize = -1)
        {
            byte[] array = new byte[Math.Max(minBufferSize, 1)];
            Requests.Add(minBufferSize);
            Rented.Add(new WeakReference(array));

            return new Owner(array);
        }


        /// <inheritdoc/>
        protected override void Dispose(bool disposing)
        {
        }


        /// <summary>The owner of one array, of exactly the size that was asked for.</summary>
        private sealed class Owner(byte[] array): IMemoryOwner<byte>
        {
            /// <summary>The array until the release.</summary>
            private byte[]? held = array;


            /// <inheritdoc/>
            public Memory<byte> Memory => held;


            /// <inheritdoc/>
            public void Dispose()
            {
                held = null;
            }
        }
    }
}
