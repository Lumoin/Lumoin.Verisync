--------------------------- MODULE QuePaxaSuccession ---------------------------
(*
Who may claim the reserved priority at a version, when the register that wrote
the version before it may have been replaced meanwhile. The rule under test is
that the epoch that wrote the previous version leads and not merely the replica:
QuePaxaLeaderSchedule.LeaderFor answers with the previous writer under the epoch
it wrote with, so a register rebuilt for that replica under a new epoch does not
lead the instance it restarts into, while a register that kept its epoch does.

QuePaxaRestart puts a restart inside one instance and takes that instance's
leader as a constant. Here the leader is derived from the record of the version
before, so the module spans two consecutive instances and the restart can fall in
either of them. The register that proposes at the second version can therefore be
the one that wrote the first, its replacement, or a replacement that wrote the
first version itself.

The first instance is one step. It ends in a record that names its writer, and
agreement on that record is what QuePaxaConcrete checks. What the second instance
takes from it is the writer and the epoch, which are fields of the decided value,
so every recorder and every proposer derives from the same fact. A replica that
has not learned the record yet neither proposes nor serves at the second version,
which here is a proposal not sent yet or a request not served yet. The second
instance is QuePaxaConcrete's own, with the restart, the processes, the identities
and the state view of QuePaxaRestart.

The writer of the first version is a register of the replica that restarts. That
is the first process at any time, because a proposal it left behind can be decided
through another proposer after it died, and its replacement once that one has
started. A first version written by the other replica is left out: its register
never restarts, so the two rules compared here give the same answer for it.

LeadershipComparesEpoch is the rule. Withdrawn, the replica alone is compared, by
the proposer that claims the priority and by the recorder that honours it, as they
read one derivation in the code.

The parent's constants fix who leads for a whole run, so the module does not use
them for that. Leaders is empty in the configurations, which leaves the parent's
Send to draw a priority for everyone, and ClaimReserved is the send of a proposer
that believes it leads. On the recorder's side the configurations replace the
parent's Honoured with HonouredByDerivation, so Admitted and Serve are inherited
unchanged and read the derived leader.
*)
EXTENDS QuePaxaRestart

CONSTANTS
    LeadershipComparesEpoch  \* Rule: the previous writer leads under the epoch it wrote with, and no other.

ASSUME LeadershipComparesEpoch \in BOOLEAN

\* The parent's own derivation of who leads is off, and every process proposes
\* under an identity of its own.
ASSUME Leaders = {}
ASSUME RestartIdentity = RestartedProcess

VARIABLE
    previousWriter  \* The identity that wrote the first version, or NoProposer while it is open.

successionVars == <<restartVars, previousWriter>>

\* The replica an identity belongs to, named by its first process. The two
\* processes of the restarting replica differ in their epoch.
ReplicaOf(i) == IF i = RestartedProcess THEN FirstProcess ELSE i

\* Whether an identity leads the second instance.
Leads(i) ==
    IF LeadershipComparesEpoch
    THEN i = previousWriter
    ELSE ReplicaOf(i) = ReplicaOf(previousWriter)

\* What a recorder honours. It replaces the parent's Honoured.
HonouredByDerivation(j, p) == p.priority # H \/ Leads(p.proposer)

SuccessionInit == RestartInit /\ previousWriter = NoProposer

(* The first version is decided as a record of the restarting replica. *)
DecideFirstVersion(w) ==
    /\ previousWriter = NoProposer
    /\ w = FirstProcess \/ (w = RestartedProcess /\ restarted)
    /\ previousWriter' = w
    /\ UNCHANGED restartVars

(* A proposer that believes it leads sends its proposal under the reserved
   priority, which is the priority its template starts with. *)
ClaimReserved(i) ==
    /\ pdec[i] = NoValue
    /\ pstep[i] = 4
    /\ ~sent[i]
    /\ reqs' = reqs \union
           {[prop |-> i, rec |-> j, step |-> 4, proposal |-> ptmpl[i]] : j \in Recorders}
    /\ sent' = [sent EXCEPT ![i] = TRUE]
    /\ UNCHANGED <<rstep, rfirst, ragg, rprior, rbound, rsched, pstep, ptmpl, pdec, reps>>

ProposeAtSecondVersion(i) ==
    IF pstep[i] = 4 /\ Leads(i) THEN ClaimReserved(i) ELSE Send(i)

SuccessionNext ==
    \/ \E w \in Proposers : DecideFirstVersion(w)
    \/ Restart /\ UNCHANGED previousWriter
    \/ /\ previousWriter # NoProposer
       /\ \/ \E i \in Proposers : ProposeAtSecondVersion(i) \/ Act(i)
          \/ \E j \in Recorders : \E q \in reqs : Serve(j, q)
          \/ Halted
       /\ pstep'[FirstProcess] =< LastStepBeforeRestart \/ pstep'[FirstProcess] = NotRunning
       /\ UNCHANGED <<restarted, previousWriter>>

SuccessionSpec == SuccessionInit /\ [][SuccessionNext]_successionVars

SuccessionTypeOK ==
    /\ RestartTypeOK
    /\ previousWriter \in {NoProposer, FirstProcess, RestartedProcess}

\* The parent's view with the previous writer beside it. Every later step reads
\* the writer, so nothing about it is left out.
SuccessionView == <<StateView, previousWriter>>

(* The property the reserved priority rests on: all the proposals that stand at a
   recorder under it are one identity's. *)
OneIdentityHoldsTheReservedPriority ==
    \A p, q \in {rfirst[j] : j \in Recorders} \union {ragg[j] : j \in Recorders}
                    \union {rprior[j] : j \in Recorders} :
        (p.priority = H /\ q.priority = H) => p.proposer = q.proposer

(* A reachability witness beside the parent's own, checked as a deliberate red. A
   rule under which a rebuilt register never led again would satisfy agreement.
   This breaks where the rebuilt register wrote the first version and then decides
   the second one at the first step, which is the fast path. *)
RebuiltRegisterNeverLeads ==
    ~(/\ previousWriter = RestartedProcess
      /\ pstep[RestartedProcess] = 4
      /\ pdec[RestartedProcess] = Prefers[RestartedProcess])

=============================================================================
