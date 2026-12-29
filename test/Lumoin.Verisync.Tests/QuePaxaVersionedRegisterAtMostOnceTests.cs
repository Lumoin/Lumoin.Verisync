using Lumoin.Verisync.Core;
using System.Collections.Immutable;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// The at-most-once suite. The update is a counter increment, so a call that applies it twice shows in the
/// value, and every schedule leaves one writer's round open while a rival settles the version under it.
/// </summary>
/// <remarks>
/// The first replica wrote version four and leads version five, so its increment stands at the first host under
/// the reserved priority. A rival whose quorum includes that host carries the increment and decides it, and a
/// rival whose quorum leaves it out decides a record of its own. The first replica's requests to the other two
/// hosts are held meanwhile and are declined on release, because those hosts have learned version five by then.
/// </remarks>
[TestClass]
internal sealed class QuePaxaVersionedRegisterAtMostOnceTests
{
    private const int AttemptsPerRecorder = 2;

    public TestContext TestContext { get; set; } = null!;

    private static ReplicaId First { get; } = Replica(1);
    private static ReplicaId Second { get; } = Replica(2);
    private static ReplicaId Third { get; } = Replica(3);

    private static QuePaxaConfiguration Configuration { get; } = QuePaxaConfiguration.CreateGenesis(Membership.Of(First, Second, Third));

    private static RegisterVersion Four { get; } = new(4UL);
    private static RegisterVersion Five { get; } = new(5UL);
    private static RegisterVersion Six { get; } = new(6UL);

    /// <summary>The record every host and register starts from, holding the counter at ten.</summary>
    private static VersionedValue<int> Start { get; } = new(Four, First, ProposerEpoch.First, 0, Configuration, 10);

    /// <summary>The record the first attempt at the first replica's increment proposes at version five.</summary>
    private static VersionedValue<int> Incremented { get; } = new(Five, First, ProposerEpoch.First, 0, Configuration, 11);


    /// <summary>
    /// The call's own record is decided by a rival and learned by the host while the call's round is open. The
    /// call recognizes it, so the increment is computed once and stands in the chain once.
    /// </summary>
    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    public async Task ARetryingWriteWhoseRecordARivalDecidedReportsItCommittedAndComputesNothingFurther(int seed)
    {
        InterleavedVersionedQuePaxaCluster<int> cluster = Cluster(seed);
        QuePaxaVersionedRegister<int> register = RegisterFor(cluster, First);
        Counter counter = new();

        Task<QuePaxaWriteOutcome<int>> write = register.WriteAsync(counter.Increment, maxAttempts: 3, TestContext.CancellationToken);
        await StrandTheIncrementAndLetTheRivalCarryItAsync(cluster).ConfigureAwait(false);

        Assert.IsFalse(write.IsCompleted, "The first round ended before the rival's, so nothing raced.");
        Assert.IsTrue(register.Learn(Incremented));

        QuePaxaWriteOutcome<int> outcome = await FinishAsync(cluster, write).ConfigureAwait(false);

        TestContext.WriteLine($"seed={seed}, status={outcome.Status}, version={outcome.Version.Value}, value={outcome.Value}, computed={counter.Runs}");
        Assert.AreEqual(1, counter.Runs, "The update was computed again on top of its own result.");
        Assert.AreEqual(QuePaxaWriteStatus.Committed, outcome.Status);
        Assert.AreEqual(Incremented, outcome.Record);
        Assert.AreEqual(Five, outcome.Version);
        Assert.AreEqual(1, outcome.Attempts);
        Assert.AreEqual(RecorderStep.Zero, outcome.DecidedAt, "A decision the call learned was reported as taken by its own round.");
        Assert.IsEmpty(outcome.Proposed);
        Assert.AreEqual(Incremented, cluster.HighestCommitted, "The chain moved past the one increment that was asked for.");
    }


    /// <summary>
    /// The register is told of version six and never of version five, so the call cannot see what version five
    /// was decided at. It ends without computing or proposing again, naming the version and its own record.
    /// </summary>
    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    public async Task AWriteWhoseVersionWasSkippedEndsIndeterminateAndProposesNothingFurther(int seed)
    {
        InterleavedVersionedQuePaxaCluster<int> cluster = Cluster(seed);
        QuePaxaVersionedRegister<int> register = RegisterFor(cluster, First);
        Counter counter = new();

        Task<QuePaxaWriteOutcome<int>> write = register.WriteAsync(counter.Increment, maxAttempts: 3, TestContext.CancellationToken);
        QuePaxaVersionedRegister<int> rival = await StrandTheIncrementAndLetTheRivalCarryItAsync(cluster).ConfigureAwait(false);
        VersionedValue<int> overtaking = await AddOnTopAsync(cluster, rival).ConfigureAwait(false);

        Assert.AreEqual(Six, overtaking.Version);
        Assert.IsTrue(register.Learn(overtaking));

        QuePaxaWriteOutcome<int> outcome = await FinishAsync(cluster, write).ConfigureAwait(false);

        TestContext.WriteLine($"seed={seed}, status={outcome.Status}, version={outcome.Version.Value}, computed={counter.Runs}");
        Assert.AreEqual(1, counter.Runs, "The update was computed again although its first result may be in the chain.");
        Assert.AreEqual(QuePaxaWriteStatus.Indeterminate, outcome.Status);
        Assert.AreEqual(Five, outcome.Version, "The outcome does not name the version whose record was not seen.");
        Assert.IsNull(outcome.Record);
        Assert.IsFalse(outcome.IsCommitted);
        Assert.IsTrue(outcome.Activated);
        Assert.AreSequenceEqual([Incremented], outcome.Proposed);
        Assert.DoesNotContain(call => call.Sender == First && call.Version > Five, cluster.DeliveredCalls, "The call proposed after its version was skipped.");
        Assert.AreEqual(overtaking, cluster.HighestCommitted);

        //The records the outcome carries answer the question against any history of the chain.
        VersionedValue<int> decidedAtFive = cluster.AdoptedRecords.First(adopted => adopted.Record.Version == Five).Record;
        Assert.Contains(decidedAtFive, outcome.Proposed);
    }


    /// <summary>
    /// A register retains its latest record only, and the record of the version a call proposed at still answers
    /// that call when a later record is learned after it or before it.
    /// </summary>
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ARecordLearnedAtTheProposedVersionAnswersTheWriteThoughALaterOneIsLearnedToo(bool inOrder)
    {
        InterleavedVersionedQuePaxaCluster<int> cluster = Cluster(seed: 1);
        QuePaxaVersionedRegister<int> register = RegisterFor(cluster, First);
        Counter counter = new();

        Task<QuePaxaWriteOutcome<int>> write = register.WriteAsync(counter.Increment, maxAttempts: 3, TestContext.CancellationToken);
        QuePaxaVersionedRegister<int> rival = await StrandTheIncrementAndLetTheRivalCarryItAsync(cluster).ConfigureAwait(false);
        VersionedValue<int> overtaking = await AddOnTopAsync(cluster, rival).ConfigureAwait(false);

        if(inOrder)
        {
            Assert.IsTrue(register.Learn(Incremented));
            Assert.IsTrue(register.Learn(overtaking));
        }
        else
        {
            Assert.IsTrue(register.Learn(overtaking));
            Assert.IsFalse(register.Learn(Incremented), "A record below the held one was reported as advancing the register.");
        }

        QuePaxaWriteOutcome<int> outcome = await FinishAsync(cluster, write).ConfigureAwait(false);

        Assert.AreEqual(QuePaxaWriteStatus.Committed, outcome.Status);
        Assert.AreEqual(Incremented, outcome.Record);
        Assert.AreEqual(1, counter.Runs);
        Assert.AreSame(overtaking, register.Committed);
        Assert.IsNull(register.Snapshot.WatchedVersion, "The finished call left its version watched.");
        Assert.IsNull(register.Snapshot.WatchedRecord);
    }


    /// <summary>
    /// The version was decided as another writer's record, so the call's own proposal is dead and computing
    /// again on top of the winner is the correct second computation.
    /// </summary>
    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    public async Task AWriteWhoseVersionAnotherRecordWonRecomputesOnTopOfItAndCommitsAtTheNextVersion(int seed)
    {
        InterleavedVersionedQuePaxaCluster<int> cluster = Cluster(seed);
        QuePaxaVersionedRegister<int> register = RegisterFor(cluster, First);
        Counter counter = new();

        Task<QuePaxaWriteOutcome<int>> write = register.WriteAsync(counter.Increment, maxAttempts: 3, TestContext.CancellationToken);
        VersionedValue<int> won = await StrandTheIncrementAndLetTheRivalWinAsync(cluster).ConfigureAwait(false);

        Assert.IsTrue(register.Learn(won));

        QuePaxaWriteOutcome<int> outcome = await FinishAsync(cluster, write).ConfigureAwait(false);

        Assert.AreEqual(2, counter.Runs);
        Assert.AreEqual(QuePaxaWriteStatus.Committed, outcome.Status);
        Assert.AreEqual(Six, outcome.Version);
        Assert.AreEqual(won.Value + 1, outcome.Value);
        Assert.AreEqual(First, outcome.Writer);
        Assert.AreEqual(2, outcome.Attempts);
        Assert.AreEqual(outcome.Record, cluster.HighestCommitted);
    }


    /// <summary>
    /// Two attempts of one call can propose two different records at one version, and the one an earlier attempt
    /// left behind is the call's own as much as the last one is.
    /// </summary>
    [TestMethod]
    public async Task ARecordAnEarlierAttemptOfTheCallProposedIsRecognizedAsItsOwn()
    {
        InterleavedVersionedQuePaxaCluster<int> cluster = Cluster(seed: 1);
        QuePaxaVersionedRegister<int> register = RegisterFor(cluster, First);
        int runs = 0;

        //The first attempt reaches the first host and loses the other two, so it ends undecided and the second
        //attempt computes another value from the same one.
        cluster.Partition(1);
        cluster.Partition(2);
        Task<QuePaxaWriteOutcome<int>> write = register.WriteAsync(current => current + ++runs, maxAttempts: 2, TestContext.CancellationToken);
        while(runs < 2)
        {
            Assert.IsTrue(cluster.Step(), "The schedule emptied before the second attempt began.");
        }

        cluster.HoldRecordRequests(First, Second);
        cluster.HoldRecordRequests(First, Third);
        cluster.Heal(1);
        cluster.Heal(2);

        _ = await StrandTheIncrementAndLetTheRivalCarryItAsync(cluster).ConfigureAwait(false);
        Assert.IsTrue(register.Learn(Incremented));

        QuePaxaWriteOutcome<int> outcome = await FinishAsync(cluster, write).ConfigureAwait(false);

        Assert.AreEqual(2, runs);
        Assert.AreEqual(QuePaxaWriteStatus.Committed, outcome.Status, "The call did not recognize the record its first attempt proposed.");
        Assert.AreEqual(Incremented, outcome.Record);
        Assert.AreEqual(2, outcome.Attempts);
    }


    /// <summary>
    /// The register learns version five while the update that would be proposed there runs. Nothing is sent at
    /// the closed version, and the call computes again on top of what it learned.
    /// </summary>
    /// <param name="closes">Whether the record is learned while the update runs, or left out as the accepted case.</param>
    /// <param name="proposedAt">The one version the first replica sends a record request at.</param>
    [TestMethod]
    [DataRow(true, 6UL)]
    [DataRow(false, 5UL)]
    public async Task AVersionClosedWhileTheUpdateRunsIsNotProposedAt(bool closes, ulong proposedAt)
    {
        InterleavedVersionedQuePaxaCluster<int> cluster = Cluster(seed: 1);
        QuePaxaVersionedRegister<int> register = RegisterFor(cluster, First);
        VersionedValue<int> rival = new(Five, Second, ProposerEpoch.First, 0, Configuration, 110);
        int runs = 0;
        if(closes)
        {
            //The hosts hold the version the register is about to learn, so its next version is servable.
            cluster.Disseminate(rival, [First, Second, Third]);
            cluster.RunUntilStalled();
        }

        Task<QuePaxaWriteOutcome<int>> write = register.WriteAsync(
            current =>
            {
                runs++;
                if(closes && runs == 1)
                {
                    Assert.IsTrue(register.Learn(rival));
                }

                return current + 1;
            },
            maxAttempts: 2,
            TestContext.CancellationToken);
        QuePaxaWriteOutcome<int> outcome = await FinishAsync(cluster, write).ConfigureAwait(false);

        Assert.AreEqual(QuePaxaWriteStatus.Committed, outcome.Status);
        Assert.AreEqual(new RegisterVersion(proposedAt), outcome.Version);
        Assert.AreEqual(closes ? 111 : 11, outcome.Value);
        Assert.AreEqual(closes ? 2 : 1, runs);
        Assert.DoesNotContain(call => call.Sender == First && call.Version != new RegisterVersion(proposedAt), cluster.DeliveredCalls, "A request went to a version that was closed before the first send.");
    }


    /// <summary>
    /// A single attempt that ends undecided leaves a proposal a rival decides, and the next call remembers
    /// nothing of it, so calling again applies the increment a second time. The first outcome carries the record
    /// a caller compares before doing so.
    /// </summary>
    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    public async Task ASecondSingleAttemptCallAppliesANonIdempotentUpdateAgain(int seed)
    {
        InterleavedVersionedQuePaxaCluster<int> cluster = Cluster(seed);
        QuePaxaVersionedRegister<int> register = RegisterFor(cluster, First);

        Task<QuePaxaWriteOutcome<int>> attempt = register.TryWriteAsync(register.Committed!.Value + 1, TestContext.CancellationToken);
        _ = await StrandTheIncrementAndLetTheRivalCarryItAsync(cluster).ConfigureAwait(false);
        QuePaxaWriteOutcome<int> first = await FinishAsync(cluster, attempt).ConfigureAwait(false);

        Assert.AreEqual(QuePaxaWriteStatus.Undecided, first.Status);
        Assert.AreEqual(Five, first.Version);
        Assert.AreSequenceEqual([Incremented], first.Proposed);
        Assert.AreEqual(Incremented, cluster.HighestCommitted, "The undecided proposal was not the one decided, so the second call repeats nothing.");

        Assert.IsTrue(register.Learn(Incremented));
        QuePaxaWriteOutcome<int> second = await FinishAsync(cluster, register.TryWriteAsync(register.Committed.Value + 1, TestContext.CancellationToken)).ConfigureAwait(false);

        Assert.AreEqual(QuePaxaWriteStatus.Committed, second.Status);
        Assert.AreEqual(Six, second.Version);
        Assert.AreEqual(12, second.Value);
    }


    /// <summary>
    /// A single attempt reports what the register learned at its version while it ran: its own record as
    /// committed, and another writer's as the record that superseded it.
    /// </summary>
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ASingleAttemptReportsTheRecordLearnedAtItsVersionWhileItRan(bool carried)
    {
        InterleavedVersionedQuePaxaCluster<int> cluster = Cluster(seed: 1);
        QuePaxaVersionedRegister<int> register = RegisterFor(cluster, First);

        Task<QuePaxaWriteOutcome<int>> attempt = register.TryWriteAsync(11, TestContext.CancellationToken);
        VersionedValue<int> decided = Incremented;
        if(carried)
        {
            _ = await StrandTheIncrementAndLetTheRivalCarryItAsync(cluster).ConfigureAwait(false);
        }
        else
        {
            decided = await StrandTheIncrementAndLetTheRivalWinAsync(cluster).ConfigureAwait(false);
        }

        Assert.IsTrue(register.Learn(decided));
        QuePaxaWriteOutcome<int> outcome = await FinishAsync(cluster, attempt).ConfigureAwait(false);

        Assert.AreEqual(carried ? QuePaxaWriteStatus.Committed : QuePaxaWriteStatus.Superseded, outcome.Status);
        Assert.AreEqual(decided, outcome.Record);
        Assert.AreEqual(Five, outcome.Version);
        Assert.AreEqual(1, outcome.Attempts);
        Assert.IsEmpty(outcome.Proposed);
    }


    /// <summary>
    /// A reconfiguration runs on the same loop, so its own record decided by a rival is recognized rather than
    /// re-applied and answered as a change that was already in place.
    /// </summary>
    [TestMethod]
    public async Task AReconfigurationWhoseRecordARivalDecidedIsAppliedOnce()
    {
        InterleavedVersionedQuePaxaCluster<int> cluster = Cluster(seed: 1);
        QuePaxaVersionedRegister<int> register = RegisterFor(cluster, First);
        VersionedValue<int> installing = Start with { Version = Five, NextConfiguration = Configuration.Without(Third) };
        int runs = 0;

        Task<QuePaxaWriteOutcome<int>> write = register.ReconfigureAsync(
            current =>
            {
                runs++;

                return current.Without(Third);
            },
            maxAttempts: 3,
            TestContext.CancellationToken);
        _ = await StrandTheIncrementAndLetTheRivalCarryItAsync(cluster).ConfigureAwait(false);

        Assert.AreEqual(installing, cluster.HighestCommitted, "The rival did not carry the reconfiguration.");
        Assert.IsTrue(register.Learn(installing));

        QuePaxaWriteOutcome<int> outcome = await FinishAsync(cluster, write).ConfigureAwait(false);

        Assert.AreEqual(1, runs, "The change was applied again on top of its own result.");
        Assert.AreEqual(QuePaxaWriteStatus.Committed, outcome.Status);
        Assert.AreEqual(installing, outcome.Record);
        Assert.AreEqual(1, outcome.Attempts);
    }


    /// <summary>
    /// Two calls on one register propose the same value at one open version. The record that is decided names the
    /// attempt it came from, so the first caller sees that its increment is not the one in the chain, and the
    /// second that its own is.
    /// </summary>
    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    public async Task TwoCallsThatProposeOneValueAtOneVersionTellTheirRecordsApart(int seed)
    {
        InterleavedVersionedQuePaxaCluster<int> cluster = Cluster(seed);
        QuePaxaVersionedRegister<int> register = RegisterFor(cluster, First);
        SetPartitioned(cluster, isPartitioned: true, 0, 1, 2);

        QuePaxaWriteOutcome<int> earlier = await FinishAsync(cluster, register.TryWriteAsync(11, TestContext.CancellationToken)).ConfigureAwait(false);

        Assert.AreEqual(QuePaxaWriteStatus.Undecided, earlier.Status);
        Assert.AreSequenceEqual([Incremented], earlier.Proposed);

        SetPartitioned(cluster, isPartitioned: false, 0, 1, 2);
        QuePaxaWriteOutcome<int> later = await FinishAsync(cluster, register.WriteAsync(static current => current + 1, maxAttempts: 1, TestContext.CancellationToken)).ConfigureAwait(false);

        Assert.AreEqual(QuePaxaWriteStatus.Committed, later.Status);
        Assert.AreEqual(Five, later.Version);
        Assert.AreEqual(11, later.Value);
        Assert.AreEqual(later.Record, cluster.HighestCommitted);
        Assert.DoesNotContain(later.Record!, earlier.Proposed, "The first caller finds a record it did not propose among its own and counts one increment twice.");
        Assert.AreEqual(Incremented with { WriterLane = 1 }, later.Record, "The two records differ in more than the attempt, so the value would have told them apart.");
    }


    /// <summary>
    /// A change that asks for nothing on a later attempt does not report the installed membership while the record
    /// of an earlier attempt can still be decided. The call ends undecided carrying that record, which a rival then
    /// decides.
    /// </summary>
    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    public async Task AChangeThatAsksForNothingAfterProposingEndsWithItsOpenRecord(int seed)
    {
        InterleavedVersionedQuePaxaCluster<int> cluster = Cluster(seed);
        QuePaxaVersionedRegister<int> register = RegisterFor(cluster, First);
        VersionedValue<int> installing = Start with { Version = Five, NextConfiguration = Configuration.Without(Third) };
        int runs = 0;
        SetPartitioned(cluster, isPartitioned: true, 1, 2);

        QuePaxaWriteOutcome<int> outcome = await FinishAsync(
            cluster,
            register.ReconfigureAsync(current => ++runs == 1 ? current.Without(Third) : current, maxAttempts: 3, TestContext.CancellationToken)).ConfigureAwait(false);

        Assert.AreEqual(2, runs, "The call went on after the change asked for nothing.");
        Assert.AreEqual(QuePaxaWriteStatus.Undecided, outcome.Status, "The call reported a membership its own open record can replace.");
        Assert.AreEqual(Five, outcome.Version);
        Assert.IsNull(outcome.Record);
        Assert.AreSequenceEqual([installing], outcome.Proposed);
        Assert.AreEqual(2, outcome.Attempts);

        SetPartitioned(cluster, isPartitioned: false, 1, 2);
        _ = await StrandTheIncrementAndLetTheRivalCarryItAsync(cluster).ConfigureAwait(false);

        Assert.AreEqual(installing, cluster.HighestCommitted, "The open record was not decided, so nothing was in doubt.");
    }


    /// <summary>
    /// A change that asks for nothing once the version of its open record is known to be another writer's reports
    /// the installed membership, because nothing of the call is in doubt.
    /// </summary>
    [TestMethod]
    public async Task AChangeThatAsksForNothingAfterItsRecordLostReportsTheInstalledMembership()
    {
        InterleavedVersionedQuePaxaCluster<int> cluster = Cluster(seed: 1);
        QuePaxaVersionedRegister<int> register = RegisterFor(cluster, First);
        VersionedValue<int> won = new(Five, Second, ProposerEpoch.First, 0, Configuration, 110);
        int runs = 0;
        SetPartitioned(cluster, isPartitioned: true, 1, 2);

        QuePaxaWriteOutcome<int> outcome = await FinishAsync(
            cluster,
            register.ReconfigureAsync(
                current =>
                {
                    runs++;
                    if(runs == 2)
                    {
                        Assert.IsTrue(register.Learn(won));
                    }

                    return runs == 1 ? current.Without(Third) : current;
                },
                maxAttempts: 4,
                TestContext.CancellationToken)).ConfigureAwait(false);

        Assert.AreEqual(3, runs);
        Assert.AreEqual(QuePaxaWriteStatus.Committed, outcome.Status);
        Assert.AreEqual(won, outcome.Record);
        Assert.IsEmpty(outcome.Proposed);
        Assert.AreEqual(2, outcome.Attempts);
        Assert.IsTrue(outcome.Activated);
    }


    /// <summary>
    /// A host's learn of a later version during a round that then decides leaves the register at the later
    /// record with that record's own membership, and the write still reports what its round decided.
    /// </summary>
    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    public async Task ALaterRecordLearnedDuringARoundThatDecidesStaysPairedWithItsOwnMembership(int seed)
    {
        InterleavedVersionedQuePaxaCluster<int> cluster = Cluster(seed);
        QuePaxaVersionedRegister<int> register = RegisterFor(cluster, First);
        VersionedValue<int> later = new(new RegisterVersion(9UL), Second, ProposerEpoch.First, 0, Configuration.Without(Third), 90);

        Task<QuePaxaWriteOutcome<int>> write = register.WriteAsync(static current => current + 1, maxAttempts: 1, TestContext.CancellationToken);

        Assert.IsFalse(write.IsCompleted);
        Assert.IsTrue(register.Learn(later));

        QuePaxaWriteOutcome<int> outcome = await FinishAsync(cluster, write).ConfigureAwait(false);

        Assert.AreEqual(QuePaxaWriteStatus.Committed, outcome.Status);
        Assert.AreEqual(Incremented, outcome.Record);
        Assert.AreSame(later, register.Committed, "The round's own record replaced a later one.");
        Assert.AreSame(later.NextConfiguration, register.ActiveConfiguration);
        Assert.AreSequenceEqual([First, Second], register.LeaderSchedule.Schedule.Order);
        Assert.AreEqual(new RegisterInstance(new RegisterVersion(10UL), later.NextConfiguration, Second, ProposerEpoch.First), register.Instance);
    }


    /// <summary>
    /// Leaves the first replica's version-five round holding the first host's answer alone, and runs a rival whose
    /// quorum is the first two hosts, which decides what the first host holds.
    /// </summary>
    /// <param name="cluster">The bench, on which the first replica's write has started.</param>
    /// <returns>The rival's register, which has learned version five.</returns>
    private async Task<QuePaxaVersionedRegister<int>> StrandTheIncrementAndLetTheRivalCarryItAsync(InterleavedVersionedQuePaxaCluster<int> cluster)
    {
        QuePaxaVersionedRegister<int> rival = StrandTheFirstWriter(cluster);
        cluster.HoldRecordRequests(Second, Third);

        QuePaxaWriteOutcome<int> carried = await FinishRivalAsync(cluster, rival.TryWriteAsync(999, TestContext.CancellationToken)).ConfigureAwait(false);

        Assert.AreEqual(QuePaxaWriteStatus.Superseded, carried.Status, "The rival decided its own record instead of carrying the first writer's.");
        Assert.AreEqual(Five, carried.Version);
        Assert.AreEqual(First, carried.Writer);

        return rival;
    }


    /// <summary>
    /// Leaves the first replica's version-five round holding the first host's answer alone, and runs a rival whose
    /// quorum is the other two hosts, which decides the rival's own record.
    /// </summary>
    /// <param name="cluster">The bench, on which the first replica's write has started.</param>
    /// <returns>The record version five was decided at.</returns>
    private async Task<VersionedValue<int>> StrandTheIncrementAndLetTheRivalWinAsync(InterleavedVersionedQuePaxaCluster<int> cluster)
    {
        QuePaxaVersionedRegister<int> rival = StrandTheFirstWriter(cluster);
        cluster.HoldRecordRequests(Second, First);

        QuePaxaWriteOutcome<int> won = await FinishRivalAsync(cluster, rival.TryWriteAsync(110, TestContext.CancellationToken)).ConfigureAwait(false);

        Assert.AreEqual(QuePaxaWriteStatus.Committed, won.Status);
        Assert.AreEqual(Five, won.Version);

        return won.Record!;
    }


    /// <summary>Delivers the first replica's requests to the first host, holds the others, and creates the rival.</summary>
    private static QuePaxaVersionedRegister<int> StrandTheFirstWriter(InterleavedVersionedQuePaxaCluster<int> cluster)
    {
        cluster.HoldRecordRequests(First, Second);
        cluster.HoldRecordRequests(First, Third);
        cluster.RunUntilStalled();

        Assert.IsGreaterThan(0, cluster.RecordRequestsAt(First), "The first writer reached no host, so it left nothing to carry.");

        return RegisterFor(cluster, Second);
    }


    /// <summary>Writes one hundred more than the committed value as <paramref name="rival"/>.</summary>
    /// <returns>The decided record.</returns>
    private async Task<VersionedValue<int>> AddOnTopAsync(InterleavedVersionedQuePaxaCluster<int> cluster, QuePaxaVersionedRegister<int> rival)
    {
        QuePaxaWriteOutcome<int> added = await FinishRivalAsync(cluster, rival.WriteAsync(static current => current + 100, maxAttempts: 1, TestContext.CancellationToken)).ConfigureAwait(false);

        Assert.AreEqual(QuePaxaWriteStatus.Committed, added.Status);

        return added.Record!;
    }


    /// <summary>Runs the rival's write to its end while the first writer's requests stay held.</summary>
    private static async Task<QuePaxaWriteOutcome<int>> FinishRivalAsync(InterleavedVersionedQuePaxaCluster<int> cluster, Task<QuePaxaWriteOutcome<int>> write)
    {
        cluster.RunUntilStalled();

        Assert.IsTrue(write.IsCompleted, "The rival did not finish without the held requests.");

        return await write.ConfigureAwait(false);
    }


    /// <summary>Releases the first writer's requests and runs its write to its end.</summary>
    private static async Task<QuePaxaWriteOutcome<int>> FinishAsync(InterleavedVersionedQuePaxaCluster<int> cluster, Task<QuePaxaWriteOutcome<int>> write)
    {
        cluster.ReleaseRecordRequests(First, Second);
        cluster.ReleaseRecordRequests(First, Third);
        cluster.RunToQuiescence([write]);

        return await write.ConfigureAwait(false);
    }


    /// <summary>Partitions or heals the hosts at <paramref name="hosts"/>.</summary>
    private static void SetPartitioned(InterleavedVersionedQuePaxaCluster<int> cluster, bool isPartitioned, params ReadOnlySpan<int> hosts)
    {
        foreach(int host in hosts)
        {
            if(isPartitioned)
            {
                cluster.Partition(host);
            }
            else
            {
                cluster.Heal(host);
            }
        }
    }


    private static InterleavedVersionedQuePaxaCluster<int> Cluster(int seed)
    {
        QuePaxaLeaderSchedule schedule = new(HedgingSchedule.Create([First, Second, Third], TimeSpan.FromMilliseconds(40)));

        return new InterleavedVersionedQuePaxaCluster<int>(schedule, 3, seed, Start);
    }


    private static QuePaxaVersionedRegister<int> RegisterFor(InterleavedVersionedQuePaxaCluster<int> cluster, ReplicaId self)
    {
        QuePaxaVersionedRegister<int> register = cluster.CreateRegister(self, AttemptsPerRecorder);

        Assert.IsTrue(register.Learn(Start));

        return register;
    }


    private static ReplicaId Replica(byte id)
    {
        Span<byte> buffer = stackalloc byte[ReplicaId.Size];
        buffer[0] = id;

        return ReplicaId.FromSpan(buffer);
    }


    /// <summary>The increment, counting how often it was computed.</summary>
    private sealed class Counter
    {
        /// <summary>How many times the increment was computed.</summary>
        public int Runs { get; private set; }


        /// <summary>Computes the increment.</summary>
        /// <param name="current">The value to increment.</param>
        /// <returns>One more than <paramref name="current"/>.</returns>
        public int Increment(int current)
        {
            Runs++;

            return current + 1;
        }
    }
}
