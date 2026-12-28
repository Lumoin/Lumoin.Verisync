--------------------------- MODULE QuePaxaRegisters ---------------------------
(*
Several registers of one replica proposing in one consensus instance, one after
another or at the same time. QuePaxaRestart has one restart, and the process it
replaces is dead before the replacement proposes. QuePaxaVersionedRegister makes
the wider claim: the epoch makes two registers of one replica distinct proposers
whether one replaced the other after a restart or both run at once.

Registers is the set of processes that run a register of that replica, and the
other proposers are other replicas. FirstRegister runs from the start and leads
the instance. A further register can start at any time as long as MaxRestarts
allows another one and fewer than MaxLive of them are live, and a live register can
stop to make room for one. The order in which the later ones start is free, because an epoch
carries no order that anything reads for recency.

FreshEpochs is the rule under test. In force, every register proposes under an
identity of its own. Withdrawn, they all propose under the first one's, which is
what a register without an epoch, or with a repeated one, does: each counts its
lanes from zero in its own memory. Whether a register claims the reserved priority
follows from its identity, as in QuePaxaRestart, and is not a second difference.

A process and an identity are two things here for the reason QuePaxaRestart gives:
a reply belongs to the process that asked. The module extends QuePaxaConcrete, so
Send, Serve and Act are the protocol's own. A process that is not running stands
past the last step.

A stopped register differs from a slow one only in what it lets another do, which
is to start where MaxLive binds. A register that dies where nothing waits for its
place is therefore one that takes no further step, which every configuration
explores, and Stop is confined to the states where a place is wanted. What the module adds to QuePaxaConcrete is
therefore the shared identity and more proposers than its configurations have, and
a register under a fresh identity is a proposer like any other.

RivalsLastStep is a bound and not a rule. A proposer of another replica takes no
step past it. Below MaxStep the rivals fall silent there with their requests still
in the network, which leaves their proposals in the round and removes the runs in
which they go on.

MaxStep is 6 in the configurations and recorder symmetry is declared, both on the
reasoning QuePaxaRestart gives. LiveView is that module's view with the registers
that have started in place of its one restart. A register that has decided or has
run out of steps sends nothing more, so it does not count as live.
*)
EXTENDS QuePaxaConcrete

CONSTANTS
    Registers,      \* The processes that run a register of the one replica.
    FirstRegister,  \* The one that runs from the start.
    MaxRestarts,    \* How many further registers can start.
    MaxLive,        \* How many of them can be live at once.
    RivalsLastStep, \* The last step a proposer of another replica acts in.
    FreshEpochs     \* Rule: every register proposes under an identity of its own.

ASSUME Registers \subseteq Proposers
ASSUME FirstRegister \in Registers
ASSUME MaxRestarts \in Nat /\ MaxLive \in Nat
ASSUME MaxLive > 0
ASSUME RivalsLastStep \in 4..MaxStep
ASSUME FreshEpochs \in BOOLEAN

VARIABLE
    started  \* The registers of the replica that have started.

registerVars == <<vars, started>>

IdentityOf(i) == IF i \in Registers /\ ~FreshEpochs THEN FirstRegister ELSE i

\* The processes that claim the reserved priority. Configurations assign this to
\* the parent's Leaders.
BelievedLeaders == {i \in Proposers : IdentityOf(i) = ConfiguredLeader}

\* Where a process that has not started or has stopped stands.
NotRunning == MaxStep + 1

RegistersInit ==
    /\ rstep = [j \in Recorders |-> 0]
    /\ rfirst = [j \in Recorders |-> NilProp]
    /\ ragg = [j \in Recorders |-> NilProp]
    /\ rprior = [j \in Recorders |-> NilProp]
    /\ rbound = [j \in Recorders |-> NoProposer]
    /\ rsched = [j \in Recorders |-> NoProposer]
    /\ pstep = [i \in Proposers |->
                    IF i \in Registers \ {FirstRegister} THEN NotRunning ELSE 4]
    /\ ptmpl = [i \in Proposers |->
                    [priority |-> H, proposer |-> IdentityOf(i), value |-> Prefers[i]]]
    /\ pdec = [i \in Proposers |-> NoValue]
    /\ sent = [i \in Proposers |-> FALSE]
    /\ reqs = {}
    /\ reps = {}
    /\ started = {FirstRegister}

\* A process that takes no further step: it has decided, it has stopped, it has
\* run out of steps, or it has not started.
Finished(i) == pdec[i] # NoValue \/ pstep[i] > MaxStep

Live == {i \in started : ~Finished(i)}

(* Another register of the replica starts and proposes its own value. *)
Start(i) ==
    /\ i \in Registers \ started
    /\ Cardinality(started) =< MaxRestarts
    /\ Cardinality(Live) < MaxLive
    /\ started' = started \union {i}
    /\ pstep' = [pstep EXCEPT ![i] = 4]
    /\ UNCHANGED <<rstep, rfirst, ragg, rprior, rbound, rsched, ptmpl, pdec, sent, reqs, reps>>

(* A live register stops, where another one can start only in its place. Its
   requests stay in the network. *)
Stop(i) ==
    /\ i \in Live
    /\ Cardinality(started) =< MaxRestarts
    /\ Cardinality(Live) = MaxLive
    /\ pstep' = [pstep EXCEPT ![i] = NotRunning]
    /\ sent' = [sent EXCEPT ![i] = FALSE]
    /\ reps' = {r \in reps : r.prop # i}
    /\ UNCHANGED <<rstep, rfirst, ragg, rprior, rbound, rsched, ptmpl, pdec, reqs, started>>

(* A rival at its last step falls silent. *)
FallSilent(i) ==
    /\ i \in Proposers \ Registers
    /\ RivalsLastStep < MaxStep
    /\ pstep[i] = RivalsLastStep
    /\ pdec[i] = NoValue
    /\ sent[i]
    /\ pstep' = [pstep EXCEPT ![i] = NotRunning]
    /\ sent' = [sent EXCEPT ![i] = FALSE]
    /\ reps' = {r \in reps : r.prop # i}
    /\ UNCHANGED <<rstep, rfirst, ragg, rprior, rbound, rsched, ptmpl, pdec, reqs, started>>

RivalsAreBounded ==
    \A i \in Proposers \ Registers : pstep'[i] =< RivalsLastStep \/ pstep'[i] > MaxStep

RegistersNext ==
    \/ Next /\ RivalsAreBounded /\ UNCHANGED started
    \/ \E i \in Proposers : FallSilent(i)
    \/ \E i \in Registers : Start(i)
    \/ \E i \in Registers : Stop(i)

RegistersSpec == RegistersInit /\ [][RegistersNext]_registerVars

RegistersTypeOK == TypeOK /\ started \subseteq Registers /\ FirstRegister \in started

\* A request that can no longer change anything, on QuePaxaRestart's reasoning.
Spent(q) ==
    /\ q.step < rstep[q.rec]
    /\ Finished(q.prop) \/ pstep[q.prop] # q.step

(* The state with what no later step can read removed, on QuePaxaRestart's
   reasoning. The template of a register that has not started is what the initial
   state gave it, so which registers have started says everything about it. *)
LiveView ==
    <<rstep, rfirst, ragg, rprior, rbound, rsched, pdec, started,
      [i \in Proposers |-> IF Finished(i) THEN NotRunning ELSE pstep[i]],
      [i \in Proposers |-> IF Finished(i) THEN NilProp ELSE ptmpl[i]],
      [i \in Proposers |-> sent[i] /\ ~Finished(i)],
      {q \in reqs : ~Spent(q)},
      {r \in reps : ~Finished(r.prop)}>>

RecorderSymmetry == Permutations(Recorders)

\* Every running process that has sent still has a majority to hear from, which
\* is deadlock freedom in the form a view leaves checkable.
EveryStepCanFinish ==
    \A i \in Proposers :
        (sent[i] /\ ~Finished(i)) =>
            Majority({q.rec : q \in {x \in reqs : x.prop = i /\ x.step = pstep[i]}}
                     \union {r.rec : r \in Answers(i)})

\* The uniqueness contract on ProposalKey: an identity names one value.
OneValuePerIdentity ==
    \A q \in reqs : \A i \in Proposers :
        IdentityOf(i) = q.proposal.proposer => q.proposal.value = Prefers[i]

(* The reachability witness, checked as a deliberate red. Agreement would hold of
   a model in which the later registers never got anywhere. This breaks where a
   later register's value is decided while the first register is still live and has
   a proposal of its own at a recorder. *)
LaterRegisterNeverWinsBesideTheFirst ==
    ~(/\ FirstRegister \in Live
      /\ \E j \in Recorders : Prefers[FirstRegister] \in {rfirst[j].value, ragg[j].value}
      /\ \E i \in Registers \ {FirstRegister} : pdec[i] = Prefers[i])

=============================================================================
