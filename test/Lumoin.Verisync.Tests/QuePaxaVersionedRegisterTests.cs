using Lumoin.Verisync.Core;
using Microsoft.Extensions.Time.Testing;
using System.Collections.Immutable;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// The versioned register's suite. The subjects are the three outcomes a write can establish and how each is
/// retried, the two-part commit test, the hedging the leader schedule drives, and the guards that keep one
/// proposal key to one value.
/// </summary>
[TestClass]
internal sealed class QuePaxaVersionedRegisterTests
{
    private const int AttemptsPerRecorder = 2;

    public TestContext TestContext { get; set; } = null!;

    private static ReplicaId First { get; } = Replica(1);
    private static ReplicaId Second { get; } = Replica(2);
    private static ReplicaId Third { get; } = Replica(3);
    private static ReplicaId Fourth { get; } = Replica(4);
    private static ReplicaId Stranger { get; } = Replica(9);

    private static TimeSpan BaseDelay { get; } = TimeSpan.FromMilliseconds(40);

    /// <summary>
    /// The per-member patience the deadline rows spend. It is measured on a fake clock, so the value only has
    /// to be one a test can advance past exactly.
    /// </summary>
    private static TimeSpan ProbeDeadline { get; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The membership a register over this suite's agreed order stamps on its records, so a record built here
    /// compares equal to one the register wrote.
    /// </summary>
    private static QuePaxaConfiguration Configuration { get; } = QuePaxaConfiguration.CreateGenesis(Membership.Of(First, Second, Third));

    /// <summary>A membership over the same replicas in the same order on a different chain.</summary>
    private static QuePaxaConfiguration ForeignChain { get; } = QuePaxaConfiguration.CreateGenesis(Membership.Of(First, Second, Stranger)).Without(Stranger).With(Membership.Member(Third));

    /// <summary>The epoch a register of this suite carries when it stands for one rebuilt after a restart.</summary>
    private static ProposerEpoch Restarted { get; } = new(7UL);

    private static int[] LaneZero { get; } = [0];
    private static int[] LanesZeroAndOne { get; } = [0, 1];
    private static int[] LanesZeroToTwo { get; } = [0, 1, 2];


    /// <summary>
    /// The decision step is asserted because a commit at phase two would satisfy every other assertion here.
    /// </summary>
    [TestMethod]
    public async Task TheBootstrapLeaderCommitsTheFirstVersionOnTheFastPath()
    {
        VersionedQuePaxaCluster<string> cluster = new(Schedule(), 3);
        QuePaxaVersionedRegister<string> register = Register(cluster, First);

        QuePaxaWriteOutcome<string> outcome = await register.TryWriteAsync("a", TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(QuePaxaWriteStatus.Committed, outcome.Status);
        Assert.AreEqual(RegisterVersion.First, outcome.Version);
        Assert.AreEqual("a", outcome.Value);
        Assert.AreEqual(First, outcome.Writer);
        Assert.IsTrue(outcome.TookFastPath);
        Assert.AreEqual(RecorderStep.RoundOnePhaseZero, outcome.DecidedAt);
        Assert.AreEqual(1, outcome.Attempts);
        Assert.IsTrue(outcome.Activated);
    }


    /// <summary>
    /// A register rebuilt after a restart cannot make one version decide two records. The register it replaced
    /// left its reserved proposal at one recorder and stopped, the rebuilt one writes another value over the
    /// other two, and a third proposer then acts on a quorum that holds both proposals.
    /// </summary>
    /// <remarks>
    /// The quorum each writer acts on is chosen by partition and the priorities are scripted, so the schedule is
    /// the same on every run. The third proposer's quorum answers in host order, so the abandoned proposal is the
    /// first one it folds, which is the order that spreads that proposal when both carry one key.
    /// </remarks>
    [TestMethod]
    public async Task ARestartedRegisterCannotDecideASecondRecordAtTheVersionItsPredecessorProposedAt()
    {
        VersionedQuePaxaCluster<string> cluster = new(Schedule(TimeSpan.Zero), 3);

        //The bootstrap leader's reserved proposal reaches the first host only, and the process stops there.
        cluster.Partition(1);
        cluster.Partition(2);

        QuePaxaVersionedRegister<string> stopped = Register(cluster, First, baseDelay: TimeSpan.Zero, epoch: ProposerEpoch.First);
        QuePaxaWriteOutcome<string> abandoned = await stopped.TryWriteAsync("x", TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(QuePaxaWriteStatus.Undecided, abandoned.Status);

        int beforeRestart = cluster.Recorded.Count;

        //The rebuilt register writes another value and reaches the two hosts that never saw the first one.
        cluster.Heal(1);
        cluster.Heal(2);
        cluster.Partition(0);

        QuePaxaVersionedRegister<string> restarted = Register(cluster, First, baseDelay: TimeSpan.Zero, epoch: Restarted, drawPriority: static () => new ProposalPriority(10));
        QuePaxaWriteOutcome<string> rewritten = await restarted.TryWriteAsync("y", TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(QuePaxaWriteStatus.Committed, rewritten.Status);

        int beforeThird = cluster.Recorded.Count;

        //The third proposer reaches the first two hosts, which hold one proposal each.
        cluster.Heal(0);
        cluster.Partition(2);

        QuePaxaVersionedRegister<string> third = Register(cluster, Second, baseDelay: TimeSpan.Zero, drawPriority: static () => new ProposalPriority(20));
        QuePaxaWriteOutcome<string> observed = await third.TryWriteAsync("z", TestContext.CancellationToken).ConfigureAwait(false);

        TestContext.WriteLine($"restarted decided '{rewritten.Value}', third decided '{observed.Value}'");

        //Agreement is asserted before anything about the keys, so a reused epoch is reported as what it costs.
        VersionedValue<string>[] decided = [.. new[] { rewritten.Record, observed.Record }.OfType<VersionedValue<string>>()];

        Assert.HasCount(2, decided, "The third proposer decided nothing, so the schedule compared one record with nothing.");
        Assert.AreEqual(decided[0], decided[1], "Version one has two decided records.");

        ProposalKey[] predecessorKeys = [.. cluster.Recorded.Take(beforeRestart).Select(entry => entry.Key).Distinct()];
        ProposalKey[] restartedKeys = [.. cluster.Recorded.Take(beforeThird).Skip(beforeRestart).Select(entry => entry.Key).Distinct()];

        Assert.AreSequenceEqual([new ProposalKey(ProposalPriority.Reserved, ProposerLane.For(First))], predecessorKeys);
        Assert.AreSequenceEqual([new ProposalKey(new ProposalPriority(10), ProposerLane.For(First, Restarted))], restartedKeys, "The restarted register proposed under a key other than its own epoch's, or claimed the reserved priority.");
    }


    /// <summary>
    /// A restart costs the fast path once. The rebuilt register's first write takes the ordinary phases, and the
    /// version after the one it decides is its own to lead, on the reserved priority at the round's first step.
    /// </summary>
    [TestMethod]
    public async Task ARestartedRegisterLeadsTheVersionAfterItsOwnRecordAndDecidesItAtTheFirstStep()
    {
        VersionedQuePaxaCluster<string> cluster = new(Schedule(), 3);
        QuePaxaVersionedRegister<string> stopped = Register(cluster, First);

        QuePaxaWriteOutcome<string> before = await stopped.TryWriteAsync("a", TestContext.CancellationToken).ConfigureAwait(false);

        Assert.IsTrue(before.TookFastPath);
        cluster.LearnAll(before.Record!);

        QuePaxaVersionedRegister<string> restarted = Register(cluster, First, epoch: Restarted);
        Assert.IsTrue(restarted.Learn(before.Record!));
        Assert.AreEqual(Restarted, restarted.Epoch);

        QuePaxaWriteOutcome<string> first = await restarted.TryWriteAsync("b", TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(QuePaxaWriteStatus.Committed, first.Status);
        Assert.IsFalse(first.TookFastPath, "The restarted register led the instance it restarted into.");
        Assert.AreEqual(Restarted, first.Record!.WriterEpoch);
        cluster.LearnAll(first.Record);

        Assert.AreEqual(new RegisterInstance(new RegisterVersion(3UL), cluster.Genesis, First, Restarted), restarted.Instance);

        int beforeSecond = cluster.Recorded.Count;
        QuePaxaWriteOutcome<string> second = await restarted.TryWriteAsync("c", TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(QuePaxaWriteStatus.Committed, second.Status);
        Assert.AreEqual(new RegisterVersion(3UL), second.Version);
        Assert.IsTrue(second.TookFastPath, "The restarted register did not lead the version after its own record.");
        Assert.AreEqual(RecorderStep.RoundOnePhaseZero, second.DecidedAt);
        Assert.AreSequenceEqual(
            [new ProposalKey(ProposalPriority.Reserved, ProposerLane.For(First, Restarted))],
            cluster.Recorded.Skip(beforeSecond).Select(entry => entry.Key).Distinct());
    }


    /// <summary>
    /// The register a restart replaced leads nothing once its successor's record is decided: it makes no reserved
    /// claim of its own, and a recorder handed one in its name records it at the lowest ordinary priority.
    /// </summary>
    [TestMethod]
    public async Task TheReplacedRegisterCannotClaimTheVersionItsSuccessorLeads()
    {
        VersionedQuePaxaCluster<string> cluster = new(Schedule(), 3);
        QuePaxaVersionedRegister<string> replaced = Register(cluster, First, drawPriority: static () => new ProposalPriority(10));
        QuePaxaVersionedRegister<string> successor = Register(cluster, First, epoch: Restarted);

        QuePaxaWriteOutcome<string> decided = await successor.TryWriteAsync("a", TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(QuePaxaWriteStatus.Committed, decided.Status);
        cluster.LearnAll(decided.Record!);
        Assert.IsTrue(replaced.Learn(decided.Record!));

        //The two claims differ in the epoch alone and each meets a host whose instance is unwritten, so the
        //epoch is what one is declined on and the other honoured on.
        RegisterVersion next = new(2UL);
        VersionedRecordReply<VersionedValue<string>> declined = cluster.Host(1).Handle(ReservedClaim(next, ProposerEpoch.First));
        VersionedRecordReply<VersionedValue<string>> honoured = cluster.Host(2).Handle(ReservedClaim(next, Restarted));

        Assert.AreEqual(ProposalPriority.Lowest, declined.Reply.First.Key.Priority, "A recorder honoured the replaced register's reserved claim.");
        Assert.AreEqual(ProposalPriority.Reserved, honoured.Reply.First.Key.Priority);

        //The replaced register reaches the first host alone, so every key it sends is one of its own.
        cluster.Partition(1);
        cluster.Partition(2);
        int before = cluster.Recorded.Count;
        _ = await replaced.TryWriteAsync("b", TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreSequenceEqual(
            [new ProposalKey(new ProposalPriority(10), ProposerLane.For(First))],
            cluster.Recorded.Skip(before).Select(entry => entry.Key).Distinct());
    }


    /// <summary>
    /// A record that agrees with this register's own in everything but the epoch is another register's, so the
    /// write is reported superseded although the winner names this replica and carries the same value.
    /// </summary>
    [TestMethod]
    public async Task AWriteWonByAnotherEpochOfTheSameReplicaIsSupersededEvenWithTheSameValue()
    {
        VersionedQuePaxaCluster<string> cluster = new(Schedule(), 3);
        QuePaxaVersionedRegister<string> stopped = Register(cluster, First);
        QuePaxaVersionedRegister<string> restarted = Register(cluster, First, epoch: Restarted);

        QuePaxaWriteOutcome<string> won = await stopped.TryWriteAsync("same", TestContext.CancellationToken).ConfigureAwait(false);
        QuePaxaWriteOutcome<string> outcome = await restarted.TryWriteAsync("same", TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(QuePaxaWriteStatus.Committed, won.Status);
        Assert.AreEqual(QuePaxaWriteStatus.Superseded, outcome.Status);
        Assert.AreEqual(First, outcome.Writer);
        Assert.AreEqual(ProposerEpoch.First, outcome.Record!.WriterEpoch);
    }


    [TestMethod]
    public async Task TheFastPathSurvivesThreeConsecutiveVersionsAsTheLeaderRotatesToEachWriter()
    {
        VersionedQuePaxaCluster<string> cluster = new(Schedule(), 3);
        QuePaxaVersionedRegister<string> register = Register(cluster, First);

        for(int version = 1; version <= 3; version++)
        {
            QuePaxaWriteOutcome<string> outcome = await register.TryWriteAsync($"v{version}", TestContext.CancellationToken).ConfigureAwait(false);

            Assert.AreEqual(QuePaxaWriteStatus.Committed, outcome.Status);
            Assert.AreEqual(new RegisterVersion((ulong)version), outcome.Version);
            Assert.IsTrue(outcome.TookFastPath, $"Version {version} did not take the fast path, so the rotation lost the leader its reserved claim.");

            //Without dissemination the hosts stay on the version just decided and decline the next one.
            cluster.LearnAll(new VersionedValue<string>(outcome.Version, outcome.Writer!.Value, outcome.Record!.WriterEpoch, outcome.Record!.WriterLane, Configuration, outcome.Value!));
        }

        Assert.AreEqual(new RegisterVersion(3UL), register.Committed!.Version);
    }


    /// <summary>
    /// The change function records its input because a retry re-proposing the original value would still pass.
    /// </summary>
    [TestMethod]
    public async Task ASupersededWriteAdoptsTheWinnerAndRecomputesFromIt()
    {
        VersionedQuePaxaCluster<string> cluster = new(Schedule(), 3);
        FakeTimeProvider clock = new();
        QuePaxaVersionedRegister<string> other = Register(cluster, Second, clock);

        //The retry has nowhere to go until the version that beat it has reached the hosts.
        QuePaxaVersionedRegister<string> register = Register(cluster, First, clock, publish: (committed, _, _) =>
        {
            cluster.LearnAll(committed);

            return ValueTask.CompletedTask;
        });

        Task<QuePaxaWriteOutcome<string>> delayed = other.TryWriteAsync("theirs", TestContext.CancellationToken);
        clock.Advance(BaseDelay);
        QuePaxaWriteOutcome<string> theirs = await delayed.ConfigureAwait(false);

        Assert.AreEqual(QuePaxaWriteStatus.Committed, theirs.Status);

        List<string?> seen = [];
        Task<QuePaxaWriteOutcome<string>> retried = register.WriteAsync(
            current =>
            {
                seen.Add(current);

                return $"{current ?? "<none>"}+mine";
            },
            maxAttempts: 2,
            TestContext.CancellationToken);

        //The version after a write of the second replica puts the first one last in the order. The in-memory hosts
        //answer synchronously, so the retry is already parked on that delay here.
        Assert.IsFalse(retried.IsCompleted, "The retry did not park on its hedging delay.");
        clock.Advance(2 * BaseDelay);
        QuePaxaWriteOutcome<string> outcome = await retried.ConfigureAwait(false);

        Assert.AreSequenceEqual(new string?[] { null, "theirs" }, seen);
        Assert.AreEqual(QuePaxaWriteStatus.Committed, outcome.Status);
        Assert.AreEqual("theirs+mine", outcome.Value);
        Assert.AreEqual(First, outcome.Writer);
        Assert.AreEqual(new RegisterVersion(2UL), outcome.Version);
        Assert.AreEqual(2, outcome.Attempts);
    }


    [TestMethod]
    public async Task ASupersededWriteReportsTheWinnersRecordRatherThanFailing()
    {
        VersionedQuePaxaCluster<string> cluster = new(Schedule(), 3);
        FakeTimeProvider clock = new();
        QuePaxaVersionedRegister<string> other = Register(cluster, Second, clock);
        QuePaxaVersionedRegister<string> register = Register(cluster, First);

        Task<QuePaxaWriteOutcome<string>> delayed = other.TryWriteAsync("theirs", TestContext.CancellationToken);
        clock.Advance(BaseDelay);
        _ = await delayed.ConfigureAwait(false);

        QuePaxaWriteOutcome<string> outcome = await register.TryWriteAsync("mine", TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(QuePaxaWriteStatus.Superseded, outcome.Status);
        Assert.IsFalse(outcome.IsCommitted);
        Assert.AreEqual("theirs", outcome.Value);
        Assert.AreEqual(Second, outcome.Writer);

        //A single attempt and no retry is what separates the two entry points.
        Assert.AreEqual(1, outcome.Attempts);
        Assert.AreEqual(new RegisterVersion(2UL), register.NextVersion);
    }


    /// <summary>
    /// An undecided proposal may be decided later, so treating it as a conflict would abandon a live write.
    /// </summary>
    /// <remarks>
    /// Two of three hosts are partitioned so the quorum is missed while the third still records what it was
    /// asked, which is what lets the lanes be read rather than inferred from the attempt count.
    /// </remarks>
    [TestMethod]
    public async Task AnUndecidedWriteRetriesAtTheSameVersionOnAFreshLane()
    {
        VersionedQuePaxaCluster<string> cluster = new(Schedule(), 3);
        cluster.Partition(1);
        cluster.Partition(2);

        QuePaxaVersionedRegister<string> register = Register(cluster, First);

        List<string?> seen = [];
        QuePaxaWriteOutcome<string> outcome = await register.WriteAsync(
            current =>
            {
                seen.Add(current);

                return "a";
            },
            maxAttempts: 3,
            TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(QuePaxaWriteStatus.Undecided, outcome.Status);
        Assert.AreEqual(3, outcome.Attempts);
        Assert.AreEqual(RegisterVersion.First, outcome.Version);

        Assert.AreSequenceEqual(new string?[] { null, null, null }, seen);
        Assert.IsNull(register.Committed);

        Assert.AreSequenceEqual(
            LanesZeroToTwo,
            LanesAt(cluster, RegisterVersion.First, First),
            "The three attempts did not run on three distinct lanes, so two proposals shared a key at one version.");
    }


    /// <summary>
    /// The lane is a property of the register and the version rather than of the call, so a caller cannot put
    /// a second value under the first attempt's key by calling the single-attempt entry point again.
    /// </summary>
    /// <remarks>
    /// For the version's leader the key is the reserved priority on lane zero and so is identical whatever the
    /// value, which makes reuse a silent divergence rather than a detectable one.
    /// </remarks>
    [TestMethod]
    public async Task ASecondSingleAttemptWriteAtAnUndecidedVersionRunsOnAFreshLane()
    {
        VersionedQuePaxaCluster<string> cluster = new(Schedule(), 3);
        cluster.Partition(1);
        cluster.Partition(2);

        QuePaxaVersionedRegister<string> register = Register(cluster, First);

        QuePaxaWriteOutcome<string> first = await register.TryWriteAsync("a", TestContext.CancellationToken).ConfigureAwait(false);
        QuePaxaWriteOutcome<string> second = await register.TryWriteAsync("b", TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(QuePaxaWriteStatus.Undecided, first.Status);
        Assert.AreEqual(QuePaxaWriteStatus.Undecided, second.Status);
        Assert.AreEqual(RegisterVersion.First, first.Version);
        Assert.AreEqual(RegisterVersion.First, second.Version);

        Assert.AreSequenceEqual(
            LanesZeroAndOne,
            LanesAt(cluster, RegisterVersion.First, First),
            "The second call reused the first attempt's lane, so one proposal key named two values.");
    }


    /// <summary>
    /// A superseded attempt runs at a version this register has never proposed at, so its lane counter starts
    /// again rather than continuing.
    /// </summary>
    /// <remarks>
    /// Without this the lane would climb across versions and the reserved priority, which is granted to lane
    /// zero alone, would be unreachable after the first retry.
    /// </remarks>
    [TestMethod]
    public async Task TheLaneCounterStartsAgainAtAVersionThisRegisterHasNotProposedAt()
    {
        VersionedQuePaxaCluster<string> cluster = new(Schedule(), 3);
        FakeTimeProvider clock = new();
        QuePaxaVersionedRegister<string> other = Register(cluster, Second, clock);
        QuePaxaVersionedRegister<string> register = Register(cluster, First, clock, publish: (committed, _, _) =>
        {
            cluster.LearnAll(committed);

            return ValueTask.CompletedTask;
        });

        Task<QuePaxaWriteOutcome<string>> delayed = other.TryWriteAsync("theirs", TestContext.CancellationToken);
        clock.Advance(BaseDelay);
        _ = await delayed.ConfigureAwait(false);

        Task<QuePaxaWriteOutcome<string>> retried = register.WriteAsync(
            current => $"{current ?? "<none>"}+mine",
            maxAttempts: 2,
            TestContext.CancellationToken);

        //The in-memory hosts answer synchronously, so the retry is already parked on its hedging delay here.
        Assert.IsFalse(retried.IsCompleted, "The retry did not park on its hedging delay.");
        clock.Advance(2 * BaseDelay);
        QuePaxaWriteOutcome<string> outcome = await retried.ConfigureAwait(false);

        Assert.AreEqual(QuePaxaWriteStatus.Committed, outcome.Status);
        Assert.AreEqual(new RegisterVersion(2UL), outcome.Version);

        Assert.AreSequenceEqual(LaneZero, LanesAt(cluster, RegisterVersion.First, First), "The superseded attempt did not run on lane zero.");
        Assert.AreSequenceEqual(LaneZero, LanesAt(cluster, new RegisterVersion(2UL), First), "The attempt at the next version continued the previous version's lane counter.");
    }


    [TestMethod]
    public async Task ALaterWriterWaitsItsHedgingDelayAndTheLeaderDoesNot()
    {
        VersionedQuePaxaCluster<string> cluster = new(Schedule(), 3);
        FakeTimeProvider clock = new();
        QuePaxaVersionedRegister<string> later = Register(cluster, Third, clock);

        Assert.AreEqual(2 * BaseDelay, later.Delay!.Value);

        Task<QuePaxaWriteOutcome<string>> pending = later.TryWriteAsync("y", TestContext.CancellationToken);

        Assert.AreEqual(0, cluster.Served[0]);

        clock.Advance(2 * BaseDelay);
        QuePaxaWriteOutcome<string> outcome = await pending.ConfigureAwait(false);

        Assert.IsTrue(outcome.Activated);
        Assert.AreEqual(QuePaxaWriteStatus.Committed, outcome.Status);

        QuePaxaVersionedRegister<string> leader = Register(cluster, First, clock);

        Assert.AreEqual(TimeSpan.Zero, leader.Delay!.Value);
    }


    [TestMethod]
    public async Task ADelayedWriterStandsDownWhenTheVersionIsAlreadyCommitted()
    {
        VersionedQuePaxaCluster<string> cluster = new(Schedule(), 3);
        FakeTimeProvider clock = new();
        QuePaxaVersionedRegister<string> later = Register(cluster, Third, clock, _ => new ValueTask<RegisterVersion>(RegisterVersion.First));

        Task<QuePaxaWriteOutcome<string>> pending = later.TryWriteAsync("y", TestContext.CancellationToken);
        clock.Advance(2 * BaseDelay);
        QuePaxaWriteOutcome<string> outcome = await pending.ConfigureAwait(false);

        Assert.IsFalse(outcome.Activated);
        Assert.AreEqual(QuePaxaWriteStatus.Undecided, outcome.Status);
        Assert.AreEqual(0, cluster.Served[0], "A writer that stood down still sent a request.");
    }


    /// <summary>
    /// This is the only vector that fails if the stand-down is hoisted out of the delay guard.
    /// </summary>
    [TestMethod]
    public async Task AZeroBaseDelayActivatesEveryWriterEvenWhenTheVersionIsReportedCommitted()
    {
        VersionedQuePaxaCluster<string> cluster = new(Schedule(TimeSpan.Zero), 3);
        FakeTimeProvider clock = new();
        QuePaxaVersionedRegister<string> later = Register(cluster, Third, clock, _ => new ValueTask<RegisterVersion>(RegisterVersion.First), TimeSpan.Zero);

        QuePaxaWriteOutcome<string> outcome = await later.TryWriteAsync("y", TestContext.CancellationToken).ConfigureAwait(false);

        Assert.IsTrue(outcome.Activated);
        Assert.AreEqual(QuePaxaWriteStatus.Committed, outcome.Status);
    }


    /// <summary>
    /// This pins the liveness cost that the single-live-instance rule pays for its safety.
    /// </summary>
    [TestMethod]
    public async Task AWriteReachesAQuorumOnlyWhereThePreviousVersionHasBeenDisseminated()
    {
        VersionedQuePaxaCluster<string> cluster = new(Schedule(), 3);
        QuePaxaVersionedRegister<string> register = Register(cluster, First);

        QuePaxaWriteOutcome<string> first = await register.TryWriteAsync("a", TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(QuePaxaWriteStatus.Committed, first.Status);

        VersionedValue<string> committed = new(first.Version, first.Writer!.Value, first.Record!.WriterEpoch, first.Record!.WriterLane, Configuration, first.Value!);

        //One host learns, which leaves the quorum one short: two of three must serve.
        _ = cluster.LearnAt(0, committed);

        QuePaxaWriteOutcome<string> starved = await register.TryWriteAsync("b", TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(QuePaxaWriteStatus.Undecided, starved.Status);
        Assert.IsNotEmpty(cluster.Declined);

        _ = cluster.LearnAt(1, committed);

        QuePaxaWriteOutcome<string> served = await register.TryWriteAsync("b", TestContext.CancellationToken).ConfigureAwait(false);

        //The quorum decides the record the starved call left at the first member. That record carries the same
        //value on another lane, so the later call reports it as superseding its own.
        Assert.AreEqual(QuePaxaWriteStatus.Superseded, served.Status);
        Assert.AreEqual(starved.Proposed.Single(), served.Record);
        Assert.AreEqual(new RegisterVersion(2UL), served.Version);
    }


    /// <summary>
    /// Counting a reply from another instance would decide on a set that is a minority of the instance it
    /// names.
    /// </summary>
    [TestMethod]
    public async Task AVersionSwappingTransportYieldsNoDecisionRatherThanAWrongOne()
    {
        VersionedQuePaxaCluster<string> cluster = new(Schedule(), 3);
        QuePaxaVersionedRegister<string> register = Register(cluster, First, resolve: member =>
        {
            VersionedRecorderEndpointDelegate<VersionedValue<string>> inner = cluster.Resolve(member);

            return async (request, token) =>
            {
                VersionedRecordReply<VersionedValue<string>> reply = await inner(request, token).ConfigureAwait(false);

                return reply with { Version = reply.Version.Next() };
            };
        });

        QuePaxaWriteOutcome<string> outcome = await register.TryWriteAsync("a", TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(QuePaxaWriteStatus.Undecided, outcome.Status);
    }


    /// <summary>
    /// Two slots answered by one host would count one replica twice, and a quorum counted over distinct
    /// members is what majority intersection rests on.
    /// </summary>
    /// <remarks>
    /// Two of the three slots are pointed at the first host, so an unchecked register sees three answers where
    /// one replica answered and commits on a minority of one.
    /// </remarks>
    [TestMethod]
    public async Task AReplyFromAMemberOtherThanTheOneAddressedIsRefusedRatherThanCounted()
    {
        VersionedQuePaxaCluster<string> cluster = new(Schedule(), 3);
        QuePaxaVersionedRegister<string> register = Register(cluster, First, resolve: _ => cluster.Resolve(First));

        QuePaxaWriteOutcome<string> outcome = await register.TryWriteAsync("a", TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(QuePaxaWriteStatus.Undecided, outcome.Status);
        Assert.IsNull(register.Committed);

        //The one honest slot did answer, so the write failed on the identity of the other two rather than on
        //a transport that carried nothing.
        Assert.IsGreaterThan(0, cluster.Served[0]);
        Assert.AreEqual(0, cluster.Served[1]);
        Assert.AreEqual(0, cluster.Served[2]);
    }


    /// <summary>
    /// A reply carrying the addressed member under another store is refused on the same comparison, because a
    /// store the membership never admitted filling a slot of a quorum is the majority intersection failing at
    /// a member rather than at an arithmetic.
    /// </summary>
    /// <remarks>
    /// Every rewritten reply names the member the slot was addressed to, so the mis-wiring arm provably
    /// cannot fire and only the store comparison can refuse them. The hosts do serve — the counts below say
    /// so — which is what separates this from a transport that carried nothing, and it is what a register
    /// comparing only replicas would count into a commit.
    /// </remarks>
    [TestMethod]
    public async Task AReplyCarryingTheAddressedMemberUnderAnotherStoreIsRefusedRatherThanCounted()
    {
        VersionedQuePaxaCluster<string> cluster = new(Schedule(), 3);
        QuePaxaVersionedRegister<string> register = Register(cluster, First, resolve: member =>
        {
            VersionedRecorderEndpointDelegate<VersionedValue<string>> inner = cluster.Resolve(member);

            return async (request, token) =>
            {
                VersionedRecordReply<VersionedValue<string>> reply = await inner(request, token).ConfigureAwait(false);

                return reply with { Recorder = Membership.Restored(member) };
            };
        });

        QuePaxaWriteOutcome<string> outcome = await register.TryWriteAsync("a", TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(QuePaxaWriteStatus.Undecided, outcome.Status);
        Assert.IsNull(register.Committed);

        //Every host answered, so the write failed on the store each answer named and not on silence.
        Assert.IsGreaterThan(0, cluster.Served[0]);
        Assert.IsGreaterThan(0, cluster.Served[1]);
        Assert.IsGreaterThan(0, cluster.Served[2]);
    }


    /// <summary>
    /// A reply carrying another member's identity is refused on a retransmission exactly as it is on a first
    /// send, so a mis-answering recorder concludes as unavailability inside the attempt budget.
    /// </summary>
    /// <remarks>
    /// The neighbouring row points two slots at one host, so the mis-wiring is in the resolver and those hosts
    /// never serve at all. Here the wiring is honest and the hosts do serve: each mis-answering member drops
    /// its first send without answering, which is the only way the proposer spends a retransmission on it, and
    /// answers the retransmission with a rewritten identity. A register that checked identity only on a first
    /// send would count both retransmitted replies and commit on three answers against a quorum of two, so the
    /// undecided outcome fires on the identity rule and on nothing else — the dropped first sends alone cannot
    /// produce it.
    /// </remarks>
    [TestMethod]
    public async Task AMismatchedIdentityIsRefusedOnARetransmissionAsWellAsOnAFirstSend()
    {
        VersionedQuePaxaCluster<string> cluster = new(Schedule(), 3);

        //The counter lives outside the resolver because the resolver is invoked once per member per attempt,
        //so state kept inside it would reset before the retransmission it is counting.
        Dictionary<ReplicaId, int> sends = new() { [Second] = 0, [Third] = 0 };

        QuePaxaVersionedRegister<string> register = Register(cluster, First, resolve: member =>
        {
            VersionedRecorderEndpointDelegate<VersionedValue<string>> inner = cluster.Resolve(member);
            if(member.Equals(First))
            {
                return inner;
            }

            return async (request, token) =>
            {
                if(sends[member]++ == 0)
                {
                    throw new IOException("The first send to this member is dropped, so the proposer spends a retransmission on it.");
                }

                VersionedRecordReply<VersionedValue<string>> reply = await inner(request, token).ConfigureAwait(false);

                return reply with { Recorder = Membership.Member(First) };
            };
        });

        QuePaxaWriteOutcome<string> outcome = await register.TryWriteAsync("a", TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(QuePaxaWriteStatus.Undecided, outcome.Status);
        Assert.IsNull(register.Committed);
        Assert.IsNull(outcome.Record);

        //A retransmission was actually spent on each mis-answering member, and each host actually answered it,
        //so the refusal was taken against a reply that existed rather than against a transport that carried
        //nothing.
        Assert.IsGreaterThan(1, sends[Second]);
        Assert.IsGreaterThan(1, sends[Third]);
        Assert.IsGreaterThan(0, cluster.Served[1]);
        Assert.IsGreaterThan(0, cluster.Served[2]);
    }


    /// <summary>
    /// A round that decided a record carrying another version faults the write rather than being adopted.
    /// </summary>
    /// <remarks>
    /// The envelope guards refuse a transport that mis-answers the wrapper, and this is the arm they cannot
    /// see: every envelope is honest while the record inside each gathered proposal carries another version,
    /// so the round concludes a decision the instance was never addressed with. The write faults before
    /// adoption, because a misrouted decision let into the committed state would set the next instance's
    /// leader.
    /// </remarks>
    [TestMethod]
    public async Task ADecisionCarryingAnotherVersionFaultsTheWriteRatherThanBeingAdopted()
    {
        VersionedQuePaxaCluster<string> cluster = new(Schedule(), 3);
        QuePaxaVersionedRegister<string> register = Register(cluster, First, resolve: member =>
        {
            VersionedRecorderEndpointDelegate<VersionedValue<string>> inner = cluster.Resolve(member);

            return async (request, token) =>
            {
                VersionedRecordReply<VersionedValue<string>> reply = await inner(request, token).ConfigureAwait(false);

                return reply with { Reply = Reversion(reply.Reply) };
            };
        });

        ConsensusRefusedException reported = await Assert.ThrowsExactlyAsync<ConsensusRefusedException>(
            async () => await register.TryWriteAsync("a", TestContext.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);

        Assert.AreEqual(ConsensusRefusal.MisroutedDecision, reported.Refusal);

        Assert.Contains("decided a record carrying version", reported.Message);
        Assert.IsNull(register.Committed, "A record the write refused was adopted anyway.");

        static PrioritizedProposal<VersionedValue<string>> Rewrap(PrioritizedProposal<VersionedValue<string>> proposal)
        {
            return proposal with { Value = proposal.Value with { Version = proposal.Value.Version.Next() } };
        }

        static RecordReply<VersionedValue<string>> Reversion(RecordReply<VersionedValue<string>> reply)
        {
            return reply with
            {
                First = Rewrap(reply.First),
                PriorAggregate = reply.PriorAggregate is { } prior ? Rewrap(prior) : null,
            };
        }
    }


    /// <summary>
    /// A round that decided a record of another chain faults the write rather than being adopted.
    /// </summary>
    /// <remarks>
    /// Every envelope is honest while the record inside each gathered proposal names another chain, which a
    /// recorder that applies the chain rule never answers with. The write faults before adoption with the
    /// register's own refusal rather than the learn's argument exception.
    /// </remarks>
    [TestMethod]
    public async Task ADecisionNamingAnotherChainFaultsTheWriteRatherThanBeingAdopted()
    {
        VersionedQuePaxaCluster<string> cluster = new(Schedule(), 3);
        QuePaxaVersionedRegister<string> register = Register(cluster, First, resolve: member =>
        {
            VersionedRecorderEndpointDelegate<VersionedValue<string>> inner = cluster.Resolve(member);

            return async (request, token) =>
            {
                VersionedRecordReply<VersionedValue<string>> reply = await inner(request, token).ConfigureAwait(false);

                return reply with { Reply = Rechain(reply.Reply) };
            };
        });

        ConsensusRefusedException reported = await Assert.ThrowsExactlyAsync<ConsensusRefusedException>(
            async () => await register.TryWriteAsync("a", TestContext.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);

        Assert.AreEqual(ConsensusRefusal.MisroutedDecision, reported.Refusal);

        Assert.Contains("decided a record of chain", reported.Message);
        Assert.IsNull(register.Committed, "A record the write refused was adopted anyway.");

        static PrioritizedProposal<VersionedValue<string>> Rewrap(PrioritizedProposal<VersionedValue<string>> proposal)
        {
            return proposal with { Value = proposal.Value with { NextConfiguration = ForeignChain } };
        }

        static RecordReply<VersionedValue<string>> Rechain(RecordReply<VersionedValue<string>> reply)
        {
            return reply with
            {
                First = Rewrap(reply.First),
                PriorAggregate = reply.PriorAggregate is { } prior ? Rewrap(prior) : null,
            };
        }
    }


    [TestMethod]
    public async Task AConcurrentWriteIsRefusedRatherThanSharingALane()
    {
        VersionedQuePaxaCluster<string> cluster = new(Schedule(), 3);
        FakeTimeProvider clock = new();
        QuePaxaVersionedRegister<string> register = Register(cluster, Third, clock);

        Task<QuePaxaWriteOutcome<string>> pending = register.TryWriteAsync("a", TestContext.CancellationToken);

        //One proposal key naming two values is what the key's uniqueness contract forbids.
        ConsensusRefusedException concurrent = await Assert.ThrowsExactlyAsync<ConsensusRefusedException>(
            async () => await register.TryWriteAsync("b", TestContext.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);

        Assert.AreEqual(ConsensusRefusal.ConcurrentWrite, concurrent.Refusal);

        clock.Advance(2 * BaseDelay);
        _ = await pending.ConfigureAwait(false);
    }


    [TestMethod]
    public void TheConstructorRefusesAMissingGenesisResolverPriorityOrClock()
    {
        VersionedQuePaxaCluster<string> cluster = new(Schedule(), 3);
        UnwaitedTimeProvider clock = new();

        Assert.ThrowsExactly<ArgumentNullException>(() => _ = new QuePaxaVersionedRegister<string>(
            null!, First, ProposerEpoch.First, BaseDelay, cluster.Resolve, ProposalPriority.Cryptographic, AttemptsPerRecorder, clock));

        Assert.ThrowsExactly<ArgumentNullException>(() => _ = new QuePaxaVersionedRegister<string>(
            cluster.Genesis, First, ProposerEpoch.First, BaseDelay, null!, ProposalPriority.Cryptographic, AttemptsPerRecorder, clock));

        Assert.ThrowsExactly<ArgumentNullException>(() => _ = new QuePaxaVersionedRegister<string>(
            cluster.Genesis, First, ProposerEpoch.First, BaseDelay, cluster.Resolve, null!, AttemptsPerRecorder, clock));

        Assert.ThrowsExactly<ArgumentNullException>(() => _ = new QuePaxaVersionedRegister<string>(
            cluster.Genesis, First, ProposerEpoch.First, BaseDelay, cluster.Resolve, ProposalPriority.Cryptographic, AttemptsPerRecorder, null!));

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => _ = new QuePaxaVersionedRegister<string>(
            cluster.Genesis, First, ProposerEpoch.First, BaseDelay, cluster.Resolve, ProposalPriority.Cryptographic, 0, clock));

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => _ = new QuePaxaVersionedRegister<string>(
            cluster.Genesis, First, ProposerEpoch.First, -BaseDelay, cluster.Resolve, ProposalPriority.Cryptographic, AttemptsPerRecorder, clock));
    }


    /// <summary>
    /// A register for a replica the membership does not list is how a joiner starts and what a removed replica
    /// becomes, so construction cannot refuse it and the write reports it per version instead.
    /// </summary>
    /// <remarks>
    /// The write spends no attempt and sends nothing at all, which is what separates a settled refusal from an
    /// unlucky round.
    /// </remarks>
    [TestMethod]
    public async Task AWriteFromOutsideTheMembershipIsReportedWithoutSpendingAnAttempt()
    {
        VersionedQuePaxaCluster<string> cluster = new(Schedule(), 3);
        QuePaxaVersionedRegister<string> outsider = Register(cluster, Stranger);

        Assert.IsNull(outsider.Delay, "A replica outside the membership has no position in the hedging order and so no delay.");

        QuePaxaWriteOutcome<string> outcome = await outsider.WriteAsync(static _ => "a", maxAttempts: 3, TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(QuePaxaWriteStatus.OutsideConfiguration, outcome.Status);
        Assert.AreEqual(RegisterVersion.First, outcome.Version);
        Assert.AreEqual(0, outcome.Attempts, "A refusal that cannot change with a retry burned the retry budget.");
        Assert.IsFalse(outcome.Activated);
        Assert.IsNull(outcome.Writer);
        Assert.IsEmpty(cluster.Recorded, "An outsider's write reached a recorder.");
        Assert.IsNull(outsider.Committed);
    }


    [TestMethod]
    public async Task AnAttemptBudgetBelowOneIsRefused()
    {
        VersionedQuePaxaCluster<string> cluster = new(Schedule(), 3);
        QuePaxaVersionedRegister<string> register = Register(cluster, First);

        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(
            async () => await register.WriteAsync(static _ => "a", 0, TestContext.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(
            async () => await register.WriteAsync(static _ => "a", -1, TestContext.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
        await Assert.ThrowsExactlyAsync<ArgumentNullException>(
            async () => await register.WriteAsync(null!, 1, TestContext.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
    }


    /// <summary>
    /// One honest host settles it because a committed record is a decided fact under the crash-fault model.
    /// </summary>
    [TestMethod]
    public async Task AReadAdoptsTheHighestRecordAnyHostReports()
    {
        VersionedQuePaxaCluster<string> cluster = new(Schedule(), 3);
        VersionedValue<string> committed = new(new RegisterVersion(7UL), Second, ProposerEpoch.First, 0, Configuration, "learned");
        _ = cluster.LearnAt(2, committed);

        QuePaxaVersionedRegister<string> register = new(
            cluster.Genesis,
            First,
            ProposerEpoch.First,
            BaseDelay,
            cluster.Resolve,
            ProposalPriority.Cryptographic,
            AttemptsPerRecorder,
            new UnwaitedTimeProvider(),
            resolveCommittedRecordReader: cluster.ResolveReader);

        Assert.IsNull(register.Committed);

        VersionedValue<string>? read = await register.ReadAsync(Timeout.InfiniteTimeSpan, TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(committed, read);
        Assert.AreEqual(new RegisterVersion(8UL), register.NextVersion);
    }


    /// <summary>
    /// A record of another chain that stands above the held one is refused, and nothing the register holds
    /// moves. The version rule would adopt it, so the chain rule is the only one that can refuse it.
    /// </summary>
    [TestMethod]
    public void ANewerRecordOfAnotherChainIsRefusedAtTheLearnAndMovesNothing()
    {
        VersionedQuePaxaCluster<string> cluster = new(Schedule(), 3);
        QuePaxaVersionedRegister<string> register = Register(cluster, First);
        VersionedValue<string> held = new(new RegisterVersion(7UL), Second, ProposerEpoch.First, 0, Configuration, "held");

        Assert.IsTrue(register.Learn(held));

        //The same replicas in the same order, so nothing about the member list can be what refuses this.
        Assert.IsTrue(Configuration.Members.SequenceEqual(ForeignChain.Members));
        Assert.AreNotEqual(Configuration.Cluster, ForeignChain.Cluster);

        VersionedValue<string> foreign = new(new RegisterVersion(50UL), Second, ProposerEpoch.First, 0, ForeignChain, "foreign");

        ArgumentException refused = Assert.ThrowsExactly<ArgumentException>(() => _ = register.Learn(foreign));

        Assert.AreEqual("committed", refused.ParamName);
        Assert.AreSame(held, register.Committed);
        Assert.AreEqual(Configuration, register.ActiveConfiguration);
    }


    /// <summary>
    /// A record of another chain that stands below the held one is refused rather than reported as not newer,
    /// because version order says nothing across two chains.
    /// </summary>
    [TestMethod]
    public void AnOlderRecordOfAnotherChainIsRefusedAtTheLearnRatherThanIgnored()
    {
        VersionedQuePaxaCluster<string> cluster = new(Schedule(), 3);
        QuePaxaVersionedRegister<string> register = Register(cluster, First);
        VersionedValue<string> held = new(new RegisterVersion(7UL), Second, ProposerEpoch.First, 0, Configuration, "held");

        Assert.IsTrue(register.Learn(held));

        VersionedValue<string> foreign = new(new RegisterVersion(3UL), Second, ProposerEpoch.First, 0, ForeignChain, "foreign");

        ArgumentException refused = Assert.ThrowsExactly<ArgumentException>(() => _ = register.Learn(foreign));

        Assert.AreEqual("committed", refused.ParamName);
        Assert.AreSame(held, register.Committed);
        Assert.AreEqual(Configuration, register.ActiveConfiguration);
    }


    [TestMethod]
    public void TheLearnClassifierDeclinesAnotherChainAndNoRecordOfThisOne()
    {
        VersionedQuePaxaCluster<string> cluster = new(Schedule(), 3);
        QuePaxaVersionedRegister<string> register = Register(cluster, First);

        Assert.IsTrue(register.Learn(new VersionedValue<string>(new RegisterVersion(7UL), Second, ProposerEpoch.First, 0, Configuration, "held")));

        Assert.IsTrue(register.DeclinesLearn(new VersionedValue<string>(new RegisterVersion(3UL), Second, ProposerEpoch.First, 0, ForeignChain, "foreign")));
        Assert.IsTrue(register.DeclinesLearn(new VersionedValue<string>(new RegisterVersion(50UL), Second, ProposerEpoch.First, 0, ForeignChain, "foreign")));
        Assert.IsFalse(register.DeclinesLearn(new VersionedValue<string>(new RegisterVersion(3UL), Second, ProposerEpoch.First, 0, Configuration, "older")));
        Assert.IsFalse(register.DeclinesLearn(new VersionedValue<string>(new RegisterVersion(8UL), Second, ProposerEpoch.First, 0, Configuration, "newer")));
        Assert.ThrowsExactly<ArgumentNullException>(() => _ = register.DeclinesLearn(null!));
    }


    /// <summary>
    /// A catch-up reader wired to a host of another chain fails the read. The record learned from the member
    /// before it stays, nothing is adopted from the foreign answer however high its version, and this chain's
    /// later records are still learned.
    /// </summary>
    [TestMethod]
    public async Task ACatchUpAnswerFromAnotherChainFailsTheReadAndThisChainKeepsAdvancing()
    {
        VersionedQuePaxaCluster<string> cluster = new(Schedule(), 3);
        VersionedValue<string> ours = new(new RegisterVersion(7UL), Second, ProposerEpoch.First, 0, Configuration, "ours");
        VersionedValue<string> foreign = new(new RegisterVersion(50UL), Second, ProposerEpoch.First, 0, ForeignChain, "foreign");
        VersionedValue<string> later = new(new RegisterVersion(8UL), Second, ProposerEpoch.First, 0, Configuration, "later");

        QuePaxaVersionedRegister<string> register = Register(cluster, First, readCommitted: member =>
        {
            VersionedValue<string> answer = member.Equals(First) ? ours : member.Equals(Second) ? foreign : later;

            return _ => new ValueTask<VersionedValue<string>?>(answer);
        });

        ConsensusRefusedException refused = await Assert.ThrowsExactlyAsync<ConsensusRefusedException>(
            async () => await register.ReadAsync(Timeout.InfiniteTimeSpan, TestContext.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);

        Assert.AreEqual(ConsensusRefusal.CatchUpAnsweredByAnotherChain, refused.Refusal);
        Assert.Contains("another chain", refused.Message);
        Assert.AreSame(ours, register.Committed);
        Assert.AreEqual(Configuration, register.ActiveConfiguration);

        Assert.IsTrue(register.Learn(later));
        Assert.AreSame(later, register.Committed);
    }


    /// <summary>
    /// A record learned while the attempt is parked closes the captured version, so the attempt sends nothing
    /// when its delay ends: neither at the closed version nor under the membership the record installed. The
    /// call has no attempt left and reports the version it captured as undecided, with nothing proposed.
    /// </summary>
    [TestMethod]
    public async Task AnAttemptWhoseVersionIsClosedDuringTheDelaySendsNothing()
    {
        VersionedQuePaxaCluster<string> cluster = new(Schedule(), 3);
        FakeTimeProvider clock = new();
        QuePaxaVersionedRegister<string> later = Register(cluster, Third, clock);

        Task<QuePaxaWriteOutcome<string>> pending = later.TryWriteAsync("y", TestContext.CancellationToken);

        Assert.IsTrue(later.Learn(new VersionedValue<string>(RegisterVersion.First, Second, ProposerEpoch.First, 0, Configuration.Without(Third), "elsewhere")));

        clock.Advance(2 * BaseDelay);
        QuePaxaWriteOutcome<string> outcome = await pending.ConfigureAwait(false);

        Assert.IsEmpty(cluster.Recorded);
        Assert.IsEmpty(cluster.Declined);
        Assert.AreEqual(QuePaxaWriteStatus.Undecided, outcome.Status);
        Assert.AreEqual(RegisterVersion.First, outcome.Version);
        Assert.IsFalse(outcome.Activated);
        Assert.AreEqual(1, outcome.Attempts, "The attempt that sent nothing spent the budget and was not counted.");
        Assert.IsEmpty(outcome.Proposed);
    }


    /// <summary>
    /// A write parked on its delay learns a version beyond the one it captured. It sends nothing at the closed
    /// version, computes again from the record it learned, and commits there. A proposal at the closed version
    /// would have left the call unable to tell whether its update was applied.
    /// </summary>
    /// <remarks>
    /// The learned record is written by this replica under another epoch, so the recomputed attempt is first in
    /// the hedging order and waits no second delay. One clock advance therefore drives the whole call.
    /// </remarks>
    [TestMethod]
    public async Task AWriteWhoseVersionIsClosedDuringTheDelayRecomputesOnTheLaterRecord()
    {
        VersionedQuePaxaCluster<string> cluster = new(Schedule(), 3);
        FakeTimeProvider clock = new();
        QuePaxaVersionedRegister<string> register = Register(cluster, Third, clock);
        List<string?> computedFrom = [];

        Task<QuePaxaWriteOutcome<string>> pending = register.WriteAsync(
            current =>
            {
                computedFrom.Add(current);

                return $"{current}+1";
            },
            maxAttempts: 2,
            TestContext.CancellationToken);

        Assert.HasCount(1, computedFrom);
        Assert.IsEmpty(cluster.Recorded);

        VersionedValue<string> beyond = new(new RegisterVersion(2UL), Third, Restarted, 0, Configuration, "two");
        cluster.LearnAll(beyond);
        Assert.IsTrue(register.Learn(beyond));

        clock.Advance(2 * BaseDelay);
        QuePaxaWriteOutcome<string> outcome = await pending.ConfigureAwait(false);

        Assert.IsEmpty(cluster.Declined, "A request left for the version that closed during the delay.");
        Assert.AreEqual(QuePaxaWriteStatus.Committed, outcome.Status);
        Assert.AreEqual(new RegisterVersion(3UL), outcome.Version);
        Assert.AreEqual("two+1", outcome.Value);
        Assert.AreEqual(2, outcome.Attempts, "The attempt that stood down spent the budget and was not counted.");
        Assert.AreSequenceEqual([null, "two"], computedFrom);
        Assert.IsTrue(cluster.Recorded.All(entry => entry.Version == new RegisterVersion(3UL)));
    }


    /// <summary>
    /// The record the register learns once the attempt has started moves both the version and the membership,
    /// so an attempt that read the register again would send the version it computed to the recorder set of a
    /// membership it learned afterwards.
    /// </summary>
    /// <remarks>
    /// The record is learned while the attempt resolves its first endpoint, which is after its last look at
    /// whether the captured version is still open.
    /// </remarks>
    [TestMethod]
    public async Task AnAttemptAddressesTheInstanceItCapturedEvenWhenTheRecordMovesOnceItHasStarted()
    {
        VersionedQuePaxaCluster<string> cluster = new(Schedule(), 3);
        FakeTimeProvider clock = new();

        //A record that both closes the captured version and removes this replica from the membership: an
        //attempt reading the field again would address version two under a two-member set it is not in.
        VersionedValue<string> moved = new(RegisterVersion.First, Second, ProposerEpoch.First, 0, Configuration.Without(Third), "elsewhere");
        bool learned = false;
        QuePaxaVersionedRegister<string> later = null!;
        later = Register(cluster, Third, clock, resolve: member =>
        {
            learned |= later.Learn(moved);

            return cluster.Resolve(member);
        });

        Task<QuePaxaWriteOutcome<string>> pending = later.TryWriteAsync("y", TestContext.CancellationToken);

        Assert.AreEqual(0, cluster.Served[0], "The parked writer sent before its delay expired.");
        Assert.IsFalse(learned);

        clock.Advance(2 * BaseDelay);
        QuePaxaWriteOutcome<string> outcome = await pending.ConfigureAwait(false);

        Assert.IsTrue(learned);
        Assert.AreEqual(new RegisterVersion(2UL), later.NextVersion);
        Assert.IsFalse(later.ActiveConfiguration.Contains(Third));

        Assert.IsTrue(outcome.Activated, "The attempt stood down instead of addressing its captured instance.");
        Assert.AreEqual(RegisterVersion.First, outcome.Version);
        Assert.AreNotEqual(QuePaxaWriteStatus.OutsideConfiguration, outcome.Status);
        Assert.IsNotEmpty(cluster.Recorded);
        Assert.IsTrue(
            cluster.Recorded.All(entry => entry.Version == RegisterVersion.First),
            "A request left for a version other than the captured one, so the attempt read the register again after it had started.");
        Assert.IsGreaterThan(0, cluster.Served[2], "The third host was not addressed, so the attempt used the membership it learned after its capture.");
    }


    /// <summary>
    /// The quorum is the endpoint array's own length, so a member left out because nothing resolves it does
    /// not make the cluster smaller: it makes the majority smaller.
    /// </summary>
    /// <remarks>
    /// The second arm is the one that separates a full-length array from a filtered one, because a filtered
    /// array of one decides on one host.
    /// </remarks>
    [TestMethod]
    public async Task AnUnresolvableMemberKeepsItsSlotSoTheQuorumStaysTheMembershipsOwn()
    {
        VersionedQuePaxaCluster<string> tolerant = new(Schedule(), 3);
        QuePaxaVersionedRegister<string> withOneUnresolved = Register(tolerant, First, resolve: member => member.Equals(Third)
            ? throw new InvalidOperationException("No route to the third member.")
            : tolerant.Resolve(member));

        QuePaxaWriteOutcome<string> tolerated = await withOneUnresolved.TryWriteAsync("a", TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(QuePaxaWriteStatus.Committed, tolerated.Status, "Two of three members resolve, which is the membership's own quorum.");
        Assert.AreEqual(0, tolerant.Served[2]);

        VersionedQuePaxaCluster<string> starved = new(Schedule(), 3);
        QuePaxaVersionedRegister<string> withTwoUnresolved = Register(starved, First, resolve: member => member.Equals(First)
            ? starved.Resolve(member)
            : throw new InvalidOperationException($"No route to member {member}."));

        QuePaxaWriteOutcome<string> missed = await withTwoUnresolved.TryWriteAsync("a", TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(QuePaxaWriteStatus.Undecided, missed.Status, "One resolvable member of three decided, so the quorum was counted over the resolved members rather than over the membership.");
        Assert.IsNull(withTwoUnresolved.Committed);
    }


    /// <summary>
    /// A reconfiguration's outcome names the membership it installed, so an operator learns what its own
    /// write did without reading the register again.
    /// </summary>
    /// <remarks>
    /// Nothing here touches <see cref="QuePaxaVersionedRegister{TValue}.ActiveConfiguration"/> or
    /// <see cref="QuePaxaVersionedRegister{TValue}.Committed"/>, which is the point: both are memos any learn
    /// can move, so a caller reading them after a write reads the cluster's state and not its own write's
    /// result. An outcome carrying the record the round decided cannot drift that way.
    /// </remarks>
    [TestMethod]
    public async Task AReconfigurationsOutcomeCarriesTheMembershipItInstalled()
    {
        VersionedQuePaxaCluster<string> cluster = new(WiderSchedule(), 4);
        RecordingPublisher publisher = new(cluster);
        QuePaxaVersionedRegister<string> register = Register(cluster, First, publish: publisher.PublishAsync);

        _ = await register.TryWriteAsync("a", TestContext.CancellationToken).ConfigureAwait(false);

        QuePaxaWriteOutcome<string> shrunk = await register.ReconfigureAsync(current => current.Without(Fourth), maxAttempts: 1, TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(QuePaxaWriteStatus.Committed, shrunk.Status);
        Assert.IsNotNull(shrunk.Record, "A committed reconfiguration reported no record, so its caller cannot learn what it installed.");
        Assert.IsFalse(shrunk.Record.NextConfiguration.Contains(Fourth), "The outcome named the membership the instance ran under rather than the one the record installs.");
        Assert.HasCount(3, shrunk.Record.NextConfiguration.Members);

        //The value is carried forward by a reconfiguration, so the record proves the change was a membership
        //change and not also a value write.
        Assert.AreEqual("a", shrunk.Record.Value);
        Assert.AreEqual(First, shrunk.Record.Writer);
    }


    /// <summary>
    /// An outcome carries a record exactly where a version was decided, and the record it carries names the
    /// outcome's own version.
    /// </summary>
    /// <remarks>
    /// The three record-free statuses are asserted beside the decided one because the absence is the contract:
    /// a version reported without a record is what an undecided attempt, a stood-down writer and a refused
    /// membership each establish, and a record invented for any of them would claim a decision that was never
    /// taken.
    /// </remarks>
    [TestMethod]
    public async Task AnOutcomeCarriesARecordExactlyWhereAVersionWasDecided()
    {
        VersionedQuePaxaCluster<string> cluster = new(Schedule(), 3);
        QuePaxaVersionedRegister<string> register = Register(cluster, First);

        QuePaxaWriteOutcome<string> decided = await register.TryWriteAsync("a", TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(QuePaxaWriteStatus.Committed, decided.Status);
        Assert.IsNotNull(decided.Record);
        Assert.AreEqual(decided.Version, decided.Record.Version, "The carried record names a version other than the one the outcome reports.");
        Assert.AreEqual(decided.Record.Value, decided.Value, "The projected value disagrees with the carried record.");
        Assert.AreEqual(decided.Record.Writer, decided.Writer, "The projected writer disagrees with the carried record.");

        QuePaxaVersionedRegister<string> outsider = Register(cluster, Stranger);
        QuePaxaWriteOutcome<string> refused = await outsider.WriteAsync(static _ => "b", maxAttempts: 1, TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(QuePaxaWriteStatus.OutsideConfiguration, refused.Status);
        Assert.IsNull(refused.Record, "A write refused for membership reported a record, so it claimed a decision it never took.");
        Assert.IsNull(refused.Value);
        Assert.IsNull(refused.Writer);
    }


    /// <summary>
    /// A prohibition is absent code, so it is pinned by what the records actually carry.
    /// </summary>
    /// <remarks>
    /// Both arms matter: the membership a chain starts with is carried forward, and so is one a change
    /// installed.
    /// </remarks>
    [TestMethod]
    public async Task AnOrdinaryWriteCarriesTheMembershipForwardUnchanged()
    {
        VersionedQuePaxaCluster<string> cluster = new(WiderSchedule(), 4);
        RecordingPublisher publisher = new(cluster);
        QuePaxaVersionedRegister<string> register = Register(cluster, First, publish: publisher.PublishAsync);

        _ = await register.TryWriteAsync("a", TestContext.CancellationToken).ConfigureAwait(false);
        _ = await register.TryWriteAsync("b", TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(cluster.Genesis, register.Committed!.NextConfiguration, "An ordinary write changed the membership it inherited.");

        QuePaxaWriteOutcome<string> shrunk = await register.ReconfigureAsync(current => current.Without(Fourth), maxAttempts: 1, TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(QuePaxaWriteStatus.Committed, shrunk.Status);

        QuePaxaConfiguration installed = register.ActiveConfiguration;

        Assert.IsFalse(installed.Contains(Fourth));

        _ = await register.TryWriteAsync("c", TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(installed, register.Committed!.NextConfiguration, "An ordinary write after a change did not carry the installed membership forward.");
        Assert.AreEqual("c", register.Committed.Value);
    }


    /// <summary>
    /// A change that keeps the writer keeps that writer leading, so growing or shrinking the membership around
    /// it must cost the next instance nothing.
    /// </summary>
    /// <remarks>
    /// Only the decision step separates the two paths.
    /// </remarks>
    [TestMethod]
    public async Task AConfigurationChangeThatKeepsTheWriterKeepsTheOneRoundTripPath()
    {
        VersionedQuePaxaCluster<string> cluster = new(WiderSchedule(), 4);
        RecordingPublisher publisher = new(cluster);
        QuePaxaVersionedRegister<string> register = Register(cluster, First, publish: publisher.PublishAsync);

        QuePaxaWriteOutcome<string> first = await register.TryWriteAsync("a", TestContext.CancellationToken).ConfigureAwait(false);

        Assert.IsTrue(first.TookFastPath);

        QuePaxaWriteOutcome<string> shrunk = await register.ReconfigureAsync(current => current.Without(Fourth), maxAttempts: 1, TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(QuePaxaWriteStatus.Committed, shrunk.Status);
        Assert.IsTrue(shrunk.TookFastPath, "The reconfiguring write itself lost the leader's reserved claim.");
        Assert.AreEqual(RecorderStep.RoundOnePhaseZero, shrunk.DecidedAt);

        QuePaxaWriteOutcome<string> after = await register.TryWriteAsync("b", TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(QuePaxaWriteStatus.Committed, after.Status);
        Assert.IsTrue(after.TookFastPath, "The write after a membership change that kept the writer took the ordinary phases.");
        Assert.AreEqual(RecorderStep.RoundOnePhaseZero, after.DecidedAt);

        //Self-removal is the case where the two memberships answer differently. The instance that removes the
        //writer still runs under the membership that has it, so that write keeps the reserved claim and only
        //the instance after it is leaderless; a leader read off the membership being installed would give it
        //up a version early and take the ordinary phases for nothing.
        QuePaxaWriteOutcome<string> leaving = await register.ReconfigureAsync(current => current.Without(First), maxAttempts: 1, TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(QuePaxaWriteStatus.Committed, leaving.Status);
        Assert.IsTrue(leaving.TookFastPath, "The write that removed its own writer gave up the reserved claim a version early.");
        Assert.AreEqual(RecorderStep.RoundOnePhaseZero, leaving.DecidedAt);

        QuePaxaWriteOutcome<string> departed = await register.TryWriteAsync("c", TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(QuePaxaWriteStatus.OutsideConfiguration, departed.Status);
    }


    [TestMethod]
    public async Task AReconfigurationInstallsTheMembershipAndCarriesTheValueForward()
    {
        VersionedQuePaxaCluster<string> cluster = new(WiderSchedule(), 4);
        RecordingPublisher publisher = new(cluster);
        QuePaxaVersionedRegister<string> register = Register(cluster, First, publish: publisher.PublishAsync);

        _ = await register.TryWriteAsync("carried", TestContext.CancellationToken).ConfigureAwait(false);

        QuePaxaWriteOutcome<string> outcome = await register.ReconfigureAsync(current => current.Without(Fourth), maxAttempts: 1, TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(QuePaxaWriteStatus.Committed, outcome.Status);
        Assert.AreEqual(new RegisterVersion(2UL), outcome.Version);
        Assert.AreEqual("carried", outcome.Value, "A reconfiguration wrote a value of its own instead of carrying the committed one.");
        Assert.AreEqual(First, outcome.Writer);
        Assert.AreEqual(1, outcome.Attempts);

        Assert.AreSequenceEqual(new[] { First, Second, Third }, register.ActiveConfiguration.Members.Select(configured => configured.Replica));
        Assert.AreEqual(cluster.Genesis.Cluster, register.ActiveConfiguration.Cluster, "A membership change minted a new chain.");
        Assert.AreSequenceEqual(new[] { First, Second, Third }, cluster.Host(0).ActiveConfiguration.Members.Select(configured => configured.Replica));
    }


    [TestMethod]
    public async Task AReconfigurationIsRefusedBeforeAnythingIsCommitted()
    {
        VersionedQuePaxaCluster<string> cluster = new(WiderSchedule(), 4);
        QuePaxaVersionedRegister<string> register = Register(cluster, First);

        ConsensusRefusedException refused = await Assert.ThrowsExactlyAsync<ConsensusRefusedException>(
            async () => await register.ReconfigureAsync(current => current.Without(Fourth), maxAttempts: 1, TestContext.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);

        Assert.AreEqual(ConsensusRefusal.NothingCommittedToReconfigure, refused.Refusal);
        Assert.IsEmpty(cluster.Recorded);
    }


    [TestMethod]
    public async Task AReconfigurationToTheInstalledMembershipWritesNothing()
    {
        VersionedQuePaxaCluster<string> cluster = new(WiderSchedule(), 4);
        RecordingPublisher publisher = new(cluster);
        QuePaxaVersionedRegister<string> register = Register(cluster, First, publish: publisher.PublishAsync);

        _ = await register.TryWriteAsync("a", TestContext.CancellationToken).ConfigureAwait(false);
        _ = await register.ReconfigureAsync(current => current.Without(Fourth), maxAttempts: 1, TestContext.CancellationToken).ConfigureAwait(false);

        int served = cluster.Recorded.Count;
        QuePaxaWriteOutcome<string> again = await register.ReconfigureAsync(current => current.Without(Fourth), maxAttempts: 3, TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(QuePaxaWriteStatus.Committed, again.Status);
        Assert.AreEqual(0, again.Attempts, "A change the membership already carries ran a consensus instance.");
        Assert.IsFalse(again.Activated);
        Assert.AreEqual(new RegisterVersion(2UL), again.Version);
        Assert.HasCount(served, cluster.Recorded, "A change that installs nothing put a request on the wire.");

        //The evidence for a change that ran nothing is the record already committed, so the outcome names it
        //rather than reporting a decision with nothing behind it.
        Assert.IsNotNull(again.Record, "A reconfiguration that installed nothing reported no record, so its caller cannot see the membership it asked for is already in place.");
        Assert.AreEqual(again.Version, again.Record.Version);
        Assert.IsFalse(again.Record.NextConfiguration.Contains(Fourth));
    }


    /// <summary>
    /// Publish runs after the decision is taken and after it is learned, so a caller told its write failed
    /// would retry a write that landed.
    /// </summary>
    [TestMethod]
    public async Task AThrowingPublisherLeavesTheDecidedWriteDecided()
    {
        VersionedQuePaxaCluster<string> cluster = new(Schedule(), 3);
        int entered = 0;
        QuePaxaVersionedRegister<string> register = Register(cluster, First, publish: (_, _, _) =>
        {
            entered++;

            throw new IOException("Every push target is unreachable.");
        });

        QuePaxaWriteOutcome<string> outcome = await register.TryWriteAsync("a", TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(1, entered, "The publisher was never entered, so the vector pinned nothing.");
        Assert.AreEqual(QuePaxaWriteStatus.Committed, outcome.Status);
        Assert.AreEqual("a", outcome.Value);
        Assert.AreEqual(RegisterVersion.First, register.Committed!.Version);
    }


    /// <summary>
    /// The stub fires the caller's own token and throws bound to it, which is the one fault a guard written to
    /// re-raise cancellation would let through.
    /// </summary>
    [TestMethod]
    public async Task ACancellingPublisherLeavesTheDecidedWriteDecided()
    {
        VersionedQuePaxaCluster<string> cluster = new(Schedule(), 3);
        using CancellationTokenSource writing = new();
        int entered = 0;
        QuePaxaVersionedRegister<string> register = Register(cluster, First, publish: async (_, _, token) =>
        {
            entered++;
            await writing.CancelAsync().ConfigureAwait(false);

            throw new OperationCanceledException("The push was cancelled under the caller's own token.", token);
        });

        QuePaxaWriteOutcome<string> outcome = await register.TryWriteAsync("a", writing.Token).ConfigureAwait(false);

        Assert.AreEqual(1, entered, "The publisher was never entered, so the vector pinned nothing.");
        Assert.IsTrue(writing.IsCancellationRequested, "The stub did not fire the caller's token, so nothing tested the cancellation arm.");
        Assert.AreEqual(QuePaxaWriteStatus.Committed, outcome.Status);
        Assert.AreEqual("a", outcome.Value);
    }


    /// <summary>
    /// Two arms of one rule.
    /// </summary>
    /// <remarks>
    /// At a boundary the audience is the union, so a leaver is handed the record that removed it and a joiner
    /// is handed the record that admitted it; at an ordinary decide the union degenerates, and the arm runs
    /// immediately after a completed removal so a departed member exists to be wrongly included. Every
    /// assertion is by key on the content rather than on the length.
    /// </remarks>
    [TestMethod]
    public async Task TheAudienceIsTheUnionAtABoundaryAndTheMembershipAtAnOrdinaryDecide()
    {
        VersionedQuePaxaCluster<string> cluster = new(WiderSchedule(), 4);
        RecordingPublisher publisher = new(cluster);
        QuePaxaVersionedRegister<string> register = Register(cluster, First, publish: publisher.PublishAsync);

        _ = await register.TryWriteAsync("a", TestContext.CancellationToken).ConfigureAwait(false);

        ImmutableArray<ReplicaId> ordinary = publisher.Audiences[0];

        TestContext.WriteLine($"ordinary decide under genesis: {Describe(ordinary)}");
        Assert.Contains(Fourth, ordinary, "The genesis membership's own member was left out of an ordinary audience.");

        _ = await register.ReconfigureAsync(current => current.Without(Fourth), maxAttempts: 1, TestContext.CancellationToken).ConfigureAwait(false);

        ImmutableArray<ReplicaId> removal = publisher.Audiences[1];

        TestContext.WriteLine($"boundary removing the fourth member: {Describe(removal)}");
        Assert.Contains(Fourth, removal, "The departing member was not handed the record that removed it.");
        Assert.Contains(First, removal);
        Assert.Contains(Second, removal);
        Assert.Contains(Third, removal);

        _ = await register.TryWriteAsync("b", TestContext.CancellationToken).ConfigureAwait(false);

        ImmutableArray<ReplicaId> afterRemoval = publisher.Audiences[2];

        TestContext.WriteLine($"ordinary decide after the boundary: {Describe(afterRemoval)}");
        Assert.DoesNotContain(Fourth, afterRemoval, "A member a completed change removed is still being pushed to, so the outgoing half is stale.");
        Assert.Contains(First, afterRemoval);
        Assert.Contains(Second, afterRemoval);
        Assert.Contains(Third, afterRemoval);

        _ = await register.ReconfigureAsync(current => current.Without(Second).With(Membership.Member(Fourth)), maxAttempts: 1, TestContext.CancellationToken).ConfigureAwait(false);

        ImmutableArray<ReplicaId> replacement = publisher.Audiences[3];

        TestContext.WriteLine($"boundary replacing the second member with the fourth: {Describe(replacement)}");
        Assert.Contains(Second, replacement, "The leaver was dropped from the union.");
        Assert.Contains(Fourth, replacement, "The joiner was dropped from the union.");
        Assert.Contains(First, replacement);
        Assert.Contains(Third, replacement);
        Assert.AreSequenceEqual(new[] { First, Third, Fourth }, register.ActiveConfiguration.Members.Select(configured => configured.Replica));
    }


    [TestMethod]
    public async Task AReadinessReportNamesEveryMemberAndWhetherAQuorumHasLearned()
    {
        VersionedQuePaxaCluster<string> cluster = new(Schedule(), 3);
        QuePaxaVersionedRegister<string> register = Register(cluster, First, observeMember: (member, _) => member.Equals(Third)
            ? throw new IOException("The third member is unreachable.")
            : new ValueTask<MemberVersionReport>(new MemberVersionReport(Membership.Member(member), member.Equals(First) ? new RegisterVersion(4UL) : new RegisterVersion(3UL))));

        RegisterReadiness readiness = await register.ReadReadinessAsync(Timeout.InfiniteTimeSpan, TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(cluster.Genesis, readiness.Configuration);
        Assert.AreEqual(2, readiness.Reachable);
        Assert.AreSequenceEqual(new[] { First, Second, Third }, readiness.Members.Select(member => member.Member));

        MemberReadiness unreachable = readiness.Members.Single(member => member.Member.Equals(Third));

        Assert.IsFalse(unreachable.Reachable);
        Assert.IsNull(unreachable.Version, "An unreachable member was reported as one that has learned nothing.");
        Assert.AreEqual(new RegisterVersion(3UL), readiness.Members.Single(member => member.Member.Equals(Second)).Version);

        Assert.IsTrue(readiness.QuorumHasLearned(new RegisterVersion(3UL)));
        Assert.IsFalse(readiness.QuorumHasLearned(new RegisterVersion(4UL)), "A quorum was claimed at a version one member reported below.");
    }


    [TestMethod]
    public async Task AReadinessReportIsRefusedWhenNoMemberVersionQueryWasSupplied()
    {
        VersionedQuePaxaCluster<string> cluster = new(Schedule(), 3);
        QuePaxaVersionedRegister<string> register = Register(cluster, First);

        ConsensusRefusedException refused = await Assert.ThrowsExactlyAsync<ConsensusRefusedException>(
            async () => await register.ReadReadinessAsync(Timeout.InfiniteTimeSpan, TestContext.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);

        //An unwired query and a cluster that answered nothing are told apart by the rule, which is the whole
        //reason this refusal exists rather than an empty report.
        Assert.AreEqual(ConsensusRefusal.ReadinessWithoutMemberQuery, refused.Refusal);
    }


    /// <summary>
    /// A version probe answered by another member fails the report rather than being counted.
    /// </summary>
    /// <remarks>
    /// Two probe routes landing on one host let one replica fill two slots of a report counted over distinct
    /// members, and a decommission gate cleared on it would retire a host on fewer distinct answers than the
    /// arithmetic claims. The refusal is loud rather than a null slot, because the defect is the deployment's
    /// endpoint map and never any member's availability.
    /// </remarks>
    [TestMethod]
    public async Task AReadinessProbeAnsweredByAnotherMemberFailsTheReportRatherThanCounting()
    {
        VersionedQuePaxaCluster<string> cluster = new(Schedule(), 3);
        QuePaxaVersionedRegister<string> register = Register(cluster, First, observeMember: (_, _) =>
            new ValueTask<MemberVersionReport>(new MemberVersionReport(Membership.Member(First), new RegisterVersion(3UL))));

        ConsensusRefusedException reported = await Assert.ThrowsExactlyAsync<ConsensusRefusedException>(
            async () => await register.ReadReadinessAsync(Timeout.InfiniteTimeSpan, TestContext.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);

        Assert.AreEqual(ConsensusRefusal.ProbeAnsweredByAnotherMember, reported.Refusal);
    }


    /// <summary>
    /// A probe answered under the right member by another store fails the report on its own rule, because a
    /// gate that retires a member on a report from the store that replaced it measures the wrong store at the
    /// one moment the membership is being changed.
    /// </summary>
    /// <remarks>
    /// Every answer names the member that was asked, so the wrong-member arm provably cannot fire and the
    /// refusal is the store arm's alone. Its own refusal is asserted for the same reason: two rules under one
    /// name would leave an operator unable to tell a mis-wired map from a replaced store.
    /// </remarks>
    [TestMethod]
    public async Task AReadinessProbeAnsweredByAnotherStoreOfTheSameMemberFailsTheReportRatherThanCounting()
    {
        VersionedQuePaxaCluster<string> cluster = new(Schedule(), 3);
        QuePaxaVersionedRegister<string> register = Register(cluster, First, observeMember: (member, _) =>
            new ValueTask<MemberVersionReport>(new MemberVersionReport(Membership.Restored(member), new RegisterVersion(3UL))));

        ConsensusRefusedException reported = await Assert.ThrowsExactlyAsync<ConsensusRefusedException>(
            async () => await register.ReadReadinessAsync(Timeout.InfiniteTimeSpan, TestContext.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);

        Assert.AreEqual(ConsensusRefusal.ProbeAnsweredByAnotherStore, reported.Refusal);

        //The admitted store answers the same probe and the report is taken, so what refused it is the store
        //and not the shape of the answer.
        QuePaxaVersionedRegister<string> honest = Register(cluster, First, observeMember: (member, _) =>
            new ValueTask<MemberVersionReport>(new MemberVersionReport(Membership.Member(member), new RegisterVersion(3UL))));

        RegisterReadiness readiness = await honest.ReadReadinessAsync(Timeout.InfiniteTimeSpan, TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(3, readiness.Reachable);
    }


    /// <summary>
    /// Readiness is measurable over a membership the register does not yet run under.
    /// </summary>
    /// <remarks>
    /// The incoming side of an admission is gated before any register runs under it, so the report takes the
    /// membership as an argument: the joiner is asked by name, its unreachability is its answer, and the
    /// quorum arithmetic is the incoming membership's own. A membership of another chain is refused, because
    /// a report over it would answer a question about a different register.
    /// </remarks>
    [TestMethod]
    public async Task ReadinessIsMeasurableOverAnIncomingMembershipBeforeTheChangeCommits()
    {
        VersionedQuePaxaCluster<string> cluster = new(Schedule(), 3);
        QuePaxaVersionedRegister<string> register = Register(cluster, First, observeMember: (member, _) => member.Equals(Fourth)
            ? throw new IOException("The joiner is not serving yet.")
            : new ValueTask<MemberVersionReport>(new MemberVersionReport(Membership.Member(member), new RegisterVersion(2UL))));

        QuePaxaConfiguration incoming = cluster.Genesis.With(Membership.Member(Fourth));
        RegisterReadiness readiness = await register.ReadReadinessAsync(incoming, Timeout.InfiniteTimeSpan, TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(incoming, readiness.Configuration);
        Assert.AreSequenceEqual(new[] { First, Second, Third, Fourth }, readiness.Members.Select(member => member.Member));
        Assert.IsFalse(readiness.Members.Single(member => member.Member.Equals(Fourth)).Reachable);
        Assert.IsTrue(readiness.QuorumHasLearned(new RegisterVersion(2UL)), "Three of four answered at the version, which is the incoming membership's own quorum.");

        QuePaxaConfiguration foreign = QuePaxaConfiguration.CreateGenesis(Membership.Of(First, Second));
        ArgumentException refused = await Assert.ThrowsExactlyAsync<ArgumentException>(
            async () => await register.ReadReadinessAsync(foreign, Timeout.InfiniteTimeSpan, TestContext.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);

        Assert.Contains("another chain", refused.Message);
    }


    /// <summary>
    /// A member that answers nothing at all is reported unreachable once its deadline passes, and the members
    /// after it are still asked.
    /// </summary>
    /// <remarks>
    /// The silent probe ignores the token it is handed, which is the whole point of the row: a deadline
    /// enforced by cancellation alone would leave this report parked forever, because nothing obliges a query
    /// to honour anything. The one-line rewrite this fails against is awaiting the probe directly instead of
    /// racing it, which does not report a wrong answer — it never reports at all.
    /// </remarks>
    [TestMethod]
    public async Task ASilentMemberIsReportedUnreachableAndTheMembersAfterItAreStillAsked()
    {
        FakeTimeProvider clock = new();
        VersionedQuePaxaCluster<string> cluster = new(Schedule(), 3);

        TaskCompletionSource asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<MemberVersionReport> silent = new(TaskCreationOptions.RunContinuationsAsynchronously);

        QuePaxaVersionedRegister<string> register = Register(cluster, First, clock: clock, observeMember: (member, token) =>
        {
            if(!member.Equals(Second))
            {
                return new ValueTask<MemberVersionReport>(new MemberVersionReport(Membership.Member(member), new RegisterVersion(2UL)));
            }

            _ = asked.TrySetResult();

            return new ValueTask<MemberVersionReport>(silent.Task);
        });

        Task<RegisterReadiness> reading = register.ReadReadinessAsync(ProbeDeadline, TestContext.CancellationToken);

        await asked.Task.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
        clock.Advance(ProbeDeadline);

        RegisterReadiness readiness = await reading.ConfigureAwait(false);

        Assert.HasCount(3, readiness.Members);
        Assert.IsTrue(readiness.Members[0].Reachable);
        Assert.IsFalse(readiness.Members[1].Reachable, "A member that answered nothing at all was not reported unreachable.");
        Assert.IsTrue(readiness.Members[2].Reachable, "A silent member cost the members after it their answers, so the deadline was spent over the report rather than per member.");

        //The abandoned probe is still running, and answering it after the fact changes nothing that was
        //already reported.
        _ = silent.TrySetResult(new MemberVersionReport(Membership.Member(Second), new RegisterVersion(2UL)));
    }


    /// <summary>
    /// A probe that honours its token is cancelled at the deadline rather than merely abandoned.
    /// </summary>
    /// <remarks>
    /// The race is what bounds the report and the token is what lets a well-behaved query release its
    /// transport instead of holding it until it finishes on its own. Only the second is asserted here,
    /// because the first is the row above.
    /// <para>
    /// The probe reports its own cancellation through a completion rather than a flag, because the report is
    /// finished the moment the race is decided and the abandoned probe's continuation has not run yet. A flag
    /// read straight after the report is read before it is written.
    /// </para>
    /// </remarks>
    [TestMethod]
    public async Task TheDeadlineCancelsACooperativeProbeBesideGivingUpOnIt()
    {
        FakeTimeProvider clock = new();
        VersionedQuePaxaCluster<string> cluster = new(Schedule(), 3);

        TaskCompletionSource asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource told = new(TaskCreationOptions.RunContinuationsAsynchronously);

        QuePaxaVersionedRegister<string> register = Register(cluster, First, clock: clock, observeMember: async (member, token) =>
        {
            if(!member.Equals(First))
            {
                return new MemberVersionReport(Membership.Member(member), new RegisterVersion(2UL));
            }

            _ = asked.TrySetResult();

            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
            }
            catch(OperationCanceledException)
            {
                _ = told.TrySetResult();

                throw;
            }

            return new MemberVersionReport(Membership.Member(member), RegisterVersion.First);
        });

        Task<RegisterReadiness> reading = register.ReadReadinessAsync(ProbeDeadline, TestContext.CancellationToken);

        await asked.Task.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
        clock.Advance(ProbeDeadline);

        RegisterReadiness readiness = await reading.ConfigureAwait(false);

        Assert.IsFalse(readiness.Members[0].Reachable);

        //The barrier, not a flag: a probe that was never told would leave this wait pending, which the
        //harness ends, instead of racing it.
        await told.Task.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
    }


    /// <summary>
    /// The caller's own cancellation ends the report, and is not absorbed as a member's unreachability.
    /// </summary>
    /// <remarks>
    /// A deadline and a caller's signal both arrive as cancellation at the same await, and only one of them
    /// means the caller stopped asking. The row exists because collapsing them would make a cancelled report
    /// return a plausible answer instead of throwing.
    /// </remarks>
    [TestMethod]
    public async Task ACallersCancellationDuringAProbeEndsTheReportRatherThanReportingUnreachable()
    {
        FakeTimeProvider clock = new();
        VersionedQuePaxaCluster<string> cluster = new(Schedule(), 3);

        using CancellationTokenSource caller = new();
        TaskCompletionSource asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<MemberVersionReport> silent = new(TaskCreationOptions.RunContinuationsAsynchronously);

        QuePaxaVersionedRegister<string> register = Register(cluster, First, clock: clock, observeMember: (member, token) =>
        {
            _ = asked.TrySetResult();

            return new ValueTask<MemberVersionReport>(silent.Task);
        });

        Task<RegisterReadiness> reading = register.ReadReadinessAsync(ProbeDeadline, caller.Token);

        await asked.Task.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
        await caller.CancelAsync().ConfigureAwait(false);

        _ = await Assert.ThrowsAsync<OperationCanceledException>(() => reading).ConfigureAwait(false);

        _ = silent.TrySetResult(new MemberVersionReport(Membership.Member(First), RegisterVersion.First));
    }


    /// <summary>
    /// A deadline is positive, or infinite said out loud.
    /// </summary>
    /// <remarks>
    /// Zero is refused rather than read as no patience: it reports every member unreachable, which is what a
    /// wholly silent cluster reports, and this surface already refuses that collapse when no query was
    /// supplied at all.
    /// </remarks>
    [TestMethod]
    public async Task AProbeDeadlineIsPositiveOrExplicitlyInfinite()
    {
        VersionedQuePaxaCluster<string> cluster = new(Schedule(), 3);
        QuePaxaVersionedRegister<string> register = Register(cluster, First, observeMember: (member, _) =>
            new ValueTask<MemberVersionReport>(new MemberVersionReport(Membership.Member(member), RegisterVersion.First)));

        _ = await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(
            async () => await register.ReadReadinessAsync(TimeSpan.Zero, TestContext.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);

        _ = await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(
            async () => await register.ReadReadinessAsync(TimeSpan.FromSeconds(-5), TestContext.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);

        _ = await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(
            async () => await register.ReadAsync(TimeSpan.Zero, TestContext.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);

        //The one negative span that is not a refusal, said out loud rather than spelled as a number.
        RegisterReadiness patient = await register.ReadReadinessAsync(Timeout.InfiniteTimeSpan, TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(3, patient.Reachable);
    }


    /// <summary>
    /// A catch-up query that answers nothing is skipped once its deadline passes, and the members after it are
    /// still asked.
    /// </summary>
    /// <remarks>
    /// The catch-up's exposure is the readiness read's, one seam over, and its cure is the same: a host that
    /// says nothing is a host that failed without admitting it, and learning from fewer hosts is a weaker
    /// result rather than a wrong one. The silent query here ignores its token for the reason the readiness
    /// row's does.
    /// </remarks>
    [TestMethod]
    public async Task ASilentCatchUpQueryIsSkippedAndTheMembersAfterItAreStillAsked()
    {
        FakeTimeProvider clock = new();
        VersionedQuePaxaCluster<string> cluster = new(Schedule(), 3);
        QuePaxaVersionedRegister<string> writer = Register(cluster, First);

        _ = await writer.TryWriteAsync("a", TestContext.CancellationToken).ConfigureAwait(false);

        VersionedValue<string> committed = writer.Committed!;
        TaskCompletionSource asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<VersionedValue<string>?> silent = new(TaskCreationOptions.RunContinuationsAsynchronously);

        QuePaxaVersionedRegister<string> behind = Register(cluster, Second, clock: clock, readCommitted: member => member.Equals(First)
            ? token =>
            {
                _ = asked.TrySetResult();

                return new ValueTask<VersionedValue<string>?>(silent.Task);
            }
            : token => new ValueTask<VersionedValue<string>?>(committed));

        Assert.IsNull(behind.Committed);

        Task<VersionedValue<string>?> reading = behind.ReadAsync(ProbeDeadline, TestContext.CancellationToken);

        await asked.Task.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
        clock.Advance(ProbeDeadline);

        VersionedValue<string>? caughtUp = await reading.ConfigureAwait(false);

        Assert.IsNotNull(caughtUp, "A silent first member parked the catch-up, so the members after it were never asked.");
        Assert.AreEqual(committed.Version, caughtUp.Version);

        _ = silent.TrySetResult(null);
    }


    /// <summary>
    /// A caller's cancellation that lands during the last member's probe ends the report rather than returning
    /// it with that member reported unreachable.
    /// </summary>
    /// <remarks>
    /// The neighbouring row cancels during the first of three probes, where a signal taken for a member's silence
    /// is still caught by the next member's own check. The last member has no member after it, so a report that
    /// absorbed the caller's signal there would return a plausible answer instead of throwing, which is the
    /// collapse the neighbouring row exists to prevent.
    /// </remarks>
    [TestMethod]
    public async Task ACallersCancellationDuringTheLastMembersProbeEndsTheReportRatherThanReturningIt()
    {
        FakeTimeProvider clock = new();
        VersionedQuePaxaCluster<string> cluster = new(Schedule(), 3);

        using CancellationTokenSource caller = new();
        TaskCompletionSource asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<MemberVersionReport> silent = new(TaskCreationOptions.RunContinuationsAsynchronously);

        QuePaxaVersionedRegister<string> register = Register(cluster, First, clock: clock, observeMember: (member, token) =>
        {
            if(!member.Equals(Third))
            {
                return new ValueTask<MemberVersionReport>(new MemberVersionReport(Membership.Member(member), RegisterVersion.First));
            }

            _ = asked.TrySetResult();

            return new ValueTask<MemberVersionReport>(silent.Task);
        });

        Task<RegisterReadiness> reading = register.ReadReadinessAsync(ProbeDeadline, caller.Token);

        await asked.Task.WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
        await caller.CancelAsync().ConfigureAwait(false);

        _ = await Assert.ThrowsAsync<OperationCanceledException>(() => reading).ConfigureAwait(false);

        _ = silent.TrySetResult(new MemberVersionReport(Membership.Member(Third), RegisterVersion.First));
    }


    /// <summary>
    /// A retrying write holds the single-flight latch while it is parked, so a call made meanwhile through
    /// another entry point is refused as concurrent.
    /// </summary>
    /// <remarks>
    /// The neighbouring row parks the single-attempt entry point, and this one parks the retrying one. The call
    /// made meanwhile is a reconfiguration on a register that holds nothing committed, so a latch the parked
    /// write never took lets that call through to a refusal of its own, which names another rule and fails the
    /// row at once rather than parking a second attempt beside the first.
    /// </remarks>
    [TestMethod]
    public async Task ARetryingWriteHoldsTheLatchSoACallMadeMeanwhileIsRefusedAsConcurrent()
    {
        VersionedQuePaxaCluster<string> cluster = new(Schedule(), 3);
        FakeTimeProvider clock = new();
        QuePaxaVersionedRegister<string> register = Register(cluster, Third, clock);

        Task<QuePaxaWriteOutcome<string>> pending = register.WriteAsync(static _ => "a", maxAttempts: 1, TestContext.CancellationToken);

        Assert.IsFalse(pending.IsCompleted, "The write did not park on its hedging delay, so nothing was in flight to refuse against.");

        ConsensusRefusedException concurrent = await Assert.ThrowsExactlyAsync<ConsensusRefusedException>(
            async () => await register.ReconfigureAsync(current => current.Without(Second), maxAttempts: 1, TestContext.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);

        Assert.AreEqual(ConsensusRefusal.ConcurrentWrite, concurrent.Refusal);

        clock.Advance(2 * BaseDelay);
        _ = await pending.ConfigureAwait(false);
    }


    /// <summary>
    /// A write whose token is already signalled throws before it classifies the membership or computes a value,
    /// through either entry point.
    /// </summary>
    /// <remarks>
    /// The outsider is the arm where nothing after the attempt's own check would notice the signal: a write that
    /// missed it returns an outside-the-membership outcome, which is a settled answer a caller acts on rather
    /// than an unwind. The member arm counts the update's invocations, because a member's attempt that missed the
    /// signal still throws, from its first step, but only after it has run the caller's update.
    /// </remarks>
    [TestMethod]
    public async Task AWriteWhoseTokenIsAlreadySignalledThrowsBeforeItClassifiesTheMembershipOrComputesAValue()
    {
        VersionedQuePaxaCluster<string> cluster = new(Schedule(), 3);
        using CancellationTokenSource cancelled = new();
        await cancelled.CancelAsync().ConfigureAwait(false);

        QuePaxaVersionedRegister<string> outsider = Register(cluster, Stranger);

        _ = await Assert.ThrowsAsync<OperationCanceledException>(
            async () => await outsider.TryWriteAsync("a", cancelled.Token).ConfigureAwait(false)).ConfigureAwait(false);
        _ = await Assert.ThrowsAsync<OperationCanceledException>(
            async () => await outsider.WriteAsync(static _ => "a", maxAttempts: 3, cancelled.Token).ConfigureAwait(false)).ConfigureAwait(false);

        QuePaxaVersionedRegister<string> leader = Register(cluster, First);
        int computed = 0;

        _ = await Assert.ThrowsAsync<OperationCanceledException>(
            async () => await leader.WriteAsync(
                _ =>
                {
                    computed++;

                    return "a";
                },
                maxAttempts: 1,
                cancelled.Token).ConfigureAwait(false)).ConfigureAwait(false);

        Assert.AreEqual(0, computed, "The update ran under a signalled token, so the attempt computed a value before it checked.");
        Assert.IsEmpty(cluster.Recorded, "A write under a signalled token reached a recorder.");
    }


    /// <summary>
    /// Learning reports whether a record advanced the register, and a record that does not advance it is
    /// ignored without moving the version or the membership.
    /// </summary>
    /// <remarks>
    /// Both ignored records are asserted: the one already held, which is equal rather than newer, and an older
    /// one naming another membership, which a register that adopted it would show in its membership memo. The
    /// returned flag is the only thing that separates ignoring a record from reporting that it was adopted.
    /// </remarks>
    [TestMethod]
    public void LearningAdvancesTheRegisterAndIgnoresARecordThatDoesNot()
    {
        VersionedQuePaxaCluster<string> cluster = new(Schedule(), 3);
        QuePaxaVersionedRegister<string> register = Register(cluster, First);
        VersionedValue<string> held = new(new RegisterVersion(5UL), Second, ProposerEpoch.First, 0, Configuration, "five");

        Assert.IsTrue(register.Learn(held));

        Assert.IsFalse(register.Learn(held), "The record already held was reported as advancing the register.");
        Assert.IsFalse(register.Learn(new VersionedValue<string>(new RegisterVersion(4UL), Third, ProposerEpoch.First, 0, Configuration.Without(Third), "four")), "An older record was reported as advancing the register.");

        Assert.AreSame(held, register.Committed);
        Assert.AreEqual(new RegisterVersion(6UL), register.NextVersion);
        Assert.AreEqual(Configuration, register.ActiveConfiguration);
    }


    /// <summary>
    /// Two learns interleaved in the losing order leave the newer record with its own membership: the older one
    /// passes its version test, the newer one lands, and the older one then makes its swap.
    /// </summary>
    /// <remarks>
    /// The interleaving is driven through the internal swap. The snapshot is taken before the newer record is
    /// learned and handed to the older record's swap afterwards, which is exactly the state of a learn that was
    /// suspended between its test and its swap. The older record names another membership and another writer, so
    /// any part of it that survived shows. The second half swaps the newer record from the same stale snapshot
    /// over the older one, which has to land.
    /// </remarks>
    [TestMethod]
    public void AnOlderLearnThatPassedItsTestBeforeANewerOneLandedLeavesTheNewerRecordAndItsMembership()
    {
        VersionedQuePaxaCluster<string> cluster = new(Schedule(), 3);
        VersionedValue<string> older = new(new RegisterVersion(5UL), Third, ProposerEpoch.First, 0, Configuration.Without(Second), "five");
        VersionedValue<string> newer = new(new RegisterVersion(6UL), Second, ProposerEpoch.First, 0, Configuration.Without(Third), "six");

        QuePaxaVersionedRegister<string> register = Register(cluster, First);
        QuePaxaRegisterSnapshot<string> observed = register.Snapshot;

        Assert.IsTrue(register.Learn(newer));
        Assert.IsFalse(register.LearnFrom(observed, older), "The older record was adopted over the newer one.");
        AssertHoldsNewer(register);

        QuePaxaVersionedRegister<string> winning = Register(cluster, First);
        observed = winning.Snapshot;

        Assert.IsTrue(winning.Learn(older));
        Assert.IsTrue(winning.LearnFrom(observed, newer), "The newer record was dropped because another learn landed first.");
        AssertHoldsNewer(winning);

        void AssertHoldsNewer(QuePaxaVersionedRegister<string> held)
        {
            Assert.AreSame(newer, held.Committed);
            Assert.AreSame(newer.NextConfiguration, held.ActiveConfiguration);
            Assert.AreSequenceEqual([First, Second], held.LeaderSchedule.Schedule.Order);
            Assert.AreEqual(new RegisterInstance(new RegisterVersion(7UL), newer.NextConfiguration, Second, ProposerEpoch.First), held.Instance);
        }
    }


    /// <summary>
    /// A change that computes a membership of another chain is refused at the call, naming both chains, before
    /// any endpoint is resolved or called. A change that computes none is refused the same way, and a change of
    /// this chain still commits on the same register.
    /// </summary>
    [TestMethod]
    public async Task AReconfigurationToAnotherChainIsRefusedBeforeAnythingIsProposed()
    {
        VersionedQuePaxaCluster<string> cluster = new(Schedule(), 3);
        VersionedValue<string> held = new(RegisterVersion.First, First, ProposerEpoch.First, 0, Configuration, "held");
        cluster.LearnAll(held);

        int resolved = 0;
        int called = 0;
        QuePaxaVersionedRegister<string> register = Register(cluster, First, resolve: member =>
        {
            resolved++;
            VersionedRecorderEndpointDelegate<VersionedValue<string>> inner = cluster.Resolve(member);

            return (request, token) =>
            {
                called++;

                return inner(request, token);
            };
        });

        Assert.IsTrue(register.Learn(held));

        ArgumentException foreign = await Assert.ThrowsExactlyAsync<ArgumentException>(
            async () => await register.ReconfigureAsync(static _ => ForeignChain, maxAttempts: 2, TestContext.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);

        Assert.AreEqual("change", foreign.ParamName);
        Assert.Contains($"{Configuration.Cluster}", foreign.Message);
        Assert.Contains($"{ForeignChain.Cluster}", foreign.Message);

        ArgumentException missing = await Assert.ThrowsExactlyAsync<ArgumentException>(
            async () => await register.ReconfigureAsync(static _ => null!, maxAttempts: 2, TestContext.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);

        Assert.AreEqual("change", missing.ParamName);
        Assert.AreEqual(0, resolved, "A refused change resolved an endpoint.");
        Assert.AreEqual(0, called, "A refused change reached a recorder.");
        Assert.AreSame(held, register.Committed);

        QuePaxaWriteOutcome<string> shrunk = await register.ReconfigureAsync(static current => current.Without(Third), maxAttempts: 1, TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(QuePaxaWriteStatus.Committed, shrunk.Status);
        Assert.AreEqual(Configuration.Without(Third), register.ActiveConfiguration);
        Assert.IsGreaterThan(0, called);
    }


    /// <summary>
    /// Two outcomes that carry equal proposed records are equal whichever arrays hold them, and an outcome built
    /// without any reads as carrying none.
    /// </summary>
    [TestMethod]
    public void AnOutcomesEqualityComparesTheProposedRecordsAndNotTheirArray()
    {
        QuePaxaWriteOutcome<string> one = Outcome([Proposed("a")]);

        Assert.AreEqual(one, Outcome([Proposed("a")]));
        Assert.AreEqual(one.GetHashCode(), Outcome([Proposed("a")]).GetHashCode());
        Assert.AreNotEqual(one, Outcome([Proposed("b")]));
        Assert.AreNotEqual(one, Outcome([Proposed("a") with { WriterLane = 1 }]));
        Assert.AreNotEqual(one, Outcome([]));
        Assert.IsEmpty(Outcome(default).Proposed);
        Assert.IsEmpty((one with { Proposed = default }).Proposed);

        static VersionedValue<string> Proposed(string value) => new(RegisterVersion.First, First, ProposerEpoch.First, 0, Configuration, value);

        static QuePaxaWriteOutcome<string> Outcome(ImmutableArray<VersionedValue<string>> proposed)
        {
            return new QuePaxaWriteOutcome<string>(QuePaxaWriteStatus.Undecided, RegisterVersion.First, null, RecorderStep.Zero, 1, true, proposed);
        }
    }


    /// <summary>
    /// Two outcomes that differ in any one field are unequal.
    /// </summary>
    [TestMethod]
    public void AnOutcomesEqualityComparesEveryField()
    {
        VersionedValue<string> record = new(RegisterVersion.First, First, ProposerEpoch.First, 0, Configuration, "a");
        QuePaxaWriteOutcome<string> baseline = new(QuePaxaWriteStatus.Undecided, RegisterVersion.First, record, RecorderStep.Zero, 1, true, [record]);

        Assert.IsTrue(baseline.Equals(baseline with { }));
        Assert.IsFalse(baseline.Equals(baseline with { Status = QuePaxaWriteStatus.Committed }), "Status was not compared.");
        Assert.IsFalse(baseline.Equals(baseline with { Version = new RegisterVersion(2UL) }), "Version was not compared.");
        Assert.IsFalse(baseline.Equals(baseline with { Record = record with { WriterLane = 1 } }), "Record was not compared.");
        Assert.IsFalse(baseline.Equals(baseline with { DecidedAt = RecorderStep.RoundOnePhaseZero }), "DecidedAt was not compared.");
        Assert.IsFalse(baseline.Equals(baseline with { Attempts = 2 }), "Attempts was not compared.");
        Assert.IsFalse(baseline.Equals(baseline with { Activated = false }), "Activated was not compared.");
        Assert.IsFalse(baseline.Equals(baseline with { Proposed = [] }), "Proposed was not compared.");
    }


    /// <summary>
    /// An outcome's hash code covers every field: a change to any one of them changes it, and an equal copy keeps it.
    /// </summary>
    /// <remarks>
    /// Each variant folds as many values as the baseline and differs from it in the hash of exactly one of them.
    /// Every step of the fold is a bijection in the value it takes, so the hashes differ under every hash seed.
    /// </remarks>
    [TestMethod]
    public void AnOutcomesHashCoversEveryField()
    {
        VersionedValue<string> record = new(RegisterVersion.First, First, ProposerEpoch.First, 0, Configuration, "a");
        QuePaxaWriteOutcome<string> baseline = new(QuePaxaWriteStatus.Undecided, RegisterVersion.First, record, RecorderStep.Zero, 1, true, [record]);
        int hash = baseline.GetHashCode();

        Assert.AreEqual(hash, (baseline with { }).GetHashCode());
        Assert.AreNotEqual(hash, (baseline with { Status = QuePaxaWriteStatus.Committed }).GetHashCode(), "Status was not hashed.");
        Assert.AreNotEqual(hash, (baseline with { Version = new RegisterVersion(2UL) }).GetHashCode(), "Version was not hashed.");
        Assert.AreNotEqual(hash, (baseline with { Record = record with { WriterLane = 1 } }).GetHashCode(), "Record was not hashed.");
        Assert.AreNotEqual(hash, (baseline with { DecidedAt = RecorderStep.RoundOnePhaseZero }).GetHashCode(), "DecidedAt was not hashed.");
        Assert.AreNotEqual(hash, (baseline with { Attempts = 2 }).GetHashCode(), "Attempts was not hashed.");
        Assert.AreNotEqual(hash, (baseline with { Activated = false }).GetHashCode(), "Activated was not hashed.");
        Assert.AreNotEqual(hash, (baseline with { Proposed = [record with { WriterLane = 1 }] }).GetHashCode(), "Proposed was not hashed.");
    }


    /// <summary>A copy of an outcome carries the proposed records it is given.</summary>
    [TestMethod]
    public void AnOutcomeCopiedWithProposedRecordsCarriesThem()
    {
        VersionedValue<string> record = new(RegisterVersion.First, First, ProposerEpoch.First, 0, Configuration, "a");
        QuePaxaWriteOutcome<string> none = new(QuePaxaWriteStatus.Undecided, RegisterVersion.First, null, RecorderStep.Zero, 1, true, []);

        QuePaxaWriteOutcome<string> copied = none with { Proposed = [record] };

        Assert.AreSequenceEqual([record], copied.Proposed);
    }


    /// <summary>
    /// An attempt that stands down because the version it waited on is observed committed does not end the call:
    /// the call spends every attempt it was given while its own register has not learned the record.
    /// </summary>
    [TestMethod]
    public async Task AnAttemptThatStandsDownOnAnObservedCommitLeavesTheCallItsOtherAttempts()
    {
        VersionedQuePaxaCluster<string> cluster = new(Schedule(), 3);
        int observations = 0;
        TimerObservingTimeProvider clock = new();
        QuePaxaVersionedRegister<string> register = Register(cluster, Second, clock, observe: _ =>
        {
            observations++;

            return ValueTask.FromResult(RegisterVersion.First);
        });

        Task<QuePaxaWriteOutcome<string>> write = register.WriteAsync(static _ => "b", maxAttempts: 2, TestContext.CancellationToken);
        for(int attempt = 0; attempt < 2; attempt++)
        {
            //An advance fires only a delay that is already registered. A call that ended without this attempt
            //registers no delay, so its completion ends the wait as well.
            _ = await Task.WhenAny(clock.NextTimerAsync(TestContext.CancellationToken), write).ConfigureAwait(false);
            clock.Advance(BaseDelay);
        }

        QuePaxaWriteOutcome<string> outcome = await write.ConfigureAwait(false);

        Assert.AreEqual(QuePaxaWriteStatus.Undecided, outcome.Status);
        Assert.AreEqual(2, outcome.Attempts, "A stand-down ended the call with attempts left.");
        Assert.AreEqual(2, observations);
        Assert.IsFalse(outcome.Activated);
    }


    /// <summary>
    /// No await on a readiness report's path resumes on the caller's synchronization context, whether a member's
    /// probe runs against a deadline or without one.
    /// </summary>
    /// <remarks>
    /// The first member's probe has not answered when each call returns, so the await that waits on it is the
    /// first to suspend and is reached with the counting context current, and the members after it answer at
    /// once. The deadline arm runs on a fake clock, so its deadline cannot pass while the probe is held.
    /// </remarks>
    [TestMethod]
    public async Task AReadinessReportNeverResumesOnTheCallersSynchronizationContext()
    {
        PostCountingSynchronizationContext context = new();
        FakeTimeProvider clock = new();
        VersionedQuePaxaCluster<string> cluster = new(Schedule(), 3);

        TaskCompletionSource<MemberVersionReport> unbounded = new(TaskCreationOptions.RunContinuationsAsynchronously);
        QuePaxaVersionedRegister<string> patient = Register(cluster, First, clock: clock, observeMember: (member, _) => member.Equals(First)
            ? new ValueTask<MemberVersionReport>(unbounded.Task)
            : new ValueTask<MemberVersionReport>(new MemberVersionReport(Membership.Member(member), RegisterVersion.First)));

        Task<RegisterReadiness> waiting = context.Start(() => patient.ReadReadinessAsync(Timeout.InfiniteTimeSpan, TestContext.CancellationToken));

        Assert.IsFalse(waiting.IsCompleted, "The report did not park on the first member's probe.");

        _ = unbounded.TrySetResult(new MemberVersionReport(Membership.Member(First), RegisterVersion.First));
        RegisterReadiness withoutDeadline = await waiting.ConfigureAwait(false);

        Assert.AreEqual(3, withoutDeadline.Reachable);
        Assert.AreEqual(0, context.Posts, "A probe without a deadline resumed on the caller's synchronization context.");
        Assert.AreEqual(0, context.Sends, "A probe without a deadline resumed on the caller's synchronization context.");

        TaskCompletionSource<MemberVersionReport> bounded = new(TaskCreationOptions.RunContinuationsAsynchronously);
        QuePaxaVersionedRegister<string> racing = Register(cluster, First, clock: clock, observeMember: (member, _) => member.Equals(First)
            ? new ValueTask<MemberVersionReport>(bounded.Task)
            : new ValueTask<MemberVersionReport>(new MemberVersionReport(Membership.Member(member), RegisterVersion.First)));

        Task<RegisterReadiness> raced = context.Start(() => racing.ReadReadinessAsync(ProbeDeadline, TestContext.CancellationToken));

        Assert.IsFalse(raced.IsCompleted, "The report did not park on the first member's probe.");

        _ = bounded.TrySetResult(new MemberVersionReport(Membership.Member(First), RegisterVersion.First));
        RegisterReadiness withDeadline = await raced.ConfigureAwait(false);

        Assert.AreEqual(3, withDeadline.Reachable);
        Assert.AreEqual(0, context.Posts, "A probe raced against its deadline resumed on the caller's synchronization context.");
        Assert.AreEqual(0, context.Sends, "A probe raced against its deadline resumed on the caller's synchronization context.");
    }


    /// <summary>
    /// No await on a write's path resumes on the caller's synchronization context, so a caller that blocks a
    /// single-threaded context on a write cannot deadlock the register's own continuations behind it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Each arm starts one call with a counting context current and restores the caller's before anything
    /// completes, so a continuation reaches the counting context only by having captured it. Only an await
    /// reached before the call's first genuine yield can capture it, so each arm makes a different await the
    /// first to suspend: recorders that have not answered, a publisher that has not finished, a hedging delay,
    /// and a stand-down observation behind a delay short enough to complete at once.
    /// </para>
    /// <para>
    /// The last arm's premise is recorded inside the observation and asserted once the call returns, because a
    /// delay that yielded would move the observation off the caller's context and leave that arm reaching
    /// nothing. Nothing the test supplies awaits on the captured context or runs on it, so every count is the
    /// register's own.
    /// </para>
    /// </remarks>
    [TestMethod]
    public async Task AWriteNeverResumesOnTheCallersSynchronizationContext()
    {
        PostCountingSynchronizationContext context = new();

        //The single-attempt entry point parks on three recorders that have not answered, which is the only way
        //the leader's proposal suspends: a quorum answering at once decides the step synchronously.
        TaskCompletionSource answering = new(TaskCreationOptions.RunContinuationsAsynchronously);
        QuePaxaVersionedRegister<string> proposing = Register(new VersionedQuePaxaCluster<string>(Schedule(), 3), First, resolve: _ => async (_, _) =>
        {
            await answering.Task.ConfigureAwait(false);

            throw new IOException("The recorder answers once the caller's context is gone, and answers with a fault.");
        });

        Task<QuePaxaWriteOutcome<string>> proposed = context.Start(() => proposing.TryWriteAsync("a", TestContext.CancellationToken));

        Assert.IsFalse(proposed.IsCompleted, "The write did not park on its recorders.");

        _ = answering.TrySetResult();
        QuePaxaWriteOutcome<string> unanswered = await proposed.ConfigureAwait(false);

        Assert.AreEqual(QuePaxaWriteStatus.Undecided, unanswered.Status);
        Assert.AreEqual(0, context.Posts, "A write parked on its recorders resumed on the caller's synchronization context.");
        Assert.AreEqual(0, context.Sends, "A write parked on its recorders resumed on the caller's synchronization context.");

        //The retrying entry point decides synchronously and then parks on a publisher that has not finished.
        bool publisherEntered = false;
        TaskCompletionSource publishing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        QuePaxaVersionedRegister<string> publisher = Register(new VersionedQuePaxaCluster<string>(Schedule(), 3), First, publish: async (_, _, _) =>
        {
            publisherEntered = true;
            await publishing.Task.ConfigureAwait(false);
        });

        Task<QuePaxaWriteOutcome<string>> published = context.Start(() => publisher.WriteAsync(static _ => "a", maxAttempts: 1, TestContext.CancellationToken));

        Assert.IsTrue(publisherEntered, "The write did not reach its publisher before it yielded, so this arm parked on an earlier await.");
        Assert.IsFalse(published.IsCompleted, "The write did not park on its publisher.");

        _ = publishing.TrySetResult();
        QuePaxaWriteOutcome<string> committed = await published.ConfigureAwait(false);

        Assert.AreEqual(QuePaxaWriteStatus.Committed, committed.Status);
        Assert.AreEqual(0, context.Posts, "A write parked on its publisher resumed on the caller's synchronization context.");
        Assert.AreEqual(0, context.Sends, "A write parked on its publisher resumed on the caller's synchronization context.");

        //The reconfiguring entry point parks on the hedging delay of a replica that does not lead the version.
        FakeTimeProvider clock = new();
        QuePaxaVersionedRegister<string> reconfiguring = Register(new VersionedQuePaxaCluster<string>(Schedule(), 3), Second, clock);

        Assert.IsTrue(reconfiguring.Learn(new VersionedValue<string>(RegisterVersion.First, First, ProposerEpoch.First, 0, Configuration, "a")));

        Task<QuePaxaWriteOutcome<string>> reconfigured = context.Start(() => reconfiguring.ReconfigureAsync(current => current.Without(Third), maxAttempts: 1, TestContext.CancellationToken));

        Assert.IsFalse(reconfigured.IsCompleted, "The reconfiguration did not park on its hedging delay.");

        clock.Advance(BaseDelay);
        _ = await reconfigured.ConfigureAwait(false);

        Assert.AreEqual(0, context.Posts, "A reconfiguration parked on its hedging delay resumed on the caller's synchronization context.");
        Assert.AreEqual(0, context.Sends, "A reconfiguration parked on its hedging delay resumed on the caller's synchronization context.");

        //The stand-down observation sits behind a delay below one millisecond, which Task.Delay truncates to
        //zero on the system clock, so it completes without yielding.
        TaskCompletionSource<RegisterVersion> observed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        SynchronizationContext? observedOn = null;
        QuePaxaVersionedRegister<string> hedging = Register(new VersionedQuePaxaCluster<string>(Schedule(), 3), Third, observe: _ =>
        {
            observedOn = SynchronizationContext.Current;

            return new ValueTask<RegisterVersion>(observed.Task);
        }, baseDelay: TimeSpan.FromTicks(1_000));

        Task<QuePaxaWriteOutcome<string>> standing = context.Start(() => hedging.TryWriteAsync("a", TestContext.CancellationToken));

        Assert.AreSame(context, observedOn, "The sub-millisecond delay yielded, so the observation ran off the caller's context and this arm reached nothing.");

        _ = observed.TrySetResult(RegisterVersion.First);
        QuePaxaWriteOutcome<string> stoodDown = await standing.ConfigureAwait(false);

        Assert.IsFalse(stoodDown.Activated);
        Assert.AreEqual(0, context.Posts, "A write parked on its stand-down observation resumed on the caller's synchronization context.");
        Assert.AreEqual(0, context.Sends, "A write parked on its stand-down observation resumed on the caller's synchronization context.");
    }


    /// <summary>
    /// Learning refuses a missing record, and a reconfiguration refuses a missing change and a budget below one
    /// attempt, each before the register moves or sends anything.
    /// </summary>
    /// <remarks>
    /// The register already holds a record its own replica wrote, so it leads the next version and nothing but
    /// the argument rule stands between each call and a state it would change: a missing change let through runs
    /// an ordinary write that carries the value forward, a budget of zero returns an undecided outcome that spent
    /// nothing, and a missing record faults on the version it cannot read.
    /// </remarks>
    [TestMethod]
    public async Task TheRegisterRefusesAMissingRecordAMissingChangeAndAReconfigurationBudgetBelowOne()
    {
        VersionedQuePaxaCluster<string> cluster = new(Schedule(), 3);
        QuePaxaVersionedRegister<string> register = Register(cluster, First);
        VersionedValue<string> held = new(RegisterVersion.First, First, ProposerEpoch.First, 0, Configuration, "a");

        Assert.IsTrue(register.Learn(held));

        Assert.ThrowsExactly<ArgumentNullException>(() => _ = register.Learn(null!));

        await Assert.ThrowsExactlyAsync<ArgumentNullException>(
            async () => await register.ReconfigureAsync(null!, maxAttempts: 1, TestContext.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(
            async () => await register.ReconfigureAsync(current => current.Without(Third), maxAttempts: 0, TestContext.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);

        Assert.AreSame(held, register.Committed, "A refused call moved the committed record.");
        Assert.IsEmpty(cluster.Recorded, "A refused call put a request on the wire.");
    }


    /// <summary>
    /// An attempt whose round actually ran and reached no decision still reports that it sent something,
    /// which is what distinguishes it from a delayed writer that stood down before proposing anything.
    /// </summary>
    [TestMethod]
    public async Task AnUndecidedAttemptThatSentAProposalReportsActivated()
    {
        VersionedQuePaxaCluster<string> cluster = new(Schedule(), 3);
        cluster.Partition(1);
        cluster.Partition(2);

        QuePaxaVersionedRegister<string> register = Register(cluster, First);

        QuePaxaWriteOutcome<string> outcome = await register.TryWriteAsync("a", TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(QuePaxaWriteStatus.Undecided, outcome.Status);
        Assert.IsTrue(outcome.Activated, "An attempt that reached its recorders and proposed reported that it never sent anything.");
    }


    /// <summary>
    /// A reserved claim at <paramref name="version"/>'s first step in the name of lane zero of
    /// <paramref name="epoch"/> under <see cref="First"/>.
    /// </summary>
    private static VersionedRecordRequest<VersionedValue<string>> ReservedClaim(RegisterVersion version, ProposerEpoch epoch)
    {
        VersionedValue<string> record = new(version, First, epoch, 0, Configuration, "claimed");
        PrioritizedProposal<VersionedValue<string>> proposal = new(new ProposalKey(ProposalPriority.Reserved, ProposerLane.For(First, epoch)), record);

        return new VersionedRecordRequest<VersionedValue<string>>(version, new RecordRequest<VersionedValue<string>>(RecorderStep.RoundOnePhaseZero, proposal));
    }


    private static string Describe(ImmutableArray<ReplicaId> audience)
    {
        return string.Join(", ", audience.Select(member => Convert.ToHexStringLower(member.AsSpan())[..4]));
    }


    private static QuePaxaVersionedRegister<string> Register(
        VersionedQuePaxaCluster<string> cluster,
        ReplicaId self,
        TimeProvider? clock = null,
        ObserveCommittedVersionDelegate? observe = null,
        TimeSpan? baseDelay = null,
        PublishCommittedRecordDelegate<string>? publish = null,
        ResolveRecorderEndpointDelegate<string>? resolve = null,
        ObserveMemberVersionDelegate? observeMember = null,
        ResolveCommittedRecordReaderDelegate<string>? readCommitted = null,
        ProposerEpoch? epoch = null,
        ProposalPrioritySourceDelegate? drawPriority = null)
    {
        return new QuePaxaVersionedRegister<string>(
            cluster.Genesis,
            self,
            epoch ?? ProposerEpoch.First,
            baseDelay ?? BaseDelay,
            resolve ?? cluster.Resolve,
            drawPriority ?? ProposalPriority.Cryptographic,
            AttemptsPerRecorder,
            clock ?? new UnwaitedTimeProvider(),
            observe,
            resolveCommittedRecordReader: readCommitted,
            publishCommittedRecord: publish,
            observeMemberVersion: observeMember);
    }


    /// <summary>
    /// A publisher that tells the hosts the audience names and records every audience it was handed, so a
    /// test reads what the register computed rather than what the hosts ended up holding.
    /// </summary>
    private sealed class RecordingPublisher(VersionedQuePaxaCluster<string> cluster)
    {
        /// <summary>Every audience handed over, in the order the writes decided.</summary>
        public List<ImmutableArray<ReplicaId>> Audiences { get; } = [];


        public ValueTask PublishAsync(VersionedValue<string> committed, ImmutableArray<ReplicaId> audience, CancellationToken cancellationToken)
        {
            Audiences.Add(audience);
            foreach(ReplicaId member in audience)
            {
                _ = cluster.LearnAtMember(member, committed);
            }

            return ValueTask.CompletedTask;
        }
    }


    /// <summary>
    /// The distinct lanes one replica proposed on at one version, in the order they first arrived.
    /// </summary>
    /// <remarks>
    /// A proposal key repeats across the steps of one attempt, so the distinct lanes are what count the
    /// attempts.
    /// </remarks>
    private static int[] LanesAt(VersionedQuePaxaCluster<string> cluster, RegisterVersion version, ReplicaId replica)
    {
        return [.. cluster.Recorded
            .Where(entry => entry.Version == version && entry.Key.Owner.Replica == replica)
            .Select(entry => entry.Key.Owner.Lane)
            .Distinct()];
    }


    private static QuePaxaLeaderSchedule Schedule(TimeSpan? baseDelay = null)
    {
        ImmutableArray<ReplicaId> order = [First, Second, Third];

        return new QuePaxaLeaderSchedule(HedgingSchedule.Create(order, baseDelay ?? BaseDelay));
    }


    /// <summary>
    /// A four-replica order, which is what a membership change needs: a shrink has somewhere to shrink to and
    /// a replacement has an identity to admit that the three-replica suite has no host for.
    /// </summary>
    private static QuePaxaLeaderSchedule WiderSchedule(TimeSpan? baseDelay = null)
    {
        ImmutableArray<ReplicaId> order = [First, Second, Third, Fourth];

        return new QuePaxaLeaderSchedule(HedgingSchedule.Create(order, baseDelay ?? BaseDelay));
    }


    private static ReplicaId Replica(byte id)
    {
        Span<byte> buffer = stackalloc byte[ReplicaId.Size];
        buffer[0] = id;

        return ReplicaId.FromSpan(buffer);
    }
}
