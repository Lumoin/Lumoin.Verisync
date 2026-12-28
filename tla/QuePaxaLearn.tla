----------------------------- MODULE QuePaxaLearn -----------------------------
(*
Concurrent learns on one versioned register. A host may call
QuePaxaVersionedRegister.Learn from any thread at any time, so the test that a
record is newer and the change it permits can have another learn between them.
The rule under test is that the newest record offered is the one the register
ends up holding, together with the membership and the leader derivation that
record implies.

A record is its version. The membership and the leader derivation are functions
of the record, so each is represented by the version of the record it was taken
from, and the three belong together exactly when they are equal. The chain check
that precedes a learn is QuePaxaMembership's subject and is left out.

LearnMode is how a learn changes the register. CompareExchange is
QuePaxaVersionedRegister.LearnFrom: the test is made against a snapshot, the
snapshot is replaced whole, and the replacement happens only if the snapshot is
still the one the test was made against. A learn that lost the swap makes its
test again on what it finds. SwapWithoutComparing replaces the snapshot whole and
does not look whether it moved since the test. SeparateAssignments makes the test
and then sets the record, the membership and the leader derivation one after
another.

A snapshot is compared here by value where the code compares references. The two
agree, because the version only grows under the comparing swap, so no snapshot
that has been replaced ever comes back. The version a write in flight watches
travels in the same snapshot and is left out; QuePaxaWriteCall is about what it
is for.

Every learner calls Learn once with a version of its own choosing. Terminal
states are states where all of them have returned, so deadlock is not checked.
*)
EXTENDS Naturals, FiniteSets

CONSTANTS
    Learners,    \* The threads that each call Learn once.
    MaxVersion,  \* The highest version a record can carry.
    LearnMode    \* How a learn changes the register.

ASSUME Learners # {}
ASSUME MaxVersion \in Nat /\ MaxVersion > 0
ASSUME LearnMode \in {"CompareExchange", "SwapWithoutComparing", "SeparateAssignments"}

Versions == 1..MaxVersion

\* The version a register that holds no record stands at.
Unwritten == 0

VARIABLES
    committed,   \* The version of the committed record the register holds.
    membership,  \* The version of the record the active membership was taken from.
    leader,      \* The version of the record the leader derivation was taken from.
    at,          \* Where each learner stands in its call.
    offered,     \* The version each learner was called with, or Unwritten before its call.
    observed,    \* The snapshot each learner made its test against.
    highest,     \* Ghost state: the highest version the register has ever held.
    contended    \* Ghost state: whether a learner has found its snapshot replaced.

vars == <<committed, membership, leader, at, offered, observed, highest, contended>>

Snapshot == <<committed, membership, leader>>

Places == {"idle", "testing", "record", "membership", "leader", "returned"}

Max(a, b) == IF a > b THEN a ELSE b

Init ==
    /\ committed = Unwritten
    /\ membership = Unwritten
    /\ leader = Unwritten
    /\ at = [t \in Learners |-> "idle"]
    /\ offered = [t \in Learners |-> Unwritten]
    /\ observed = [t \in Learners |-> <<Unwritten, Unwritten, Unwritten>>]
    /\ highest = Unwritten
    /\ contended = FALSE

(* A learner is called with a record and reads the register. *)
Enter(t, v) ==
    /\ at[t] = "idle"
    /\ at' = [at EXCEPT ![t] = "testing"]
    /\ offered' = [offered EXCEPT ![t] = v]
    /\ observed' = [observed EXCEPT ![t] = Snapshot]
    /\ UNCHANGED <<committed, membership, leader, highest, contended>>

\* Whether the record is newer than the one in the snapshot the learner read.
Newer(t) == offered[t] > observed[t][1]

(* The record is not newer than the one the learner read, so it changes nothing. *)
Ignore(t) ==
    /\ at[t] = "testing"
    /\ ~Newer(t)
    /\ at' = [at EXCEPT ![t] = "returned"]
    /\ UNCHANGED <<committed, membership, leader, offered, observed, highest, contended>>

(* The learner replaces the snapshot in one step. Under CompareExchange it does
   so only where the snapshot is the one it tested, and otherwise it takes the
   replacement and tests again. *)
Swap(t) ==
    /\ at[t] = "testing"
    /\ Newer(t)
    /\ LearnMode \in {"CompareExchange", "SwapWithoutComparing"}
    /\ contended' = (contended \/ Snapshot # observed[t])
    /\ IF LearnMode = "CompareExchange" /\ Snapshot # observed[t]
       THEN /\ observed' = [observed EXCEPT ![t] = Snapshot]
            /\ UNCHANGED <<committed, membership, leader, at, highest>>
       ELSE /\ committed' = offered[t]
            /\ membership' = offered[t]
            /\ leader' = offered[t]
            /\ highest' = Max(highest, offered[t])
            /\ at' = [at EXCEPT ![t] = "returned"]
            /\ UNCHANGED observed
    /\ UNCHANGED offered

(* The learner has passed its test and will set the three parts one by one. *)
Pass(t) ==
    /\ LearnMode = "SeparateAssignments"
    /\ at[t] = "testing"
    /\ Newer(t)
    /\ at' = [at EXCEPT ![t] = "record"]
    /\ UNCHANGED <<committed, membership, leader, offered, observed, highest, contended>>

AssignRecord(t) ==
    /\ at[t] = "record"
    /\ committed' = offered[t]
    /\ highest' = Max(highest, offered[t])
    /\ at' = [at EXCEPT ![t] = "membership"]
    /\ UNCHANGED <<membership, leader, offered, observed, contended>>

AssignMembership(t) ==
    /\ at[t] = "membership"
    /\ membership' = offered[t]
    /\ at' = [at EXCEPT ![t] = "leader"]
    /\ UNCHANGED <<committed, leader, offered, observed, highest, contended>>

AssignLeader(t) ==
    /\ at[t] = "leader"
    /\ leader' = offered[t]
    /\ at' = [at EXCEPT ![t] = "returned"]
    /\ UNCHANGED <<committed, membership, offered, observed, highest, contended>>

Next ==
    \E t \in Learners :
        \/ \E v \in Versions : Enter(t, v)
        \/ Ignore(t)
        \/ Swap(t)
        \/ Pass(t)
        \/ AssignRecord(t)
        \/ AssignMembership(t)
        \/ AssignLeader(t)

Spec == Init /\ [][Next]_vars

TypeOK ==
    /\ committed \in 0..MaxVersion
    /\ membership \in 0..MaxVersion
    /\ leader \in 0..MaxVersion
    /\ at \in [Learners -> Places]
    /\ offered \in [Learners -> 0..MaxVersion]
    /\ observed \in [Learners -> (0..MaxVersion) \X (0..MaxVersion) \X (0..MaxVersion)]
    /\ highest \in 0..MaxVersion
    /\ contended \in BOOLEAN

\* The register holds the highest version it has ever held.
KnowledgeNeverRunsBackwards == committed = highest

\* Whether some learner is between two of its assignments.
Assigning == \E t \in Learners : at[t] \in {"membership", "leader"}

(* The membership and the leader derivation are the committed record's. The
   claim is made where no learn stands between two of its assignments, because a
   single learn already breaks it there and the hazard is what two learns leave
   behind when both have returned. *)
MembershipIsTheCommittedRecords ==
    ~Assigning => (membership = committed /\ leader = committed)

\* A learn that returned left the register at its record or at a newer one,
\* whichever order the calls landed in.
ReturnedLearnIsHeld == \A t \in Learners : at[t] = "returned" => committed >= offered[t]

(* The reachability witness, checked as a deliberate red. Two learns that never
   met would satisfy every invariant above under any mode. *)
NoLearnIsContended == ~contended

=============================================================================
