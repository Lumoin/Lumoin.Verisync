using Lumoin.Base;
using Lumoin.Verisync.Core;
using System.Diagnostics.CodeAnalysis;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// The law of an exchange that stops between two frames, over generated set pairs whose transfers travel one entry in a
/// part: wherever it stops, each side holds a valid set, and the next exchange brings both to the
/// <see cref="DottedVersionVectorSet{T}.Merge(DottedVersionVectorSet{T})"/> of the two original sets without moving an
/// entry again.
/// </summary>
[TestClass]
internal sealed class SplitTransferLawTests
{
    /// <summary>The number of generated pairs.</summary>
    private const int PairCount = 24;

    /// <summary>The seed the pairs are generated from.</summary>
    private const ulong Seed = 0x9E3779B97F4A7C15UL;

    /// <summary>The number of symbols a responder sends for one trigger.</summary>
    private const int BatchSize = 4;

    /// <summary>The contract of every session here.</summary>
    private static ReconciliationContract Contract { get; } = ReconciliationContract.ContentHashDefault;

    /// <summary>The test context supplying cancellation.</summary>
    public TestContext TestContext { get; set; } = null!;


    /// <summary>
    /// For every number of delivered frames, both sides hold sets that
    /// <see cref="DottedVersionVectorSet{T}.FromState"/> accepts, no part one side applied travels to it again, and an
    /// uninterrupted exchange after it leaves both at the merge of the two original sets.
    /// </summary>
    [TestMethod]
    public async Task AnExchangeCutOffAfterAnyFrameIsFinishedByTheNextOne()
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        SetPairs pairs = new(Seed);
        int cutsWithProgress = 0;
        for(int pair = 0; pair < PairCount; pair++)
        {
            (DottedVersionVectorSet<string> left, DottedVersionVectorSet<string> right) = pairs.Next();
            DottedVersionVectorSet<string> expected = left.Merge(right);
            bool isWhole = false;
            for(int delivered = 0; !isWhole; delivered++)
            {
                string label = $"Pair {pair}, {delivered} frames delivered";
                Exchange first = await RunAsync(left, right, delivered, cancellationToken).ConfigureAwait(false);
                isWhole = first.IsWhole;
                Assert.AreEqual(first.Initiator, DottedVersionVectorSet<string>.FromState(first.Initiator.ToState()), label);
                Assert.AreEqual(first.Responder, DottedVersionVectorSet<string>.FromState(first.Responder.ToState()), label);
                if(isWhole)
                {
                    Assert.AreEqual(expected, first.Initiator, label);
                    Assert.AreEqual(expected, first.Responder, label);
                }

                Exchange second = await RunAsync(first.Initiator, first.Responder, int.MaxValue, cancellationToken).ConfigureAwait(false);
                Assert.IsTrue(second.IsWhole, label);
                Assert.AreEqual(expected, second.Initiator, label);
                Assert.AreEqual(expected, second.Responder, label);
                Assert.IsEmpty(first.AppliedByInitiator.Intersect(second.Answered), $"{label}: an applied entry was fetched again.");
                Assert.IsEmpty(first.AppliedByResponder.Intersect(second.Pushed), $"{label}: an applied entry was pushed again.");
                if(!isWhole && first.AppliedByInitiator.Length + first.AppliedByResponder.Length > 0)
                {
                    cutsWithProgress++;
                }
            }
        }

        //The law says nothing unless many cuts fall between two applied parts.
        Assert.IsGreaterThan(PairCount, cutsWithProgress);
    }


    /// <summary>
    /// Runs one exchange a frame at a time, in the order the frames were sent, and winds both sides down after the given
    /// number of deliveries or when no frame is left.
    /// </summary>
    /// <param name="initiatorStart">The initiator's set.</param>
    /// <param name="responderStart">The responder's set.</param>
    /// <param name="deliveries">The most frames to deliver.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    [SuppressMessage("Usage", "CA2025:Ensure tasks using IDisposable instances complete before the instances are disposed", Justification = "Both runs are awaited before the sessions leave their scope.")]
    private static async Task<Exchange> RunAsync(DottedVersionVectorSet<string> initiatorStart, DottedVersionVectorSet<string> responderStart, int deliveries, CancellationToken cancellationToken)
    {
        RemoveAwareReconciliationHost initiatorHost = new(initiatorStart);
        RemoveAwareReconciliationHost responderHost = new(responderStart);
        using AntiEntropySession<DottedEntry<string>> initiator = CreateSession(AntiEntropyRole.Initiator, initiatorHost);
        using AntiEntropySession<DottedEntry<string>> responder = CreateSession(AntiEntropyRole.Responder, responderHost);
        List<string> appliedByInitiator = [];
        List<string> appliedByResponder = [];
        List<string> answered = [];
        List<string> pushed = [];

        //Every delivery is waited for before the next one, so one loop at a time adds to the queue and to the records.
        Queue<(AntiEntropySession<DottedEntry<string>> Receiver, ReconciliationEnvelope<DottedEntry<string>> Envelope)> wire = [];
        SendReconciliationEnvelopeDelegate<DottedEntry<string>> toInitiator = (envelope, _) =>
        {
            wire.Enqueue((initiator, envelope));

            return ValueTask.CompletedTask;
        };
        SendReconciliationEnvelopeDelegate<DottedEntry<string>> toResponder = (envelope, _) =>
        {
            wire.Enqueue((responder, envelope));

            return ValueTask.CompletedTask;
        };
        Task responderRun = RunAsync(responder, responderHost, toInitiator, answered, appliedByResponder, cancellationToken);
        Task initiatorRun = RunAsync(initiator, initiatorHost, toResponder, pushed, appliedByInitiator, cancellationToken);

        int batches = ReconciliationPacing.BatchesToDecode(Contract, initiatorHost.Items, responderHost.Items, BatchSize);
        for(int delivered = 0; delivered < deliveries && wire.TryDequeue(out (AntiEntropySession<DottedEntry<string>> Receiver, ReconciliationEnvelope<DottedEntry<string>> Envelope) next); delivered++)
        {
            //The initiator's context is the frame after its offer, so the wait on it covers the triggers queued before it.
            if(next.Receiver == responder && next.Envelope.Context is not null)
            {
                for(int batch = 0; batch < batches; batch++)
                {
                    await responder.TriggerBatchAsync(BatchSize, cancellationToken).ConfigureAwait(false);
                }
            }

            await next.Receiver.SubmitAndWaitAsync(next.Envelope, cancellationToken).ConfigureAwait(false);
        }

        initiator.Complete();
        responder.Complete();
        await Task.WhenAll(initiatorRun, responderRun).ConfigureAwait(false);

        return new Exchange(
            initiatorHost.Current,
            responderHost.Current,
            initiator.IsConverged && responder.IsConverged,
            [.. appliedByInitiator],
            [.. appliedByResponder],
            [.. answered],
            [.. pushed]);
    }


    /// <summary>Runs a session over its host's hooks and records the dots it sends and the ones it hands over to be added.</summary>
    /// <param name="session">The session.</param>
    /// <param name="host">Its host.</param>
    /// <param name="send">Takes every frame the session sends.</param>
    /// <param name="sent">Receives the dots of the entries sent.</param>
    /// <param name="applied">Receives the dots of the entries handed over.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    private static Task RunAsync(
        AntiEntropySession<DottedEntry<string>> session,
        RemoveAwareReconciliationHost host,
        SendReconciliationEnvelopeDelegate<DottedEntry<string>> send,
        List<string> sent,
        List<string> applied,
        CancellationToken cancellationToken)
    {
        return session.RunAsync(
            (envelope, token) =>
            {
                if(envelope.Elements is { } elements)
                {
                    sent.Add(DotText(Assert.ContainsSingle(elements.Entries).Element));
                }

                return send(envelope, token);
            },
            host.ResolveDifference,
            host.ReadEntries,
            host.ReadItemDot,
            RemoveAwareReconciliationHost.ReadDot,
            async (entries, foldContext, token) =>
            {
                await host.ApplyElements(entries, foldContext, token).ConfigureAwait(false);
                applied.AddRange(entries.Select(entry => DotText(entry.Element)));
            },
            host.ApplyDrops,
            host.MergeContext,
            cancellationToken);
    }


    /// <summary>Creates a remove-aware session over the host's items that sends one entry in a part.</summary>
    private static AntiEntropySession<DottedEntry<string>> CreateSession(AntiEntropyRole role, RemoveAwareReconciliationHost host)
    {
        return new AntiEntropySession<DottedEntry<string>>(
            role,
            Contract,
            host.Items,
            BatchSize,
            ReconciliationTestLimits.MaxAbsorbedSymbols,
            ReconciliationTestLimits.MaxCounterAdvance,
            maxTransferPartEntries: 1,
            BaseMemoryPool.Shared,
            host.LocalContext);
    }


    /// <summary>Writes the dot of an entry.</summary>
    private static string DotText(DottedEntry<string> entry)
    {
        return $"{entry.Replica[0]}.{entry.Counter}";
    }


    /// <summary>What one exchange left behind.</summary>
    /// <param name="Initiator">The initiator's set.</param>
    /// <param name="Responder">The responder's set.</param>
    /// <param name="IsWhole">Whether both sides converged.</param>
    /// <param name="AppliedByInitiator">The dots the initiator was handed to add.</param>
    /// <param name="AppliedByResponder">The dots the responder was handed to add.</param>
    /// <param name="Answered">The dots of the entries the responder sent.</param>
    /// <param name="Pushed">The dots of the entries the initiator sent.</param>
    private sealed record Exchange(
        DottedVersionVectorSet<string> Initiator,
        DottedVersionVectorSet<string> Responder,
        bool IsWhole,
        string[] AppliedByInitiator,
        string[] AppliedByResponder,
        string[] Answered,
        string[] Pushed);


    /// <summary>
    /// Generates pairs of sets that share an ancestor and have diverged by adds and by removals on both sides. The
    /// replicas that write on one side lie between those of the other, so either transfer spans several.
    /// </summary>
    /// <param name="seed">The seed, which is not zero.</param>
    private sealed class SetPairs(ulong seed)
    {
        /// <summary>The number of replicas; the odd ones write on the right side and the even ones on the left.</summary>
        private const int ReplicaCount = 5;

        /// <summary>The state of the xorshift generator.</summary>
        private ulong State { get; set; } = seed;

        /// <summary>The number of values made so far, which keeps every value distinct.</summary>
        private int ValueCount { get; set; }


        /// <summary>Returns the next pair.</summary>
        public (DottedVersionVectorSet<string> Left, DottedVersionVectorSet<string> Right) Next()
        {
            DottedVersionVectorSet<string> ancestor = DottedVersionVectorSet<string>.Empty;
            for(int replica = 1; replica <= ReplicaCount; replica++)
            {
                ancestor = AddSome(ancestor, replica);
            }

            DottedVersionVectorSet<string> left = RemoveSome(ancestor);
            DottedVersionVectorSet<string> right = RemoveSome(ancestor);
            for(int replica = 1; replica <= ReplicaCount; replica++)
            {
                if(replica % 2 == 0)
                {
                    left = AddSome(left, replica);
                }
                else
                {
                    right = AddSome(right, replica);
                }
            }

            //A second removal takes entries only one side has ever held, so a context covers dots the peer never sees.
            return (RemoveSome(left), RemoveSome(right));
        }


        /// <summary>Adds up to two new values under a replica.</summary>
        private DottedVersionVectorSet<string> AddSome(DottedVersionVectorSet<string> set, int replica)
        {
            int count = Draw(3);
            for(int i = 0; i < count; i++)
            {
                set = set.Add(Replica((byte)replica), $"value {ValueCount++}");
            }

            return set;
        }


        /// <summary>Removes each value with a chance of one in four.</summary>
        private DottedVersionVectorSet<string> RemoveSome(DottedVersionVectorSet<string> set)
        {
            foreach(string value in set.Values.Order(StringComparer.Ordinal).ToArray())
            {
                if(Draw(4) == 0)
                {
                    set = set.RemoveValue(value);
                }
            }

            return set;
        }


        /// <summary>Draws a number below the bound.</summary>
        private int Draw(int bound)
        {
            State ^= State << 13;
            State ^= State >> 7;
            State ^= State << 17;

            return (int)(State % (ulong)bound);
        }


        /// <summary>Creates a replica id whose first byte is the seed.</summary>
        private static ReplicaId Replica(byte seed)
        {
            Span<byte> buffer = stackalloc byte[ReplicaId.Size];
            buffer[0] = seed;

            return ReplicaId.FromSpan(buffer);
        }
    }
}
