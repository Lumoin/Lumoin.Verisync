# TLA+ workspace

Model-checked specifications for the protocol tiers this repository ships: the anti-entropy session
pair with the completion frame and its answer, the fold rule of a transfer that travels in parts, the
consensus-anchored checkpoint seal, QuePaxa, Raft's leader election and log rules, and the end of a
runner's loop. The session pair, the parted transfer, the seal, the election, the log and the loop's end
model the code as it is. The two QuePaxa protocol modules model the published protocol, which the code
follows, while the QuePaxa durability module and its torn-write sibling model that code's durable
state, and `QuePaxaInstanceChange` carries that state from one consensus instance to the next.
`QuePaxaMembership` and `QuePaxaIncarnation` are a third case: they model the
reconfiguration and the store binding this repository ships, neither of which is in the published
protocol, since the QuePaxa paper is silent on reconfiguration. `QuePaxaMembershipRestart` puts crashes
under the first of them. `QuePaxaRestart`, `QuePaxaRegisters` and `QuePaxaSuccession` put a proposer
restart on top of the concrete protocol module, and `QuePaxaWriteCall` and `QuePaxaLearn` model the
versioned register above the rounds. The abstraction decisions are documented in each module's
header comment.

## Negative models

A negative model is a configuration that enables a forbidden behavior (or removes a shipped
guard) and whose TLC run MUST report a violation. A green negative run means the model is too
abstract to trust and its positive runs prove nothing. The runners (`Run-SessionAndSeal`,
`Run-QuePaxa` and `Run-Raft`, each as a `.ps1` and a `.sh`) enforce the expected outcome of every
configuration in the matrices below and fail on any deviation. A configuration that no runner pins does not
belong in this directory. The two shapes of each runner read one matrix file, so they pin one set of
configurations and cannot drift apart.

A bound is derived from what the property needs to express, not from what finishes quickly. A
constant chosen for cost can leave the hazard unwritable rather than unreached: the Figure 8
scenario of the Raft log needs a leader, a rival, the leader again and the rival again, so at three
terms the sequence cannot be constructed at all and its negative goes green over a state space in
which the defect does not exist. That green is indistinguishable from the green a sound bound
produces, which is what makes the rule worth stating rather than inferring.

The test that settles a bound follows from it: a positive is only meaningful at a bound where its
paired negative is red. Pinning both arms at the same constants is what shows the bound admits the
hazard, and only then does the positive beside them carry the claim that the guard excludes it.
`RaftElection` takes its term bound per pair on that basis rather than as a concession to run time. The
pairs about who sent a message and about what a restart remembers run at `MaxTerm = 1`, because each of
their negatives is red there. The pair about votes that outlive their candidacy runs at `MaxTerm = 2`,
because a server cannot campaign twice below that and its negatives could not be written; a positive
checked at a bound where its negative is green certifies nothing about the guard between them.

## Toolchain

A `tla2tools.jar` and a Java runtime to run it with. The standard TLA+ distribution supplies both,
the jar at the top of the toolchain directory and a bundled runtime beneath it in `jre`, so
installing that distribution is the whole prerequisite.

What a machine has to tell the runners is where the jar is. `TLAPLUS_HOME`, or `-ToolchainPath`,
names the directory holding `tla2tools.jar`; `TLA2TOOLS_JAR`, or `-Tla2ToolsJar`, names the jar
itself, for an installation that keeps it somewhere other than beside the rest of the toolchain.
Each runner invokes `java` directly with an explicit class path and enters `tla2sany.SANY` and
`tlc2.TLC` by main class, so nothing has to be on `PATH` and no wrapper script has to exist.

The runtime is taken from the toolchain's own `jre` directory first, then from `JAVA_HOME`, and only
then from `PATH`. That order matters on a machine that carries an older `java` on `PATH` for
something else: the current toolchain does not run on it, and the failure that produces reads as a
specification error rather than as the missing prerequisite it is.

`TLA_JAVA_HEAP` sets the heap TLC runs with and defaults to `-Xmx2g`; raise it for a configuration
whose state space outgrows that. SANY parses rather than model-checks and keeps a small heap of its
own regardless. Run from this directory:

    $env:TLAPLUS_HOME = "<the toolchain directory>"
    .\Run-SessionAndSeal.ps1
    .\Run-QuePaxa.ps1
    .\Run-Raft.ps1

or, on a shell:

    export TLAPLUS_HOME=<the toolchain directory>
    ./Run-SessionAndSeal.sh
    ./Run-QuePaxa.sh
    ./Run-Raft.sh

Both shapes take the same switches, spelled for their own host: `-Workers`, `-ToolchainPath`,
`-Tla2ToolsJar` and `-Record` in PowerShell, and `--workers`, `--toolchain-path`, `--tla2tools-jar` and
`--record` on a shell.

A single module or configuration takes the same two entry points the runners take:

    & "$env:TLAPLUS_HOME\jre\bin\java.exe" -Xmx512m -cp "$env:TLAPLUS_HOME\tla2tools.jar" tla2sany.SANY .\SessionPair.tla
    & "$env:TLAPLUS_HOME\jre\bin\java.exe" -Xmx2g -XX:+UseParallelGC -cp "$env:TLAPLUS_HOME\tla2tools.jar" tlc2.TLC -workers 4 -checkpoint 0 -config .\MCSessionPairSafety.cfg .\SessionPair.tla

## Promises, the check and the run record

`PROMISES.md` lists what the models promise, one section per specification. A promise is an invariant or a
property that holds at the green rows named beside it and is shown breakable by the red rows named beside
it, and it claims nothing beyond the constants of those rows. A name that green rows check and no red row
breaks stands apart in the section, as checked without a negative pair. A section can close with its
witnesses, the statements a red row shows to be false of the model on purpose. Each is named with its row
and says what is reachable, so a reader must not assume the statement.

`Check-Models.ps1` holds the text of this directory together. It needs PowerShell 7 and git but no Java,
prints every disagreement it finds and exits with 1 when there is one. It checks that:

- every configuration stands in exactly one matrix row, every row names files that exist, and every
  invariant a red row names is defined and listed in its configuration, while a red row that names none
  checks one temporal property and nothing else;
- `PROMISES.md` names exactly the promises and the witnesses, and the rows for each, that the matrices and
  configurations give;
- this file mentions every configuration a matrix names and no other;
- each matrix has its two runners, and each runner reads the matrix of its own name;
- `Matrix-Runs.tsv` has a current line for each matrix, which `-SkipRecord` leaves out.

`Matrix-Runs.tsv` is the run record. A runner given `-Record`, or `--record` on a shell, writes the line of
its own matrix there when the whole matrix matched its pins, and writes nothing otherwise. The line carries
a digest of the matrix, its configurations, its specifications and the local modules those extend, beside
the date, the TLC version and the counts of green and red rows. A change to any of those files, even to a
comment, makes the line stale until the matrix runs whole again with the switch.

CI runs the check on every build. When a file under this directory changed, and on every release and manual
run, it also runs the session and seal matrix and the Raft matrix. It does not run the QuePaxa matrix, which
takes about two hours: for that one the run record is the evidence. A pull request that changes only
Markdown starts no build, and the check meets it at the push that follows.

    ./Check-Models.ps1

## The session and seal matrix

`SessionPair` is the session and its turn-taking, `PartedTransfer` is what a receiver folds as a transfer arrives in parts,
and `SealProtocol` and `SealRebirth` are the checkpoint seal and the recovery beside it. The CASPaxos register the seal commits through is out of scope and is collapsed to a
linearizable cell with the seal's monotone dominate-or-refuse change function.

| Configuration | Spec | Checks | Expected |
|---|---|---|---|
| `MCSessionPairSafety` | SessionPair | every state invariant of the session, with refusal in either direction, lost refusals, crash, wind-down and a cut connection everywhere | green |
| `MCSessionPairTC` | SessionPair | a merged context implies eventual delivery under arbitrary wind-down, and every state invariant; neither a completion whose answer is lost nor a serving end without the completion frame converges | green |
| `MCSessionPairCrashTC` | SessionPair | a merged context implies eventual delivery with refusal in either direction and crash at every await | green |
| `MCSessionPairDrainClobber` | SessionPair | negative model: the drain epilogue merges a captured context on a wind-down, which no delivery follows | red (required) |
| `MCSessionPairDrainMerges` | SessionPair | negative model: the same drain leaves an Interrupted end with a merged context | red (required) |
| `MCSessionPairLocalDropsMerge` | SessionPair | negative model: the local drops merge the whole context with the fetch still to be answered, and the initiator ends Incomplete with it | red (required) |
| `MCSessionPairDoneMerges` | SessionPair | negative model: the serving end merges the whole context at the done signal and ends Incomplete with it | red (required) |
| `MCSessionPairLiveness` | SessionPair | crash-free fair sessions converge both contexts in one session, whatever number of parts either transfer takes, with one part in flight and no frame rejected | green |
| `MCSessionPairMergedTwice` | SessionPair | negative model: each part merges the whole context, so a side merges it more than once | red (required) |
| `MCSessionPairDropFolds` | SessionPair | negative model: the serving end folds at a drop | red (required) |
| `MCSessionPairCountsPushOnly` | SessionPair | negative model: the completion frame counts no drops, and the serving end rejects the frame of an honest initiator | red (required) |
| `MCSessionPairPushUnasked` | SessionPair | negative model: the initiator sends each push part without waiting for the continue frame | red (required) |
| `MCSessionPairNeverAsks` | SessionPair | negative model: the serving end applies a part of the push and does not ask for the next, so each end waits for the other | red (required) |
| `MCSessionPairNeverAsksRest` | SessionPair | negative model: the same wedge, pinned on the state without a successor it ends in | red (required) |
| `MCSessionPairLastPartConverges` | SessionPair | negative model: the serving end reports converged on the last part of the push, before it is Completed | red (required) |
| `MCSessionPairLastPartVouches` | SessionPair | negative model: the same serving end holds every transfer and has not accepted the completion frame | red (required) |
| `MCSessionPairLocalDropsFold` | SessionPair | negative model: the initiator folds at its local drops | red (required) |
| `MCSessionPairUnansweredCompletes` | SessionPair | negative model: the initiator is Completed at its last send, with the serving end still to apply and merge what is on its way | red (required) |
| `MCSessionPairAnswered` | SessionPair | with a serving end free to refuse at every part, drop and merge, every exchange ends with its word: landed is told as converged, refused as refused | green |
| `MCSessionPairNeverAsksAnswered` | SessionPair | negative model: the serving end does not ask for the next part of the push, and the exchange never ends at the initiator | red (required) |
| `MCSessionPairLandedUnsent` | SessionPair | negative model: the serving end completes and does not send its answer | red (required) |
| `MCSessionPairSilentRefusal` | SessionPair | negative model: the serving end refuses and tells its peer nothing | red (required) |
| `MCSessionPairEarlyRefusal` | SessionPair | negative model: the initiator accepts a refusal only where it awaits the answer, and rejects one that comes earlier | red (required) |
| `MCSessionPairRefusedApplies` | SessionPair | negative model: a serving end that refused goes on applying what still arrives | red (required) |
| `MCSessionPairUnansweredRefusal` | SessionPair | negative model: the initiator converges at its last send beside a serving end that refused | red (required) |
| `MCSessionPairUnansweredEnds` | SessionPair | negative model: the initiator ends at its last send, and no answer has told it anything | red (required) |
| `MCSessionPairUnansweredLoss` | SessionPair | negative model: the initiator converges at its last send beside a serving end wound down before the push | red (required) |
| `MCSessionPairUnansweredAhead` | SessionPair | negative model: the initiator converges at its last send before the serving end has completed | red (required) |
| `MCSessionPairSentConverges` | SessionPair | negative model: the initiator reports converged once its last frame is sent, while it still awaits the answer | red (required) |
| `MCSessionPairDrainRefuses` | SessionPair | negative model: an initiator wound down before its answer ends Refused with nothing refused | red (required) |
| `MCSessionPairDrainConverges` | SessionPair | negative model: a serving end wound down after the done signal and before the completion frame reports converged without a transfer its peer has yet to send | red (required) |
| `MCSessionPairIncompleteWitness` | SessionPair | reachability witness: a serving end does end Incomplete | red (required) |
| `MCSessionPairCutOff` | SessionPair | a connection that ends after any frame: no side has merged the whole context unless its incoming transfer was whole, and a side that completed had every part of both transfers applied | green |
| `MCSessionPairCutOffEveryPart` | SessionPair | negative model: each part merges the whole context, so one is merged behind the first of two parts, before any cut | red (required) |
| `MCSessionPairCutOffCompletes` | SessionPair | negative model: a serving end takes the end of the connection for the end of the exchange | red (required) |
| `MCSessionPairCutOffServingWitness` | SessionPair | reachability witness: a serving end is cut off between two parts of the push | red (required) |
| `MCSessionPairCutOffInitiatorWitness` | SessionPair | reachability witness: an initiator is cut off between two parts of the answer | red (required) |
| `MCSessionPairStrayContinue` | SessionPair | one continue frame that no part gave rise to, in either channel at any moment, beside refusal and wind-down: no end merges, converges or completes past what it applied, and the push stays behind the answer | green |
| `MCSessionPairAnyContinue` | SessionPair | negative model: a continue frame is accepted in every phase, and the push overtakes the answer | red (required) |
| `MCSessionPairRefusalEitherWay` | SessionPair | either end may refuse in place of a frame it cannot send: a refusal that is not lost ends both ends Refused, whichever made it, and two that cross fault neither | green |
| `MCSessionPairSilentInitiatorRefusal` | SessionPair | negative model: the initiator refuses in place of a frame it cannot send and tells its peer nothing | red (required) |
| `MCSessionPairRefusalEitherWayWitness` | SessionPair | reachability witness: a serving end that refused nothing does end Refused on the initiator's word | red (required) |
| `MCSessionPairCrossingRefusal` | SessionPair | negative model: a serving end that refused rejects the initiator's crossing refusal as out of turn | red (required) |
| `MCSessionPairAddOnlySafety` | SessionPair | the add-only exchange: every state invariant with refusal in either direction, crash, wind-down and a cut connection everywhere | green |
| `MCSessionPairAddOnlyAnswered` | SessionPair | the add-only exchange: every exchange ends with the serving end's word | green |
| `MCSessionPairAddOnlyUnanswered` | SessionPair | negative model: the add-only initiator converges at its last send beside a serving end that refused | red (required) |
| `MCPartedTransferSafety` | PartedTransfer | the prefix fold in dot order, at two replicas and two counters: at every cut-off each context covers what its end holds and no standing entry it does not, and a completed exchange leaves both ends equal | green |
| `MCPartedTransferSafetyCounters` | PartedTransfer | the same at two replicas and three counters | green |
| `MCPartedTransferSafetyReplicas` | PartedTransfer | the same at three replicas and two counters | green |
| `MCPartedTransferWholeContext` | PartedTransfer | negative model: each part folds the peer's whole context | red (required) |
| `MCPartedTransferWholeContextReplicas` | PartedTransfer | negative model: the same over three replicas | red (required) |
| `MCPartedTransferWholeReplica` | PartedTransfer | negative model: each part folds the peer's counter for its own replica, past the entry that has arrived | red (required) |
| `MCPartedTransferWholeReplicaReplicas` | PartedTransfer | negative model: the same over three replicas | red (required) |
| `MCPartedTransferAnyOrder` | PartedTransfer | negative model: the prefix fold with the entries arriving in any order | red (required) |
| `MCPartedTransferAnyOrderReplicas` | PartedTransfer | negative model: the same over three replicas | red (required) |
| `MCPartedTransferFoldAtEnd` | PartedTransfer | negative model: a part folds nothing, and the whole context is folded once the transfer is whole | red (required) |
| `MCPartedTransferFoldAtEndReplicas` | PartedTransfer | negative model: the same over three replicas | red (required) |
| `MCPartedTransferPartsOnly` | PartedTransfer | negative model: each part folds its prefix, and the whole context is not folded once the transfer is whole | red (required) |
| `MCPartedTransferPartsOnlyReplicas` | PartedTransfer | negative model: the same over three replicas | red (required) |
| `MCSealForeignFrontier` | SealProtocol | negative model: a member seals a frontier it has not fully observed, so the committed digest omits an element and no member that has observed the frontier can apply it | red (required) |
| `MCSealConcurrentSeals` | SealProtocol | negative model: the register admits a seal that does not dominate the committed one, and two members record commitments with concurrent frontiers | red (required) |
| `MCSealRepeatedFrontier` | SealProtocol | negative model: the same constants, pinned on a frontier the register takes twice, so two members record different digests for it | red (required) |
| `MCSealOffChain` | SealProtocol | negative model: the same constants, pinned on a member whose recorded frontier the register's does not dominate | red (required) |
| `MCSealUncheckedDigest` | SealProtocol | negative model: a member applies a committed seal without checking its digest, and records a seal of a generation it is not on | red (required) |
| `MCSealSafety` | SealProtocol | the chain invariant, the order of any two recorded commitments, recorded-generation consistency and the applicability of a committed seal through seals, applies, merges, adoptions, partitions | green |
| `MCSealCaughtUpWitness` | SealProtocol | reachability witness: a member does catch up with a committed seal it has not recorded | red (required) |
| `MCSealIsland` | SealProtocol | negative model: the shipped protocol still wedges when every partition heals; the partition is not what wedges it | red (required) |
| `MCSealIslandGuarded` | SealProtocol | the full host gate with partitions enabled: partitions that heal never stop the group re-converging | green |
| `MCSealRace` | SealProtocol | negative model: a seal racing gossip wedges the group with no partition at all | red (required) |
| `MCSealProbeOnly` | SealProtocol | negative model: the seal-time probe-fold without the write barrier | red (required) |
| `MCSealProbeOnlyRest` | SealProtocol | negative model: the same wedge, pinned on the state without a successor it ends in | red (required) |
| `MCSealBarrierOnly` | SealProtocol | negative model: the write barrier without the seal-time probe-fold | red (required) |
| `MCSealGuarded` | SealProtocol | the full host gate: group probe-fold at seal plus the write barrier through the apply window | green |
| `MCRebirthDetector` | SealRebirth | the conflicting-identity detector keeps acquired copies stable | green |
| `MCRebirthSilent` | SealRebirth | negative model: vertex-union-by-overwrite silently merges divergent re-mint camps | red (required) |

After the done signal `SessionPair` runs a fetch, its answer and a push, each of up to two parts and each possibly
absent, with up to two drop frames after each answer part; `MaxParts` and `MaxDrops` are those bounds, and every
combination within them is an initial state. The add-only exchange has no drops, so there only the parts vary. Two
parts are the least that have a point between them. A part is a number there: the state counts the parts and drops
each end applied, its partial folds and its merges of the whole context. Each negative model sets `Defect` to the
one rule that is off, and apart from it runs at the constants of a green row that checks the same property.

An end wound down before the done signal is Interrupted and has applied nothing. One wound down after it is
Incomplete and keeps the parts it applied: a serving end has then not merged the whole context, and an initiator
has only if its answer was whole. An initiator wound down after its completion frame and before the answer to it is
Unanswered, and an end that is Completed or Refused before the wind-down stays so. `InterruptedAppliedNothing` and
`IncompleteMergedBehindAnswer` state the two, and `MCSessionPairLocalDropsMerge` and `MCSessionPairDoneMerges`
break the second on one role each. In the same way `MCSessionPairDropFolds` and `MCSessionPairLocalDropsFold` break
`OneFoldPerPart` at the serving end and at the initiator, and `MCSessionPairLastPartConverges` and
`MCSessionPairSentConverges` break `TerminalConverged`. A cut delivers some prefix of what was under way in each
direction and winds both ends down, and `MergedOnlyWhole` holds in every reachable state, so at every cut.

A session converges at an end only once the exchange has landed there: at the initiator on the landed answer, at
the serving end on the completion frame. `ConvergedBehindLanded` states the first and
`ServingConvergedHoldsTransfers` the second. The done signal precedes every transfer, so a serving end that took it
for convergence would vouch for a transfer it never received, which is what `MCSessionPairDrainConverges` shows.
The shipped end is Incomplete. `MCSessionPairTC` has no crash and no refusal, so an exchange cut short by either is
outside it, and `MCSessionPairSafety` carries the same invariants there without the fold-delivery property.

`NoHonestFrameRejected` is the turn-taking seen from the guards: between two honest ends no handler refuses a frame
for its phase or its count. The continue frame's guard has nothing to reject there, so `MCSessionPairStrayContinue`
sends one frame that no part gave rise to, and leaves out that invariant and `OnePartInFlight`, which such a frame
may break.

`StopsOnlyAtRest` says what a state without a successor has to be, which stands in for the deadlock check the rows
switch off. The initiator has stopped, in one of the states that end its session, on a frame it rejected or in a
crash. The serving end is in one of the states that end its session, or has stopped on a rejected frame or in a
crash, and unless it has stopped its incoming channel is empty. Where nothing can cut the exchange short, both ends
are Completed or both are Refused. The loop of a completed or refused serving end runs on until its host winds it
down, so it need not have stopped. The wedge of `MCSessionPairNeverAsksRest` is the state the invariant excludes.

In `SealProtocol` the invariant of the same name says that a group with no step left has recorded the committed
seal at every member and has observed exactly its frontier. `MCSealGuarded` lists it and `MCSealProbeOnlyRest`
breaks it. The shipped protocol does not have it, because a member the generation fence keeps from the committed
seal can be left with no step, and where partitions are enabled a step is always possible, so it would say nothing
there. The other two modules have no such invariant: a run of `PartedTransfer` ends where its exchange does, and a
run of `SealRebirth` ends with the copies spread or with two camps the detector keeps apart.

A refusal is one frame in both directions, legal in every phase before the receiver's own end and never answered. A
serving end whose host refused answers at once and ignores the transfer frames and the refusal that still arrive.
The model lets either end refuse at each of its sends but that of the landed answer, prologue included, and a
refusal is lost where a crash is allowed, because the connection failed. A landed answer the channel cannot carry
leaves the serving end Completed with nothing sent, which is the lost arm of that send.
`MCSessionPairRefusalEitherWay` allows neither crash nor wind-down: with them on, a refusal need not be told, and
only the safety rows speak. A symbol limit or a counter-advance limit that is passed faults the session and tells
the peer nothing, which is the crash action here, and a contract mismatch is not modelled, so what those three
answer is the unit suite's.

The host supplies the frontier a seal is computed at, and two checks in `CheckpointedSequence.Seal` bound it. The
quiescence probe refuses a frontier that leaves uncovered an insert the sealer holds, and it cannot report an
insert the sealer never received. The dominance check refuses a frontier the sealer has not fully observed.
`MCSealForeignFrontier` withdraws the second. Neither `RecordedOnChain` nor `RecordedGenConsistent` reads what a
digest covers. What breaks is that the committed digest is one nobody who catches up can reproduce, so the step
that applies the seal is disabled at such a member, and `CaughtUpMemberCanApply` is that. The liveness rows cannot
carry this pair: without the host gate `GroupConverges` is red with the check in force, and the gate's probe-fold
admits only the sealer's own context, which the check admits too. `MCSealUncheckedDigest` withdraws the digest
check at the other end, where a committed seal is applied, and a member then records a seal of a generation it is
not on. The two halves of the host gate are each red alone, the probe-fold in `MCSealProbeOnly` and the write
barrier in `MCSealBarrierOnly`.

`PartedTransfer` holds the rule a parted transfer rests on: entries travel in ascending dot order, and after a
part the receiver folds the peer's context for the replicas below that of the part's last entry, and that
entry's counter for its own replica. A part is one entry there, and every state of an exchange is a possible
cut-off. The positive's three bounds are two replicas with two and three counters and three replicas with two;
each negative is red at the first and the last of them, and the middle one contains the first. Local writes
during an exchange, two sessions of one end, a peer that breaks the rules and the turn-taking of the frames are
outside it, the last being `SessionPair`'s. No row checks deadlock, because a run ends where its exchange does.

Gossip hands over the later recorded commitment, as `CheckpointedSequence.Merge` does, so a member can record a
commitment without applying it. That is confined to one generation by the fence, and no outcome in the table
depends on it.

`CheckpointedSequence.Merge` refuses two operands whose recorded commitments differ at one ballot, or whose
frontier at the higher ballot is behind or concurrent to the other. `RecordedFrontiersAreOrdered` and
`OneCommitmentPerFrontier` say that no two members of the model are such operands, where commitments differ by
their digest and the model's flag for a change of the base is not compared, so the refusals meet only a forged or
corrupt one, or a host that recorded what the register never chose. What they rest on is the register's rule that a
new seal strictly dominates the committed one, which `SealsAscend` withdraws. The model has no ballots: a frontier
stands in for the ballot it was admitted at, so the rows say nothing about a commitment recorded under a ballot it
was not learned at.

## The recorded-session matrix

`SessionPairTrace` holds `SessionPair` to what the code says. `SessionPairTraces` is generated: the test
`TheCommittedTracesAreWhatTheSessionsSay` runs two real ends of `AntiEntropySession` through eight scenarios, one
delivered frame at a time, and fails when the committed file is not what they said. These rows ask the model whether it
can say the same.

| Configuration | Spec | Checks | Expected |
|---|---|---|---|
| `MCSessionPairTraceWhole` | SessionPairTrace | reachability witness: the recording of a fetch, its answer, a drop and a push of one part each is a behaviour | red (required) |
| `MCSessionPairTraceParted` | SessionPairTrace | reachability witness: the same with two parts in each transfer, two drops after each part of the answer and one local drop | red (required) |
| `MCSessionPairTracePushOnly` | SessionPairTrace | reachability witness: the recording of a push with nothing to fetch | red (required) |
| `MCSessionPairTraceAddOnly` | SessionPairTrace | reachability witness: the recording of an add-only fetch and its answer of two parts each, with nothing to push | red (required) |
| `MCSessionPairTraceRefusedDrop` | SessionPairTrace | reachability witness: the recording of a serving end whose host refuses a drop between two parts of the answer | red (required) |
| `MCSessionPairTraceInitiatorRefuses` | SessionPairTrace | reachability witness: the recording of an initiator that cannot send its push and refuses in its place | red (required) |
| `MCSessionPairTraceCrossing` | SessionPairTrace | reachability witness: the recording of a refusal by each end, the two crossing | red (required) |
| `MCSessionPairTraceCut` | SessionPairTrace | reachability witness: the recording of a connection that ends with the serving end's continue frame under way | red (required) |
| `MCSessionPairTraceMiscountRefused` | SessionPairTrace | the parted recording with a completion count that leaves out the drops is no behaviour | green |
| `MCSessionPairTraceMiscountSaid` | SessionPairTrace | negative model: the completion frame counts no drops, and the same edited recording is a behaviour | red (required) |
| `MCSessionPairTraceUnaskedRefused` | SessionPairTrace | the parted recording with the second push part sent before it is asked for is no behaviour | green |
| `MCSessionPairTraceUnaskedSaid` | SessionPairTrace | negative model: the initiator pushes without waiting, and the same edited recording is a behaviour | red (required) |

A recording is the frames each end's channel accepted, in order, and what can be observed of each end after its run:
its state, whether it converged, refused or rejected, and how many parts, drops, partial folds and merges its host
took. A frame is its type, the number the model gives it, and `after`, the number of frames its sender had received when
it sent it, the one it was handling included. Without `after` the turn-taking would be lost, because an initiator that
pushes its second part unasked says the same frames in the same order. The steps that send nothing are free, and so is
the ground truth, which TLC finds among the initial states.

`RecordingIsNoBehaviour` denies that the model can say the recording and end as the code ended, so each scenario is
pinned red. The other four rows are the control. Each edited recording changes one number of one frame of the parted
recording and stops at that frame: the shipped protocol cannot say it, and it can be said once `Defect` switches off the
one rule the edit offends, so the edit is refused for that rule and not for a mismatch elsewhere.

The inclusion runs one way, from the code to the model, over eight scenarios and one delivery schedule each. It does not
show that the code can do all that the model can, and it says nothing of symbols, dots, the content of a fold, the words
of a refusal, a dishonest peer, a crash, a lost refusal or any other schedule. The test judges only that the committed
file is what the code says. A file that was written again is judged by these rows alone, so it counts for nothing until
they have run.

## The QuePaxa matrix

`QuePaxaAbstract` is Algorithm 1 of the QuePaxa paper over threshold synchronous broadcast, with the
two tcast properties as the network's contract. `QuePaxaConcrete` is Algorithm 4 over the interval
summary registers of Algorithm 3, asynchronous and message-passing. Each module names the paper's lemma
or algorithm at the operator that states it, and its header says which modelling decisions it takes.

| Configuration | Spec | Checks | Expected |
|---|---|---|---|
| `MCAbstractSafety` | QuePaxaAbstract | the five Appendix B lemmas over every starting assignment, two rounds, no crashes | green |
| `MCAbstractCrash` | QuePaxaAbstract | the same with one replica permitted to crash at any point in a round | green |
| `MCAbstractSweep` | QuePaxaAbstract | the baseline swept to three priorities, so a round can hold a strict ranking of all three proposals as well as every tie pattern two priorities can make | green |
| `MCAbstractTieDetection` | QuePaxaAbstract | the five Appendix B lemmas under Algorithm 5's uniqueBest predicate, with the priority key reduced so that ties are reachable, over one round | green |
| `MCAbstractNoUniversalWitness` | QuePaxaAbstract | negative model: tcast returns a merely received input rather than a universally delivered one, which is property T2 withdrawn | red (required) |
| `MCAbstractDecideOnCommon` | QuePaxaAbstract | negative model: the decision predicate reads best(C) where Algorithm 1 reads best(E) | red (required) |
| `MCAbstractCarryExistent` | QuePaxaAbstract | negative model: the round carries best(E).value where Algorithm 1 carries best(C).value | red (required) |
| `MCAbstractTiedPriorities` | QuePaxaAbstract | negative model: the proposal key is the priority alone, with the priority space collapsed so every round ties | red (required) |
| `MCAbstractFirstInput` | QuePaxaAbstract | negative model: a tcast returns on the first input it hears, which is property T1 withdrawn, and the sets a round reads fall below a majority | red (required) |
| `MCAbstractUnwitnessedSets` | QuePaxaAbstract | negative model: the constants of `MCAbstractNoUniversalWitness`, pinned on the containment of the universal sets in the common ones, which agreement rests on | red (required) |
| `MCAbstractCommonRedelivery` | QuePaxaAbstract | negative model: the constants of `MCAbstractDecideOnCommon`, pinned on a replica that would deliver a second and different value | red (required) |
| `MCConcreteSingleLeader` | QuePaxaConcrete | Algorithm 4 unmodified under the leader agreement Section 4.2.5 assumes | green |
| `MCConcreteTwoLeaders` | QuePaxaConcrete | negative model: two proposers each believe they lead round one, so two proposals carry the reserved priority and Lemma C.10 loses its hypothesis | red (required) |
| `MCConcreteIdenticalKeyOnly` | QuePaxaConcrete | negative model: the fast-path defence alone, which makes two fast decisions agree but does not stop the losing proposer spreading the other reserved-priority proposal | red (required) |
| `MCConcreteFirstClaimBindsOnly` | QuePaxaConcrete | negative model: first-come binding alone, where nothing makes the recorders agree on whom they bound | red (required) |
| `MCConcreteConfiguredLeaderOnly` | QuePaxaConcrete | the configured-leader defence alone, which is the one that holds | green |
| `MCConcreteTwoLeadersGuarded` | QuePaxaConcrete | the same two believed leaders with all three defences in force | green |
| `MCConcreteDeclaredScheduleBinds` | QuePaxaConcrete | the declared-schedule defence alone, where each recorder binds the first leader a request names and refuses any request naming another | green |
| `MCConcreteSingleLeaderDeclaredSchedule` | QuePaxaConcrete | the declared-schedule defence with the schedule agreed, which must match `MCConcreteSingleLeader` state for state | green |
| `MCConcreteRewindingRecorder` | QuePaxaConcrete | negative model: a recorder takes a request for any step but its own for a new step, so a stale one turns its clock back under an unread answer | red (required) |
| `MCConcreteLaggingRecorder` | QuePaxaConcrete | negative model: a recorder follows by one step at a time, so it answers a request from below the step it was asked about | red (required) |
| `MCConcreteFirstClaimBinding` | QuePaxaConcrete | what first-come binding does give: a recorder that has not left the first step holds the reserved claim of the proposer it bound and of nobody else | green |
| `MCConcreteUnboundClaim` | QuePaxaConcrete | negative model: the same bounds with the binding withdrawn, so a recorder holds a reserved claim and has bound nobody | red (required) |
| `MCConcreteBindingWitness` | QuePaxaConcrete | reachability witness: a recorder binds a proposer on a claim its register never takes in | red (required) |
| `MCConcreteMixedLeaderlessWideDowngrade` | QuePaxaConcrete | negative model: one recorder honours no leader while the others honour the agreed one, which is the state a host reaches before it has learned the version the leader is derived from, with the downgrade applied at every step | red (required) |
| `MCConcreteMixedLeaderlessNarrowDowngrade` | QuePaxaConcrete | the same mixed configuration under the downgrade the library applies, which is the round's first step, where the reserved priority is read | green |
| `MCConcreteSplitLeadersWideDowngrade` | QuePaxaConcrete | negative model: the recorders disagree about whom the defence protects, with the defence in force at every one of them and the downgrade at every step | red (required) |
| `MCConcreteSplitLeadersNarrowDowngrade` | QuePaxaConcrete | negative model: the same split under the downgrade the library applies, which must not rescue it and does not | red (required) |

The two mixed and the two split rows exist because a versioned register derives the leader from committed state, so two recorders
that have learned different amounts would otherwise be unrepresentable. `RecorderLeader` is therefore a
function over the recorders rather than a single scalar, and `ConfiguredLeader` remains for the
declared-schedule arm. They are the two-by-two of the two misconfigurations against the two downgrade
widths, and the narrow arm carries the rule the library applies: the recorder rewrites a declined reserved
claim at the round's first step and records one arriving above that step verbatim. Every other concrete
configuration carries the narrow rule too, and each that checks agreement has the same state count under the
wide one, which is what says the narrowing is inert wherever the recorders are uniform rather than merely
harmless there.

The split is red under both widths, and that is what makes the deployment obligation a checked fact rather
than prose: a recorder that derives a different leader for the instance must not serve the instance,
because two reserved claims are then honoured at the step the fast path reads. The mixed pair names the
second key rather than the non-uniform configuration itself as the cause of that configuration's
divergence. Under the wide rule the recorder honouring no leader rewrites the leader's carried template at
every step, so one logical proposal exists under two keys through the ordinary phases and a quorum holding
only the rewritten copy carries an ordinary proposal past it; under the narrow rule the rewrite reaches the
first step alone and the configuration is green. That green is not a licence to run such a cluster: it
holds at one leaderless recorder of three and at this bound, and a host that cannot derive the instance's
leader declines it rather than serving it leaderless.

The first-claim binding is made when a claim is served and not when the register takes it in, and
`MCConcreteBindingWitness` shows that the two differ. The binding is sound all the same because of the
narrow downgrade: it is read at the round's first step alone, and a recorder that has left that step records
nothing there. `BindingNamesTheRecordedClaim` states what is left to hold, and `MCConcreteFirstClaimBinding`
checks it where the binding is the only defence. That row stops after step 5, because no binding is read past
step 4 and step 5 is where a carried proposal first brings the reserved priority to a recorder. In
`MCConcreteTwoLeadersGuarded` the binding declines nothing, because the configured leader is the only one
whose claim is honoured there. No row combines the binding with the wide downgrade, which would read it at
every step.

## The QuePaxa durability matrix

`QuePaxaDurable` is one recorder across a crash: what has to be on stable storage before it answers,
what a restart brings back, and what a restart is allowed to take away. Lemma C.10's argument for the
fast path turns on the first proposal of a step never being overwritten, which a running recorder holds
by construction, because Algorithm 3 assigns the first proposal only on the branch that advances the
step. A crash is where it can be lost, and a recorder that comes back below the step it answered from
takes a fresh first proposal at a step a proposer has already read.

The module is a single recorder, and that follows from the protocol rather than from cost. Recorders
are passive and never address one another, all communication being proposer-to-recorder, so indexing
every variable by a recorder would give a product of independent copies with no shared variable between
them, and the invariant over that product is the conjunction of the per-recorder ones. The
cross-recorder property, that two quorums never decide differently, is `QuePaxaConcrete`'s and is not
repeated. Three rules are constants in the `RaftLog` mould, so the model is what says each of them is
load-bearing rather than tidy: `RepliesAfterPersist`, the persist-before-reply obligation;
`RestoresFromDurableState`, the restore itself; and `PersistsWholeRegister`, whether the durable state
is all four register fields or the step and the first proposal alone.

| Configuration | Module | What it models | Expected |
| --- | --- | --- | --- |
| `MCDurableRecorder` | QuePaxaDurable | all three rules in force, where no crash takes back an answer a proposer has read | green |
| `MCDurableVolatileReply` | QuePaxaDurable | negative model: the persist-before-reply obligation withdrawn, so an answer leaves on state the disk does not hold | red (required) |
| `MCDurableFreshRestart` | QuePaxaDurable | negative model: the restore withdrawn, so a recorder that persisted faithfully comes back unwritten anyway | red (required) |
| `MCDurablePartialPersist` | QuePaxaDurable | negative model: the durable state is the step and the first proposal alone, so the prior aggregate a reply carried does not survive the crash | red (required) |
| `MCDurableStepZeroServed` | QuePaxaDurable | negative model: the same obligation withdrawn, pinned instead on the premise a host's step-zero short circuit rests on | red (required) |

All five run at the same constants, three proposal keys over steps four to seven, which is one complete
round and is what the concrete configurations run. Three keys rather than two is `MCAbstractSweep`'s
reason: two are enough for a first proposal that differs from another, and three for a strict ranking
of all of them as well as every tie two can make. Every negative is red at exactly the constants the
positive is green at, which is the test the bounds rule above sets.

The ghost state is what makes the property checkable at all. Stated as "a proposer never reads a first
proposal at a step the recorder later re-takes" it refers to the future, and TLC checks state predicates
rather than two-point trace properties. `served[s]` records the summary the recorder has answered for
step `s`, and `ServedFirstIsStable` and `ServedPriorAggregateIsStable` assert that a recorder standing
at `s` still holds it, which is a state predicate. The ghost survives a crash because it is what a
proposer holds rather than what the recorder does, and that is the whole of why it can express the
loss. Keeping one summary per step rather than a set of them loses nothing, because a second answer
differing from the first is reachable only through a state in which the recorder already stands at that
step holding the differing summary, and the invariants fail in that state before any action can
overwrite the ghost.

Each negative lists exactly the invariant it exists for and no other, which here is a requirement
rather than a habit. Two of the three rules break more than one of these invariants when withdrawn,
and TLC stops at its first violation, so a negative listing more than one reports whichever it reaches
first. That choice is sometimes decided and sometimes a tie: withdrawing the persist-before-reply
obligation reaches `StepZeroDurableStateWasNeverServed` strictly earlier than `ServedFirstIsStable`,
so a merged configuration never reaches the second at all, while withdrawing the restore reaches both
at the same depth and names one of them for reasons no run reproduces. Both were checked by running the
merged configurations rather than argued.

The last two configurations carry identical constants and differ only in the invariant each lists,
which is the first of those cases. `MCDurableStepZeroServed` is what the pair exists for: rebuilding
a step-zero durable state as an unwritten register is what a host's restore does with a snapshot the
recorder's own restore refuses, and it is safe only because such a state has answered nothing. What
makes that true is the reply waiting for the write, so the dependency between the two rules is checked
here rather than argued.

`TypeOK` carries the other half of that restore. A durable state at step zero holding no proposal in
any slot is the only step-zero state a faithful host writes, so the snapshot the restore refuses is one
this module says is unreachable rather than one it has to defend against - under a faithful store,
which is this module's standing assumption and is exactly what the torn-write matrix below withdraws.
Which states the restore refuses, as against which states a host reaches, stays with the unit suite,
where each rule is pinned by a rejection test and a mutant; which refusals a real store can make
necessary is the torn-write matrix's subject.

## The QuePaxa torn-write matrix

`QuePaxaTornWrite` is the durability model's store made unreliable: a write that can land field by
field, a store that can return a tuple it was never given, and the restore's state-local refusal
rules standing between the disk and the register. It answers the one durability question the unit
suite cannot: which torn snapshots the restore's rules catch, and which they provably cannot. The
module extends `QuePaxaDurable` rather than copying it: `Serve`, `Persist`, `Observe`, `Init`, the
served ghost and all four parent invariants are inherited as the same operators and cannot drift,
and the crash action is the one restatement - `GuardedCrash` places the restore guard in front of
the parent's `Crash` body, and the atomic configurations' digit-for-digit identity with
`MCDurableRecorder` is what holds that restatement to the parent. That placement is itself a checked result
rather than taste: the parent's `TypeOK` asserts the durable tuple is one a faithful host wrote,
which is precisely what a tear falsifies, so `MCTornDurableShape` lists the parent's `TypeOK` and is
red on it, and an in-module dimension would have had to weaken a shipped invariant under a constant.

Three rules are constants in the shipped mould. `WritesTupleAtomically`: a durable write lands whole
or not at all, and its withdrawal admits every per-field mix of the tuple on the disk and the tuple
being written, which covers every prefix tear under every field order a codec could pick, so the
results are independent of a serialization order nothing in this repository fixes.
`StoreReturnsWhatItWrote`: the store returns only tuples it was given, and its withdrawal admits
fabrication, kept apart from tearing because it answers a different question. And
`RestoreRefusesImpossibleStates`: a restart runs the refusal rules, in their expressible form - the
step floor, a first proposal above step zero, an aggregate ordering at or above it, no carry into the
round's first step, and nothing in any slot at step zero. A refused restore is a disabled crash: the
C# restore throws and the host does not start, so a refused host answers nothing further, and
disabling the action is exact for safety - the reachable states and the violation depths are those an
explicit halted-host encoding would produce - and silent about availability. The refused tuple stays
on the disk, where `DurableStateIsRestorable` reads it, so the refusal is checked and only the
restart is elided.

| Configuration | Module | What it models | Expected |
| --- | --- | --- | --- |
| `MCTornAtomic` | QuePaxaTornWrite | atomic writes, faithful store, restore guard in force; must reproduce `MCDurableRecorder` digit for digit | green |
| `MCTornAtomicUnvalidated` | QuePaxaTornWrite | the same store with the guard withdrawn; must reproduce the same digits, so the rules refuse nothing a faithful host writes | green |
| `MCTornRefusedTear` | QuePaxaTornWrite | negative model: a torn write leaves a tuple the restore refuses - the caught half | red (required) |
| `MCTornAcceptedTear` | QuePaxaTornWrite | negative model: a torn write leaves a tuple the restore accepts that contradicts an answer already given - the uncatchable half | red (required) |
| `MCTornRestoreLoses` | QuePaxaTornWrite | negative model: the accepted tear restored, so the register comes back holding a different first proposal at an answered step | red (required) |
| `MCTornPriorAggregate` | QuePaxaTornWrite | negative model: the accepted tear that moves the aggregate a proposer's phase two and three read | red (required) |
| `MCTornDurableShape` | QuePaxaTornWrite | negative model: the parent's `TypeOK` under tearing, which is the placement argument as a run | red (required) |
| `MCTornStepZeroPremise` | QuePaxaTornWrite | the tearing green: no tear breaks the step-zero premise, and the guarded register never leaves recorder-reachable states | green |
| `MCTornUnguardedRestore` | QuePaxaTornWrite | negative model: the guard withdrawn, so a torn restore installs a register state the register cannot reach on its own | red (required) |
| `MCTornFabricated` | QuePaxaTornWrite | negative model: atomic writes and the guard in force against a lying store - the boundary of what atomicity buys | red (required) |
| `MCTornFabricatedStepZero` | QuePaxaTornWrite | negative model: the same constants, pinned on the step-zero premise, which a store breaks by returning an unwritten state after an answer | red (required) |

All eleven run at the parent's constants with all three parent durability rules in force, because a
corruption result under a withdrawn durability rule would not say which of the two produced it.

The headline is a pair, and neither arm alone is the result. `MCTornRefusedTear` is the caught half:
the refusable mixes include a landed step with no first proposal beside it and a step-zero tuple
carrying a proposal, which is the one register shape the versioned host's own restore in
`QuePaxaVersionedNode.FromState` refuses rather than handing to the recorder's restore, and
which no other configuration in this directory can hand that check as a reachable input.
`MCTornAcceptedTear` is the uncatchable half: TLC's own counterexample tears a single field - the
register at `(6,1,1,1)` over an answered durable `(5,1,1,Nil)`, the write landing only the carried
aggregate, leaving `(5,1,1,1)` on the disk - and the mix passes every rule because it is a state some
honest run of the register reaches, so only the history of what was answered says otherwise. The
accepted mixes are crash-free reachable inside `MCDurableRecorder`'s own green, so any state
predicate that refused them would turn the shipped positive red: there is no stronger state-local
rule to write, and whole-tuple atomicity is load-bearing in the persist contract rather than
advisory. `MCTornFabricated` bounds the claim from the other side: with writes atomic and the guard
in force, a store that returns a tuple it was never given still hands the restore an accepted state
contradicting an answer already given - atomicity defends against tearing and not against a lying
store, whose defence is a self-checking document, outside this alphabet.

Each negative lists exactly the invariant it exists for, and the merged runs that justify the
assignments were run rather than argued. A configuration listing all five red subjects names the
parent's `TypeOK` on every attempt, because the earliest tears break the durable shape and the
restorability predicate in the same states, so the shallow pair is an order-dependent tie and a
merged listing names whichever comes first in the file - swapping the order swaps the answer.
`DurableRestoreKeepsEveryAnswer` is reached strictly before either stability invariant - it reads
the disk, and the crash that moves the loss into the register is one transition further - so a
merged listing of the three never reports the stability pair at all. The two stability invariants
are reached at the same depth, and repeated merged runs name sometimes one and sometimes the
other - the same irreproducible naming the durability matrix records for its fresh-restart
negative, there between a different pair of invariants. The two singleton-constant negatives are
justified the same way: at the unguarded constants the parent's `TypeOK` masks
`RegisterHoldsOnlyRecorderStates`, and at the fabrication constants it masks everything, so each
row at either lists its own subject alone.

`MCTornStepZeroPremise` is the tearing green and the module's one exhaustive run over the tear
alphabet, at 10,694,841 states generated and 641,422 distinct, reproduced digit for digit over
three runs. It certifies that no tear breaks the premise the host's step-zero short circuit rests
on - after the first completed write both mix sources stand at or above the round's first step, so
the durable step never returns to zero. `MCTornFabricatedStepZero` is the premise's own negative in this
module, because a store that lies can return the unwritten state no tear leaves. The row also certifies,
through `RegisterHoldsOnlyRecorderStates`, that the
guarded restore keeps the register inside the states a recorder-driven register can hold, which is
the closure of the accepted set under the register's own operation. One boundary of that green must
be read precisely: the step-zero-carries-a-proposal clause gets a reachable input here, but no
invariant in this alphabet expresses what it defends, which is the silent discard of a proposal that
was never answered. Withdrawing that clause alone breaks nothing the `served` ghost records, so the
green must not be read as the C# check being redundant - what it protects is outside what this
module can state.

These two modules certify the step-zero premise for a single consensus instance and for nothing wider.
In the versioned host, `QuePaxaVersionedNode.Learn` adopts a newer committed record and installs an
unwritten recorder for the instance after it, which stands at step zero, and the next durable write
makes that register the stored one. Across instances the durable step therefore does return to zero.
Neither `QuePaxaDurable` nor this module has a version or an action that replaces the register. The next
section does.

## The QuePaxa instance-change matrix

`QuePaxaInstanceChange` is one versioned host that learns a committed record, leaves the instance it was
serving and starts the next one with an unwritten register, with a crash possible on either side of the
write that records the change. It extends `QuePaxaDurable` and inherits `Serve`, `Observe` and the
stability invariants, whose `served` holds the answers of the instance the host is serving. `Persist` and
`Crash` are restated because they carry the instance beside the register.

Three rules are constants. `RepliesAfterInstanceWrite` has a reply for an instance wait for the write
that records the change to it. `WritesInstanceWithRegister` makes the instance and the register one write.
`RestoreRefusesForeignRegister` is the check `QuePaxaVersionedNode.FromState` makes on the versions the
register's own proposals carry.

| Configuration | Spec | Checks | Expected |
|---|---|---|---|
| `MCInstanceChangeDurable` | QuePaxaInstanceChange | every rule in force: no crash takes back an answer for the instance the host stands at, or returns it to an instance before one it has answered for | green |
| `MCInstanceChangeVolatile` | QuePaxaInstanceChange | negative model: the host answers for the new instance before the write that records it, and after a crash answers one step twice | red (required) |
| `MCInstanceChangeReturns` | QuePaxaInstanceChange | negative model: the same constants, pinned on the return to the earlier instance, which is reached first | red (required) |
| `MCInstanceChangeVolatilePrior` | QuePaxaInstanceChange | negative model: the same constants, pinned on the aggregate from the step below, which the host answers differently after the crash | red (required) |
| `MCInstanceChangeSplitWrite` | QuePaxaInstanceChange | negative model: the instance and the register are two writes, and the unwritten register lands over an answered one | red (required) |
| `MCInstanceChangeSplitPremise` | QuePaxaInstanceChange | negative model: the same constants, pinned on the premise that an unwritten register on the disk has answered nothing for the instance beside it, which falls before any crash | red (required) |
| `MCInstanceChangeForeignRegister` | QuePaxaInstanceChange | negative model: two writes and no check on the register's own proposals, so one instance is served from the register of another | red (required) |
| `MCInstanceChangeWitness` | QuePaxaInstanceChange | reachability witness: a new instance is in memory, with a proposal recorded, over an answered earlier one on the disk | red (required) |

The first three negatives share their constants and differ in the invariant each lists, on the durability
matrix's precedent, and so do the two about the split write.
`MCInstanceChangeSplitWrite` runs with the restore's check in force, and that is its
point: the check reads the proposals in the register, an unwritten register has none, and a host that has
forgotten its answers looks exactly like one that has just learned the record. The single write is
therefore the store's obligation and not something a restore can stand in for.

The parent's `StepZeroDurableStateWasNeverServed` is false of a versioned host and no configuration here
lists it. `UnwrittenDurableInstanceWasNeverServed` is the premise that holds: an unwritten register on
the disk has answered nothing for the instance stored beside it.

Three things are outside these rows. A write that tears inside one instance is the torn-write matrix's
and is not combined with the change. The membership is not modelled, and neither is the rule for when a
learn is written before it is answered: where it moves the membership or skips a version, where the write
such a learn owed has failed and is still owed, and always under `LearnDurability.Durable`. And the
instances are numbered one to three, which lets a host
change twice and lets it skip an instance, and leaves a longer run of changes out.

## The QuePaxa membership matrix

`QuePaxaMembership` is dynamic membership for the versioned register: the configuration is a field
of the decided record, and the configuration carried by the record decided at version *v* governs
consensus instance *v+1* and no other. It sits above `QuePaxaConcrete` rather than beside it. One
instance's protocol is collapsed into a single atomic `Decide` guarded by a quorum of that
instance's configuration, because the question here is not whether an instance is safe - that is
`QuePaxaConcrete`'s discharged subject - but whether every quorum that ever completes lies inside
one configuration, and whether two hosts serving one instance can derive different ones. The
composition between the two modules is a named predicate rather than a checked refinement:
`QuePaxaConcrete` assumes the recorders of one instance run under one configuration, and
`OneConfigurationPerInstance` is that assumption discharged as a checked invariant here for the hosts of
one chain. Hosts of two chains can stand at one version number under different configurations, as they do
in the initial state of `MCMembershipGuardedGenesis`. They serve two registers, and
`NoCrossClusterDecision` is what says that no decision counts a host of another chain.
That argument is exact for the leader hypothesis and holds for the recorder set only because
`QuePaxaConcrete` carries a single `Recorders` constant.

Every row below has run and matched its pin. The four greens explored their state spaces to
exhaustion with nothing left on the queue - `MCMembershipShipped` at 11,555,481 states generated
and 2,838,113 distinct, `MCMembershipDisjointChange` at 4,477,323 and 1,082,351,
`MCMembershipRemovedProposer` at 946,629 and 245,515, and `MCMembershipGuardedGenesis` at 3,873
and 2,044 - and each negative went red on exactly the invariant its own configuration names. A red
here is pinned by its exit code and by the invariant TLC reports and by nothing else, because a
run that stops at its first violation leaves the state counts to whichever states the workers had
reached at that instant.

The three assignments with more than one candidate were settled by merged runs rather than argued,
which is this directory's rule. `MCMembershipLocalConfig` and `MCMembershipOutsiderCounted` each
list the shallower of their two candidates and the merged listings name it: the local
configuration reaches `OneConfigurationPerInstance` at depth 3 with `Agreement` one decision
further on, and the counted outsider reaches `DecisionsCountOnlyMembers` at depth 2, because the
stranger is counted in the very first decision while the fork that breaks `Agreement` needs a
second decision to stand beside the first. At `MCMembershipSplitGenesis`'s constants the merged
listing names `NoCrossClusterDecision` even though `Agreement` was listed ahead of it, which is
the general fact those runs exist to establish: TLC reports the invariant its breadth-first search
falsifies first rather than the first entry in the `INVARIANTS` list. That is exactly why the
earlier invariant is pinned in a sibling configuration at the same constants instead of as a
second entry in that file.

`Decide` carries one guard that is not a deployment rule but the collapsed-level encoding of
intra-instance agreement: a host counted in a decision at a version is not counted again at that
version for a different record. Without it two quorums of one uniform configuration could both
decide, every positive would be red and the matrix would pin nothing. With it, two different
records at one version need disjoint quorums, which majorities of one member set cannot supply,
while a split genesis affords them across the forked configurations. That is the witness class the
design panel settled on, and it matters: two majorities of one member set can share a single
recorder, and a shared recorder is not a fork, because its aggregate carries the decided proposal
forward.

A decision installs the record at its writer alone. The recorders counted in a quorum have
*recorded* rather than *learned* - dissemination is best effort and reports nothing - and `Learn`
is what moves a record anywhere else. That asymmetry is the model's statement of the mechanism
that preserves a decision: agreement within the instance over its one fixed recorder set, and not
the version gate, which is the activation boundary rather than the preservation rule.

Six rules are constants in the shipped mould. `ConfigDerivedFromRecord`, `VersionGateBinds`,
`RepliesOnlyFromMembers`, `ClusterBinds` and `DecommissionGated` each get a negative.
`ProposerMustBeMember` is the one whose withdrawal stays green, and that green is what its row was
run for.

| Configuration | Module | What it models | Expected |
| --- | --- | --- | --- |
| `MCMembershipShipped` | QuePaxaMembership | every rule in force over an agreeing deployment, with the member set changing at every version of a three-version chain | green |
| `MCMembershipDisjointChange` | QuePaxaMembership | the headline: a change to a member set sharing nothing with the outgoing one, so no pair of quorums could intersect | green |
| `MCMembershipRemovedProposer` | QuePaxaMembership | the non-member proposer filter withdrawn, which must change nothing - the green that prices that filter as operability rather than safety | green |
| `MCMembershipGuardedGenesis` | QuePaxaMembership | a split genesis against the chain-identity check, where the fork becomes a stranded host | green |
| `MCMembershipLocalConfig` | QuePaxaMembership | negative model: the configuration read from each host's deployment file instead of derived from its record, so one instance runs under two member sets | red (required) |
| `MCMembershipSplitGenesis` | QuePaxaMembership | negative model: one host provisioned with a different genesis list and no chain identity to notice, so two disjoint quorums decide one version | red (required) |
| `MCMembershipCrossClusterQuorum` | QuePaxaMembership | negative model: the same constants, pinned instead on the quorum with hosts of another chain that is reachable one decision earlier than the fork | red (required) |
| `MCMembershipServesAWindow` | QuePaxaMembership | negative model: the version gate withdrawn, so a decision counts hosts that never learned the record installing them | red (required) |
| `MCMembershipOutsiderCounted` | QuePaxaMembership | negative model: an answer counted from a host outside the instance's configuration, which is an endpoint slot wired to the wrong machine | red (required) |
| `MCMembershipEagerDecommission` | QuePaxaMembership | negative model: the decommission gate withdrawn, so the only live holder of the newest record is retired and the register is wedged | red (required) |

One green is half of a constants-matched pair, and it is what keeps the negatives from being the
whole argument. `MCMembershipGuardedGenesis` runs at `MCMembershipSplitGenesis`'s constants and
differs in one flag, which is the bounds rule this directory sets: the positive is only meaningful
where its paired negative is red. The other three greens are not paired, and each is unpaired for
its own reason worth stating rather than glossing. `MCMembershipShipped` is the baseline every
negative except the genesis trio is a one-flag departure from, so its pairing is with all four of
them at once. `MCMembershipLocalConfig` also names divided deployment files, which nothing reads while
the flag it withdraws is in force. Those four also sit one version shallower than the baseline, which is the permitted
direction, since the rule this directory sets forbids a positive checked shallower than its
negative rather than deeper. `MCMembershipDisjointChange` is a standalone claim - that no overlap is required
between consecutive configurations - and has no negative because the thing it certifies is the
absence of a requirement rather than the presence of a guard. `MCMembershipRemovedProposer` is the
sixth flag's price, and it is green: withdrawing that flag breaks nothing, so a negative would
have nothing to demonstrate. A red there would have made the flag load-bearing and reopened the
design decision resting on it.

`MCMembershipCrossClusterQuorum` carries the split negative's constants
exactly and differs only in the invariant it lists, on the precedent the durability matrix already
records - a fork needs two decisions before `Agreement` can see it, while one quorum with a host of another chain breaks
`NoCrossClusterDecision` at the first, so a single file listing both would report whichever TLC
reached first and the other would stop testing what it was written for.

Three things a reader would otherwise over-read from this matrix. **What a green certifies is
narrower than its invariant list.** Every green lists all seven invariants, but three of them -
`DecisionsCountOnlyMembers`, `DecisionsCountOnlyCaughtUpHosts` and `NoCrossClusterDecision` - are
state-predicate restatements of guards `Decide` already conjoins wherever their flag is TRUE, so
they cannot fail in a positive and carry no assurance beyond the guard. They are written that way
on purpose, because each has to be able to go red in the one negative that withdraws its flag, and
a rule that is enforced in the action and checked in the state is the only shape that does both.
In a green, the real checks are `TypeOK`, `Agreement`, `OneConfigurationPerInstance` and
`LatestDecisionSurvives`. `MCMembershipGuardedGenesis` checks less, because no membership change is
representable in it: a record there can only name the configuration of the host that decides it.
**The cluster arm is inert in seven of the ten rows**, which bind
`OneCluster`: one identity is carried by every configuration there, so both sides of the check are
equal by construction and `ClusterBinds = TRUE` constrains nothing. Only the genesis trio exercises
it. **And the recorder-side refusals need no placement negative**, which is the one obligation this
matrix discharges by derivation instead of by a run. `RaftElection` carries a placement pair
(`MCRaftElectionTermInflation` and `MCRaftElectionFilterFirst`) because Raft's term rule moves a
member's term *before* the tally, so a filter placed after it leaves an outsider a lever. The
versioned host has no such lever: every refusal in `QuePaxaVersionedNode.Handle` precedes any
mutation, so no state exists for a wrongly-ordered filter to move, and there is nothing for a
negative to demonstrate. The Raft pair is described under the Raft election matrix and must not be
imported here on the strength of the resemblance.

Three bounds are derived rather than chosen for cost. `Hosts` is strictly larger than every
configuration in every row, or `MCMembershipOutsiderCounted` would have no outsider to inject and
`MCMembershipRemovedProposer` no non-member to propose - the `RaftElection` `Outsiders` shape
applied at the recorder. The split-genesis constants must afford a pair of disjoint majorities
between the two genesis member lists, or under the binding guard that red is unreachable rather
than merely mis-witnessed.

And the chain length is bound per row rather than matrix-wide, because the rows do not all have the
same subject. `MCMembershipShipped` and `MCMembershipDisjointChange` run three versions, which is
what it takes to decide under a configuration that a decision installed rather than one genesis
supplied; at two versions the rule this section opens with is exercised for exactly one step, and
the chained step is outside the alphabet. The other eight rows run two, because neither the
proposer filter, which is per-decision, nor the genesis defence, which lives at the genesis
boundary, gains anything structural from a second change, and a negative is cheapest at the
shallowest bound that still reaches its violation. Three is where the chain stops: every guard and
every invariant here reads the held records, the per-version decision sets and the highest decided
version, nothing quantifies backwards over a chain, and the invariants are at most pairwise, so an
interacting pair spans at most two generations beside the deciding one and a fourth version adds
states without adding a shape. That derivation is the one to revisit first if the module ever
grows chain-depth-sensitive machinery, configuration reclamation above all.

Symmetry is not available. `Members`, `Genesis` and `Cluster` name hosts and configurations by
identity, so a host permutation is a symmetry of the constants only if the configurations are
permuted with them. No configuration declares one.

Two modelling decisions cut the alphabet and are worth stating because each looks like an omission.
A record carries no value: `Agreement` needs two records at one version to be distinguishable, the
writer already distinguishes them, and no invariant or guard in the module reads a value, so a
value field would be a dimension that only multiplies states. And a decision counts exactly a
quorum rather than at least one, which is faithful rather than a reduction - the endpoint array has
one slot per member, so a stranger occupies a slot instead of adding one.

## The QuePaxa membership-restart matrix

`QuePaxaMembershipRestart` puts a disk, a crash and a restore under `QuePaxaMembership`, whose hosts move
forward and never back. It asks what a host must have written before it answers that it learned a
membership, and which stored record a restarted host may take up. `Decide` and `Learn` are the parent's
with their effect on the disk conjoined. `Decommission` is restated, because its gate reads what hosts
answered rather than what they hold.

`LearnGate` says when a learn is answered. `Debt` is the rule of `QuePaxaVersionedNode`: a learn owes a
write where the record's membership differs from the held one or where the record is not the direct
successor of the held one, the debt outlives a write that failed, and no learn is answered while it stands.
A direct successor under an unchanged membership is answered from memory. `GateReads` says what the decommission gate takes for an answer, the completion of a learn
or a readiness report, which a host gives after making its state durable. `RestoreBindsCluster` is the
chain check of `QuePaxaVersionedNode.FromState`.

| Configuration | Spec | Checks | Expected |
|---|---|---|---|
| `MCMembershipRestartDurable` | QuePaxaMembershipRestart | the shipped learn gate, with hosts free to skip versions: no crash takes back a membership the host answered for, and the newest decision stays recoverable | green |
| `MCMembershipRestartVolatileLearn` | QuePaxaMembershipRestart | negative model: every learn is answered from memory, and one that moved the membership is lost with the process | red (required) |
| `MCMembershipRestartLostInstall` | QuePaxaMembershipRestart | negative model: the same constants, pinned on what the lost answer costs once the outgoing hosts are retired on the strength of it | red (required) |
| `MCMembershipRestartRetriedLearn` | QuePaxaMembershipRestart | negative model: a learn repeated after a failed write is answered, because it owes nothing itself | red (required) |
| `MCMembershipRestartWitness` | QuePaxaMembershipRestart | reachability witness: a crash does take back a record its host answered for | red (required) |
| `MCMembershipRestartSkippedInstall` | QuePaxaMembershipRestart | negative model: the gate that compares memberships only, so a host that skipped a change and its reversal answers without a write | red (required) |
| `MCMembershipRestartSkipWitness` | QuePaxaMembershipRestart | reachability witness: a host does answer for a record it learned over a change and its reversal | red (required) |
| `MCMembershipRestartUnwrittenRound` | QuePaxaMembershipRestart | negative model: recorders answer a round before their write, so no host counted in the newest decision has on its disk what it needs to serve that instance after a crash | red (required) |
| `MCMembershipRestartOutsiderCounted` | QuePaxaMembershipRestart | negative model: answers counted from outside the configuration, so a proposer that lost its decision in a crash decides the version again on the answer of a host that never recorded it | red (required) |
| `MCMembershipRestartOutsiderDivides` | QuePaxaMembershipRestart | negative model: the same constants, pinned on the two configurations the next instance then runs under | red (required) |
| `MCMembershipRestartProbed` | QuePaxaMembershipRestart | the decommission gate reads readiness reports instead of learn completions: the newest decision stays recoverable | green |
| `MCMembershipRestartProbedWitness` | QuePaxaMembershipRestart | reachability witness: the gate does let the deciding hosts be retired | red (required) |
| `MCMembershipRestartGuardedStore` | QuePaxaMembershipRestart | a host may come back over another host's store, and the chain check keeps it in its own chain | green |
| `MCMembershipRestartForeignStore` | QuePaxaMembershipRestart | negative model: the chain check withdrawn, so the host serves a chain it was never provisioned into | red (required) |
| `MCMembershipRestartUncheckedChain` | QuePaxaMembershipRestart | negative model: the chain check withdrawn at the recorder and the learn instead, so a decision counts a host that has taken up a record of the other chain | red (required) |

`MCMembershipRestartSkippedInstall` is why a skip owes a write. The membership changes from one set of hosts
to another and back. A founding host that never learned the change away compares the change back with the
membership it runs under and finds them equal, although the record installed that membership. Answered from
memory, it gives an answer that is true at the time and that a crash can make false. The versions tell the
host what the memberships cannot, and `MCMembershipRestartDurable` is green at the same constants. The gate
that `docs/quepaxa.md` describes reads readiness reports, which are written before they are given, and
`MCMembershipRestartProbed` is its row.

`LatestDecisionRecoverable` leaves two ways back. A running host holds the newest record, or the
configuration that decided it can be asked again. The second asks for a running quorum of that configuration
with a host in it that was counted in the decision and has the version before on its disk.
`MCMembershipRestartUnwrittenRound` is what the disk is for. The invariant says that a way back exists and
not that a host takes it.

The memberships are the smallest pair with nothing in common, two founding hosts and a third that takes the
chain over, over three versions. Three versions is what a change and its reversal take, with one more
decision under the restored membership. Outside the rows are a longer chain, a membership of three or more
hosts, and a store of the same chain attached to the wrong host, which the code refuses by the host
identity and this module does not model.

## The QuePaxa incarnation matrix

`QuePaxaIncarnation` is the duplicated identity: two stores answering under one replica identity. A
host there is a pair of an identity and an incarnation, the membership counts identities and the
transport reaches hosts. The rule under test is the one the versioned host and register enforce: the
membership admits one incarnation per identity, and an answer from another store of that identity is
refused.

| Configuration | Spec | Checks | Expected |
|---|---|---|---|
| `MCIncarnationGuarded` | QuePaxaIncarnation | agreement with an identity bound to the incarnation the membership admits | green |
| `MCIncarnationShared` | QuePaxaIncarnation | negative model: a membership naming identities alone, so two stores of one identity both count | red (required) |
| `MCIncarnationVolatile` | QuePaxaIncarnation | negative model: the binding held only in memory and lost with the process | red (required) |
| `MCIncarnationWitness` | QuePaxaIncarnation | reachability witness: the guarded model still decides | red (required) |

## The QuePaxa restart matrix

`QuePaxaRestart` is a proposer whose process restarts inside one consensus instance and proposes again,
with another value. The question is what identity it proposes under. `ProposalKey` requires that one
key name one value, and an identity made of a replica and a lane counted in memory repeats after a
restart. The rule under test is that the restarted proposer takes an identity never used before for its
replica, which an epoch supplied by the host gives it, and that this identity is not the configured
leader of the instance it restarts into.

The module extends `QuePaxaConcrete` and inherits `Send`, `Serve` and `Act` unchanged, so the fold that
keeps the incumbent on an exact key tie and the fast path are the parent's own operators. It adds one
variable, one action and no constant to the parent, whose configurations are unaffected.

| Configuration | Spec | Checks | Expected |
|---|---|---|---|
| `MCRestartReusedIdentity` | QuePaxaRestart | negative model: the restarted leader proposes a second value under the identity it already used, reserved priority included, with every defence the library ships in force | red (required) |
| `MCRestartOneIdentityTwoValues` | QuePaxaRestart | negative model: the same constants, pinned on the contract that one identity names one value, which is broken as soon as the identity that stands for both processes is sent | red (required) |
| `MCRestartFreshIdentity` | QuePaxaRestart | the same restart under a fresh identity that is not the configured leader | green |
| `MCRestartWitness` | QuePaxaRestart | reachability witness: under the fresh identity the second value is still decided while a recorder holds the first | red (required) |
| `MCRestartSilentRecorder` | QuePaxaRestart | negative model: a recorder leaves a request below its own step unanswered, so a proposer that has fallen behind has no majority to hear from | red (required) |

All five run at three recorders, a leader that restarts and one other proposer, which is what the
failure needs. One recorder holds the first proposal when the leader dies. The other two record the
second one under the same key and give the restarted leader a fast-path decision. The other proposer
reads one recorder of each kind, sees one key with two values, and carries the first value to a decision
through the ordinary phases. `MCRestartReusedIdentity` and the positive differ in `RestartIdentity` alone. Whether a
process claims the reserved priority follows from its identity, as `QuePaxaRound.ClaimsLeadership` has
it, so it is not a second difference.

A restarted proposer that takes a fresh identity and still claims the reserved priority has no
configuration here, because the concrete matrix already has it: two identities, two values and two
reserved claims. Where the recorders honour both claims, that is `MCConcreteTwoLeaders`, and
`MCConcreteIdenticalKeyOnly` under the library's fast path; both are red. Where the recorders honour the
configured leader alone, the second claim is recorded at the lowest ordinary priority, which is
`MCConcreteConfiguredLeaderOnly` and is green. A restart adds only that the first claimant stops, and a
proposer that stops is already among the behaviours of those configurations.

The positive explores about 4.86 million distinct states to exhaustion, under recorder symmetry and a
state view that removes what no later step can read. The module's comments carry the argument for both.
Its counts are not reproducible digit for digit, unlike those of the other greens here: TLC picks the
representative of a symmetry class from the whole state before it applies the view, so what the view
hides can decide which of several representatives is counted. Two exhaustive runs gave 4,855,962 and
4,835,847. The view without the symmetry reproduces
exactly. Judge the row by its outcome and its empty queue. Four limits bound what it certifies:

- The first process never goes past step 5, whether or not it is replaced. It decides on the fast path at
  step 4 or not at all, so a first process that goes on to step 6 is outside the bound, and so is a restart
  after that.
- The process restarts once, and the two processes never run at the same time. `QuePaxaRegisters` below
  has further restarts and registers that run together.
- The fresh identity is assumed. That a host never supplies an epoch twice is the host's obligation, and
  nothing here checks it.
- One instance is modelled. Who holds the reserved priority in the next instance after a restart is
  `QuePaxaSuccession`'s subject.

## The QuePaxa registers matrix

`QuePaxaRegisters` lets one replica run several registers in one instance, one after another or at the same
time. `QuePaxaVersionedRegister` claims that the epoch makes them distinct proposers in both cases. The
module extends `QuePaxaConcrete` and inherits its actions. `MaxRestarts` is how many further registers can
start and `MaxLive` how many can be live at once. `FreshEpochs` is the rule, and it is the only difference
between each negative that withdraws it and its positive. `MCRegistersSilentRecorder` keeps it and withdraws
the recorder's answer to a late request.

| Configuration | Spec | Checks | Expected |
|---|---|---|---|
| `MCRegistersLiveFresh` | QuePaxaRegisters | two registers of one replica, live together, each under an epoch of its own, beside a proposer of another replica | green |
| `MCRegistersLiveReused` | QuePaxaRegisters | negative model: the same two registers under one identity | red (required) |
| `MCRegistersOneIdentityTwoValues` | QuePaxaRegisters | negative model: the same constants, pinned on the contract that one identity names one value | red (required) |
| `MCRegistersTwiceFresh` | QuePaxaRegisters | three registers of one replica, one live at a time, each under an epoch of its own | green |
| `MCRegistersTwiceReused` | QuePaxaRegisters | negative model: the same three registers under one identity | red (required) |
| `MCRegistersWitness` | QuePaxaRegisters | reachability witness: a later register's value is decided while the first register is live and has its own proposal at a recorder | red (required) |
| `MCRegistersSilentRecorder` | QuePaxaRegisters | negative model: a recorder leaves a request below its own step unanswered, so a register that has fallen behind has no majority to hear from | red (required) |

No other replica is needed for either red on agreement. In `MCRegistersLiveReused` the two live registers reach
different decisions between themselves, and in `MCRegistersTwiceReused` two successors of a stopped one do.
The configured-leader check at the recorders and the whole-proposal fast path are in force throughout.

The positives are bounded where their state spaces outgrow a working session, and each negative carries the
bounds of its positive. The two live registers draw one ordinary priority, so two ordinary proposals are
always ranked by their proposer and never by the draw, and the other replica's proposer falls silent after
the round's first step, which leaves its proposal in the network and removes the runs in which it goes on.
Two priorities, or a rival that acts throughout, make a state space that is not explored here, and nothing
is claimed there. The three registers that follow one another draw two priorities and have no
rival. Two restarts beside a rival, three registers live at once, and a restarted register that writes in a
later instance are outside both rows.

## The QuePaxa succession matrix

`QuePaxaSuccession` spans two consecutive instances and asks who may claim the reserved priority in the
second. `QuePaxaLeaderSchedule.LeaderFor` answers with the previous writer under the epoch it wrote with, so
a register rebuilt for that replica under a new epoch does not lead the instance it restarts into. The
module extends `QuePaxaRestart`, collapses the first instance to a record naming its writer, and derives the
leader of the second from it, at the proposer that claims the priority and at the recorder that honours it.

| Configuration | Spec | Checks | Expected |
|---|---|---|---|
| `MCSuccessionEpochLeads` | QuePaxaSuccession | the epoch that wrote the previous version leads: agreement, and one identity holding the reserved priority | green |
| `MCSuccessionReplicaLeads` | QuePaxaSuccession | negative model: the replica alone is compared, so a register and its replacement both lead and decide differently | red (required) |
| `MCSuccessionTwoClaims` | QuePaxaSuccession | negative model: the same constants, pinned on the two claims the recorders then hold, which are reached first | red (required) |
| `MCSuccessionWitness` | QuePaxaSuccession | reachability witness: the rebuilt register's value is decided while a recorder holds its predecessor's | red (required) |
| `MCSuccessionLeadsAgain` | QuePaxaSuccession | reachability witness: a rebuilt register that wrote the previous version decides the next at its first step | red (required) |
| `MCSuccessionSilentRecorder` | QuePaxaSuccession | negative model: a recorder leaves a request below its own step unanswered, so a proposer that has fallen behind has no majority to hear from | red (required) |

Fresh identities do not help the negative. Its two claims carry different keys, and
the recorders honour both, which is the state `MCConcreteIdenticalKeyOnly` is red on. What the epoch in the
comparison buys is that this state is never reached.

The positive explores about 4.90 million distinct states, counted under the parent's symmetry and view and
therefore no more reproducible than the parent's. Outside its bound are a first version written by the
other replica, whose register never restarts and for which the two rules agree, a restart after step 5, a
second restart, and the rounds of the first instance. Every recorder derives from the one decided record,
so recorders that have learned different amounts stay with the split-leader rows of the concrete matrix.

## The QuePaxa write-call matrix

`QuePaxaWriteCall` is one call to a versioned register's write methods. An attempt can end without a
decision and leave a proposal that another proposer carries to a decision later, so a call that computes its
update again may apply it twice. The rounds are collapsed to one decided record for each version, chosen
among the records proposed there, which is the agreement `QuePaxaConcrete` checks. The invariants are that
the chain carries the call's update at most once, whenever its proposals are decided, that the call
reports the write committed exactly when it knows a record it proposed to be the decided one, and that a
decided record is one call's. A reconfiguration that asks for the installed membership with no proposal of
its own still open is outside the module: it proposes nothing, is reported committed, and names the record
already installed.

The last two rest on a record being unique to the attempt that proposed it. `VersionedValue` carries the
writer, the writer's epoch and the lane beside the version, which is the attempt's `ProposerLane`. The writer
and the epoch keep a rival's record from equalling the call's, and the model has them distinct throughout.
The lane separates the attempts of one register, and `RecordsNameTheLane` withdraws it. A register runs one
write at a time, so the other attempt that matters is one an earlier call left undecided, which the initial
state holds or does not.

| Configuration | Spec | Checks | Expected |
|---|---|---|---|
| `MCWriteCallOnce` | QuePaxaWriteCall | every rule in force: at most one application, and a report that agrees with the chain | green |
| `MCWriteCallUncompared` | QuePaxaWriteCall | negative model: a record learned at the version the call proposed at is taken for a rival's without comparing it | red (required) |
| `MCWriteCallUncomparedReport` | QuePaxaWriteCall | negative model: the same constants, pinned on the report, which calls the write superseded while its record stands in the chain | red (required) |
| `MCWriteCallComparesVersion` | QuePaxaWriteCall | negative model: the comparison reads the version alone, so a rival's record at the version the call proposed at is reported as the call's own | red (required) |
| `MCWriteCallKeepsLost` | QuePaxaWriteCall | negative model: the call keeps the proposals of a version it has lost open beside the ones it sends later, so what it compares with stands at two versions | red (required) |
| `MCWriteCallSkipLost` | QuePaxaWriteCall | negative model: a version the register passed without its record is counted as lost, and the call proposes again | red (required) |
| `MCWriteCallForgetsWatched` | QuePaxaWriteCall | negative model: the register keeps only its latest record, so the call ends in doubt about a decision it had learned | red (required) |
| `MCWriteCallSharedRecord` | QuePaxaWriteCall | negative model: records without the lane, so a record an earlier call left behind equals the call's own and its decision answers for both | red (required) |
| `MCWriteCallWitness` | QuePaxaWriteCall | reachability witness: a call does end indeterminate | red (required) |
| `MCWriteCallEarlierWitness` | QuePaxaWriteCall | reachability witness: the record an earlier call left is decided at a version the call proposed at too | red (required) |

All ten run at five versions and four attempts, with at most one record left by an earlier call. An indeterminate
end is the price of the guarantee and not a failure of it: the record of the version the call proposed at
never reached its register, so the call can neither claim the write nor repeat it. The row bounds one call. A
caller that issues the same write again after an undecided or indeterminate end makes a second call, and both
can be applied. What the rows say about the pair is only that no decided record is credited to both. A call ended by an exception or a cancellation reports nothing and is left out. No
progress is claimed.

## The QuePaxa learn matrix

`QuePaxaLearn` is concurrent learns on one versioned register, which a host may start from any thread. The
register has to end at the newest record offered, beside the membership and the leader derivation of that
same record. `LearnMode` says how a learn changes the register, and `CompareExchange` is
`QuePaxaVersionedRegister.LearnFrom`.

| Configuration | Spec | Checks | Expected |
|---|---|---|---|
| `MCLearnCompareExchange` | QuePaxaLearn | the snapshot is replaced whole, and only where it is the one the version test was made against | green |
| `MCLearnUncompared` | QuePaxaLearn | negative model: the snapshot is replaced whole without that comparison, so an older record overwrites a newer one | red (required) |
| `MCLearnUncomparedReturn` | QuePaxaLearn | negative model: the same constants, pinned on the learn that returned and whose record is then replaced by an older one | red (required) |
| `MCLearnSeparateAssignments` | QuePaxaLearn | negative model: the test and the three assignments are separate steps, so one record is left beside another's membership | red (required) |
| `MCLearnWitness` | QuePaxaLearn | reachability witness: a learn does find its snapshot replaced | red (required) |

All five run four learners over four versions, one learn each. The memory model is outside the module: each
step is atomic and seen by every learner at once.

## The Raft election matrix

`RaftElection` models leader election over a fixed membership. It exists for a hazard no conventional Raft
specification can express: a specification that quantifies messages over the server set makes every sender a
member by construction, so the question of a message from somewhere else cannot be asked. A deployment
cannot assume it, because the sender identity arrives from the wire and a codec that validates field shapes
does not know the membership. `Outsiders` is the set of identities outside the membership that may inject a
well-formed message, and it is empty in the configurations that are not about them.

A vote request carries two identities: the envelope's sender and the candidate the payload names. `RaftNode`
sees the payload alone and filters on it. `RaftRunner.HandleEnvelopeAsync` sees both, drops an envelope from
outside the membership, and drops a request that names someone other than its sender. The module has a constant
for each layer. Beside them it models the term and the vote on disk, a restart that restores them, and the
order of the write and the send.

Logs and `AppendEntries` are not modelled here. Election safety follows from one vote per term and majority
intersection alone, and the election restriction that compares logs only ever refuses votes, so a model without
it admits every interleaving a model with it admits and more.

| Configuration | Module | What it models | Expected |
| --- | --- | --- | --- |
| `MCRaftElectionClosed` | RaftElection | the closed cluster, where every message comes from a member | green |
| `MCRaftElectionOutsiderUnguarded` | RaftElection | negative model: the tally counts a granted reply from an outsider, so two candidates complete a majority count in one term | red (required) |
| `MCRaftElectionOutsiderGuarded` | RaftElection | the same outsider against a filter placed after the term rule, which is enough to restore election safety | green |
| `MCRaftElectionReplyInflation` | RaftElection | negative model: the constants of `MCRaftElectionOutsiderGuarded`, pinned on what that row leaves out: a reply the tally discards has already moved the member's term | red (required) |
| `MCRaftElectionTermInflation` | RaftElection | negative model: the filter placed after the term rule, where an outsider that cannot win still moves a member's term | red (required) |
| `MCRaftElectionOutsiderVoted` | RaftElection | negative model: the node discards nobody, so a member gives its vote to an outsider that asks in its own name | red (required) |
| `MCRaftElectionFilterFirst` | RaftElection | the shipped placement, with the filter before the term rule, which closes the inflation lever for an outsider that names itself | green |
| `MCRaftElectionImpersonated` | RaftElection | negative model: the runner's sender rule withdrawn, so an outsider that names a member passes the node's filter and moves a member's term | red (required) |
| `MCRaftElectionImpersonatedSafe` | RaftElection | the constants of `MCRaftElectionImpersonated` without the invariant it breaks: one leader a term and a vote that names a member hold while the outsider impersonates a member | green |
| `MCRaftElectionSenderBound` | RaftElection | the shipped pair of filters against an outsider that names any member | green |
| `MCRaftElectionSenderWitness` | RaftElection | reachability witness: a server is still elected under the sender rule | red (required) |
| `MCRaftElectionStaleVote` | RaftElection | negative model: the tally counts a grant for an earlier term, so a candidate wins a term no majority voted for it in | red (required) |
| `MCRaftElectionKeptVotes` | RaftElection | negative model: a new candidacy keeps the earlier one's votes, with the same result | red (required) |
| `MCRaftElectionTwoTerms` | RaftElection | both rules in force over two terms, with every earlier reply still deliverable | green |
| `MCRaftElectionTwoTermsWitness` | RaftElection | reachability witness: a server leads the second term while a stale grant waits to be counted | red (required) |
| `MCRaftElectionVolatileVote` | RaftElection | negative model: a message leaves before the vote it rests on is on disk, and a restarted server votes twice in one term | red (required) |
| `MCRaftElectionDurableVote` | RaftElection | restarts with the write before the send | green |
| `MCRaftElectionRestartWitness` | RaftElection | reachability witness: a candidate restarts with its vote intact and another server is elected in that term | red (required) |
| `MCRaftElectionForgottenDebt` | RaftElection | negative model: a write that failed is forgotten by the runner that follows, a repeated request is answered on a vote no disk holds, and a restarted server votes twice in one term | red (required) |
| `MCRaftElectionDebtDropped` | RaftElection | negative model: the constants of `MCRaftElectionForgottenDebt`, pinned on the debt itself: a server owes nothing while its memory is ahead of its disk | red (required) |
| `MCRaftElectionKeptDebt` | RaftElection | writes that fail and restarts from the disk, with the owed write kept on the node | green |
| `MCRaftElectionFailedWriteWitness` | RaftElection | reachability witness: a candidate is elected while a server that voted for it stands behind a failed write | red (required) |

`MCRaftElectionTermInflation` and `MCRaftElectionFilterFirst` are the pair that decided the placement of the
node's filter rather than recording it. The runner's rule is off in both, and in the
`MCRaftElectionOutsiderUnguarded` pair, because with it on nothing an outsider sends reaches the node.

Discarding a non-member before the tally is enough for election safety, and `MCRaftElectionOutsiderGuarded` is
green on it, but `NoTermInflation` fails at the same constants, which `MCRaftElectionReplyInflation` pins: a
stranger that can never complete a quorum can raise a member's term and unseat a leader the cluster agreed on.
Filtering before the term rule closes that, and it costs nothing for member traffic, because the filter admits
every member unconditionally.

`VoteNamesAMember` rests on the node's filter as well. The member that receives a request reads the candidate
from the payload, and without the filter it votes for whoever is named there.

Neither placement helps against an outsider that names a member, because the name passes. The runner's rule
does, and the red beside it is on `NoTermInflation`: a member adopts a term nobody campaigned at, and gives its
vote there to a member that did not ask. `MCRaftElectionImpersonatedSafe` says what holds meanwhile: at the same constants
election safety and `VoteNamesAMember` are green, so the impersonation costs a term and a vote, not a second leader. The two halves of the rule cannot be told apart in this module, since the only sender
that names someone else is an outsider. The rule covers the leader an `AppendEntries` request names in the same
way, and no configuration checks that arm.

`ElectionSafety` reads every election there ever was, not the leaders standing at one moment. A leader that
restarted has lost its role but was still elected, and comparing only current leaders would miss a second
election in its term.

The durability rows separate handling, writing and sending, so a restart can fall between any two. They run at
one term, where their negative is red. A restart in a later term, and one combined with votes left over from an
earlier candidacy, are outside them. Under `EphemeralPersistence.RaftState` nothing is written at all, so a
restart there is among the behaviours of the negative and not of the positive.

A write can also fail with the process still up. The loop ends, what it was about to send is lost, and a fresh
runner over the same `RaftNode` finds a memory that is ahead of the disk. `RaftNode.OwesDurableWrite` keeps the
debt on the node, and nothing is sent while it stands. A gate that asked only what the present runner's items
changed would answer a repeated vote request without a write, because the request changes nothing the second
time. `DebtIsWhatTheDiskLacks` ties the debt to the difference between memory and disk. `MCRaftElectionKeptDebt`
checks it, and `MCRaftElectionDebtDropped` breaks it at the failed write. The first has 11,438 distinct states,
against 8,658 in `MCRaftElectionDurableVote`, where no write fails. These rows run at one term as well, so a
candidate whose own write failed never campaigns again there. The log has a debt of the same kind, and `RaftLog`
has no failed write.

## The Raft log matrix

`RaftLog` models the rules that govern the log: the Figure 8 commit restriction, the persist-before-reply
obligation, and the follower's refusal to remove an entry it knows committed. Each is a constant, so the model
is what says the rule is load-bearing rather than tidy. Elections are collapsed into a single `Elect` action
that raises the term against the paper's election restriction, because running the votes message by message
adds only interleavings that reach the same leader states, and `RaftElection` already carries the message-level
election with the sender identity a tally must filter. Replication gives a follower the leader's whole log in one step on the splice
rule of `RaftNode.HandleAppendEntries`: a missing or conflicting entry brings the follower to the leader's
log, and a follower that already extends it is left alone. The same step tells the follower what the leader knows
committed. The probing for the common prefix and a request delivered late are not modelled. Durability is a
second log per server rather than a length: `disk[s]` changes only when `Persist` runs and is what a crash restores, so a follower whose entries are overwritten in memory
does not count as holding the new ones durably. `known[s]` is the prefix a server knows committed. It is as
volatile as `RaftNode.CommitIndex`, so a crash empties it.

| Configuration | Module | What it models | Expected |
| --- | --- | --- | --- |
| `MCRaftLogVolatileCommit` | RaftLog | negative model: a commit may count a replica holding the entry only in memory, so a committed entry is on fewer disks than a quorum | red (required) |
| `MCRaftLogVolatileReplicas` | RaftLog | negative model: a commit may count a replica holding the entry only in memory, a crash takes the entry back, and a server without it wins the next term | red (required) |
| `MCRaftLogDurable` | RaftLog | every rule in force with crashes enabled, so no crash takes back what a commit was counted on, and no follower ever has cause to refuse | green |
| `MCRaftLogFourVolatileCommit` | RaftLog | negative model: a committed entry on fewer disks than a quorum, at the constants of `MCRaftLogFollowerKeeps` | red (required) |
| `MCRaftLogFourVolatileReplicas` | RaftLog | negative model: a leader without a committed entry, at the constants of `MCRaftLogFollowerKeeps` | red (required) |
| `MCRaftLogDurableFour` | RaftLog | every rule in force with crashes enabled at four servers, the positive of the four-server rows that withdraw persist-before-reply | green |
| `MCRaftLogVolatileWithoutCrashes` | RaftLog | a commit may count a replica holding the entry only in memory, and no server crashes: every leader still has every committed entry | green |
| `MCRaftLogFollowerOverwrites` | RaftLog | negative model: a follower takes any leader's log whole, and a leader elected without a committed entry removes it from a running server that knows it committed | red (required) |
| `MCRaftLogFollowerForgets` | RaftLog | negative model: the same constants, pinned on the step: a diverged leader commits a longer log of its own, and its append replaces an entry the follower knows committed | red (required) |
| `MCRaftLogFollowerKeeps` | RaftLog | the follower's refusal in force beside volatile replicas: no running server loses an entry it knows committed | green |
| `MCRaftLogFollowerRefusesWitness` | RaftLog | negative model of `MCRaftLogDurableFour`, and the reachability witness of the row above: a follower does refuse a leader's append at those constants | red (required) |
| `MCRaftLogFigure8Withdrawn` | RaftLog | negative model: the Figure 8 restriction withdrawn, so a leader commits an inherited entry a quorum happens to hold and a server that never held it still wins a later term | red (required) |
| `MCRaftLogFigure8` | RaftLog | the restriction in force, where an inherited entry commits only as a side effect of one above it | green |

Each negative differs from its positive in exactly one constant, which is what makes the positive mean something.
The follower's rows, `MCRaftLogDurableFour` with its two negatives and `MCRaftLogVolatileWithoutCrashes` run at four
servers and three terms, and every other row at five servers. Five servers and five terms are the setting of the
paper's Figure 8 and not the least that shows the hazards: withdrawing any of the three rules is red at three
servers too, and the Figure 8 negative is red at `MaxTerm = 4`. At `MaxTerm = 3` that one runs green, at three
servers and at five, which is the failure the bounds rule above describes.

The two volatile negatives share their constants and differ in the invariant. `MCRaftLogVolatileCommit` breaks
`CommittedIsDurableAtAQuorum` at the commit itself, before any crash. `MCRaftLogVolatileReplicas` breaks
`LeaderCompleteness`, which takes a crash and an election more. With crashes off, `LeaderCompleteness` holds
even though the commit rests on memory, which `MCRaftLogVolatileWithoutCrashes` checks at four servers, so the first
invariant says something the second cannot.

A refused append leaves the follower's log and its commit index as they were. The term rule precedes the
refusal, so the follower's term, role and observed leader may still move, which the module does not model.

The follower's refusal decides nothing while the other two rules hold: every leader then has every committed
entry, and `NoFollowerRefuses` is green in `MCRaftLogDurable` and `MCRaftLogDurableFour`. The pair of the refusal
therefore runs where persist-before-reply is withdrawn, the world in which a leader that lacks a committed entry is
elected. `MCRaftLogFollowerKeeps` leaves out `LeaderCompleteness` and `CommittedIsDurableAtAQuorum`, which the lost
durability breaks: `MCRaftLogFourVolatileReplicas` and `MCRaftLogFourVolatileCommit` pin both as red at the same
constants.

What `MCRaftLogFollowerKeeps` claims takes two statements. `CommittedEntriesStay` compares two parts of one
state: the log holds every entry the server knows committed. An append that replaced an entry in both parts at
once would pass it, and without the refusal the model has such appends. `KnownCommittedOnlyGrows` is an action
property and speaks of the step: what a server knows committed is extended, or emptied by a crash, and never
changed. `MCRaftLogFollowerForgets` breaks it. Together they say that a running server loses no entry it knows committed. What they do not say
is that the cluster agrees. A server that restarts comes back with a commit index of zero, so it takes the
diverged leader's log, and two servers can then know different entries committed at one index. The refusal keeps
what a running server knows and makes the damage visible; it does not repair it.

`EntryTermsAdmissible` says that no log a server holds in memory has terms that decrease or exceed the current
term, so the follower's other check, on the entry terms, has nothing to refuse here and is the unit suite's. It
has no negative, because it rests on no rule a constant withdraws: the term of the module never falls, and a
leader appends at the current one.

What a leader does with a refusal is liveness, and the module has no fairness, so no row covers it. A leader
resends after a prefix mismatch only while the retreat moves the follower's next index, and sends nothing to a
follower that answered with a divergence until a later reply of it succeeds or the leadership ends.
`RaftRunnerTests.APrefixMismatchIsAnsweredAtOnceOnlyWhileTheRetreatMoves` and
`RaftRunnerTests.ADivergedFollowerIsReportedOnBothSidesAndSentNothingMore` own that. The model lets the leader
try again at any time, which only adds steps.

A crash clears the leadership when the crashed server holds it. The role is volatile by Figure 2 and
`RaftNode.FromState` restores a follower with a commit index of zero, so a model that leaves a crashed leader
leading reports a `LeaderCompleteness` violation for a leader no deployment still has: the counterexample is a leader whose
own copy of an entry is still volatile while three followers have made it durable, which is a lawful commit
the leader is not itself counted in.

Every configuration names `Servers` as model values and declares `SYMMETRY ServerSymmetry`. The module
carries the argument for why that is sound; the short form is that no action and no invariant reads a server
except through equality, set membership or a cardinality, and a log entry carries the term that created it
rather than the server that appended it. The declaration was checked rather than assumed, by running the
positives at three servers both with it and without it, and with `known` in the state. `MCRaftLogDurable` is green
at the same depth either way and goes from 85,776 distinct states to 15,293. So is `MCRaftLogFollowerKeeps`, from
786,809 to 135,412, and `MCRaftLogFigure8` without its view, from 456,019 to 77,886. The factors are 5.6, 5.8 and
5.9, all below the 6 that three servers permit, as a sound quotient must be, since a factor above `3!` could only
come from collapsing states no permutation relates. `KnownCommittedOnlyGrows` is among what the first two check, and
the constants of `MCRaftLogFollowerForgets` break it at three servers with the declaration and without. At the pinned
bounds none has a brute-force counterpart. The wall clock falls with the state count on
whatever machine runs both, which is what makes `Run-Raft.ps1` runnable inside a working session; the figure itself
is a property of the machine and is not recorded here. Run the brute-force comparison again if the module's actions
ever start reading a server for anything but its identity.

`MCRaftLogFigure8` also declares `VIEW WithoutKnown`, which leaves out what each server knows committed. While
`LeaderCompleteness` holds, that knowledge decides nothing, and the module carries the argument. It was checked
at `MaxTerm = 4`: without the view the configuration is green at 2,006,197 distinct states on every invariant
`MCRaftLogDurable` lists but `CommittedIsDurableAtAQuorum`, of which that figure says nothing, and with the view
it is green at 846,597. At three servers and `MaxTerm = 4` it is green without the view on that invariant as
well. At the pinned `MaxTerm = 5` it has 5,105,299 distinct states under the view, and it says nothing about
`known` there.

## The runner loop-end matrix

`RunnerLoopEnd` is the end of a runner's loop, which `QuePaxaVersionedRunner` and `RaftRunner` share. Its rows
are in the matrix of `Run-Raft`. A node is driven by one running loop at a time, and whoever learns that a loop
has ended may start a fresh runner over the same node at once. The module has one node, three runners and one
open call on each. An end takes four steps in the order of `EndRun`: the claim on the node is released, the
status is published, the host is told through its delegate, and the open calls are completed. The task of the
loop completes after them. Every step is separate, so another runner can act between any two.

`EndOrder` is that order. Three rules stand beside it as constants: a refused runner leaves the owner's claim
alone, a refused runner tells its host as any other, and a delegate that throws does not stop the end. A fourth
constant is about the host: `HostWaitsForTheCall` has it wait inside the delegate for a call the end completes only
afterwards, which the remarks of `ObserveLoopEndDelegate` say never ends.

| Configuration | Module | What it models | Expected |
| --- | --- | --- | --- |
| `MCRunnerLoopEndReleasesLast` | RunnerLoopEnd | negative model: the claim is released after everything else, so a runner whose status reads ended still holds the node | red (required) |
| `MCRunnerLoopEndTellsBeforeRelease` | RunnerLoopEnd | negative model: the host is told while the runner still holds the node | red (required) |
| `MCRunnerLoopEndFreshRefused` | RunnerLoopEnd | negative model: the same constants, pinned on what they cost: the told host's fresh runner is refused over the claim of the runner it was told about | red (required) |
| `MCRunnerLoopEndTellsBeforeStatus` | RunnerLoopEnd | negative model: the host is told before the status reads ended | red (required) |
| `MCRunnerLoopEndCompletesFirst` | RunnerLoopEnd | negative model: the open call is completed before the host is told | red (required) |
| `MCRunnerLoopEndReleasesTwice` | RunnerLoopEnd | negative model: one runner releases twice, the second release drops the claim of the runner that followed, and two loops run | red (required) |
| `MCRunnerLoopEndRefusedReleases` | RunnerLoopEnd | negative model: a refused runner releases the claim of the owner, and two loops run | red (required) |
| `MCRunnerLoopEndRefusedUntold` | RunnerLoopEnd | negative model: a refused runner ends without telling its host | red (required) |
| `MCRunnerLoopEndTellsTwice` | RunnerLoopEnd | negative model: the end tells the host a second time before it completes the call | red (required) |
| `MCRunnerLoopEndHostFailureStops` | RunnerLoopEnd | negative model: the exception of the host's delegate leaves the open call uncompleted | red (required) |
| `MCRunnerLoopEndHostWaits` | RunnerLoopEnd | negative model: the host waits inside the delegate for the call its runner has open, and a state is reached where no step is possible and that runner has not returned | red (required) |
| `MCRunnerLoopEndShipped` | RunnerLoopEnd | the shipped order with every rule in force: at most one loop runs, a runner that reads ended or has told its host holds no claim, a call is completed only after the host was told, every runner that returns told its host once and left no call open, and no step is possible only where every runner has returned | green |
| `MCRunnerLoopEndWitness` | RunnerLoopEnd | reachability witness: a told host's fresh runner runs while the runner that ran before it still has its call to complete | red (required) |
| `MCRunnerLoopEndNeverReturns` | RunnerLoopEnd | negative model: the waiting host under fairness, whose runner never returns | red (required) |
| `MCRunnerLoopEndReturns` | RunnerLoopEnd | the shipped constants under fairness: every run that has started returns | green |

The code's claim is one flag that names no owner, and a release clears it whoever holds it. That is why a second
release and a refused runner's release are hazards at all, and three runners are the least that show either: one
that lets go wrongly, one that loses its claim, and one that takes the node beside it.

Each negative that breaks an invariant lists the one it is pinned on beside `TypeOK`, and apart from two cases breaks
no other. A late release breaks three together, `EndedRunnerHoldsNoClaim`, `ToldHostSeesTheEnd` and
`FreshRunnerIsNotRefused`, because both orders that have one also publish the ended status before it. A refused runner
that tells nobody breaks `CallsEndAfterTheHost` beside `ReturnedRunnerToldItsHost`, because its call is completed with
no host told.

A fresh runner can still be refused lawfully, when another runner took the node first. `FreshRunnerIsNotRefused`
says only that a runner started from inside the delegate is never refused over the runner whose end that delegate
tells of. A runner started after the delegate was left is one started from elsewhere, and `ToldHostSeesTheEnd` says
that the claim is gone by then too. A run started without the delegate that is told of the end, and a second call of
`RunAsync`, are outside the module, and so is the content of the status and of a completed call's fault. That a host
is told exactly once is two invariants, `NoHostIsToldTwice` and `ReturnedRunnerToldItsHost`, because different
defects break them. The positive has 529,376 distinct states.

`NothingIsStuck` says that a state without a next step is one where every runner has returned, so it takes the place
of TLC's own deadlock check, which cannot tell that state from a wedge. It says nothing of whether a step is taken.
`EveryStartedRunReturns` does, and it is checked under `FairSpec`, which takes for granted that some step is taken
while one is possible. That includes a loop's end and a host's leaving its delegate, so the property says that nothing
in the end itself keeps a run from returning and not that a loop ends.

## Scope notes (what a green run does not certify)

- The session's fail-closed rejection layer is reached in two ways only: by the stray continue frame
  of `MCSessionPairStrayContinue`, and in negative models. Every other input those guards reject (a
  misordered or wrong-role frame of another kind, a lost or repeated transfer) is one the FIFO
  exactly-once transport between honest ends never produces, which `NoHonestFrameRejected` checks.
  Rejection behavior is owned by the unit suite.
- The liveness property of the seal rows is the recurrence form (always-eventually): a
  once-ever form would stay satisfied by any single early convergence and go blind to a
  converge-then-wedge regression.
- The seal matrix takes its fairness per kind of action rather than on the next-state relation, because a
  member that partitions and reconnects forever satisfies weak fairness on the whole relation while nothing
  else happens. Applies and seals are weakly fair, gossip is strongly fair, and the whole group is reachable
  infinitely often. A green liveness row therefore says nothing about a partition that never heals.
- No seal row is red because of a partition, and at the shipped guards none can be. A partition step changes
  who can gossip and nothing else, so with the partition steps left out of a behaviour what remains is a
  behaviour of the model without partitions. For safety that settles it: `MCSealSafety` has exactly eight times
  the distinct states it has with `AllowPartition` off, one copy for each set of partitioned members. For
  liveness it holds while `AllowAdopt` is off, because every other step then happens finitely often, so
  what was fair stays fair. The red of `MCSealIsland` therefore certifies that healing every
  partition does not undo the wedge `MCSealRace` already has, and `MCSealIslandGuarded` certifies that the full
  gate converges although gossip is interrupted. A gate that attests only the members it can reach is not in
  the code, and no configuration says anything about one.
- The session model treats sends into a closed channel as silent loss (the socket transport's
  view); the in-process transport's sender-side throw is covered by the separately-enabled crash
  action. A cut connection is a wind-down of both ends that may also lose the last frames under way.
- QuePaxa liveness is not checked at all. Per-round decision probability (Lemmas B.9 and C.11) is
  not a temporal property; the authors argue it rather than check it, and Appendix D records that
  SPIN could not check it either. Deadlock freedom is checked in the positive configurations
  instead, and it carries meaning there: it asserts that no reachable state has run out of outcomes
  the tcast properties admit, or of replies a proposer can act on. The positives that check it are those
  of the abstract, concrete, durability, torn-write, instance-change, incarnation, restart, registers and
  succession matrices, with one exception, which the next note gives. The positives of the membership,
  membership-restart, write-call and learn matrices do not, because a run there ends where its bound does:
  the versions are spent, the call has returned or every learn is done. Negatives and witnesses set `CHECK_DEADLOCK FALSE`, because a model that stops at its first
  violation says nothing about whether the rest of its state space had successors. The incarnation
  configurations are the exception there: they leave the setting out, and TLC then checks deadlock in all
  four.
- `MCConcreteDeclaredScheduleBinds` is the one positive configuration of the concrete matrix that does not
  check deadlock, and the reason is the defence rather than the model. A recorder that has bound one declared leader
  refuses every request naming another, so the proposer that is wrong about the schedule is left one
  reply short of a quorum and can never act again. Those terminal states are the defence working.
  What the configuration therefore certifies is agreement, and nothing about progress.
- Code coverage is a gate here, as it was for the paper's own Promela models, and it is a gate on
  the module rather than on any single configuration. No action of either protocol module is unreachable.
  `MCConcreteTwoLeadersGuarded` covers every phase branch, the catch-up branch, the
  demote-the-reserved-priority path and the defence conjuncts it enables. It does not cover
  `QuePaxaConcrete` on its own: the `Refuse` action and the recorder's declared-schedule binding are
  unreachable unless `DeclaredScheduleBinds` is set, so the concrete module's covering union is
  `MCConcreteTwoLeadersGuarded` together with `MCConcreteDeclaredScheduleBinds`, which reaches
  `Refuse` at 209 distinct states of its 292. Reading that number needs one piece of local knowledge:
  TLC names an action only where it can decompose the disjunct, and it cannot here, because the
  quantifier ranges over the `reqs` variable. `Serve` and `Refuse` are therefore reported as
  coordinate-tagged anonymous actions under `Next`, and they are written as two separate disjuncts
  rather than one disjunction precisely so that those coordinates tell them apart. Collapsed into one
  disjunct they share a single entry and no coverage run can say whether a refusal ever happened.
  `QuePaxaAbstract` needs three configurations between them, because the
  round conclusion has one call site per tie regime and a configuration selects exactly one:
  `MCAbstractCrash` takes the ordered-key site, `MCAbstractTieDetection` the tie-detecting site and
  `MCAbstractTiedPriorities` the unordered site. Their union leaves nothing uncovered.
  `QuePaxaDurable` needs no union: `MCDurableRecorder` reaches all four actions and both sides of
  every branch in them, the same-step fold at 82,662 and the advance at 11,406, the fold keeping the
  incumbent at 66,556 and taking the newcomer at 16,106, and the carry taking the aggregate at 10,206
  and clearing it at 1,200. `QuePaxaTornWrite` needs a pair, and one member of it is a red:
  `MCTornStepZeroPremise` fires every action except `Fabricate` - `Serve` 2,162,811 times,
  `TornWrite` 7,451,170, `Persist` 599,901, `GuardedCrash` 439,438 and `Observe` 41,520 - and
  `Fabricate` is disabled at every tearing configuration's constants by design, so its firing is
  witnessed by `MCTornFabricated`'s own counterexample trace rather than by an exhaustive run.
  Those invocation totals reproduce digit for digit at one and four workers; the per-action
  distinct-state figures do not, because here more than one action can be first to a state and the
  attribution races, so unlike the parent's, only the invocation totals are recorded. In
  `MCTornAtomic` the guarded crash fires 19,406 times and adds nothing, which is the parent's
  crash-adds-nothing result reproduced through the guard.
- `QuePaxaDurable` and `QuePaxaTornWrite` are one recorder and every invariant they check is local to
  that recorder, so what a green run there certifies is that a crash never takes back an answer the
  recorder has already given. It certifies nothing about a quorum. That two quorums never decide
  differently is `QuePaxaConcrete`'s subject and that module has no crash at all, so no configuration
  in this directory covers a decision resting on a quorum that a crash then disperses - and none
  joins the corruption cause to the divergence consequence either: a torn snapshot here loses one
  recorder's answers, while the divergent committed record it could produce at the versioned host
  needs versions, a committed record, reserved priorities and a second host, all outside this
  alphabet, and stays with the split-leaders configurations and the unit suite's rejection tests for
  a restored snapshot whose configured leader or recorder version is not the one its own committed
  record derives. Reaching either would mean a durability dimension in the concrete module, whose
  largest configuration already holds 27,328,647 distinct states.
- `QuePaxaMembership` checks no progress property. `Learn` is enabled from any live holder, so
  dissemination is over-approximated and nothing there says a joiner catches up; the availability
  cost of a membership change, which is the whole of the operator guidance, is outside what the
  module states. `LatestDecisionSurvives` is the one thing said about it, and it is a possibility
  predicate - recovery remains possible - rather than a claim that recovery happens. The gate it
  checks is also unenforceable: nothing in the library stops a host being killed, so what the red
  beside it buys is that the rule is checked, not that it is imposed.
- `QuePaxaMembership` does not close the standing gap in the note above. That gap joins a
  *corruption* cause to the divergence consequence and needs reserved priorities in the alphabet;
  this module supplies a *configuration-divergence* cause instead, which is the adjacent gap. The
  restore rules that would carry the corruption side stay with the unit suite, on the same
  precedent the durability matrix records. `QuePaxaMembershipRestart` adds a crash to this module and no
  tearing: a stored record there is one some host wrote whole.
- No configuration in the membership matrix checks deadlock. The chain is bounded by `MaxVersion`,
  so every run reaches a state with nothing left to decide, and that terminal state is the bound
  rather than a defect. Both Raft matrices and the loop-end matrix set `CHECK_DEADLOCK FALSE` throughout,
  for three reasons. `RaftLog` ends only with the terms spent, because until then the server with the most up
  to date log can be elected. A run of `RunnerLoopEnd` ends once every runner has returned, and
  `NothingIsStuck` says that it ends nowhere else. `RaftElection` has a next step in every reachable state of
  its greens but one, because a request once sent can be delivered again. The exception is
  `MCRaftElectionOutsiderGuarded`, where the outsider moves terms: every member can stand above `MaxTerm`
  with nothing sent and nobody able to campaign, which is the bound again. A deadlock check on the other
  greens passes and says only that messages are redelivered, not that an election completes.
- `QuePaxaMembership` needs no union either, and that is a result rather than a convenience. It has
  three actions (`Decide`, `Learn` and `Decommission`, written as separate `Next` disjuncts so a
  coverage run can tell them apart), and every one of the four greens fires all three a nonzero
  number of times, so the covering union is any single green and no configuration in that matrix
  exists to reach an action the others cannot. In `MCMembershipShipped` `Decide` fires 403,848
  times, `Learn` 8,110,176 and `Decommission` 3,041,456, which with the initial state is the whole
  11,555,481 states that run generates, so the arithmetic itself says no action was missed. Only
  the invocation totals are recorded, on the reason the torn-write note above gives: where more
  than one action can be first to a state, the per-action distinct-state split is an attribution
  race rather than a figure. `Learn` is the largest of the three totals in every green but the
  smallest, where `Decommission` edges past it, which is the ordinary shape of a model where
  learning is the high-fan-out step; `MCMembershipGuardedGenesis` fires the three 444, 1,632 and
  1,796 times, so it covers them shallowly and is a cheap smoke row rather than a substitute for
  the others. The two rows that run three versions were measured at both bounds, and what the
  comparison says is that the third version is not more of the same: `Decide` grows from 11,544
  invocations to 403,848 while the state space around it grows by a smaller multiple, so the
  deeper chain reaches a proposer regime the two-version bound does not, and the same shape
  appears in `MCMembershipDisjointChange`. What none of it says is whether an action's guards were
  pinned - coverage says only that the action fired.
- `QuePaxaTornWrite`'s tear alphabet has edges that are scope notes rather than claims. The mix runs
  against the current volatile tuple only, because the reply waits for the persist and the host's
  runner is single-consumer, so one write is in flight at a time and reordering across concurrent
  writes cannot arise. The reserved-priority refusals are out of its alphabet - proposals are opaque
  ordered keys, so a tear that preserves the tuple's shape and changes only a key's priority is
  unrepresentable here and stays with the recorder's unit suite. A refused restore says nothing
  about availability: a host that fails closed and never starts is invisible to a safety model. And
  the module cannot say whether a checksum would close the accepted-tear hole, because the durable
  tuple carries no field to check; it covers a checksummed store only insofar as a detected tear is
  a refused restore. Two conjuncts of the restore guard are deliberately inseparable: the
  aggregate-beside-a-first-proposal rule is subsumed by the ordering rule under the integer
  encoding, and the recorder's step floor and the host's step-zero branch are one test because the
  steps between them are not in the alphabet, so no negative pins either pair apart and none
  pretends to.
- In `MCDurableRecorder` the crash action generates 19,406 successor states and none of them is new,
  which is the sharpest available statement of what the restore buys: with all three rules in force a
  crash reaches no state a crash-free run does not. It is a result rather than an artefact of an
  unreachable action, and the two halves of that are worth keeping apart. The action fires 19,406
  times, so it is not disabled; and it adds nothing because an answer requires the durable state to
  match, so the durable step never lags a step that has been answered from and a crash therefore
  returns to a state already visited. Under three of the four negatives the same action does add
  states and stands in the counterexample. The fourth, `MCDurableStepZeroServed`, violates with no
  crash at all, and that is what its invariant is for: it states the premise the short circuit rests
  on rather than the loss that follows, so a negative model exists to make the premise fail. The
  restart itself is exercised against that invariant in the positive, which lists it and crashes
  against it throughout.
- The concrete configurations run one consensus round, steps 4 to 7. The paper's own Promela
  baseline ran two, so a green concrete run certifies one leadered round and nothing beyond it: the
  carry from phase 3 into the next round's phase 0 is never exercised, and neither is the leaderless
  priority draw that every round after the first uses. The hazard these configurations exist for
  lives entirely inside step 4, so the limit does not weaken what is being claimed, but it does
  bound it. The abstract configurations run two rounds, except `MCAbstractTieDetection`, which runs one.
- The refinement from `QuePaxaConcrete` onto `QuePaxaAbstract` is argued and not checked. The argument is
  Appendix C of the paper, and the concrete module checks its own invariants and the hazard directly. Six
  differences keep TLC from checking it as the modules stand. The abstract replicas propose and make up the
  majorities, while the concrete proposers and recorders are two roles with a majority of recorders. An
  abstract replica draws one priority for a round, and a concrete proposer draws one for each recorder, from
  a domain that excludes zero and has a reserved priority the abstract module does not know. All abstract
  replicas move through a tcast together, while each concrete proposer has a step of its own and can catch up
  over several. A decision on the fast path at step 4 has no abstract action. The abstract sets of proposals
  are not in the registers, which keep a first proposal and two maxima, so a mapping needs ghost state. The
  abstract rows run two rounds or one from every assignment of values, and the concrete rows run one round
  from one assignment.
- Every green QuePaxa configuration listed above explored its state space to exhaustion
  and drained its queue to zero; nothing
  here used bitstate-equivalent techniques, and nothing may be reported as verified that did. A red
  configuration stops at its first violation and is not exhaustive by design - what it certifies is
  that the defect is reachable, which is all a negative model is for.
- Exhaustion is itself probabilistic and TLC reports by how much. Every completed run of any size
  prints an estimate of the chance it skipped a reachable state because two distinct states shared a
  fingerprint, calculated from the state count, and every run but the smallest prints a second
  one taken from the fingerprints it actually saw. They are not uniformly negligible, and which
  configuration is worst is not the one size alone suggests. Under `ServerSymmetry`, `MCRaftLogDurable`
  reports 2.8e-7 calculated and 1.7e-7 from the actual fingerprints at 614,679 distinct states, and
  `MCRaftLogFollowerKeeps` 2.4e-7 and 5.6e-8 at 713,078. `MCRaftLogFigure8`, the largest
  Raft row, reports 1.7e-5 and 2.3e-7 at its 5,105,299. The QuePaxa greens follow, and the
  largest of them is `MCAbstractSweep`.

  | Configuration | Distinct states | Calculated | From the actual fingerprints |
  |---|---|---|---|
  | `MCAbstractSweep` | 29,496,528 | 0.0012 | 1.0e-4 |
  | `MCConcreteSingleLeader` | 27,328,647 | 2.8e-4 | 1.5e-5 |
  | `MCAbstractCrash` | 19,703,792 | 1.1e-4 | 3.3e-5 |
  | `MCAbstractSafety` | 8,739,712 | 3.0e-5 | 6.5e-6 |
  | `MCConcreteTwoLeadersGuarded` | 7,038,491 | 1.8e-5 | 1.2e-6 |
  | `MCSuccessionEpochLeads` | 4,903,637 | 1.2e-5 | 5.6e-6 |
  | `MCRestartFreshIdentity` | 4,835,847 | 1.2e-5 | 9.2e-7 |
  | `MCMembershipShipped` | 2,838,113 | 1.3e-6 | 2.1e-5 |
  | `MCRegistersLiveFresh` | 2,408,634 | 2.3e-6 | 1.3e-5 |
  | `MCInstanceChangeDurable` | 2,013,978 | 1.7e-6 | 1.2e-8 |
  | `MCMembershipRestartGuardedStore` | 1,238,472 | 5.3e-7 | 3.5e-7 |
  | `MCMembershipDisjointChange` | 1,082,351 | 2.0e-7 | 3.7e-8 |
  | `MCRegistersTwiceFresh` | 839,231 | 2.7e-7 | 1.1e-8 |
  | `MCTornStepZeroPremise` | 641,422 | 3.5e-7 | 1.9e-10 |
  | `MCMembershipRestartDurable` | 523,512 | 7.7e-8 | 1.5e-8 |
  | `MCMembershipRestartProbed` | 282,372 | 2.9e-8 | 1.1e-8 |
  | `MCMembershipRemovedProposer` | 245,515 | 9.3e-9 | 3.7e-9 |
  | `MCWriteCallOnce` | 140,205 | 1.5e-9 | 6.0e-10 |
  | `MCLearnCompareExchange` | 100,321 | 7.3e-10 | 5.5e-11 |
  | `MCDurableRecorder` | 27,555 | 1.7e-10 | 1.0e-11 |

  The calculated column is a function of the state counts and reproduces run to run where they do. The
  actual column follows the fingerprints a run happens to draw, so each figure in it is one run's
  snapshot. The counts of the restart, registers and succession rows are taken under recorder symmetry
  and a view and move a little between runs, for the reason the restart matrix gives.
  `MCConcreteSingleLeaderDeclaredSchedule` matches `MCConcreteSingleLeader` on both counts and on
  the calculated estimate, as it must, and reports 3.9e-5 from its own fingerprints, the one column
  where two runs of the same state graph are entitled to differ. `MCAbstractSweep` is the only
  QuePaxa configuration whose calculated estimate reaches a thousandth, and its actual figure of
  about one in 10,000 still leaves it the weakest line in the table on both columns. In `MCMembershipShipped` and
  `MCRegistersLiveFresh` the actual estimate is
  the worse of the two rather than the better. The two estimates
  come from different formulas, and "optimistic" names the assumptions the first one makes rather
  than a promise to bound the second. Read both lines on any configuration past a few million
  distinct states rather than assuming they stay small. Below a few thousand distinct states there
  is only one line to read: the four smallest greens in the matrix, `MCMembershipGuardedGenesis` at
  2,044 distinct states and calculated 2.0e-13, `MCConcreteFirstClaimBinding` at 1,226 and 2.0e-13,
  `MCIncarnationGuarded` at 328 and 9.4e-15, and
  `MCConcreteDeclaredScheduleBinds` at 292, print the calculated estimate and no second one, because the state space is too small to support one.
- Value symmetry is declared in the abstract QuePaxa configurations and is sound there: nothing in
  the module reads a value except to compare it with another value, and the single CHOOSE picks by
  a predicate that ignores values. Where the proposal key leaves that choice open, which is the
  tie-detection configuration, the proposal CHOOSE returns is consumed only under a guard that the
  maxima are unique, so an arbitrary choice never reaches a state. Replica symmetry is not
  available in either QuePaxa module, because the tiebreak reads replica and proposer identities.
  Recorders are a separate role in `QuePaxaConcrete` and enter no tiebreak, so `QuePaxaRestart`,
  `QuePaxaRegisters` and `QuePaxaSuccession` declare symmetry over them, which holds only while every
  recorder honours the same leader.
- Server symmetry is declared in every `RaftLog` configuration, and it is available there for
  exactly the reason it is unavailable in QuePaxa: no action and no invariant reads a server except
  through equality, set membership or a cardinality over a set comprehension, and a log entry carries
  the term that created it rather than the server that appended it, so nothing tiebreaks on an
  identity. The declaration covers the invariants those configurations check and the one action property
  among them, `KnownCommittedOnlyGrows`, which TLC checks on each step as it checks an invariant on each
  state. It covers no liveness property, because the quotient can hide a temporal counterexample rather
  than report it. The Raft log matrix section above records the both-ways runs that licensed it.
