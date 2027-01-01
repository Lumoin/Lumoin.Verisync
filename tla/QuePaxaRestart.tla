---------------------------- MODULE QuePaxaRestart ----------------------------
(*
A proposer whose process restarts inside one consensus instance. The question
is what identity the process that comes back proposes under, because the
protocol orders proposals by priority and then by proposer identity, and one
proposal key must name one value.

The code states that contract on ProposalKey. A versioned register keeps it
within one register instance, since QuePaxaVersionedRegister.AllocateLane
draws a new lane for every proposal, and across register instances through the
ProposerEpoch the host supplies, which is part of the identity. The lane
counter is held in memory, so a register rebuilt after a restart draws the
lanes its predecessor drew, and an identity without the epoch names the old
proposal and the new one. The restarted leader draws lane zero again, so
without the epoch it is also the identity QuePaxaLeaderSchedule.LeaderFor
answers with, and it claims the reserved priority a second time for a second
value.

RestartIdentity is the rule under test. Set to FirstProcess, the restarted
process proposes under the identity already used. Set to RestartedProcess, it
proposes under an identity of its own, which is what an epoch supplied by the
host and never used before for that replica gives it. Whether a process claims
the reserved priority is derived from its identity and is not a second knob:
QuePaxaRound.ClaimsLeadership compares the proposer with the believed leader,
and BelievedLeaders is that comparison. A restarted leader under a fresh
identity is therefore not the configured leader of the instance it restarts
into, and draws an ordinary priority.

The module extends QuePaxaConcrete rather than restating it, because the
hazard lives in the parent's operators and a copy could drift from them. Send,
Serve and Act are inherited unchanged, and with them the three rules the
hazard turns on. Aggregate keeps the incumbent on an exact key tie, as
IntervalSummaryRegister.Best does. A register's first proposal is assigned
only where its step advances, as IntervalSummaryRegister.Record does. FastPath
with IdenticalKeyFastPath decides on a quorum of one whole reserved proposal,
as QuePaxaRound.Conclude does. The restart is not a constant of the parent,
because the parent's configurations would each have to assign it and their
state would grow a variable that none of them reads. It is added here beside
the parent, which no configuration of the parent can observe.

A process and an identity are two things here. The parent identifies them, and
its request and reply records name the sender, so in this module Proposers is
the set of processes and IdentityOf gives the identity each stamps on its
proposals. Two processes rather than one reset process is what keeps a reply
to the process that died from being read by the process that replaced it, and
keeps one recorder's two replies from counting twice toward one quorum. A
process that is not running stands past the last step, where the parent's Send
and Act are disabled and Serve creates no reply for it.

The recorders keep their registers across the restart. That is the durability
QuePaxaDurable checks, so the restart of the host takes away what the proposer
held in memory and nothing else. A request already sent stays in the network
and can be served at any later point or never. A decision the first process
returned before it died stands, because its caller may have acted on it.

BestOf resolves an exact key tie between two values by a choice that is
arbitrary and fixed, where QuePaxaRound.Conclude keeps whichever answer it
read first. Under a reused identity the model therefore has a subset of the
code's behaviour, which is enough for a violation to be real. Under a fresh
identity no such tie exists, and OneValuePerIdentity checks that.

Two bounds are taken for cost. MaxStep is 6 in the configurations, because the
parent's Act decides at steps 4 and 6 alone, and step 7 only carries a
template into a round the model does not run. LastStepBeforeRestart is the
last step the first process reaches in any behaviour, whether or not it is
replaced. At 5 the first process never enters step 6, so it decides at step 4 or
not at all, and what the configurations certify leaves out a first process that
goes on through the ordinary phases as well as a restart after step 5.

Recorder symmetry is sound here. A recorder is read only through equality, set
membership and cardinality while every recorder honours the same leader, and
the tiebreak reads proposer identities alone. A configuration that makes
RecorderLeader non-uniform must not declare it. StateView is described where it
is defined. Under both reductions together the distinct-state count varies
between runs, because TLC picks the representative of a symmetry class from the
whole state before it applies the view. A class can then be counted more than
once and is never dropped.
*)
EXTENDS QuePaxaConcrete

CONSTANTS
    FirstProcess,          \* The process that runs first and may die.
    RestartedProcess,      \* The process that replaces it in the same instance.
    RestartIdentity,       \* The identity the replacement proposes under.
    LastStepBeforeRestart  \* The last step the first process reaches, replaced or not.

ASSUME {FirstProcess, RestartedProcess} \subseteq Proposers
ASSUME FirstProcess # RestartedProcess
ASSUME RestartIdentity \in {FirstProcess, RestartedProcess}
ASSUME LastStepBeforeRestart \in 4..MaxStep

VARIABLE
    restarted    \* Whether the first process has been replaced.

restartVars == <<vars, restarted>>

IdentityOf(i) == IF i = RestartedProcess THEN RestartIdentity ELSE i

\* The processes that claim the reserved priority, which are those proposing
\* under the identity the instance is configured to be led by. Configurations
\* assign this to the parent's Leaders.
BelievedLeaders == {i \in Proposers : IdentityOf(i) = ConfiguredLeader}

\* Where a process that has not started or has died stands.
NotRunning == MaxStep + 1

\* The parent's initial state, except that the replacement is not running and
\* each template carries the identity its process proposes under.
RestartInit ==
    /\ rstep = [j \in Recorders |-> 0]
    /\ rfirst = [j \in Recorders |-> NilProp]
    /\ ragg = [j \in Recorders |-> NilProp]
    /\ rprior = [j \in Recorders |-> NilProp]
    /\ rbound = [j \in Recorders |-> NoProposer]
    /\ rsched = [j \in Recorders |-> NoProposer]
    /\ pstep = [i \in Proposers |-> IF i = RestartedProcess THEN NotRunning ELSE 4]
    /\ ptmpl = [i \in Proposers |->
                    [priority |-> H, proposer |-> IdentityOf(i), value |-> Prefers[i]]]
    /\ pdec = [i \in Proposers |-> NoValue]
    /\ sent = [i \in Proposers |-> FALSE]
    /\ reqs = {}
    /\ reps = {}
    /\ restarted = FALSE

(* The first process dies and its replacement starts the round from the
   beginning with its own value. It can happen once, at any point up to
   LastStepBeforeRestart: before the first process sends, after it, or after
   it has decided. *)
Restart ==
    /\ ~restarted
    /\ restarted' = TRUE
    /\ pstep' = [pstep EXCEPT ![FirstProcess] = NotRunning, ![RestartedProcess] = 4]
    /\ sent' = [sent EXCEPT ![FirstProcess] = FALSE]
    /\ reps' = {r \in reps : r.prop # FirstProcess}
    /\ UNCHANGED <<rstep, rfirst, ragg, rprior, rbound, rsched, ptmpl, pdec, reqs>>

RestartNext ==
    \* The bound on the first process holds in every step and not only in the ones
    \* before a restart.
    \/ /\ Next
       /\ pstep'[FirstProcess] =< LastStepBeforeRestart \/ pstep'[FirstProcess] = NotRunning
       /\ UNCHANGED restarted
    \/ Restart

RestartSpec == RestartInit /\ [][RestartNext]_restartVars

RestartTypeOK == TypeOK /\ restarted \in BOOLEAN

\* A process that will take no further step: it has decided, it has died, it
\* has run out of steps, or it is the replacement and has not started.
Finished(i) == pdec[i] # NoValue \/ pstep[i] > MaxStep

\* A request that can no longer change anything. Its recorder has passed its
\* step and its sender will not read a reply to it, and both stay true, because
\* a recorder's step and a process's step only increase.
Spent(q) ==
    /\ q.step < rstep[q.rec]
    /\ Finished(q.prop) \/ pstep[q.prop] # q.step

(* The state with what no later step can read removed: spent requests, replies
   to a finished process, and the position of a finished process. Two states
   that agree on it have the same continuations up to serving spent requests,
   and agree on every variable Agreement and Validity read, so exploring one of
   them is exhaustive for both. The template of a replacement that has not
   started is kept, because it is what the replacement starts from. *)
StateView ==
    <<rstep, rfirst, ragg, rprior, rbound, rsched, pdec, restarted,
      [i \in Proposers |-> IF Finished(i) THEN NotRunning ELSE pstep[i]],
      [i \in Proposers |->
          IF Finished(i) /\ (i = RestartedProcess => restarted) THEN NilProp ELSE ptmpl[i]],
      [i \in Proposers |-> sent[i] /\ ~Finished(i)],
      {q \in reqs : ~Spent(q)},
      {r \in reps : ~Finished(r.prop)}>>

RecorderSymmetry == Permutations(Recorders)

(* Every running process that has sent still has a majority to hear from,
   counting the recorders that hold its request and those that have answered.
   Deadlock freedom is stated this way because the view merges a state holding
   only spent requests, which has a successor, with the state after they are
   served, which is the one a deadlock would be found in. *)
EveryStepCanFinish ==
    \A i \in Proposers :
        (sent[i] /\ ~Finished(i)) =>
            Majority({q.rec : q \in {x \in reqs : x.prop = i /\ x.step = pstep[i]}}
                     \union {r.rec : r \in Answers(i)})

\* The uniqueness contract on ProposalKey, in the form that covers every
\* priority a proposal is drawn under: an identity names one value. A register
\* takes in only what a request carried, so the requests are enough to check.
OneValuePerIdentity ==
    \A q \in reqs : \A i \in Proposers :
        IdentityOf(i) = q.proposal.proposer => q.proposal.value = Prefers[i]

\* A proposal the first process introduced, standing in a recorder's register.
FirstValueRecorded ==
    \E j \in Recorders :
        Prefers[FirstProcess] \in {rfirst[j].value, ragg[j].value, rprior[j].value}

(* The reachability witness, checked as a deliberate red. Agreement also holds
   of a model whose restart never happens, or whose replacement never gets a
   value through, and a replacement deciding in an instance its predecessor
   never reached would say nothing about two proposals of one replica. This
   breaks only where the replacement's value is decided while a recorder still
   holds the value proposed before the restart. *)
SecondValueNeverDecidedBesideTheFirst ==
    ~(FirstValueRecorded /\ \E i \in Proposers : pdec[i] = Prefers[RestartedProcess])

=============================================================================