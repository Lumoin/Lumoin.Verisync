---------------------------- MODULE SealProtocol ----------------------------
(*
The consensus-anchored checkpoint protocol: Seal / ApplyCommittedSeal / Adopt
over the CASPaxos register holding a frontier-carrying commitment. The model
follows src/Lumoin.Verisync.Core/CheckpointedSequence.cs and
OffsetAnchoredSequence.cs.

Abstractions:
 - A member's live state collapses to its causal context (a small vector
   clock of observed inserts) plus its generation identity (the BaseFrontier,
   genesis = the zero clock). Removes are omitted: a remove consumes a dot as
   an insert does, and the one check that tells the two apart is the
   quiescence probe, which reports inserts only.
 - The digest collapses to the triple (frontier, source generation, observed
   part). The observed part is what the projecting member had seen of the
   frontier, because a projection holds only elements the member holds. Two
   members on one generation that have both observed the whole frontier digest
   equal there; a member that has not digests different, and so does a
   post-base-change projection at an old frontier (the sentinel re-keying).
   This one abstraction carries the equal-digest re-seal arm, the apply-side
   digest verification, its generation-bound limit, and the apply-once
   refusal of a base-changing seal.
 - The two CASPaxos phases collapse to one linearizable Choose guarded by the
   monotone dominate-or-refuse change function; a refusal changes nothing and
   is therefore not a transition. Consensus-internal behavior is out of scope
   here. The register stays reachable during gossip partitions: partitions cut
   the gossip plane, not the acceptor quorum.
 - Whether a seal is base-changing is a nondeterministic choice made at seal
   time and recorded in the commitment, so every applier makes the identical
   generation decision (the real flag is a pure function of state at the
   frontier; nondeterminism over-approximates it).
 - The frontier a seal is computed at is an argument the host supplies, so
   Seal(m) chooses it freely and never from the group fold. Hard-wiring the
   group minimum here would make the straggler island unconstructible and the
   liveness check vacuous.
 - Two local checks of CheckpointedSequence.Seal bound that choice. The
   insert-quiescence probe, OffsetAnchoredSequence.UnstableInserts, refuses a
   frontier that leaves uncovered any insert the sealer holds as a vertex. It
   reads nothing the sealer lacks, so a frontier naming inserts the sealer has
   not observed passes it. The model asks the frontier to cover the sealer's
   whole context instead. The two agree on every frontier the register admits,
   because an insert that is no longer a vertex was compacted at a committed
   frontier, and the register admits only a frontier above that one.
 - SealerDominates is the second check: the sealer's context must dominate the
   frontier. With both checks the sealer's own context is the only frontier
   left; with the probe alone, every frontier at or above it is.
 - The ballot a commitment was learned at orders the recorded commitments, and
   the register admits a chain, so a higher ballot never carries an earlier
   commitment. Merge's higher-ballot rule is therefore modelled as keeping the
   commitment with the dominating frontier. Merge also refuses two operands whose
   recorded commitments break that chain. The refusal is not a step here, and
   RecordedFrontiersAreOrdered and OneCommitmentPerFrontier say that no two
   members of the model ever meet it.
 - SealsAscend is the register's rule that a new seal must strictly dominate the
   committed one. It is what makes the committed line a chain.
 - DigestChecked is the digest check of ApplyCommittedSeal, which refuses a seal
   of another generation or of an incomplete projection.
 - Adopt collapses wholesale replacement plus the merge higher-ballot
   inheritance into copying the donor's context, generation and recorded
   commitment. It requires gossip reachability. Note adoption is
   host-choreographed: adopting in the wrong direction (the island's last
   holder adopting a group member) deepens the wedge rather than exiting it,
   which is why no liveness credit is taken for it here.

SealGuard and WriteBarrier are the two halves of a host coordination surface
the shipped protocol does not have: the group probe-fold at seal time (a seal
is permitted only when every member's context equals the proposed frontier,
which is the frontier folded from every member's digest, at which every
member's probe is empty) and the write barrier through the apply window (a
member inserts only once its recorded commitment is current). They are separate
constants because they are only jointly sufficient: the probe-fold alone still
wedges on an insert that lands between the seal and a straggling apply
(MCSealProbeOnly pins that red), and the barrier alone on a seal whose frontier
is not every member's context (MCSealBarrierOnly pins that red). Both FALSE is
the shipped protocol, whose seal-side checks read the sealer alone. The modeled
probe-fold attests the FULL group; a gate that attests reachable members only is
neither in the code nor in this model.

Partitions disable gossip and adoption and nothing else, so for a safety
property over the other variables they add no reachable state. They add no
liveness failure either while AllowAdopt is FALSE: every other step then happens
finitely often, so which members gossip can still change settles, and dropping
the partition steps from a fair behaviour leaves a fair behaviour of the same
model without partitions.
*)
EXTENDS Naturals

CONSTANTS
    Members,            \* The group of members, e.g. {m1, m2, m3}.
    MaxC,               \* The per-axis insert bound.
    AllowAdopt,         \* When true, the wholesale-adoption action is enabled.
    AllowPartition,     \* When true, gossip partitions are enabled.
    SealGuard,          \* When true, sealing requires the group probe-fold (one gate half).
    WriteBarrier,       \* When true, a member inserts only once its commitment is current (the other half).
    SealerDominates,    \* When true, a sealer must have observed everything below the frontier it seals.
    SealsAscend,        \* When true, the register admits only a frontier strictly above the committed one.
    DigestChecked,      \* When true, a member applies only a seal whose digest its own projection reproduces.
    NoCommit            \* A model value standing for the empty register and an unrecorded commitment.

VARIABLES
    ctx,                \* Each member's vector clock of observed inserts.
    gen,                \* Each member's generation identity; the zero clock is genesis.
    committed,          \* The register cell: NoCommit, or a commitment record.
    mCommit,            \* Each member's recorded commitment; NoCommit until it seals, applies, merges or adopts one.
    disc                \* The set of gossip-partitioned members.

vars == <<ctx, gen, committed, mCommit, disc>>

Clock == [Members -> 0..MaxC]
ZeroClock == [m \in Members |-> 0]
\* A commitment: its frontier f, the source generation g, the part p of the
\* frontier the sealer had observed, and whether applying it changes the base.
Commitments == [f: Clock, g: Clock, p: Clock, bc: BOOLEAN]

Dominates(a, b) == \A x \in Members : a[x] >= b[x]
StrictlyDominates(a, b) == Dominates(a, b) /\ a # b
ClockMax(a, b) == [x \in Members |-> IF a[x] >= b[x] THEN a[x] ELSE b[x]]
ClockMin(a, b) == [x \in Members |-> IF a[x] <= b[x] THEN a[x] ELSE b[x]]

\* The recorded commitment a merge keeps. The receiver's own stays unless the
\* other operand's was committed later on the chain.
LaterCommitment(mine, theirs) ==
    IF theirs = NoCommit THEN mine
    ELSE IF mine = NoCommit THEN theirs
    ELSE IF Dominates(mine.f, theirs.f) THEN mine ELSE theirs

TypeOK ==
    /\ ctx \in [Members -> Clock]
    /\ gen \in [Members -> Clock]
    /\ committed \in Commitments \union {NoCommit}
    /\ mCommit \in [Members -> Commitments \union {NoCommit}]
    /\ disc \subseteq Members

Init ==
    /\ ctx = [m \in Members |-> ZeroClock]
    /\ gen = [m \in Members |-> ZeroClock]
    /\ committed = NoCommit
    /\ mCommit = [m \in Members |-> NoCommit]
    /\ disc = {}

-----------------------------------------------------------------------------

(* A local insert bumps the member's own axis. A partitioned member keeps
   editing. Under the guarded discipline the write barrier spans the whole
   checkpoint: a member may insert only once its recorded commitment is the
   current one. A barrier held only at seal time still wedges, since an
   insert landing between the seal and a straggling apply fails the
   apply-side probe forever. *)
Insert(m) ==
    /\ WriteBarrier => (committed = NoCommit \/ mCommit[m] = committed)
    /\ ctx[m][m] < MaxC
    /\ ctx' = [ctx EXCEPT ![m][m] = @ + 1]
    /\ UNCHANGED <<gen, committed, mCommit, disc>>

(* Gossip is CheckpointedSequence.Merge. The live sequences merge as CRDTs, so
   the generation fence applies (OffsetAnchoredSequence.Merge): members on
   different generations cannot exchange state as peers. The same merge hands
   over the later recorded commitment, so within one generation a member can
   record a commitment it never applied. *)
Gossip(m, n) ==
    /\ m # n /\ m \notin disc /\ n \notin disc
    /\ gen[m] = gen[n]
    /\ LET merged == ClockMax(ctx[m], ctx[n])
           kept == LaterCommitment(mCommit[m], mCommit[n])
       IN
        /\ ctx[m] # merged \/ mCommit[m] # kept
        /\ ctx' = [ctx EXCEPT ![m] = merged]
        /\ mCommit' = [mCommit EXCEPT ![m] = kept]
    /\ UNCHANGED <<gen, committed, disc>>

(* Seal (CheckpointedSequence.Seal). The host proposes any frontier. The
   quiescence probe refuses one that leaves uncovered an insert the sealer
   holds, and SealerDominates refuses one that names an insert the sealer has
   not observed. The register's change function admits the proposal only from an
   empty register or by strict frontier dominance (the idempotent equal-digest
   re-seal changes nothing and is elided; refusals change nothing and are not
   transitions).
   A winning base-changing seal advances the sealer's generation to the
   committed frontier and leaves its context as it was, because compaction
   reclaims storage and not causal knowledge. Abort-on-lose leaves the sealer
   untouched, which is exactly this action being disabled. *)
Seal(m) ==
    \E F \in Clock :
        /\ Dominates(F, ctx[m])
        /\ SealerDominates => Dominates(ctx[m], F)
        /\ SealGuard => \A n \in Members : ctx[n] = F
        /\ IF committed = NoCommit \/ ~SealsAscend THEN TRUE ELSE StrictlyDominates(F, committed.f)
        /\ \E bc \in BOOLEAN :
            /\ committed' = [f |-> F, g |-> gen[m], p |-> ClockMin(ctx[m], F), bc |-> bc]
            /\ mCommit' = [mCommit EXCEPT ![m] = committed']
            /\ gen' = IF bc THEN [gen EXCEPT ![m] = F] ELSE gen
        /\ UNCHANGED <<ctx, disc>>

(* The digest check of CheckpointedSequence.ApplyCommittedSeal: the member's own
   projection at the frontier of c is the one the sealer of c committed. *)
DigestMatches(m, c) ==
    /\ gen[m] = c.g
    /\ ClockMin(ctx[m], c.f) = c.p

(* ApplyCommittedSeal (CheckpointedSequence.ApplyCommittedSeal), whose
   preconditions are: chain order (never regress the recorded commitment),
   context dominance (the applier observed everything below the frontier), the
   digest at the committed frontier (where the sealer had observed the whole
   frontier too, equal exactly when the applier still sits on the commitment's
   source generation - the generation-bound verification),
   and the apply-side quiescence probe (no in-flight inserts above the
   frontier). The probe guarantees that the frontier covers every insert the
   applier holds as a vertex, not that the two clocks are equal: a remove
   consumes a dot too, so a context can exceed the frontier by remove-dots and
   still pass. Removes are outside this model, so here dominance and the probe
   together read as equality of the context and the committed frontier. *)
ApplyCommitted(m) ==
    /\ committed # NoCommit
    /\ mCommit[m] # committed
    /\ IF mCommit[m] = NoCommit THEN TRUE ELSE Dominates(committed.f, mCommit[m].f)
    /\ Dominates(ctx[m], committed.f)
    /\ Dominates(committed.f, ctx[m])
    /\ DigestChecked => DigestMatches(m, committed)
    /\ mCommit' = [mCommit EXCEPT ![m] = committed]
    /\ gen' = IF committed.bc THEN [gen EXCEPT ![m] = committed.f] ELSE gen
    /\ UNCHANGED <<ctx, committed, disc>>

(* Wholesale adoption (CheckpointedSequence.Adopt plus the higher-ballot
   inheritance of CheckpointedSequence.Merge): the adopter takes the donor's
   full state; its own above-frontier edits are gone. Requires reachability. *)
Adopt(m, donor) ==
    /\ AllowAdopt /\ m # donor /\ m \notin disc /\ donor \notin disc
    /\ ctx[m] # ctx[donor] \/ gen[m] # gen[donor] \/ mCommit[m] # mCommit[donor]
    /\ ctx' = [ctx EXCEPT ![m] = ctx[donor]]
    /\ gen' = [gen EXCEPT ![m] = gen[donor]]
    /\ mCommit' = [mCommit EXCEPT ![m] = mCommit[donor]]
    /\ UNCHANGED <<committed, disc>>

Partition(m) ==
    /\ AllowPartition /\ m \notin disc
    /\ disc' = disc \union {m}
    /\ UNCHANGED <<ctx, gen, committed, mCommit>>

Reconnect(m) ==
    /\ m \in disc
    /\ disc' = disc \ {m}
    /\ UNCHANGED <<ctx, gen, committed, mCommit>>

-----------------------------------------------------------------------------

Next ==
    \/ \E m \in Members : Insert(m) \/ Seal(m) \/ ApplyCommitted(m)
                          \/ Partition(m) \/ Reconnect(m)
    \/ \E m, n \in Members : Gossip(m, n) \/ Adopt(m, n)

Spec == Init /\ [][Next]_vars

(* The fairness the liveness rows rest on. It is stated per kind of
   productive action rather than on Next as a whole, because Partition and
   Reconnect are steps of Next: a member that flaps forever satisfies weak
   fairness on Next while nothing else ever happens, and GroupConverges then
   fails with no seal having wedged anything.

   Applying and sealing go through the register, which partitions do not cut,
   so weak fairness is enough for them. Gossip is disabled whenever either end
   is partitioned, so it needs strong fairness. Strong fairness alone still
   admits a partition that never heals, whether one member stays out for good
   or two are partitioned in alternation and never both reachable at once. The
   last conjunct excludes both by requiring that the whole group is reachable
   infinitely often.

   Each conjunct quantifies over the members inside the action. That is as
   strong as one conjunct per member while AllowAdopt is FALSE: gossip, seals
   and applies only ever raise bounded clocks or move a recorded commitment up
   a bounded chain, so each happens finitely often, and an action of its kind
   left enabled for good would oblige another step.
   Inserts, partitions and adoptions carry no fairness, because no member is
   obliged to perform them. *)
FairSpec ==
    /\ Spec
    /\ WF_vars(\E m \in Members : ApplyCommitted(m))
    /\ WF_vars(\E m \in Members : Seal(m))
    /\ SF_vars(\E m, n \in Members : Gossip(m, n))
    /\ []<>(disc = {})

-----------------------------------------------------------------------------

(* The chain invariant, seen from the members: a member records a commitment
   only once the register holds one, and the register's frontier dominates every
   recorded frontier. No member is ahead of the register or concurrent with it. *)
RecordedOnChain ==
    \A m \in Members :
        mCommit[m] # NoCommit =>
            /\ committed # NoCommit
            /\ Dominates(committed.f, mCommit[m].f)

(* The two halves of the chain between members, which CheckpointedSequence.Merge
   holds its operands to. The first is the refusal of a commitment whose frontier is
   behind or concurrent to one at a lower ballot. The model has no ballot and orders
   commitments by frontier, so what it can say is that any two recorded frontiers
   are comparable. *)
RecordedFrontiersAreOrdered ==
    \A m, n \in Members :
        (mCommit[m] # NoCommit /\ mCommit[n] # NoCommit) =>
            \/ Dominates(mCommit[m].f, mCommit[n].f)
            \/ Dominates(mCommit[n].f, mCommit[m].f)

(* The second is the refusal of different commitments at one ballot. The register
   admits each frontier once, so a frontier stands in for the ballot it was admitted
   at, and one frontier names one commitment. A commitment is its frontier and its
   digest in the code, so the digests are compared, which are the source generation
   and the observed part here, and the flag for a change of the base is not. *)
OneCommitmentPerFrontier ==
    \A m, n \in Members :
        (mCommit[m] # NoCommit /\ mCommit[n] # NoCommit) =>
            (mCommit[m].f = mCommit[n].f =>
                mCommit[m].g = mCommit[n].g /\ mCommit[m].p = mCommit[n].p)

(* The group always eventually converges on the current committed seal. The
   recurrence form (always-eventually) is load-bearing: the straggler wedge
   is a never-again-converges livelock, and a once-ever form would stay
   satisfied by any single early convergence and go blind to a group that
   was checkpointing and then wedges forever. *)
GroupConverges ==
    []<>(committed # NoCommit /\ \A m \in Members : mCommit[m] = committed)

(* A member that records a commitment sits on the generation that commitment
   implies: the source generation for a drop-only seal, the committed
   frontier for a base-changing one. This is the observable the apply-side
   digest verification (its generation-bound equality) protects; deleting
   that guard admits cross-generation applies this invariant catches. *)
RecordedGenConsistent ==
    \A m \in Members :
        mCommit[m] # NoCommit =>
            gen[m] = (IF mCommit[m].bc THEN mCommit[m].f ELSE mCommit[m].g)

\* A member that has not recorded the committed seal, still sits on the
\* generation it was sealed from, and has observed the frontier exactly. The
\* context and quiescence preconditions of ApplyCommittedSeal admit such a member.
CaughtUp(m) ==
    IF committed = NoCommit THEN FALSE
    ELSE /\ mCommit[m] # committed
         /\ gen[m] = committed.g
         /\ ctx[m] = committed.f

(* The commitment is one the group can use: whoever catches up with it can apply
   it, so its digest is the one that member computes and it is not behind the
   commitment that member has recorded. A commitment sealed over a frontier its
   sealer had not fully observed carries the digest of an incomplete projection,
   which no member that did observe the frontier can reproduce. *)
CaughtUpMemberCanApply ==
    \A m \in Members : IF CaughtUp(m) THEN ENABLED ApplyCommitted(m) ELSE TRUE

\* What a state without a successor has to be: every member has recorded the
\* committed seal and has observed exactly the frontier it covers.
StopsOnlyAtRest ==
    \/ ENABLED Next
    \/ /\ committed # NoCommit
       /\ \A m \in Members : mCommit[m] = committed /\ ctx[m] = committed.f

\* A reachability witness, false of the shipped protocol. A configuration that
\* lists it must be red, and the red shows that CaughtUpMemberCanApply speaks of
\* a member that is there. A seal over the empty frontier does not count, because
\* every member has observed that one from the start.
NobodyIsCaughtUp == \A m \in Members : CaughtUp(m) => committed.f = ZeroClock

=============================================================================
