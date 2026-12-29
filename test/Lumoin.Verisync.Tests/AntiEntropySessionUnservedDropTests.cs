using Lumoin.Base;
using Lumoin.Verisync.Core;
using System.Collections.Immutable;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// A remove-aware responder applies a drop only when every dot it names belongs to an entry served in the same
/// session, and refuses any other drop whole before its host sees it.
/// </summary>
[TestClass]
internal sealed class AntiEntropySessionUnservedDropTests
{
    /// <summary>The replica that issued every entry the responder holds.</summary>
    private static ReplicaId R1 { get; } = Replica(1);

    /// <summary>A replica that issued none of them.</summary>
    private static ReplicaId R2 { get; } = Replica(2);

    /// <summary>The test context supplying cancellation.</summary>
    public TestContext TestContext { get; set; } = null!;


    /// <summary>
    /// A drop that names one dot which was not served is refused whole, wherever that dot stands among served ones,
    /// whether the dot differs from a served one in its counter or in its replica.
    /// </summary>
    /// <param name="isOtherReplica">Whether the unserved dot shares a served counter under another replica instead of naming a held entry that was not served.</param>
    /// <param name="isFirst">Whether the unserved dot stands before the served ones.</param>
    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task ADropNamingOneUnservedDotBesideServedOnesIsRefusedWhole(bool isOtherReplica, bool isFirst)
    {
        DotState unserved = isOtherReplica ? Dot(R2, 1) : Dot(R1, 3);
        DotState[] dots = isFirst ? [unserved, Dot(R1, 1), Dot(R1, 2)] : [Dot(R1, 1), Dot(R1, 2), unserved];

        await AssertRefusedAsync(ServeAndDrop([1, 2], dots)).ConfigureAwait(false);
    }


    /// <summary>A drop of an entry the responder holds is refused when no fetch was served.</summary>
    [TestMethod]
    public async Task ADropWithNoFetchServedIsRefused()
    {
        await AssertRefusedAsync(ServeAndDrop([], Dot(R1, 1))).ConfigureAwait(false);
    }


    /// <summary>A drop of exactly the served dots, or of a strict subset of them, removes the entries it names and no other.</summary>
    /// <param name="isSubset">Whether the drop names one of the two served dots instead of both.</param>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ADropOfServedDotsIsApplied(bool isSubset)
    {
        DotState[] dots = isSubset ? [Dot(R1, 2)] : [Dot(R1, 2), Dot(R1, 1)];

        (Task run, List<IReadOnlyList<DotState>> applied, RemoveAwareReconciliationHost host) = await RunAsync(ServeAndDrop([1, 2], dots)).ConfigureAwait(false);
        await run.ConfigureAwait(false);

        Assert.HasCount(dots.Length, Assert.ContainsSingle(applied));
        Assert.AreSequenceEqual(isSubset ? ["one", "three"] : ["three"], ValuesOf(host));
    }


    /// <summary>
    /// A served dot stays one a drop may name after a drop has named it. One frame cannot repeat a dot, so the
    /// second naming comes in a second frame.
    /// </summary>
    [TestMethod]
    public async Task ADotNamedByTwoDropsIsNotAFault()
    {
        List<ReconciliationEnvelope<DottedEntry<string>>> frames = ServeAndDrop([1, 2], Dot(R1, 1));
        frames.Add(ReconciliationEnvelope<DottedEntry<string>>.ForDrop(new ReconciliationDrop([Dot(R1, 1), Dot(R1, 2)])));

        (Task run, List<IReadOnlyList<DotState>> applied, RemoveAwareReconciliationHost host) = await RunAsync(frames).ConfigureAwait(false);
        await run.ConfigureAwait(false);

        Assert.HasCount(2, applied);
        Assert.AreSequenceEqual(["three"], ValuesOf(host));
    }


    /// <summary>A drop may name dots of entries whose items came in different parts of the fetch.</summary>
    [TestMethod]
    public async Task ADropMayNameDotsOfEveryPartOfTheFetch()
    {
        List<ReconciliationEnvelope<DottedEntry<string>>> frames = ServeAndDrop([]);
        frames.Add(FetchOf(isLast: false, 1));
        frames.Add(FetchOf(isLast: true, 3));
        frames.Add(ReconciliationEnvelope<DottedEntry<string>>.ForDrop(new ReconciliationDrop([Dot(R1, 1), Dot(R1, 3)])));

        (Task run, List<IReadOnlyList<DotState>> applied, RemoveAwareReconciliationHost host) = await RunAsync(frames).ConfigureAwait(false);
        await run.ConfigureAwait(false);

        Assert.HasCount(1, applied);
        Assert.AreSequenceEqual(["two"], ValuesOf(host));
    }


    /// <summary>A drop after this side refused a push is ignored unread, so one that names an unserved dot is no fault there.</summary>
    [TestMethod]
    public async Task AnUnservedDropAfterARefusalIsIgnored()
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        using ReconciliationSessionProbe responder = new(AntiEntropyRole.Responder, isRemoveAware: true, ReconciliationSessionProbe.SharedItem)
        {
            ElementsFault = new ReconciliationRefusedException("The host is full.")
        };
        await responder.SubmitDoneAsync(cancellationToken).ConfigureAwait(false);
        await responder.SubmitElementsAsync(ReconciliationSessionProbe.InitiatorItem, cancellationToken).ConfigureAwait(false);
        await responder.SubmitDropAsync(cancellationToken).ConfigureAwait(false);
        responder.Session.Complete();

        await responder.RunAsync(cancellationToken).ConfigureAwait(false);

        Assert.AreEqual(AntiEntropySessionState.Refused, responder.Session.State);
        Assert.AreEqual(1, responder.ElementsCalls);
        Assert.AreEqual(0, responder.DropsCalls);
    }


    /// <summary>A remove-aware session of either role run without one of the dot readers, and with every other hook, is refused by the parameter's name.</summary>
    /// <param name="role">The session's role.</param>
    /// <param name="missing">The name of the reader left out.</param>
    [TestMethod]
    [DataRow(AntiEntropyRole.Initiator, "readItemDot")]
    [DataRow(AntiEntropyRole.Initiator, "readElementDot")]
    [DataRow(AntiEntropyRole.Responder, "readItemDot")]
    [DataRow(AntiEntropyRole.Responder, "readElementDot")]
    public async Task ARemoveAwareSessionRequiresBothDotReaders(AntiEntropyRole role, string missing)
    {
        RemoveAwareReconciliationHost host = CreateHost();
        using AntiEntropySession<DottedEntry<string>> session = CreateSession(host, role);
        ReadReconciliationItemDotDelegate? readItemDot = missing == "readItemDot" ? null : host.ReadItemDot;
        ReadReconciliationElementDotDelegate<DottedEntry<string>>? readElementDot = missing == "readElementDot" ? null : RemoveAwareReconciliationHost.ReadDot;

        //The session is wound down beforehand, so a run that is not refused returns instead of waiting for work.
        session.Complete();
        ArgumentNullException fault = await Assert.ThrowsExactlyAsync<ArgumentNullException>(
            () => session.RunAsync((_, _) => ValueTask.CompletedTask, host.ResolveDifference, host.ReadEntries, readItemDot, readElementDot, host.ApplyElements, host.ApplyDrops, host.MergeContext, TestContext.CancellationToken)).ConfigureAwait(false);

        Assert.AreEqual(missing, fault.ParamName);
    }


    /// <summary>A responder reads the dot of a served element when it is remove-aware and never when it is add-only.</summary>
    /// <param name="isRemoveAware">Whether the responder is remove-aware.</param>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task OnlyARemoveAwareResponderReadsTheDotOfAServedElement(bool isRemoveAware)
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        using ReconciliationSessionProbe responder = new(AntiEntropyRole.Responder, isRemoveAware, ReconciliationSessionProbe.SharedItem);
        await responder.SubmitDoneAsync(cancellationToken).ConfigureAwait(false);
        await responder.SubmitFetchAsync(ReconciliationSessionProbe.SharedItem, cancellationToken).ConfigureAwait(false);
        responder.Session.Complete();

        await responder.RunAsync(cancellationToken).ConfigureAwait(false);

        Assert.HasCount(1, responder.Sent.Where(envelope => envelope.Elements is not null));
        Assert.AreEqual(isRemoveAware ? 1 : 0, responder.DotReads);
    }


    /// <summary>A dot reader that returns no dot or a malformed one ends the session as a defect of this host, before the entries are sent.</summary>
    /// <param name="defect">What is wrong with the dot.</param>
    [TestMethod]
    [DataRow("null")]
    [DataRow("default replica")]
    [DataRow("short replica")]
    [DataRow("zero counter")]
    public async Task AMalformedDotFromTheReaderIsAHostDefect(string defect)
    {
        DotState malformed = defect switch
        {
            "null" => null!,
            "default replica" => new DotState(default, 1),
            "short replica" => new DotState([.. new byte[ReplicaId.Size - 1]], 1),
            _ => Dot(R1, 0)
        };
        List<ReconciliationEnvelope<DottedEntry<string>>> sent = [];
        RemoveAwareReconciliationHost host = CreateHost();
        using AntiEntropySession<DottedEntry<string>> session = CreateSession(host, AntiEntropyRole.Responder);
        foreach(ReconciliationEnvelope<DottedEntry<string>> frame in ServeAndDrop([1]))
        {
            await session.SubmitAsync(frame, TestContext.CancellationToken).ConfigureAwait(false);
        }

        session.Complete();
        InvalidOperationException fault = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => session.RunAsync(
            (envelope, _) =>
            {
                sent.Add(envelope);

                return ValueTask.CompletedTask;
            },
            null,
            host.ReadEntries,
            host.ReadItemDot,
            _ => malformed,
            host.ApplyElements,
            host.ApplyDrops,
            host.MergeContext,
            TestContext.CancellationToken)).ConfigureAwait(false);

        Assert.StartsWith("An element dot reader must return a dot", fault.Message);
        Assert.IsEmpty(sent.Where(envelope => envelope.Elements is not null));
    }


    /// <summary>Asserts that the frames end the run with the unserved-entry violation, no drop applied, and the host's set unchanged.</summary>
    /// <param name="frames">The peer's frames.</param>
    private async Task AssertRefusedAsync(List<ReconciliationEnvelope<DottedEntry<string>>> frames)
    {
        (Task run, List<IReadOnlyList<DotState>> applied, RemoveAwareReconciliationHost host) = await RunAsync(frames).ConfigureAwait(false);
        PeerProtocolException fault = await Assert.ThrowsExactlyAsync<PeerProtocolException>(() => run).ConfigureAwait(false);

        Assert.AreEqual(PeerProtocolViolation.DropNamesUnservedEntry, fault.Violation);
        Assert.IsEmpty(applied, "A refused drop must not reach the host.");
        Assert.AreEqual(StartingSet(), host.Current);
    }


    /// <summary>Submits the frames to a responder, winds it down, and runs it to its end.</summary>
    /// <param name="frames">The peer's frames.</param>
    /// <returns>The ended run, the dots of each drop that reached the host, and the host.</returns>
    private async Task<(Task Run, List<IReadOnlyList<DotState>> Applied, RemoveAwareReconciliationHost Host)> RunAsync(List<ReconciliationEnvelope<DottedEntry<string>>> frames)
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        List<IReadOnlyList<DotState>> applied = [];
        RemoveAwareReconciliationHost host = CreateHost();
        using AntiEntropySession<DottedEntry<string>> session = CreateSession(host, AntiEntropyRole.Responder);
        foreach(ReconciliationEnvelope<DottedEntry<string>> frame in frames)
        {
            await session.SubmitAsync(frame, cancellationToken).ConfigureAwait(false);
        }

        session.Complete();
        Task run = session.RunAsync(
            (_, _) => ValueTask.CompletedTask,
            null,
            host.ReadEntries,
            host.ReadItemDot,
            RemoveAwareReconciliationHost.ReadDot,
            host.ApplyElements,
            (dots, token) =>
            {
                applied.Add(dots);

                return host.ApplyDrops(dots, token);
            },
            host.MergeContext,
            cancellationToken);
        await run.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        return (run, applied, host);
    }


    /// <summary>Builds an initiator's frames up to its done signal, a fetch of the entries at the given counters, and a drop of the given dots.</summary>
    /// <param name="fetched">The counters of the entries to fetch, or none for no fetch.</param>
    /// <param name="dropped">The dots to drop, or none for no drop.</param>
    /// <returns>The frames in order.</returns>
    private static List<ReconciliationEnvelope<DottedEntry<string>>> ServeAndDrop(long[] fetched, params DotState[] dropped)
    {
        List<ReconciliationEnvelope<DottedEntry<string>>> frames =
        [
            ReconciliationEnvelope<DottedEntry<string>>.ForOffer(ReconciliationOffer.FromContract(ReconciliationContract.ContentHashDefault)),
            ReconciliationEnvelope<DottedEntry<string>>.ForContext(new ReconciliationContext(StartingSet().Context.ToState())),
            ReconciliationEnvelope<DottedEntry<string>>.ForDone(new ReconciliationDone(1))
        ];
        if(fetched.Length > 0)
        {
            frames.Add(FetchOf(isLast: true, fetched));
        }

        if(dropped.Length > 0)
        {
            frames.Add(ReconciliationEnvelope<DottedEntry<string>>.ForDrop(new ReconciliationDrop([.. dropped])));
        }

        return frames;
    }


    /// <summary>Builds a fetch of the entries at the given counters.</summary>
    /// <param name="isLast">Whether the frame is the fetch's last part.</param>
    /// <param name="counters">The counters of the first replica's entries.</param>
    /// <returns>The fetch frame.</returns>
    private static ReconciliationEnvelope<DottedEntry<string>> FetchOf(bool isLast, params long[] counters)
    {
        //The host projects its items in the order of its entries, which is the order of their counters here.
        ReadOnlyMemory<byte>[] items = CreateHost().Items;
        ImmutableArray<DottedEntry<string>> entries = StartingSet().ToState().Entries;

        return ReconciliationEnvelope<DottedEntry<string>>.ForFetch(new ReconciliationFetch([.. entries.Index().Where(entry => counters.Contains(entry.Item.Counter)).Select(entry => items[entry.Index])], isLast));
    }


    /// <summary>The values a host still holds, in order.</summary>
    private static string[] ValuesOf(RemoveAwareReconciliationHost host)
    {
        return [.. host.Current.ToState().Entries.Select(entry => entry.Value).Order(StringComparer.Ordinal)];
    }


    /// <summary>Creates a host that holds the starting set.</summary>
    private static RemoveAwareReconciliationHost CreateHost()
    {
        return new RemoveAwareReconciliationHost(StartingSet());
    }


    /// <summary>The responder's set: three entries of the first replica at counters one to three.</summary>
    private static DottedVersionVectorSet<string> StartingSet()
    {
        return DottedVersionVectorSet<string>.Empty.Add(R1, "one").Add(R1, "two").Add(R1, "three");
    }


    /// <summary>Creates a remove-aware session over the host's items.</summary>
    /// <param name="host">The host.</param>
    /// <param name="role">The session's role.</param>
    /// <returns>The session.</returns>
    private static AntiEntropySession<DottedEntry<string>> CreateSession(RemoveAwareReconciliationHost host, AntiEntropyRole role)
    {
        return new AntiEntropySession<DottedEntry<string>>(
            role,
            ReconciliationContract.ContentHashDefault,
            host.Items,
            symbolCapacityHint: 4,
            ReconciliationTestLimits.MaxAbsorbedSymbols,
            ReconciliationTestLimits.MaxCounterAdvance,
            ReconciliationTestLimits.MaxTransferPartEntries,
            BaseMemoryPool.Shared,
            host.LocalContext);
    }


    /// <summary>Creates a dot over a fresh array, so only value equality can match it with a served one.</summary>
    private static DotState Dot(ReplicaId replica, long counter)
    {
        return new DotState([.. replica.AsSpan()], counter);
    }


    /// <summary>Creates a replica id whose first byte is the seed.</summary>
    private static ReplicaId Replica(byte seed)
    {
        Span<byte> buffer = stackalloc byte[ReplicaId.Size];
        buffer[0] = seed;

        return ReplicaId.FromSpan(buffer);
    }
}
