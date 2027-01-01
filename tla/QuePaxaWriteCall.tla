--------------------------- MODULE QuePaxaWriteCall ---------------------------
(*
One call to a versioned register's write methods. The rule under test is that
the call applies its update to the chain at most once, and that it reports the
write committed exactly when it knows a record it proposed to be the decided
one.

A reconfiguration that asks for the installed membership is outside this module.
With no proposal of the call still open, QuePaxaVersionedRegister.ReconfigureAsync
proposes nothing, reports the change committed, and names the record already
installed, which the call need not have proposed.

The difficulty is that an attempt can end without a decision and leave its
proposal standing. Another proposer can carry that proposal and have it decided
later, so a call that computes its update again at the next version may apply it
twice. QuePaxaVersionedRegister keeps every record a call has proposed in
QuePaxaWriteProposals and proposes at a later version only once the earlier one
is known to have been decided as another record.

The rounds are not modelled. The chain holds one decided record for each
version, chosen among the records proposed there, which is the agreement
QuePaxaConcrete checks. A version is decided only after the version before it,
because no host serves an instance whose predecessor it has not learned. A
decision can happen at any time, during the call or after it, and it can pick a
record the call proposed in an attempt that has long ended. Rivals always have a
proposal at every version, so their proposing is not a step.

What the model assumes about a record's identity is this. A record is unique to
the attempt that proposed it, so finding a decided record equal to a proposed one
is finding that the attempt's own proposal was decided. VersionedValue provides
that: beside the version it carries the writer, the writer's epoch and the lane
the record was proposed on, which together are the ProposerLane of the attempt.
The writer and the epoch separate one register from every other, so a rival's
record is never equal to one of this register's, and the model gives it another
owner. The lane separates the attempts of one register at one version. The
value and the membership a record carries take no part in this and are left out.
In the code the lanes count from zero at each version. Here an attempt's number in
its call serves as the lane, which separates the same records.

RecordsNameTheLane is that field. Withdrawn, two attempts of one register at one
version whose updates compute the same value propose equal records, and the model
takes the case where they always do. A register runs one write at a time, so the
other attempt that matters is one an earlier call on the register left behind when
it ended undecided. The initial state holds either no such record or one at the
first version.

The register is what QuePaxaRegisterSnapshot holds, cut down to what this
question reads: the highest version it has learned, and the record learned at the
one version a write in flight watches. Learning is unordered and may skip
versions. A record arrives from the call's own round, or from the host or a
catch-up read, which are one action here because both hand over a decided
record. The register changes in single steps, which QuePaxaLearn is about.

Three more rules are constants, so that the model says what each one buys.
ComparesLearnedRecord has the call compare a record the register learned at the
version it proposed at with everything it proposed there. Withdrawn, such a
record is taken for a rival's. SkipEndsTheCall ends the call when the register
moves past that version without its record. Withdrawn, the version is counted as
lost. KeepsWatchedRecord has the register keep the record learned at the watched
version after a later one overtakes it. Withdrawn, the register keeps only its
latest record.

Two rules are operators, and a configuration puts a wrong implementation in their
place. IsOwnRecord is the comparison itself, on the whole record, and
IsOwnVersion is a call that compares the version alone and so claims a rival's
record. OpenAfterCapture drops the proposals of a version that is known to be
another's, and NothingIsDropped is a call that keeps them beside the ones it sends
at a later version.

What is left out ends a call early and so cannot add an application. A call that
ends in an exception or a cancellation reports nothing. A replica outside the
membership proposes nothing. The guarantee is the call's own, so the module follows
one call. The earlier one has ended and is present only through the record it left.

Versions are bounded, so a call that would address a version past the bound stops
there, and an ended call has nothing left to do. Deadlock is not checked for that
reason.
*)
EXTENDS Naturals, FiniteSets

CONSTANTS
    MaxVersion,             \* The highest version the chain can reach.
    MaxAttempts,            \* How many attempts the call may spend.

    ComparesLearnedRecord,  \* Rule: a learned record is compared with what the call proposed at its version.
    SkipEndsTheCall,        \* Rule: a version passed without its record ends the call.
    KeepsWatchedRecord,     \* Rule: the record learned at the watched version survives being overtaken.
    RecordsNameTheLane,     \* Rule: a record carries the lane it was proposed on.
    NoRecord                \* The sentinel for a version that is not decided and a record not learned.

Versions == 1..MaxVersion

ASSUME MaxVersion \in Nat /\ MaxVersion > 0
ASSUME MaxAttempts \in Nat /\ MaxAttempts > 0

ASSUME ComparesLearnedRecord \in BOOLEAN
ASSUME SkipEndsTheCall \in BOOLEAN
ASSUME KeepsWatchedRecord \in BOOLEAN
ASSUME RecordsNameTheLane \in BOOLEAN

\* The lane of the record an earlier call left. The call's own lanes follow it.
EarlierLane == 0

\* What this register proposes at a version on a lane. Without the lane in the
\* record, every proposal of the register at that version is the same record.
RegisterRecord(v, lane) ==
    [version |-> v, owner |-> "register", lane |-> IF RecordsNameTheLane THEN lane ELSE EarlierLane]

RegisterRecords == [version: Versions, owner: {"register"}, lane: 0..MaxAttempts]

\* What a rival proposes at a version. One is enough, because nothing here
\* tells two rivals apart.
RivalRecord(v) == [version |-> v, owner |-> "rival"]

Records == RegisterRecords \union {RivalRecord(v) : v \in Versions}

ASSUME NoRecord \notin Records

VARIABLES
    chain,      \* chain[v], the record decided at version v, or NoRecord.
    earlier,    \* The records an earlier call on this register left undecided.
    sent,       \* Every record the call has proposed. Any of them can still be decided.
    known,      \* The version of the latest record the register has learned, or zero.
    watched,    \* The version the register watches for the call, or zero.
    kept,       \* The record learned at the watched version, or NoRecord.
    open,       \* The call's proposals whose fate it has not established.
    target,     \* The version the running attempt captured, or zero between attempts.
    proposing,  \* Whether the running attempt has sent its proposal.
    attempts,   \* How many attempts the call has started.
    status,     \* Running, or what the call returned.
    outcome,    \* The record a committed or superseded call names, or NoRecord.
    seen        \* Ghost state: the versions whose record reached the register while the call ran.

vars == <<chain, earlier, sent, known, watched, kept, open, target, proposing, attempts,
          status, outcome, seen>>

Statuses == {"Running", "Committed", "Superseded", "Undecided", "Indeterminate"}

Init ==
    /\ chain = [v \in Versions |-> NoRecord]
    /\ earlier \in {{}, {RegisterRecord(1, EarlierLane)}}
    /\ sent = {}
    /\ known = 0
    /\ watched = 0
    /\ kept = NoRecord
    /\ open = {}
    /\ target = 0
    /\ proposing = FALSE
    /\ attempts = 0
    /\ status = "Running"
    /\ outcome = NoRecord
    /\ seen = {}

Decided(v) == chain[v] # NoRecord

\* The records that can be decided at a version, which are the rival's and
\* whatever this register has proposed there.
Candidates(v) == {RivalRecord(v)} \union {r \in sent \union earlier : r.version = v}

(* A version is decided. The call takes no part in it and does not learn of it
   here, so this is both a rival's round carrying one of the call's records and
   the call's own round before its answer arrives. *)
Decide(v) ==
    /\ ~Decided(v)
    /\ IF v = 1 THEN TRUE ELSE Decided(v - 1)
    /\ \E r \in Candidates(v) : chain' = [chain EXCEPT ![v] = r]
    /\ UNCHANGED <<earlier, sent, known, watched, kept, open, target, proposing, attempts,
                   status, outcome, seen>>

\* What learning the record of version v leaves in the register, as
\* QuePaxaRegisterSnapshot.Learning computes it.
Adopt(v) ==
    /\ known' = IF v > known THEN v ELSE known
    /\ kept' = IF kept = NoRecord /\ watched = v THEN chain[v] ELSE kept
    /\ seen' = seen \union {v}

(* The register learns a decided record from its host or from a catch-up read,
   whatever the call is doing. *)
Learn(v) ==
    /\ status = "Running"
    /\ Decided(v)
    /\ v \notin seen
    /\ Adopt(v)
    /\ UNCHANGED <<chain, earlier, sent, watched, open, target, proposing, attempts, status, outcome>>

\* The version every open proposal stands at.
OpenVersion == (CHOOSE r \in open : TRUE).version

\* The record the register can produce for the version the open proposals stand
\* at. A register that keeps only its latest record has it just as long as that
\* version is the latest.
Answer ==
    IF KeepsWatchedRecord
    THEN kept
    ELSE IF known = OpenVersion THEN chain[known] ELSE NoRecord

\* Whether a decided record is one the call has open.
IsOwnRecord(r) == r \in open

\* The wrong form, which takes any record of an open proposal's version for the
\* call's own. A negative configuration substitutes it for IsOwnRecord.
IsOwnVersion(r) == \E own \in open : own.version = r.version

(* What the register's knowledge says about the open proposals, which is
   QuePaxaWriteProposals.Settle. Unknown means that nothing is open or that the
   version is not known to be decided. *)
Settled ==
    IF open = {}
    THEN "Unknown"
    ELSE IF Answer # NoRecord
         THEN IF ComparesLearnedRecord /\ IsOwnRecord(Answer) THEN "Committed" ELSE "Superseded"
         ELSE IF known >= OpenVersion
              THEN IF SkipEndsTheCall THEN "Indeterminate" ELSE "Superseded"
              ELSE "Unknown"

End(result, record) ==
    /\ status' = result
    /\ outcome' = record

\* The proposals that stay open into the next attempt.
OpenAfterCapture == IF Settled = "Superseded" THEN {} ELSE open

\* The wrong form, which keeps the proposals of a version that is lost. A negative
\* configuration substitutes it for OpenAfterCapture.
NothingIsDropped == open

(* The call starts its next attempt, or ends because the register already
   answers it. The register's snapshot is settled against and captured in one
   step, as QuePaxaVersionedRegister.CaptureOrSettle does by a swap against the
   snapshot it settled. An attempt that finds the version superseded drops the
   open proposals and addresses the version after the register's latest. *)
Capture ==
    /\ status = "Running"
    /\ target = 0
    /\ IF Settled \in {"Committed", "Indeterminate"}
       THEN /\ End(Settled, IF Settled = "Committed" THEN Answer ELSE NoRecord)
            /\ UNCHANGED <<watched, kept, open, target, attempts>>
       ELSE /\ known + 1 \in Versions
            /\ target' = known + 1
            /\ watched' = known + 1
            /\ kept' = IF watched = known + 1 THEN kept ELSE NoRecord
            /\ open' = OpenAfterCapture
            /\ attempts' = attempts + 1
            /\ UNCHANGED <<status, outcome>>
    /\ UNCHANGED <<chain, earlier, sent, known, proposing, seen>>

(* The attempt sends its proposal. The register is read once more first, and a
   version it has learned to be closed gets no proposal. *)
Propose ==
    /\ status = "Running"
    /\ target # 0
    /\ ~proposing
    /\ known < target
    /\ LET r == RegisterRecord(target, attempts)
       IN /\ sent' = sent \union {r}
          /\ open' = open \union {r}
    /\ proposing' = TRUE
    /\ UNCHANGED <<chain, earlier, known, watched, kept, target, attempts, status, outcome, seen>>

(* The attempt's own round returns the decided record, which the register learns
   and which the call compares with every open proposal, an earlier attempt's
   included. *)
RoundDecides ==
    /\ status = "Running"
    /\ proposing
    /\ Decided(target)
    /\ Adopt(target)
    /\ target' = 0
    /\ proposing' = FALSE
    /\ open' = {}
    /\ IF IsOwnRecord(chain[target])
       THEN End("Committed", chain[target])
       ELSE IF attempts = MaxAttempts
            THEN End("Superseded", chain[target])
            ELSE UNCHANGED <<status, outcome>>
    /\ UNCHANGED <<chain, earlier, sent, watched, attempts>>

(* The attempt ends without a decision. Its round missed its quorum, or it sent
   nothing because the version was closed before its first send, whether the
   register had learned that or the progress signal said so. A call with no
   attempt left reports what the register knows by then, and otherwise the next
   capture settles. *)
AttemptUndecided ==
    /\ status = "Running"
    /\ target # 0
    /\ proposing \/ Decided(target)
    /\ target' = 0
    /\ proposing' = FALSE
    /\ IF attempts = MaxAttempts
       THEN End(IF Settled = "Unknown" THEN "Undecided" ELSE Settled,
                IF Settled \in {"Committed", "Superseded"} THEN Answer ELSE NoRecord)
       ELSE UNCHANGED <<status, outcome>>
    /\ UNCHANGED <<chain, earlier, sent, known, watched, kept, open, attempts, seen>>

Next ==
    \/ \E v \in Versions : Decide(v)
    \/ \E v \in Versions : Learn(v)
    \/ Capture
    \/ Propose
    \/ RoundDecides
    \/ AttemptUndecided

Spec == Init /\ [][Next]_vars

TypeOK ==
    /\ chain \in [Versions -> Records \union {NoRecord}]
    /\ earlier \subseteq RegisterRecords
    /\ sent \subseteq RegisterRecords
    /\ known \in 0..MaxVersion
    /\ watched \in 0..MaxVersion
    /\ kept \in Records \union {NoRecord}
    /\ open \subseteq sent
    /\ target \in 0..MaxVersion
    /\ proposing \in BOOLEAN
    /\ attempts \in 0..MaxAttempts
    /\ status \in Statuses
    /\ outcome \in Records \union {NoRecord}
    /\ seen \subseteq Versions

\* The premise of QuePaxaWriteProposals: every open proposal stands at one
\* version, which is what makes OpenVersion a function of the state.
OpenProposalsShareOneVersion == \A r, s \in open : r.version = s.version

\* The versions whose decided record applies the call's update.
Applications == {v \in Versions : chain[v] \in sent}

\* The decided chain carries at most one application of the call's update. The
\* chain keeps growing after the call returns, so this covers a proposal decided
\* later.
AtMostOneApplication == Cardinality(Applications) =< 1

\* A decided record is one call's. Where it could belong to two, the earlier
\* call's caller finds its open record decided and this call reports the same
\* record committed, and the chain holds one record for two writes.
DecidedRecordIsOneCalls == \A v \in Versions : ~(chain[v] \in sent /\ chain[v] \in earlier)

\* A call that reports its write committed names a record it proposed, and that
\* record is the one decided at its version.
CommittedIsDecided ==
    status = "Committed" =>
        /\ outcome \in sent
        /\ chain[outcome.version] = outcome

\* A call that ends after a record it proposed reached the register as decided
\* reports the write committed.
SeenDecisionIsReported ==
    (status # "Running" /\ seen \intersect Applications # {}) => status = "Committed"

\* A superseded call has no update in the chain and never will.
SupersededMeansAbsent == status = "Superseded" => Applications = {}

(* The reachability witness, checked as a deliberate red. A model whose register
   never skipped a version would satisfy every invariant above without the rule
   about skipping ever being used. *)
NeverIndeterminate == status # "Indeterminate"

(* A second one. It breaks where the record the earlier call left is decided at a
   version this call proposed at too, which is the case the lane is for. *)
EarlierNeverWinsBesideTheCall == ~\E v \in Versions :
    chain[v] \in earlier /\ \E r \in sent : r.version = v

=============================================================================
