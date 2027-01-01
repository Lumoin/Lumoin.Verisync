----------------------- MODULE QuePaxaMembershipRestart -----------------------
(*
Membership across a crash. QuePaxaMembership moves what a host holds forward and
never back, so a learn held only in memory and lost with the process cannot be
written there. This module adds the disk, the crash and the restore, and asks two
things: what a host must have written before it answers that it learned a
membership, and which stored record a restarted host may take up.

The module extends QuePaxaMembership and leaves its actions as they are. Decide
and Learn are the parent's, with what they do to the disk and to a host's debt
conjoined. Decommission is restated because its gate reads what hosts answered
rather than what they hold, which is all an operator or a publisher can read. A
host is one holder here as it is in the parent, so the record a writer decides is
handed to its own host in the same step, in memory.

A host learns in memory. The record becomes durable with a write, and five things
make one: a record request it answers, a checkpoint, a catch-up read, a learn under
LearnDurability.Durable, and a learn that may have moved the membership. The last is
the rule under test, and it is QuePaxaVersionedNode's. The step Write is any
of the five.

A learn owes a write where the record's membership differs from the one the host
runs under, or where the record is not the direct successor of the one it holds.
Dissemination and catch-up both let a host skip versions, and a skip can hide a
change of membership and its reversal: the host compares the change back with the
membership it never left and finds them equal, although the record installed that
membership. A learn of the direct successor under an unchanged membership is
answered from memory.

LearnGate says how much of that is in force. Debt is the rule, and no learn is
answered while a write is owed. MembershipOnly compares the memberships and does
not look at the skip. ThisLearn asks only whether the learn being answered owes a
write, so a learn repeated after a failed one is answered without it. None answers
every learn from memory.

The write itself can fail, which leaves the record in memory and ends the runner's
loop. A fresh runner over the same host goes on from there, so the debt is a
variable of the host and has three values: nothing is owed, the learn in progress
owes a write, and an earlier learn does.

GateReads is where the decommission gate takes its answers from. Learns reads the
completion of a learn. Probes reads a readiness report, which a host answers
through QuePaxaVersionedRunner.ReadCommittedAsync and therefore after making its
state durable. Answers are remembered across a crash, because the one who was told
does not forget: docs/quepaxa.md rests the gate on a host not unlearning a
version.


RestoreBindsCluster is the chain check of QuePaxaVersionedNode.FromState: a host
refuses a stored record of a chain other than its genesis's. StoresCanBeMisattached
puts the operator's error in the alphabet, a host coming back over the store of
another one. The code compares the stored host identity as well, and this module
does not, because an identity can repeat on two chains and a genesis can be edited
under a store that keeps its identity. What the chain check covers alone is what is
modelled. A refused restore is a disabled crash.

Two abstractions bound what the module says. A decision's recorders have written
what they held when they answered, because a reply waits for its write.
WrittenByRound is that write, and NothingWrittenByRound is a recorder that answers
before it, which a configuration substitutes. That a recorder recorded the proposal
at all is read from the parent's counted. A later round over a quorum of the
deciding configuration can therefore decide the same record again as long as one of
the hosts counted is in it and can serve that version after a crash, which is what
LatestDecisionRecoverable counts as a way back. That the later round happens is not
modelled.
*)
EXTENDS QuePaxaMembership

CONSTANTS
    LearnGate,              \* When a learn is answered: Debt, MembershipOnly, ThisLearn or None.
    GateReads,              \* What the decommission gate reads: Learns or Probes.

    RestoreBindsCluster,    \* Rule: a restore refuses a record of another chain.
    StoresCanBeMisattached  \* Whether a host can come back over another host's store.

ASSUME LearnGate \in {"Debt", "MembershipOnly", "ThisLearn", "None"}
ASSUME GateReads \in {"Learns", "Probes"}

ASSUME RestoreBindsCluster \in BOOLEAN
ASSUME StoresCanBeMisattached \in BOOLEAN

VARIABLES
    disk,  \* disk[h], the record a crash brings host h back at, or NoRecord.
    owes,  \* owes[h], whether a learn of this host still owes a write.
    told,  \* Ghost state: told[h], the record host h last answered that it holds, or NoRecord.
    hid    \* Ghost state: hid[h], whether the last learn of host h skipped a change and its reversal.

restartVars == <<vars, disk, owes, told, hid>>

Debts == {"nothing", "this learn", "an earlier learn"}

RestartInit ==
    /\ Init
    /\ disk = [h \in Hosts |-> NoRecord]
    /\ owes = [h \in Hosts |-> "nothing"]
    /\ told = [h \in Hosts |-> NoRecord]
    /\ hid = [h \in Hosts |-> FALSE]

\* Whether a record moves this host's membership, as far as the two can be compared.
MovesMembership(h, r) == r.config # ActiveConfigOf(h)

\* Whether a record is not the direct successor of the one this host holds.
SkipsVersions(h, r) == r.version # LiveVersionOf(h)

\* Whether learning a record owes a write.
LearnOwesWrite(h, r) ==
    MovesMembership(h, r) \/ (LearnGate # "MembershipOnly" /\ SkipsVersions(h, r))

\* Whether a record leaves this host's membership as it was, while a version
\* between the two installed another one.
HidesAChange(h, r) ==
    /\ ~MovesMembership(h, r)
    /\ \E k \in LiveVersionOf(h)..(r.version - 1) :
           \E e \in decisions[k] : e.config # ActiveConfigOf(h)

\* The disks after a round that counted the hosts of Q.
WrittenByRound(Q) == [h \in Hosts |-> IF h \in Q THEN held[h] ELSE disk[h]]

\* The disks after a round whose recorders answered before their write, which a
\* negative configuration substitutes for WrittenByRound.
NothingWrittenByRound(Q) == disk

(* A version settles. Every recorder counted wrote its state before it answered,
   which discharges whatever it owed. The writer's host takes the decided record
   up as a learn, after any answer it gave in the round. It serves the instance it
   decides, so the record is its direct successor. *)
RestartDecide(k, w, nc, Q) ==
    /\ Decide(k, w, nc, Q)
    /\ disk' = WrittenByRound(Q)
    /\ owes' = [h \in Hosts |->
                    IF h = w /\ nc # ActiveConfigOf(w)
                    THEN "this learn"
                    ELSE IF h \in Q THEN "nothing" ELSE owes[h]]
    /\ hid' = [hid EXCEPT ![w] = FALSE]
    /\ UNCHANGED told

(* A host learns in memory. Its loop finishes one learn before it takes the
   next. *)
RestartLearn(h, g) ==
    /\ owes[h] # "this learn"
    /\ Learn(h, g)
    /\ owes' = [owes EXCEPT ![h] = IF LearnOwesWrite(h, held[g]) THEN "this learn" ELSE @]
    /\ hid' = [hid EXCEPT ![h] = HidesAChange(h, held[g])]
    /\ UNCHANGED <<disk, told>>

(* A write lands, whatever asked for it. *)
Write(h) ==
    /\ alive[h]
    /\ disk[h] # held[h] \/ owes[h] # "nothing"
    /\ disk' = [disk EXCEPT ![h] = held[h]]
    /\ owes' = [owes EXCEPT ![h] = "nothing"]
    /\ UNCHANGED <<vars, told, hid>>

(* The write the learn in progress owes fails. The runner's loop ends, the learn is
   not answered, and the debt stays with the host. RunnerLoopEnd has the order in
   which a loop ends. *)
FailWrite(h) ==
    /\ alive[h]
    /\ owes[h] = "this learn"
    /\ owes' = [owes EXCEPT ![h] = "an earlier learn"]
    /\ UNCHANGED <<vars, disk, told, hid>>

LearnMayBeAnswered(h) ==
    CASE LearnGate \in {"Debt", "MembershipOnly"} -> owes[h] = "nothing"
      [] LearnGate = "ThisLearn" -> owes[h] # "this learn"
      [] LearnGate = "None" -> TRUE

(* A learn completes and tells its caller that the host holds the record. A learn
   repeated for a record already held completes here too. *)
AnswerLearn(h) ==
    /\ GateReads = "Learns"
    /\ alive[h]
    /\ held[h] # NoRecord
    /\ told[h] # held[h]
    /\ LearnMayBeAnswered(h)
    /\ told' = [told EXCEPT ![h] = held[h]]
    /\ UNCHANGED <<vars, disk, owes, hid>>

(* A host answers a readiness probe, which it does after writing what it holds. *)
AnswerProbe(h) ==
    /\ GateReads = "Probes"
    /\ alive[h]
    /\ held[h] # NoRecord
    /\ told[h] # held[h]
    /\ told' = [told EXCEPT ![h] = held[h]]
    /\ disk' = [disk EXCEPT ![h] = held[h]]
    /\ owes' = [owes EXCEPT ![h] = "nothing"]
    /\ UNCHANGED <<vars, hid>>

\* The chain a host was provisioned into.
GenesisCluster(h) == Cluster[Genesis[h]]

\* Whether a restore accepts this stored record on this host.
RestoreAccepts(h, r) ==
    IF RestoreBindsCluster /\ r # NoRecord
    THEN Cluster[r.config] = GenesisCluster(h)
    ELSE TRUE

\* The stores a host can come back over, by whose they were.
StoresFor(h) == IF StoresCanBeMisattached THEN Hosts ELSE {h}

(* A host loses its memory and comes back at the record in its store. *)
Crash(h, g) ==
    /\ alive[h]
    /\ g \in StoresFor(h)
    /\ RestoreAccepts(h, disk[g])
    /\ <<held[h], disk[h], owes[h]>> # <<disk[g], disk[g], "nothing">>
    /\ held' = [held EXCEPT ![h] = disk[g]]
    /\ disk' = [disk EXCEPT ![h] = disk[g]]
    /\ owes' = [owes EXCEPT ![h] = "nothing"]
    /\ hid' = [hid EXCEPT ![h] = FALSE]
    /\ UNCHANGED <<alive, decisions, counted, told>>

(* The parent's gate over answers: a quorum of the configuration the newest
   record installs has answered that it holds the record, not counting the host to
   be retired. *)
AnsweredDecommissionSafe(h) ==
    IF HighestDecided = 0
    THEN TRUE
    ELSE \E r \in decisions[HighestDecided] :
        Cardinality({g \in Members[r.config] : g # h /\ alive[g] /\ told[g] = r})
            >= Quorum(r.config)

RestartDecommission(h) ==
    /\ alive[h]
    /\ (DecommissionGated => AnsweredDecommissionSafe(h))
    /\ alive' = [alive EXCEPT ![h] = FALSE]
    /\ UNCHANGED <<held, decisions, counted, disk, owes, told, hid>>

RestartNext ==
    \/ \E k \in Versions, w \in Hosts, nc \in Configs, Q \in SUBSET Hosts : RestartDecide(k, w, nc, Q)
    \/ \E h, g \in Hosts : RestartLearn(h, g)
    \/ \E h \in Hosts : Write(h)
    \/ \E h \in Hosts : FailWrite(h)
    \/ \E h \in Hosts : AnswerLearn(h)
    \/ \E h \in Hosts : AnswerProbe(h)
    \/ \E h, g \in Hosts : Crash(h, g)
    \/ \E h \in Hosts : RestartDecommission(h)

RestartSpec == RestartInit /\ [][RestartNext]_restartVars

RestartTypeOK ==
    /\ TypeOK
    /\ disk \in [Hosts -> Records \union {NoRecord}]
    /\ owes \in [Hosts -> Debts]
    /\ told \in [Hosts -> Records \union {NoRecord}]
    /\ hid \in [Hosts -> BOOLEAN]

\* The version a held or stored record settles, with zero for none.
VersionOf(r) == IF r = NoRecord THEN 0 ELSE r.version

(* A host that answered a learn never comes back under another membership than the
   one it answered for. It may stand at an earlier record, because a learn that
   succeeds the held record under an unchanged membership may be answered from
   memory, and the host then runs under the same configuration. *)
AnsweredMembershipIsKept ==
    \A h \in Hosts :
        VersionOf(held[h]) < VersionOf(told[h]) => ActiveConfigOf(h) = told[h].config

\* Whether the configuration that took this decision can be asked again: a quorum
\* of it still runs, and one of the running hosts was counted in the decision and
\* has the version before it on its disk, so that no crash puts the host back below
\* the instance it recorded the decided record in.
DecidersStillRun(e) ==
    /\ Cardinality({h \in Members[e.config] : alive[h]}) >= Quorum(e.config)
    /\ \E h \in e.quorum \intersect Members[e.config] :
           alive[h] /\ VersionOf(disk[h]) >= e.record.version - 1

(* The newest decision can still be continued from. Either a running host holds
   its record, or the configuration that decided it can be asked again. The second
   way is why a lost learn is harmless until the deciding hosts are retired. *)
LatestDecisionRecoverable ==
    IF HighestDecided = 0
    THEN TRUE
    ELSE \/ \E h \in Hosts : alive[h] /\ held[h] \in decisions[HighestDecided]
         \/ \E e \in counted[HighestDecided] : DecidersStillRun(e)

\* A host serves the chain it was provisioned into.
HostsStayInTheirChain == \A h \in Hosts : ClusterOf(h) = GenesisCluster(h)

(* Three reachability witnesses, checked as deliberate reds. The first says that no
   crash takes back a record its host has answered for, which the shipped rule
   allows for a direct successor under an unchanged membership. The second says that
   the deciding configuration always keeps a quorum running, so the red shows a
   newest decision that rests on the hosts that answered for it. The third says that
   no host answers for a record it learned over a change of membership and its
   reversal. *)
AnsweredRecordIsNeverLost == \A h \in Hosts : VersionOf(held[h]) >= VersionOf(told[h])

DecidersNeverRetire ==
    IF HighestDecided = 0
    THEN TRUE
    ELSE \E e \in counted[HighestDecided] : DecidersStillRun(e)

NoAnswerHidesAChange == \A h \in Hosts : ~(hid[h] /\ told[h] = held[h])

\* The smallest pair of memberships with nothing in common. Two hosts found the
\* chain and a third takes it over, so either side can be retired whole.
HandoverMembers == [c \in Configs |-> IF c = 1 THEN {1, 2} ELSE {3}]

\* Host 3 founds a chain of its own.
ForeignGenesis == [h \in Hosts |-> IF h = 3 THEN 2 ELSE 1]

=============================================================================
