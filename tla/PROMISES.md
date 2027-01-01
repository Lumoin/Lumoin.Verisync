# What the outside may rely on

This file lists, module by module, the statements of the specifications in this directory that a reader
outside it may build on. `Check-Models.ps1` compares every row below with the matrices and the
configurations, so the lists cannot fall out of step with what the runners pin.

A promise is an invariant or a temporal property of a module that two kinds of pinned row stand behind. It
holds at the green rows named under "Holds at", and each row named under "Broken at" is a negative model that
enables a forbidden behaviour or withdraws a guard and must break that very statement. A statement that only
green rows check is not offered as a promise, because nothing shows that the model could have failed it. Such
names stand in the line "Checked without a negative pair" of their module.

Some rows run the other way. A witness is a red row pinned on a statement that no green row checks, written
to show that a state is reachable. The statement it breaks is false of the model on purpose, and the list
"Shown reachable, so not to be assumed" of a module names each one with what its row reaches.

Four limits apply to every promise.

- It holds at the constants of the rows named and says nothing beyond them. The configuration files give the
  constants and say what each bound is derived from.
- It is a statement about the model. The paragraph that opens each section says what the module models and
  what it leaves out, and `README.md` gives the scope notes for the whole directory.
- The cell "Says" restates the definition of the operator in the terms of the modelled system. Where a name
  suggests more than its definition states, the cell carries the definition.
- A green row can hold a promise vacuously, where its constants switch off the behaviour the promise speaks
  of. The row is listed all the same, because the list is what the configurations check and not a judgment
  of each.

A reader who cites a promise names the module, the promise and the rows, at a commit or a release tag.

## SessionPair

The module models one anti-entropy session between an initiator and a serving end over ordered channels: the turn-taking of a fetch, its answer and a push that travel in parts, the drop frames, the completion frame and the answer the serving end gives it, with refusal, crash, wind-down and a cut connection, in the remove-aware and the add-only exchange. It does not model entries, dots or the content of contexts, so a part is a number, a partial fold and a merge of the whole context are counts, and the symbols phase is one step. A contract mismatch and a dishonest peer, apart from one stray continue frame, are outside it.

| Promise | Kind | Says | Holds at | Broken at |
|---|---|---|---|---|
| `InterruptedAppliedNothing` | invariant | An end that is Interrupted has applied no part and no drop, has made no partial fold and has not merged the whole context of its peer. For the initiator this includes its local drops. | `MCSessionPairSafety`, `MCSessionPairTC`, `MCSessionPairLiveness`, `MCSessionPairAnswered`, `MCSessionPairCutOff`, `MCSessionPairStrayContinue`, `MCSessionPairRefusalEitherWay`, `MCSessionPairAddOnlySafety`, `MCSessionPairAddOnlyAnswered` | `MCSessionPairDrainMerges` |
| `IncompleteMergedBehindAnswer` | invariant | An initiator that is Incomplete and has merged the whole context of its peer has applied every part of the answer. A serving end that is Incomplete has not merged the whole context of its peer. | `MCSessionPairSafety`, `MCSessionPairTC`, `MCSessionPairLiveness`, `MCSessionPairAnswered`, `MCSessionPairCutOff`, `MCSessionPairStrayContinue`, `MCSessionPairRefusalEitherWay`, `MCSessionPairAddOnlySafety`, `MCSessionPairAddOnlyAnswered` | `MCSessionPairLocalDropsMerge`, `MCSessionPairDoneMerges` |
| `TerminalConverged` | invariant | An end reports converged exactly when it is Completed. | `MCSessionPairSafety`, `MCSessionPairTC`, `MCSessionPairLiveness`, `MCSessionPairAnswered`, `MCSessionPairCutOff`, `MCSessionPairStrayContinue`, `MCSessionPairRefusalEitherWay`, `MCSessionPairAddOnlySafety`, `MCSessionPairAddOnlyAnswered` | `MCSessionPairLastPartConverges`, `MCSessionPairSentConverges` |
| `MergedOnlyWhole` | invariant | Whenever the initiator has merged the whole context of its peer, then it has applied every part of the answer. Whenever the serving end has merged the whole context of its peer, then it has applied every part of the push and every drop. | `MCSessionPairSafety`, `MCSessionPairTC`, `MCSessionPairLiveness`, `MCSessionPairAnswered`, `MCSessionPairCutOff`, `MCSessionPairStrayContinue`, `MCSessionPairRefusalEitherWay`, `MCSessionPairAddOnlySafety`, `MCSessionPairAddOnlyAnswered` | `MCSessionPairCutOffEveryPart` |
| `MergedAtMostOnce` | invariant | No end ever merges the whole context of its peer more than once in a session. | `MCSessionPairSafety`, `MCSessionPairTC`, `MCSessionPairLiveness`, `MCSessionPairAnswered`, `MCSessionPairCutOff`, `MCSessionPairStrayContinue`, `MCSessionPairRefusalEitherWay`, `MCSessionPairAddOnlySafety`, `MCSessionPairAddOnlyAnswered` | `MCSessionPairMergedTwice` |
| `OneFoldPerPart` | invariant | The number of partial folds an end has made equals the number of parts it has applied in a remove-aware exchange and is zero in an add-only one, so a drop adds none. Merges of the whole context are not counted here. | `MCSessionPairSafety`, `MCSessionPairTC`, `MCSessionPairLiveness`, `MCSessionPairAnswered`, `MCSessionPairCutOff`, `MCSessionPairStrayContinue`, `MCSessionPairRefusalEitherWay`, `MCSessionPairAddOnlySafety`, `MCSessionPairAddOnlyAnswered` | `MCSessionPairDropFolds`, `MCSessionPairLocalDropsFold` |
| `CompletedHoldsTransfers` | invariant | Whenever either end is Completed, then the initiator has applied every part of the answer and all its local drops, and the serving end has applied every part of the push and every drop. In a remove-aware exchange each end has then also merged the whole context of its peer exactly once. | `MCSessionPairSafety`, `MCSessionPairTC`, `MCSessionPairLiveness`, `MCSessionPairAnswered`, `MCSessionPairCutOff`, `MCSessionPairStrayContinue`, `MCSessionPairRefusalEitherWay`, `MCSessionPairAddOnlySafety`, `MCSessionPairAddOnlyAnswered` | `MCSessionPairUnansweredCompletes`, `MCSessionPairCutOffCompletes` |
| `ConvergedBehindLanded` | invariant | Whenever the initiator reports converged, then it has been told that the exchange landed, and the serving end is Completed, has refused nothing itself and has applied every part of the push and every drop. | `MCSessionPairSafety`, `MCSessionPairTC`, `MCSessionPairLiveness`, `MCSessionPairAnswered`, `MCSessionPairCutOff`, `MCSessionPairStrayContinue`, `MCSessionPairRefusalEitherWay`, `MCSessionPairAddOnlySafety`, `MCSessionPairAddOnlyAnswered` | `MCSessionPairUnansweredAhead` |
| `ServingConvergedHoldsTransfers` | invariant | Whenever the serving end reports converged, then it has accepted the completion frame, has refused nothing itself and has applied every part of the push and every drop. | `MCSessionPairSafety`, `MCSessionPairTC`, `MCSessionPairLiveness`, `MCSessionPairAnswered`, `MCSessionPairCutOff`, `MCSessionPairStrayContinue`, `MCSessionPairRefusalEitherWay`, `MCSessionPairAddOnlySafety`, `MCSessionPairAddOnlyAnswered` | `MCSessionPairLastPartVouches`, `MCSessionPairDrainConverges` |
| `RefusedNeverConverged` | invariant | Whenever either end has itself refused the exchange, then neither end reports converged. | `MCSessionPairSafety`, `MCSessionPairTC`, `MCSessionPairLiveness`, `MCSessionPairAnswered`, `MCSessionPairCutOff`, `MCSessionPairStrayContinue`, `MCSessionPairRefusalEitherWay`, `MCSessionPairAddOnlySafety`, `MCSessionPairAddOnlyAnswered` | `MCSessionPairUnansweredRefusal`, `MCSessionPairAddOnlyUnanswered` |
| `RefusedBehindRefusal` | invariant | Whenever either end is Refused, then at least one of the two ends has itself refused the exchange. | `MCSessionPairSafety`, `MCSessionPairTC`, `MCSessionPairLiveness`, `MCSessionPairAnswered`, `MCSessionPairCutOff`, `MCSessionPairStrayContinue`, `MCSessionPairRefusalEitherWay`, `MCSessionPairAddOnlySafety`, `MCSessionPairAddOnlyAnswered` | `MCSessionPairDrainRefuses` |
| `ConvergedNeverStranded` | invariant | Whenever the initiator reports converged and the serving end has stopped, then the serving end has applied every part of the push and every drop. It says nothing of a serving end that is still running. | `MCSessionPairSafety`, `MCSessionPairTC`, `MCSessionPairLiveness`, `MCSessionPairAnswered`, `MCSessionPairCutOff`, `MCSessionPairStrayContinue`, `MCSessionPairRefusalEitherWay`, `MCSessionPairAddOnlySafety`, `MCSessionPairAddOnlyAnswered` | `MCSessionPairUnansweredLoss` |
| `RefusedAppliesNothingMore` | invariant | Once the serving end has itself refused, the total number of parts and drops it has applied, partial folds it has made and merges it has made stays what it was at the refusal. It says nothing of the initiator or of a serving end that was only told a refusal. | `MCSessionPairSafety`, `MCSessionPairTC`, `MCSessionPairLiveness`, `MCSessionPairAnswered`, `MCSessionPairCutOff`, `MCSessionPairStrayContinue`, `MCSessionPairRefusalEitherWay`, `MCSessionPairAddOnlySafety`, `MCSessionPairAddOnlyAnswered` | `MCSessionPairRefusedApplies` |
| `PushBehindAnswer` | invariant | An initiator that has sent a part of the push has applied every part of the answer. | `MCSessionPairSafety`, `MCSessionPairTC`, `MCSessionPairLiveness`, `MCSessionPairAnswered`, `MCSessionPairCutOff`, `MCSessionPairStrayContinue`, `MCSessionPairRefusalEitherWay`, `MCSessionPairAddOnlySafety`, `MCSessionPairAddOnlyAnswered` | `MCSessionPairAnyContinue` |
| `OnePartInFlight` | invariant | No more than one frame that is a fetch part, an answer part, a push part or a continue frame is ever under way, counted over both directions together. Drop frames and all other frames are not counted. | `MCSessionPairSafety`, `MCSessionPairTC`, `MCSessionPairLiveness`, `MCSessionPairAnswered`, `MCSessionPairCutOff`, `MCSessionPairRefusalEitherWay`, `MCSessionPairAddOnlySafety`, `MCSessionPairAddOnlyAnswered` | `MCSessionPairPushUnasked` |
| `NoHonestFrameRejected` | invariant | No end ever rejects a frame that reaches it. A frame that a serving end ignores after its own refusal does not count as rejected. | `MCSessionPairSafety`, `MCSessionPairTC`, `MCSessionPairLiveness`, `MCSessionPairAnswered`, `MCSessionPairCutOff`, `MCSessionPairRefusalEitherWay`, `MCSessionPairAddOnlySafety`, `MCSessionPairAddOnlyAnswered` | `MCSessionPairCountsPushOnly`, `MCSessionPairEarlyRefusal`, `MCSessionPairCrossingRefusal` |
| `StopsOnlyAtRest` | invariant | Whenever no step is possible, then the initiator has stopped, in an end state (Completed, Refused, Unanswered, Incomplete or Interrupted), on a frame it rejected or, where crashes are allowed, anywhere, and the serving end is in an end state (Completed, Refused, Incomplete or Interrupted) or has stopped in one of the other two ways, and unless the serving end has stopped no frame is on its way to it. Where no crash, wind-down, cut or stray frame is allowed, both ends are then Completed or both are Refused. | `MCSessionPairSafety`, `MCSessionPairTC`, `MCSessionPairLiveness`, `MCSessionPairAnswered`, `MCSessionPairCutOff`, `MCSessionPairStrayContinue`, `MCSessionPairRefusalEitherWay`, `MCSessionPairAddOnlySafety`, `MCSessionPairAddOnlyAnswered` | `MCSessionPairNeverAsksRest` |
| `FoldImpliesDelivery` | property | Whenever the serving end has merged the whole context of its peer, then at that moment or later it has applied every part of the push and every drop, and whenever the initiator has merged the whole context of its peer, then at that moment or later it has applied every part of the answer. It is checked under weak fairness of the next step of the whole system, so some step is taken as long as any step is possible. | `MCSessionPairTC`, `MCSessionPairCrashTC` | `MCSessionPairDrainClobber` |
| `Convergence` | property | At some moment both ends are Completed and report converged, and in a remove-aware exchange each has merged the whole context of its peer exactly once. It is checked without crash, wind-down, cut or refusal, under weak fairness of the next step of the whole system. | `MCSessionPairLiveness` | `MCSessionPairNeverAsks` |
| `ExchangeAnswered` | property | At some moment the initiator either has itself refused the exchange or is Completed or Refused and has received an answer frame. It is checked without crash, wind-down or cut, under weak fairness of the next step of the whole system. | `MCSessionPairAnswered`, `MCSessionPairRefusalEitherWay`, `MCSessionPairAddOnlyAnswered` | `MCSessionPairNeverAsksAnswered`, `MCSessionPairUnansweredEnds` |
| `LandedToldConverged` | property | Whenever the serving end is Completed, then at that moment or later the initiator is Completed and reports converged. It is checked without crash, wind-down or cut, under weak fairness of the next step of the whole system. | `MCSessionPairAnswered`, `MCSessionPairRefusalEitherWay`, `MCSessionPairAddOnlyAnswered` | `MCSessionPairLandedUnsent` |
| `RefusedToldRefused` | property | Whenever the serving end has itself refused the exchange, then at that moment or later the initiator is Refused. It is checked without crash, wind-down or cut, under weak fairness of the next step of the whole system. | `MCSessionPairAnswered`, `MCSessionPairRefusalEitherWay`, `MCSessionPairAddOnlyAnswered` | `MCSessionPairSilentRefusal` |
| `InitiatorRefusalTold` | property | Whenever the initiator has itself refused the exchange, then at that moment or later the serving end is Refused. It is checked without crash, wind-down or cut, under weak fairness of the next step of the whole system. | `MCSessionPairRefusalEitherWay` | `MCSessionPairSilentInitiatorRefusal` |

Checked without a negative pair: `TypeOK`.

Shown reachable, so not to be assumed:

- `NobodyEndsIncomplete` at `MCSessionPairIncompleteWitness`: A serving end wound down after the done signal and before the completion frame ends Incomplete.
- `NoServingEndCutBetweenParts` at `MCSessionPairCutOffServingWitness`: A serving end ends Incomplete with some parts of the push applied and folded and others missing.
- `NoInitiatorCutBetweenParts` at `MCSessionPairCutOffInitiatorWitness`: An initiator ends Incomplete with some parts of the answer applied and folded and others missing.
- `NoRefusalReachesTheServingEnd` at `MCSessionPairRefusalEitherWayWitness`: A serving end that has refused nothing itself ends Refused.

## SessionPairTrace

The module asks whether `SessionPair` has a behaviour that says exactly the frames two real session ends said in a recorded scenario, each sent after its sender had received as many frames as in the recording, and that leaves both ends as the code left them. The recordings are in `SessionPairTraces`, which a test of the code generates and compares. The promise is about two edited recordings, each the parted one with one number changed, and the witnesses are the eight recordings themselves. The inclusion runs from the code to the model only, over these eight scenarios and one delivery schedule each, and symbols, dots, the content of folds, the words of a refusal, a dishonest peer, crash and lost refusals are outside it.

| Promise | Kind | Says | Holds at | Broken at |
|---|---|---|---|---|
| `EditedRecordingIsNoBehaviour` | invariant | No behaviour says every frame of the edited recording. The edit is a completion frame that counts the push parts and no drops, or a second push part that is sent before the continue frame that asks for it. | `MCSessionPairTraceMiscountRefused`, `MCSessionPairTraceUnaskedRefused` | `MCSessionPairTraceMiscountSaid`, `MCSessionPairTraceUnaskedSaid` |

Shown reachable, so not to be assumed:

- `RecordingIsNoBehaviour` at `MCSessionPairTraceWhole`: The model says the recorded exchange of a fetch, its answer, a drop and a push of one part each, and completes both ends.
- `RecordingIsNoBehaviour` at `MCSessionPairTraceParted`: The model says the recorded exchange of two parts in each transfer with two drops after each part of the answer and one local drop, and completes both ends.
- `RecordingIsNoBehaviour` at `MCSessionPairTracePushOnly`: The model says the recorded exchange of a push with nothing to fetch, and completes both ends.
- `RecordingIsNoBehaviour` at `MCSessionPairTraceAddOnly`: The model says the recorded add-only exchange of a fetch and its answer in two parts each, and completes both ends.
- `RecordingIsNoBehaviour` at `MCSessionPairTraceRefusedDrop`: The model says the recorded exchange in which the host of the serving end refuses a drop between two parts of the answer, and ends both ends Refused.
- `RecordingIsNoBehaviour` at `MCSessionPairTraceInitiatorRefuses`: The model says the recorded exchange in which the initiator refuses in place of a push it cannot send, and ends both ends Refused.
- `RecordingIsNoBehaviour` at `MCSessionPairTraceCrossing`: The model says the recorded exchange in which the refusals of both ends cross, ends both ends Refused and faults neither on the frame of the other.
- `RecordingIsNoBehaviour` at `MCSessionPairTraceCut`: The model says the recorded exchange whose connection ends with a continue frame under way, and ends both ends Incomplete.

## PartedTransfer

The module models the data of one remove-aware exchange between two ends at the level of dots and contexts: entries travel in ascending dot order, the receiver folds a prefix of the context its peer sent after each entry, and it folds the whole context once the transfer is whole. Every reachable state is a possible cut-off. It does not model local writes or removes during an exchange, two sessions of one end at once, a peer that breaks the rules, the turn-taking of the frames or the add-only exchange.

| Promise | Kind | Says | Holds at | Broken at |
|---|---|---|---|---|
| `HeldCovered` | invariant | The context of each end covers every entry the end holds, in every state of an exchange. | `MCPartedTransferSafety`, `MCPartedTransferSafetyCounters`, `MCPartedTransferSafetyReplicas` | `MCPartedTransferFoldAtEnd`, `MCPartedTransferFoldAtEndReplicas` |
| `NoFalseDrop` | invariant | Every dot that the context of an end covers and that the end does not hold is a dot some replica has removed. This holds for both ends in every state of an exchange, before, between and after its parts. | `MCPartedTransferSafety`, `MCPartedTransferSafetyCounters`, `MCPartedTransferSafetyReplicas` | `MCPartedTransferWholeContext`, `MCPartedTransferWholeContextReplicas`, `MCPartedTransferWholeReplica`, `MCPartedTransferWholeReplicaReplicas`, `MCPartedTransferAnyOrder`, `MCPartedTransferAnyOrderReplicas` |
| `Converged` | invariant | Whenever an exchange is complete, then the two ends hold the same entries and have equal contexts. | `MCPartedTransferSafety`, `MCPartedTransferSafetyCounters`, `MCPartedTransferSafetyReplicas` | `MCPartedTransferPartsOnly`, `MCPartedTransferPartsOnlyReplicas` |

## SealProtocol

The module models the checkpoint protocol of a group of members: a member seals a frontier through a register, and the others apply the committed seal, receive the recorded commitment by gossip or adopt the whole state of another member, while members are partitioned from gossip and reconnected. A live sequence is its causal context and its generation, and a digest is the frontier, the source generation and the part of the frontier the sealer had observed. It does not model removes, ballots or the inside of consensus, which is one step on a register that partitions do not cut.

| Promise | Kind | Says | Holds at | Broken at |
|---|---|---|---|---|
| `RecordedOnChain` | invariant | Whenever a member has a recorded commitment, then the register holds a committed seal whose frontier dominates or equals the frontier of the recorded one. | `MCSealSafety` | `MCSealOffChain` |
| `RecordedFrontiersAreOrdered` | invariant | Whenever two members each have a recorded commitment, then the frontier of one of the two commitments dominates or equals the frontier of the other. | `MCSealSafety` | `MCSealConcurrentSeals` |
| `OneCommitmentPerFrontier` | invariant | Whenever two members have recorded commitments with the same frontier, then the two commitments have the same source generation and the same observed part, which together with the frontier are the digest. The flag that says whether the seal changes the base is not compared. | `MCSealSafety` | `MCSealRepeatedFrontier` |
| `RecordedGenConsistent` | invariant | A member with a recorded commitment is on the generation that commitment implies, which is the frontier of the seal when the seal changes the base and the source generation of the seal when it does not. | `MCSealSafety` | `MCSealUncheckedDigest` |
| `CaughtUpMemberCanApply` | invariant | Whenever a member has not recorded the committed seal, is on the generation the seal was made from and has observed exactly its frontier, then the step that applies the seal is open to that member, with its order, frontier and digest checks passed. It does not say that any member reaches that position. | `MCSealSafety` | `MCSealForeignFrontier` |
| `GroupConverges` | property | Again and again, without end, there is a moment at which the register holds a committed seal and every member has that seal as its recorded commitment. It says nothing of the contexts of the members. It is checked under weak fairness of applying and of sealing, strong fairness of gossip and the assumption that the whole group is free of partitions infinitely often. The rows where it holds run without adoption and with both the group probe-fold at seal time and the write barrier, which the shipped protocol does not have. | `MCSealIslandGuarded`, `MCSealGuarded` | `MCSealIsland`, `MCSealRace`, `MCSealProbeOnly`, `MCSealBarrierOnly` |
| `StopsOnlyAtRest` | invariant | Whenever no step is possible, then the register holds a committed seal, every member has it as its recorded commitment and every member has observed exactly its frontier. The row where it holds runs with both the group probe-fold at seal time and the write barrier, which the shipped protocol does not have. | `MCSealGuarded` | `MCSealProbeOnlyRest` |

Checked without a negative pair: `TypeOK`.

Shown reachable, so not to be assumed:

- `NobodyIsCaughtUp` at `MCSealCaughtUpWitness`: A member that has not recorded the committed seal is on the generation it was made from and has observed exactly its frontier, for a frontier that covers at least one insert.

## SealRebirth

The module models one lost identity that recovering members mint again, at most twice in all, with a content tag chosen each time, and the pairwise merges that spread the copies. A merge of two copies with unequal content is refused by the detector and changes nothing. It does not model the insertion geometry or the rest of the data of a sequence.

| Promise | Kind | Says | Holds at | Broken at |
|---|---|---|---|---|
| `TagStability` | invariant | A member that holds a copy of the identity holds it with the content it had when that member first acquired it, by minting it again or by a merge. | `MCRebirthDetector` | `MCRebirthSilent` |

Checked without a negative pair: `TypeOK`.

## QuePaxaAbstract

This module models Algorithm 1 of the QuePaxa paper, consensus for one slot among replicas that move in lock step. Threshold synchronous broadcast appears as the two properties it contracts for, and one constant selects Algorithm 5, which detects ties. It does not model messages, recorders, the reserved priority of a leader or the fast path, and it makes no claim about progress. The rows run three replicas for at most two rounds, and only `MCAbstractCrash` lets a replica crash.

| Promise | Kind | Says | Holds at | Broken at |
|---|---|---|---|---|
| `Agreement` | invariant | No two replicas ever decide different values, and a decision made before a crash counts. A replica is held to its first decision here. | `MCAbstractSafety`, `MCAbstractCrash`, `MCAbstractTieDetection`, `MCAbstractSweep` | `MCAbstractNoUniversalWitness`, `MCAbstractDecideOnCommon`, `MCAbstractCarryExistent`, `MCAbstractTiedPriorities` |
| `Integrity` | invariant | A replica that has decided one value never reaches a later decision on a different value. `MCAbstractTieDetection` runs one round, where no second decision exists. | `MCAbstractSafety`, `MCAbstractCrash`, `MCAbstractTieDetection`, `MCAbstractSweep` | `MCAbstractCommonRedelivery` |
| `CrossNodeSubset` | invariant | Whenever the three tcasts of a round are done and the round is not concluded, the universal set of any running replica is contained in the common set of any running replica, and that one in the existent set of any running replica. | `MCAbstractSafety`, `MCAbstractCrash`, `MCAbstractTieDetection`, `MCAbstractSweep` | `MCAbstractUnwitnessedSets` |
| `Cardinalities` | invariant | Every set of proposals that a running replica has taken from the tcasts of the current round holds more proposals than half the number of all replicas, crashed ones included. | `MCAbstractSafety`, `MCAbstractCrash`, `MCAbstractTieDetection`, `MCAbstractSweep` | `MCAbstractFirstInput` |

Checked without a negative pair: `TypeOK`, `Validity`.

## QuePaxaConcrete

This module models Algorithm 4 of the QuePaxa paper, the proposer, over the constant-space recorder registers of Algorithm 3 on an asynchronous network. It covers the fast path, the reserved priority of a leader, and the defences that apply where proposers or recorders disagree about who leads. It does not model crashes, durability or progress, and its refinement onto `QuePaxaAbstract` is argued and not checked. The rows run two proposers and three recorders for one round, steps 4 to 7, and the rows about the first-claim binding stop after step 5.

| Promise | Kind | Says | Holds at | Broken at |
|---|---|---|---|---|
| `Agreement` | invariant | No two proposers ever decide different values. | `MCConcreteSingleLeader`, `MCConcreteConfiguredLeaderOnly`, `MCConcreteTwoLeadersGuarded`, `MCConcreteDeclaredScheduleBinds`, `MCConcreteSingleLeaderDeclaredSchedule`, `MCConcreteMixedLeaderlessNarrowDowngrade` | `MCConcreteTwoLeaders`, `MCConcreteIdenticalKeyOnly`, `MCConcreteFirstClaimBindsOnly`, `MCConcreteMixedLeaderlessWideDowngrade`, `MCConcreteSplitLeadersWideDowngrade`, `MCConcreteSplitLeadersNarrowDowngrade` |
| `ReplyStepAtLeastRequest` | invariant | Every reply that its proposer has not acted on was given from the step the request named or from a later one. | `MCConcreteSingleLeader`, `MCConcreteConfiguredLeaderOnly`, `MCConcreteTwoLeadersGuarded`, `MCConcreteDeclaredScheduleBinds`, `MCConcreteSingleLeaderDeclaredSchedule`, `MCConcreteFirstClaimBinding`, `MCConcreteMixedLeaderlessNarrowDowngrade` | `MCConcreteLaggingRecorder` |
| `StepDiscipline` | invariant | A recorder that stands at step zero holds no first proposal. No recorder stands below the step of a reply it gave that is still unread, and while it stands at that step its first proposal is the one in the reply. Nothing is said once the reply has been read. | `MCConcreteSingleLeader`, `MCConcreteConfiguredLeaderOnly`, `MCConcreteTwoLeadersGuarded`, `MCConcreteDeclaredScheduleBinds`, `MCConcreteSingleLeaderDeclaredSchedule`, `MCConcreteFirstClaimBinding`, `MCConcreteMixedLeaderlessNarrowDowngrade` | `MCConcreteRewindingRecorder` |
| `BindingNamesTheRecordedClaim` | invariant | A recorder that has not left the first step of the round has bound a proposer exactly when its register holds a proposal under the reserved priority, and every such proposal there is the bound proposer's. Nothing is said about a later step. | `MCConcreteTwoLeadersGuarded`, `MCConcreteFirstClaimBinding` | `MCConcreteUnboundClaim` |

Checked without a negative pair: `TypeOK`, `Validity`.

Shown reachable, so not to be assumed:

- `EveryBindingIsRecorded` at `MCConcreteBindingWitness`: A recorder binds a proposer on a reserved claim that its register never takes in, because the claim is served after the register has left the first step.

## QuePaxaDurable

This module models one recorder across a crash: what it writes to stable storage before it answers, and what a restart brings back. A proposal is an opaque ordered key, and a request can carry any proposal at any step of one round in any order. It does not model proposers, quorums, the fast path or a second instance, and it assumes a store that writes whole and returns what it was given.

| Promise | Kind | Says | Holds at | Broken at |
|---|---|---|---|---|
| `ServedFirstIsStable` | invariant | Whenever a recorder stands at a step it has answered for, its first proposal is the one in its last answer for that step. Nothing is said while the recorder stands at another step, a lower one included. | `MCDurableRecorder` | `MCDurableVolatileReply`, `MCDurableFreshRestart` |
| `ServedPriorAggregateIsStable` | invariant | Whenever a recorder stands at a step it has answered for, the aggregate it holds for the step below is the one in its last answer for that step. Nothing is said while the recorder stands at another step. | `MCDurableRecorder` | `MCDurablePartialPersist` |
| `StepZeroDurableStateWasNeverServed` | invariant | Whenever the state on the disk of a recorder is still at step zero, the recorder has answered for no step. | `MCDurableRecorder` | `MCDurableStepZeroServed` |

Checked without a negative pair: `TypeOK`.

## QuePaxaTornWrite

This module models the recorder of `QuePaxaDurable` over an unreliable store: a write can land field by field, the store can return a state it was never given, and a restart can refuse a stored state by rules that read that state alone. A refused restart is a disabled step, so the module says nothing about availability. It does not model proposers, quorums, the reserved priority, a checksum or a second instance.

| Promise | Kind | Says | Holds at | Broken at |
|---|---|---|---|---|
| `TypeOK` | invariant | The register and the stored state each carry a first proposal exactly when they stand above step zero, and carry no proposal in any field at step zero. Every field holds a value of its own domain. | `MCTornAtomic`, `MCTornAtomicUnvalidated` | `MCTornDurableShape` |
| `ServedFirstIsStable` | invariant | Whenever a recorder stands at a step it has answered for, its first proposal is the one in its last answer for that step. Nothing is said while the recorder stands at another step, a lower one included. | `MCTornAtomic`, `MCTornAtomicUnvalidated` | `MCTornRestoreLoses` |
| `ServedPriorAggregateIsStable` | invariant | Whenever a recorder stands at a step it has answered for, the aggregate it holds for the step below is the one in its last answer for that step. Nothing is said while the recorder stands at another step. | `MCTornAtomic`, `MCTornAtomicUnvalidated` | `MCTornPriorAggregate` |
| `StepZeroDurableStateWasNeverServed` | invariant | Whenever the state on the disk of a recorder stands at step zero, the recorder has answered for no step. | `MCTornAtomic`, `MCTornAtomicUnvalidated`, `MCTornStepZeroPremise` | `MCTornFabricatedStepZero` |
| `DurableStateIsRestorable` | invariant | The stored state always passes the restore rules, whether or not a restart applies them. At step zero it carries no proposal, and above step zero it carries a first proposal, an aggregate that orders at or above it, and no aggregate from below the first step of the round. | `MCTornAtomic`, `MCTornAtomicUnvalidated` | `MCTornRefusedTear` |
| `DurableRestoreKeepsEveryAnswer` | invariant | Whenever the stored state passes the restore rules and stands at a step the recorder has answered for, its first proposal and its aggregate for the step below are those of the last answer for that step. An answer given for any other step is not compared. | `MCTornAtomic`, `MCTornAtomicUnvalidated` | `MCTornAcceptedTear`, `MCTornFabricated` |
| `RegisterHoldsOnlyRecorderStates` | invariant | The register in memory always has the shape the restore rules accept. At step zero it carries no proposal, and above step zero it carries a first proposal, an aggregate that orders at or above it, and no aggregate from below the first step of the round. | `MCTornAtomic`, `MCTornAtomicUnvalidated`, `MCTornStepZeroPremise` | `MCTornUnguardedRestore` |

Checked without a negative pair: `TornTypeOK`.

## QuePaxaInstanceChange

This module models one versioned recorder host that learns a committed record, leaves the instance it serves and starts a later one with an unwritten register, with a crash possible on either side of the write that records the change. It extends `QuePaxaDurable`, and its rows number the instances one to three. It does not model the membership, a write that tears inside one instance, or the rule for when a learn is written before it is answered.

| Promise | Kind | Says | Holds at | Broken at |
|---|---|---|---|---|
| `ServedFirstIsStable` | invariant | Whenever a host stands at a step it has answered for in the instance it serves, its first proposal is the one in its last answer for that step of that instance. Nothing is said about other steps or other instances. | `MCInstanceChangeDurable` | `MCInstanceChangeVolatile`, `MCInstanceChangeSplitWrite` |
| `ServedPriorAggregateIsStable` | invariant | Whenever a host stands at a step it has answered for in the instance it serves, the aggregate it holds for the step below is the one in its last answer for that step of that instance. Nothing is said about other steps or other instances. | `MCInstanceChangeDurable` | `MCInstanceChangeVolatilePrior` |
| `NoReturnBeforeAnAnsweredInstance` | invariant | A host never stands at an instance earlier than one it has answered for. It moves on to later instances freely. | `MCInstanceChangeDurable` | `MCInstanceChangeReturns` |
| `RegisterBelongsToItsInstance` | invariant | Whenever the register a host serves from stands above step zero, its proposals were recorded for the instance the host serves. | `MCInstanceChangeDurable` | `MCInstanceChangeForeignRegister` |
| `UnwrittenDurableInstanceWasNeverServed` | invariant | Whenever the register on the disk of a host is unwritten, the host has answered nothing for the instance stored beside it. It can have answered for an earlier instance. | `MCInstanceChangeDurable` | `MCInstanceChangeSplitPremise` |

Checked without a negative pair: `ChangeTypeOK`.

Shown reachable, so not to be assumed:

- `NoChangeIsPendingOverAnAnswer` at `MCInstanceChangeWitness`: A host stands at a new instance in memory with a proposal recorded, while its disk still names an earlier instance it has answered for.

## QuePaxaMembership

This module models dynamic membership for the versioned register: the configuration is a field of the decided record, and the configuration in the record of one version governs the next version alone. One instance is a single atomic decision by a quorum, and a guard keeps a host counted for one record of a version from being counted there for another record, which stands for the agreement that `QuePaxaConcrete` checks. It does not model the rounds, durability, the value of a record or progress.

| Promise | Kind | Says | Holds at | Broken at |
|---|---|---|---|---|
| `Agreement` | invariant | No two different records are ever decided at one version, whichever chains they belong to. | `MCMembershipShipped`, `MCMembershipDisjointChange`, `MCMembershipRemovedProposer`, `MCMembershipGuardedGenesis` | `MCMembershipSplitGenesis` |
| `OneConfigurationPerInstance` | invariant | Any two hosts that stand at the same version and belong to the same chain derive the same configuration. Hosts of different chains are not compared. | `MCMembershipShipped`, `MCMembershipDisjointChange`, `MCMembershipRemovedProposer`, `MCMembershipGuardedGenesis` | `MCMembershipLocalConfig` |
| `DecisionsCountOnlyMembers` | invariant | Every host counted in a decision is a member of the configuration that the proposer of that decision ran under. Where the rule is in force the decision step makes the same test, and it is in force in every green row, so the statement repeats a guard there and cannot fail. | `MCMembershipShipped`, `MCMembershipDisjointChange`, `MCMembershipRemovedProposer`, `MCMembershipGuardedGenesis` | `MCMembershipOutsiderCounted` |
| `DecisionsCountOnlyCaughtUpHosts` | invariant | Every host counted in a decision at a version stood at exactly that version when it was counted. Where the rule is in force the decision step makes the same test, and it is in force in every green row, so the statement repeats a guard there and cannot fail. | `MCMembershipShipped`, `MCMembershipDisjointChange`, `MCMembershipRemovedProposer`, `MCMembershipGuardedGenesis` | `MCMembershipServesAWindow` |
| `NoCrossClusterDecision` | invariant | Every host counted in a decision belonged, when it was counted, to the chain of the decided record, which is also the chain of its proposer. Where the rule is in force the decision step makes the same test, and it is in force in every green row, so the statement repeats a guard there and cannot fail. | `MCMembershipShipped`, `MCMembershipDisjointChange`, `MCMembershipRemovedProposer`, `MCMembershipGuardedGenesis` | `MCMembershipCrossClusterQuorum` |
| `LatestDecisionSurvives` | invariant | Whenever any version is decided, at least one running host holds a record decided at the highest decided version. This says that recovery stays possible and not that it happens. | `MCMembershipShipped`, `MCMembershipDisjointChange`, `MCMembershipRemovedProposer`, `MCMembershipGuardedGenesis` | `MCMembershipEagerDecommission` |

Checked without a negative pair: `TypeOK`.

## QuePaxaMembershipRestart

This module adds a disk, a crash and a restore to `QuePaxaMembership`. It models what a host has written before it answers that it learned a record, which stored record a restarted host takes up, and an operator who retires hosts on the strength of those answers. It does not model torn writes, the stored host identity that the code also compares, or progress. The rows run three hosts, two memberships with no host in common and three versions.

| Promise | Kind | Says | Holds at | Broken at |
|---|---|---|---|---|
| `Agreement` | invariant | No two different records are ever decided at one version, whatever is lost in crashes in between. | `MCMembershipRestartDurable`, `MCMembershipRestartProbed` | `MCMembershipRestartOutsiderCounted` |
| `OneConfigurationPerInstance` | invariant | Any two hosts that stand at the same version and belong to the same chain derive the same configuration, a host that has come back from a crash included. Hosts of different chains are not compared. | `MCMembershipRestartDurable`, `MCMembershipRestartProbed`, `MCMembershipRestartGuardedStore` | `MCMembershipRestartOutsiderDivides` |
| `HostsStayInTheirChain` | invariant | Every host runs under a configuration of the chain it was provisioned into. Of the rows where it holds, only `MCMembershipRestartGuardedStore` has more than one chain, and the others hold it by construction. | `MCMembershipRestartDurable`, `MCMembershipRestartProbed`, `MCMembershipRestartGuardedStore` | `MCMembershipRestartForeignStore` |
| `AnsweredMembershipIsKept` | invariant | Whenever a host holds an earlier version than the record it last answered for, it still runs under the configuration which that record installs. The record itself can be lost. | `MCMembershipRestartDurable`, `MCMembershipRestartProbed` | `MCMembershipRestartVolatileLearn`, `MCMembershipRestartRetriedLearn` |
| `LatestDecisionRecoverable` | invariant | Whenever any version is decided, there is one of two ways back to the newest decision. Either a running host holds a record decided at the highest decided version, or a quorum of a configuration that decided there is running, with a host in it that was counted in the decision and has at least the version before on its disk. This says that recovery stays possible and not that it happens. | `MCMembershipRestartDurable`, `MCMembershipRestartProbed` | `MCMembershipRestartLostInstall`, `MCMembershipRestartSkippedInstall`, `MCMembershipRestartUnwrittenRound` |
| `NoCrossClusterDecision` | invariant | Every host counted in a decision belonged, when it was counted, to the chain of the decided record, which is also the chain of its proposer. The decision step makes the same test in the green row, so the statement repeats a guard there and cannot fail. | `MCMembershipRestartGuardedStore` | `MCMembershipRestartUncheckedChain` |

Checked without a negative pair: `RestartTypeOK`.

Shown reachable, so not to be assumed:

- `AnsweredRecordIsNeverLost` at `MCMembershipRestartWitness`: A host that has answered that it holds a record comes back from a crash at an earlier version.
- `NoAnswerHidesAChange` at `MCMembershipRestartSkipWitness`: A host answers for a record it learned over a change of membership and its reversal, neither of which it saw.
- `DecidersNeverRetire` at `MCMembershipRestartProbedWitness`: The hosts of the configuration that took the newest decision are retired until no way back leads through them, and the decision rests on the hosts that answered for it.

## QuePaxaIncarnation

This module models two stores that answer under one replica identity. A host is a pair of an identity and a store incarnation, a quorum counts identities, and the membership admits one incarnation for each identity. A host records at most one value and a value is decided once a quorum of identities has recorded it. The rounds, steps and priorities of the protocol, and changes of membership, are not modelled.

| Promise | Kind | Says | Holds at | Broken at |
|---|---|---|---|---|
| `Agreement` | invariant | At most one value is ever decided, whichever hosts make up the quorums. | `MCIncarnationGuarded` | `MCIncarnationShared`, `MCIncarnationVolatile` |

Checked without a negative pair: `TypeOK`.

Shown reachable, so not to be assumed:

- `NothingDecided` at `MCIncarnationWitness`: A value is decided while each identity is bound to one incarnation.

## QuePaxaRestart

This module models a proposer whose process restarts once inside one consensus instance and proposes a second value, on top of the protocol steps of `QuePaxaConcrete`. The rule under test is the identity the replacement proposes under. The two processes never run at the same time, the first process never goes past step 5, and recorders keep their registers. That a host never supplies one epoch twice is assumed and not checked, and the next instance is not modelled.

| Promise | Kind | Says | Holds at | Broken at |
|---|---|---|---|---|
| `Agreement` | invariant | No two proposer processes ever decide different values in the instance. The process that stopped and the one that replaced it count as two, and a decision made before the restart stands. | `MCRestartFreshIdentity` | `MCRestartReusedIdentity` |
| `OneValuePerIdentity` | invariant | Every request in the network carries the value of each process that proposes under the identity it names, so an identity with two processes of different values breaks it at the first request. | `MCRestartFreshIdentity` | `MCRestartOneIdentityTwoValues` |
| `EveryStepCanFinish` | invariant | Whenever a running process has sent the requests of its step, the recorders that still hold its request and those whose answer it can read are together a majority. This says that the step can end and not that it does. | `MCRestartFreshIdentity` | `MCRestartSilentRecorder` |

Checked without a negative pair: `RestartTypeOK`, `Validity`, `ReplyStepAtLeastRequest`, `StepDiscipline`.

Shown reachable, so not to be assumed:

- `SecondValueNeverDecidedBesideTheFirst` at `MCRestartWitness`: The value of the replacement process is decided while a recorder still holds the value of the process it replaced.

## QuePaxaRegisters

This module models several registers of one replica that propose in one consensus instance, one after another or at the same time, on top of the protocol steps of `QuePaxaConcrete`. The rule under test is that each register proposes under an identity of its own. The row with two live registers draws one ordinary priority and silences the other replica after the first step, and the row with three successive registers has no other replica. Later instances and three registers live at once are not modelled.

| Promise | Kind | Says | Holds at | Broken at |
|---|---|---|---|---|
| `Agreement` | invariant | No two proposer processes ever decide different values in the instance, whether they run registers of the same replica or belong to another one. A decision made by a register that no longer runs stands. | `MCRegistersLiveFresh`, `MCRegistersTwiceFresh` | `MCRegistersLiveReused`, `MCRegistersTwiceReused` |
| `OneValuePerIdentity` | invariant | Every request in the network carries the value of each process that proposes under the identity it names, so an identity with two processes of different values breaks it at the first request. | `MCRegistersLiveFresh`, `MCRegistersTwiceFresh` | `MCRegistersOneIdentityTwoValues` |
| `EveryStepCanFinish` | invariant | Whenever a running process has sent the requests of its step, the recorders that still hold its request and those whose answer it can read are together a majority. This says that the step can end and not that it does. | `MCRegistersLiveFresh`, `MCRegistersTwiceFresh` | `MCRegistersSilentRecorder` |

Checked without a negative pair: `RegistersTypeOK`, `Validity`, `ReplyStepAtLeastRequest`, `StepDiscipline`.

Shown reachable, so not to be assumed:

- `LaterRegisterNeverWinsBesideTheFirst` at `MCRegistersWitness`: The value of a later register is decided while the first register is live and has its own proposal at a recorder.

## QuePaxaSuccession

This module models two consecutive versions and asks who may claim the reserved priority at the second one, when the register that wrote the first may have been rebuilt under a new epoch. The first version is one step that names its writer, and the second runs the protocol steps of `QuePaxaConcrete` with the restart of `QuePaxaRestart`. It does not model a first version written by the other replica, the rounds of the first version, a restart after step 5, a second restart, or recorders that have learned different amounts.

| Promise | Kind | Says | Holds at | Broken at |
|---|---|---|---|---|
| `Agreement` | invariant | No two proposer processes ever decide different values at the second version, the rebuilt register and its predecessor included. The record of the first version is a single step and is not compared. | `MCSuccessionEpochLeads` | `MCSuccessionReplicaLeads` |
| `OneIdentityHoldsTheReservedPriority` | invariant | All proposals that stand in the registers of the recorders under the reserved priority at the second version belong to one identity. Nothing is said about which identity that is or about requests still in the network. | `MCSuccessionEpochLeads` | `MCSuccessionTwoClaims` |
| `EveryStepCanFinish` | invariant | Whenever a running process has sent the requests of its step, the recorders that still hold its request and those whose answer it can read are together a majority. This says that the step can end and not that it does. | `MCSuccessionEpochLeads` | `MCSuccessionSilentRecorder` |

Checked without a negative pair: `SuccessionTypeOK`, `Validity`, `ReplyStepAtLeastRequest`, `StepDiscipline`, `OneValuePerIdentity`.

Shown reachable, so not to be assumed:

- `SecondValueNeverDecidedBesideTheFirst` at `MCSuccessionWitness`: The value of the rebuilt register is decided at the second version while a recorder still holds the value of its predecessor.
- `RebuiltRegisterNeverLeads` at `MCSuccessionLeadsAgain`: A rebuilt register that wrote the first version decides the second one at its first step.

## QuePaxaWriteCall

This module models one call to a write method of a versioned register, with its attempts, the proposals it leaves standing and the result it reports. The rounds are collapsed to one decided record for each version, chosen among the records proposed there. It does not model a call ended by an exception or a cancellation, a caller that issues the same write again, a reconfiguration that asks for the installed membership, or progress. The rows run five versions and four attempts, with at most one record left by an earlier call.

| Promise | Kind | Says | Holds at | Broken at |
|---|---|---|---|---|
| `OpenProposalsShareOneVersion` | invariant | All proposals a call has open, which are those whose fate it has not established, stand at one version. | `MCWriteCallOnce` | `MCWriteCallKeepsLost` |
| `AtMostOneApplication` | invariant | At most one version of the chain ever has a decided record that the call proposed, and decisions made after the call has returned count. | `MCWriteCallOnce` | `MCWriteCallUncompared`, `MCWriteCallSkipLost` |
| `DecidedRecordIsOneCalls` | invariant | No decided record is both one that the call proposed and one that an earlier call on the same register left undecided. | `MCWriteCallOnce` | `MCWriteCallSharedRecord` |
| `CommittedIsDecided` | invariant | Whenever a call has reported its write committed, the record it names is one it proposed and is the record decided at its version. | `MCWriteCallOnce` | `MCWriteCallComparesVersion` |
| `SeenDecisionIsReported` | invariant | Whenever a call has ended and a record it proposed reached its register as decided while the call ran, the call has reported the write committed. | `MCWriteCallOnce` | `MCWriteCallForgetsWatched` |
| `SupersededMeansAbsent` | invariant | Whenever a call has reported its write superseded, no version of the chain has a decided record that the call proposed, and none gets one later. | `MCWriteCallOnce` | `MCWriteCallUncomparedReport` |

Checked without a negative pair: `TypeOK`.

Shown reachable, so not to be assumed:

- `NeverIndeterminate` at `MCWriteCallWitness`: A call ends without knowing whether its write is in the chain.
- `EarlierNeverWinsBesideTheCall` at `MCWriteCallEarlierWitness`: The record an earlier call left undecided is decided at a version this call proposed at too.

## QuePaxaLearn

This module models concurrent learns on one versioned register, each of which offers a record and may replace what the register holds. A record is represented by its version, and so are the membership and the leader derivation taken from it. It does not cover the memory model of the machine, the chain check that precedes a learn, or the version a write in flight watches. The rows run four learners over four versions with one learn each.

| Promise | Kind | Says | Holds at | Broken at |
|---|---|---|---|---|
| `KnowledgeNeverRunsBackwards` | invariant | The register always holds the highest version it has ever held. | `MCLearnCompareExchange` | `MCLearnUncompared` |
| `MembershipIsTheCommittedRecords` | invariant | Whenever no learn stands between two of its separate assignments, the membership and the leader derivation in the register are those of the record it holds. Nothing is said while a learn is between them. | `MCLearnCompareExchange` | `MCLearnSeparateAssignments` |
| `ReturnedLearnIsHeld` | invariant | Whenever a learn has returned, the register holds the record it offered or a newer one. | `MCLearnCompareExchange` | `MCLearnUncomparedReturn` |

Checked without a negative pair: `TypeOK`.

Shown reachable, so not to be assumed:

- `NoLearnIsContended` at `MCLearnWitness`: A learn finds that the register has changed since the test it made and has to test again.

## RaftElection

The module models Raft's leader election over a fixed membership as `RaftNode` and `RaftRunner` run it: terms, votes and tallies, the filters on who sent a message and whom it names, the write of the term and the vote before a send, failed writes, and restarts from disk. A message once sent can be delivered at any time and any number of times, and an identity outside the membership can inject messages. The module does not model logs or `AppendEntries`, so neither the election restriction that compares logs nor the sender rule for a leader identity is checked here.

| Promise | Kind | Says | Holds at | Broken at |
|---|---|---|---|---|
| `ElectionSafety` | invariant | No two different servers are ever elected leader in the same term. Every election since the start counts, including that of a leader that has since restarted or moved to a higher term. | `MCRaftElectionClosed`, `MCRaftElectionOutsiderGuarded`, `MCRaftElectionFilterFirst`, `MCRaftElectionImpersonatedSafe`, `MCRaftElectionSenderBound`, `MCRaftElectionTwoTerms`, `MCRaftElectionDurableVote`, `MCRaftElectionKeptDebt` | `MCRaftElectionOutsiderUnguarded`, `MCRaftElectionStaleVote`, `MCRaftElectionKeptVotes`, `MCRaftElectionVolatileVote`, `MCRaftElectionForgottenDebt` |
| `NoTermInflation` | invariant | The current term each server holds in memory is either zero or a term at which some member has started an election. | `MCRaftElectionClosed`, `MCRaftElectionFilterFirst`, `MCRaftElectionSenderBound`, `MCRaftElectionTwoTerms`, `MCRaftElectionDurableVote`, `MCRaftElectionKeptDebt` | `MCRaftElectionReplyInflation`, `MCRaftElectionTermInflation`, `MCRaftElectionImpersonated` |
| `VoteNamesAMember` | invariant | The vote each server holds in memory names a member of the cluster or nobody. | `MCRaftElectionClosed`, `MCRaftElectionOutsiderGuarded`, `MCRaftElectionFilterFirst`, `MCRaftElectionImpersonatedSafe`, `MCRaftElectionSenderBound`, `MCRaftElectionTwoTerms`, `MCRaftElectionDurableVote`, `MCRaftElectionKeptDebt` | `MCRaftElectionOutsiderVoted` |
| `DebtIsWhatTheDiskLacks` | invariant | A server owes a write exactly while the term and the vote it holds in memory differ from those on its disk. | `MCRaftElectionKeptDebt` | `MCRaftElectionDebtDropped` |

Checked without a negative pair: `TypeOK`.

Shown reachable, so not to be assumed:

- `NobodyElected` at `MCRaftElectionSenderWitness`: A server is elected while the runner drops every envelope from outside the membership and every request that names someone other than its sender.
- `NoLeaderBesideAStaleGrant` at `MCRaftElectionTwoTermsWitness`: A server leads the second term while a vote granted to it for the first term, from a voter outside its tally, can still be delivered.
- `NoElectionBesideARestartedCandidate` at `MCRaftElectionRestartWitness`: A candidate has restarted with the vote for itself intact, and another server has been elected in the term of that vote.
- `NoElectionBesideAFailedWrite` at `MCRaftElectionFailedWriteWitness`: A candidate has been elected while a server that voted for it still owes the write of that vote after a write failed.

## RaftLog

The module models Raft's log rules: the Figure 8 commit restriction, the persist-before-reply obligation, and the follower's refusal in `RaftNode.HandleAppendEntries` to remove an entry it knows committed, with crashes that restore a server's log from its disk. An election is one step that applies the election restriction against a quorum, and replication brings a follower to the leader's whole log in one step. The module does not model individual votes, the probing for the common prefix, a request that arrives late, or what a leader does after a refusal.

| Promise | Kind | Says | Holds at | Broken at |
|---|---|---|---|---|
| `CommittedIsDurableAtAQuorum` | invariant | The longest log prefix that any leader has declared committed is, entry for entry, on the disks of at least a majority of the servers. | `MCRaftLogDurable`, `MCRaftLogDurableFour` | `MCRaftLogVolatileCommit`, `MCRaftLogFourVolatileCommit` |
| `LeaderCompleteness` | invariant | Whenever the current term has a leader, that leader's log in memory begins with the longest log prefix that any leader has declared committed, with the same term at each index. | `MCRaftLogDurable`, `MCRaftLogDurableFour`, `MCRaftLogVolatileWithoutCrashes`, `MCRaftLogFigure8` | `MCRaftLogVolatileReplicas`, `MCRaftLogFourVolatileReplicas`, `MCRaftLogFigure8Withdrawn` |
| `CommittedEntriesStay` | invariant | The log each server holds in memory begins with the prefix that server currently knows committed, with the same term at each index. A crash empties what a server knows committed, so nothing is said about what it knew before the crash, nor about two servers agreeing on what is committed. | `MCRaftLogDurable`, `MCRaftLogDurableFour`, `MCRaftLogFollowerKeeps` | `MCRaftLogFollowerOverwrites` |
| `NoFollowerRefuses` | invariant | Whenever the current term has a leader, the follower's refusal rule rejects an append of that leader's log at no server. No server knows committed an entry that differs from the entry the leader's log holds at the same index, while a committed entry beyond the end of the leader's log does not count as a difference. | `MCRaftLogDurable`, `MCRaftLogDurableFour` | `MCRaftLogFollowerRefusesWitness` |
| `KnownCommittedOnlyGrows` | property | No step ever changes or removes an entry that a server knows committed, except that a crash empties what the server knows. The entries stay at the same index with the same term, and new ones follow them. | `MCRaftLogDurable`, `MCRaftLogDurableFour`, `MCRaftLogFollowerKeeps` | `MCRaftLogFollowerForgets` |

Checked without a negative pair: `TypeOK`, `EntryTermsAdmissible`.

## RunnerLoopEnd

The module models the end of a runner's loop, which `QuePaxaVersionedRunner` and `RaftRunner` share: the claim on the node is released, the status is published, the host is told through its delegate and the open call is completed, with other runners free to act between any two steps. It has one node, several runners over it and one call on each runner. It does not model a second `RunAsync` on one runner, a run started without the delegate that is told of the end, what the loop does with its items, or the fault a completed call carries. That a loop ends and that a host leaves its delegate are assumptions of the one fairness property and not claims.

| Promise | Kind | Says | Holds at | Broken at |
|---|---|---|---|---|
| `EndedRunnerHoldsNoClaim` | invariant | Whenever the status of a runner reads completed, cancelled or faulted, the claim that stands on the node is not that runner's. | `MCRunnerLoopEndShipped` | `MCRunnerLoopEndReleasesLast` |
| `ToldHostSeesTheEnd` | invariant | From the moment a runner calls the host's delegate to tell of its end, the status of that runner reads completed, cancelled or faulted, and the claim that stands on the node is not that runner's. | `MCRunnerLoopEndShipped` | `MCRunnerLoopEndTellsBeforeRelease`, `MCRunnerLoopEndTellsBeforeStatus` |
| `FreshRunnerIsNotRefused` | invariant | A runner that the host starts from inside the delegate that tells it of another runner's end is never refused the node over the claim of that other runner. It can still be refused over the claim of a third runner. | `MCRunnerLoopEndShipped` | `MCRunnerLoopEndFreshRefused` |
| `CallsEndAfterTheHost` | invariant | Whenever the end of a runner, and not its loop, has completed the call on that runner, the host has been told of the end and is no longer inside the delegate. | `MCRunnerLoopEndShipped` | `MCRunnerLoopEndCompletesFirst` |
| `OneLoopRuns` | invariant | No two runners ever have a loop over the node at the same time. A loop counts from the moment its runner takes the claim until the loop ends, which is before the runner releases the claim. | `MCRunnerLoopEndShipped` | `MCRunnerLoopEndReleasesTwice`, `MCRunnerLoopEndRefusedReleases` |
| `ReturnedRunnerToldItsHost` | invariant | A runner whose task has completed has told its host of its end. | `MCRunnerLoopEndShipped` | `MCRunnerLoopEndRefusedUntold` |
| `NoHostIsToldTwice` | invariant | No runner ever tells its host of its end more than once. | `MCRunnerLoopEndShipped` | `MCRunnerLoopEndTellsTwice` |
| `NoCallIsLeftOpen` | invariant | A runner whose task has completed has no open call: its loop answered the call or its end completed it. | `MCRunnerLoopEndShipped` | `MCRunnerLoopEndHostFailureStops` |
| `NothingIsStuck` | invariant | Whenever no step is possible, then the task of every runner has completed. | `MCRunnerLoopEndShipped` | `MCRunnerLoopEndHostWaits` |
| `EveryStartedRunReturns` | property | Whenever a runner has started, then its task has completed at that or some later time. This is checked under weak fairness of the whole next-state relation, so some step is taken while one is possible, which takes for granted that a loop ends and that a host leaves its delegate. | `MCRunnerLoopEndReturns` | `MCRunnerLoopEndNeverReturns` |

Checked without a negative pair: `TypeOK`.

Shown reachable, so not to be assumed:

- `NoFreshRunnerRunsBesideAnEnd` at `MCRunnerLoopEndWitness`: A runner that a host started from inside the delegate runs its loop while the runner whose end the host was told of, which held the node before it, still has its call open.
