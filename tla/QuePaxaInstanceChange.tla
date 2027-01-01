------------------------- MODULE QuePaxaInstanceChange -------------------------
(*
The durability of one versioned recorder host across a change of instance. A host
that learns a committed record leaves the instance it was serving and starts the
one after it with an unwritten register, as QuePaxaVersionedNode.Learn does. The
question is what has to be on stable storage before the host answers for the new
instance, and what a crash on either side of that write brings back.

QuePaxaDurable asks the same of one instance and is extended here rather than
restated. Serve and Observe are the parent's own actions, so is the durable tuple,
and the parent's constants are set to its shipped rules in every configuration.
Its Persist and Crash are restated because they now carry the instance beside
the register. The parent's served holds the answers of the instance the host is
serving, so the parent's two stability invariants say here that a host never takes
back an answer for the instance it stands at, whichever instance that is.

The parent's StepZeroDurableStateWasNeverServed does not carry over as it stands.
A learn leaves an unwritten register, and the write that follows it takes the
durable step back to zero after the host has answered for an earlier instance.
UnwrittenDurableInstanceWasNeverServed is the premise in the form a versioned host
needs: an unwritten register on the disk has answered nothing for the instance
stored beside it.

Three rules are constants. RepliesAfterInstanceWrite has a reply for an instance
wait for the write that records the change to it, which is the gate
QuePaxaVersionedRunner runs before it completes a record request. It reads the
instance as well as the register, because QuePaxaVersionedNode compares both
generations and neither alone. WritesInstanceWithRegister puts the committed
record and the register in one write, which PersistVersionedNodeDelegate asks of
the store. Withdrawn, the two land separately and in either order.
RestoreRefusesForeignRegister is the check QuePaxaVersionedNode.FromState makes on
a register's own proposals, which carry the version they were recorded at: a
register that holds a proposal of another instance refuses to start. A refused
restore is a disabled crash, as QuePaxaTornWrite explains.

When a learn itself is answered is outside this module. In the code a learn owes a
write where it moves the membership or skips a version. The host keeps that debt
through a failed write, and no learn is answered while it stands. A learn under
LearnDurability.Durable is written before it is answered whatever it changed. Any
other learn is answered from memory. QuePaxaMembershipRestart is about the debt, and
membership is not in this module.

A learn can arrive at any time and can skip versions. A crash returns the host to
the instance its disk names, and the record it had learned can then be learned
again. Requests are the parent's: any proposal at any step in any order.

The answers of an instance are dropped once a later instance is durable. The disk
never returns to an earlier instance, so no later step serves the dropped one and
every invariant holds of it for good. That is a reduction of the state space and
loses no violation.
*)
EXTENDS QuePaxaDurable

CONSTANTS
    MaxVersion,                    \* The last instance the host can serve.
    RepliesAfterInstanceWrite,     \* Durability: a reply waits for the write that records its instance.
    WritesInstanceWithRegister,    \* Durability: the instance and the register are one write.
    RestoreRefusesForeignRegister  \* Durability: a restore refuses a register holding another instance's proposals.

ASSUME MaxVersion \in Nat /\ MaxVersion > 0
ASSUME RepliesAfterInstanceWrite \in BOOLEAN
ASSUME WritesInstanceWithRegister \in BOOLEAN
ASSUME RestoreRefusesForeignRegister \in BOOLEAN

Versions == 1..MaxVersion

VARIABLES
    version,   \* The instance the host serves, which is the one after its committed record.
    dversion,  \* The instance a crash brings back.
    owner,     \* The instance the register's proposals were recorded for.
    downer,    \* The instance the durable register's proposals were recorded for.
    answered   \* Ghost state: for each instance, the summary answered for each step.

instanceVars == <<version, dversion, owner, downer, answered>>

changeVars == <<vars, instanceVars>>

NothingAnswered == [s \in Steps |-> NoAnswer]

ChangeInit ==
    /\ Init
    /\ version = 1
    /\ dversion = 1
    /\ owner = 1
    /\ downer = 1
    /\ answered = [v \in Versions |-> NothingAnswered]

ChangeServe(s, p) ==
    /\ Serve(s, p)
    /\ UNCHANGED instanceVars

(* The host learns the record of an instance at or after the one it serves and
   moves to the instance after that record with a register nobody has written.
   Nothing is written to the disk by it. *)
LearnInstance(v) ==
    /\ v > version
    /\ version' = v
    /\ owner' = v
    /\ step' = StepZero
    /\ first' = Nil
    /\ agg' = Nil
    /\ prior' = Nil
    /\ served' = answered[v]
    /\ UNCHANGED <<dstep, dfirst, dagg, dprior, dversion, downer, answered>>

\* The answers kept once the disk names instance v.
AnswersFrom(v) == [w \in Versions |-> IF w < v THEN NothingAnswered ELSE answered[w]]

\* Whether the disk holds everything the host does.
HostIsDurable == IsDurable /\ dversion = version /\ downer = owner

WriteRegister ==
    /\ dstep' = step
    /\ dfirst' = first
    /\ dagg' = agg
    /\ dprior' = prior
    /\ downer' = owner

(* The host writes the instance and the register as one snapshot. *)
PersistHost ==
    /\ WritesInstanceWithRegister
    /\ ~HostIsDurable
    /\ WriteRegister
    /\ dversion' = version
    /\ answered' = AnswersFrom(version)
    /\ UNCHANGED <<step, first, agg, prior, served, version, owner>>

(* The two halves of a write that is not one write. *)
PersistInstanceAlone ==
    /\ ~WritesInstanceWithRegister
    /\ dversion # version
    /\ dversion' = version
    /\ answered' = AnswersFrom(version)
    /\ UNCHANGED <<vars, version, owner, downer>>

PersistRegisterAlone ==
    /\ ~WritesInstanceWithRegister
    /\ ~(IsDurable /\ downer = owner)
    /\ WriteRegister
    /\ UNCHANGED <<step, first, agg, prior, served, version, dversion, owner, answered>>

(* The host answers. Within one instance the parent's gate decides, and it is in
   force in every configuration. Across a change the instance's own gate does. *)
AnswerRequest ==
    /\ IF dversion = version /\ downer = owner THEN TRUE ELSE ~RepliesAfterInstanceWrite
    /\ IF dversion = version /\ downer = owner
       THEN Observe
       ELSE /\ first # Nil
            /\ served' = [served EXCEPT ![step] = [first |-> first, prior |-> prior]]
            /\ UNCHANGED <<step, first, agg, prior, dstep, dfirst, dagg, dprior>>
    /\ answered' = [answered EXCEPT ![version] = served']
    /\ UNCHANGED <<version, dversion, owner, downer>>

(* The host loses its memory and comes back at the instance and the register on
   its disk. A register at step zero is rebuilt unwritten and names no instance,
   so it belongs to whichever one is stored beside it. *)
CrashHost ==
    LET restored == IF dstep = StepZero
                    THEN <<StepZero, Nil, Nil, Nil>>
                    ELSE <<dstep, dfirst, dagg, dprior>>
        restoredOwner == IF dstep = StepZero THEN dversion ELSE downer
    IN  /\ RestoreRefusesForeignRegister => restoredOwner = dversion
        /\ <<restored, dversion, restoredOwner>> # <<<<step, first, agg, prior>>, version, owner>>
        /\ step' = restored[1]
        /\ first' = restored[2]
        /\ agg' = restored[3]
        /\ prior' = restored[4]
        /\ version' = dversion
        /\ owner' = restoredOwner
        /\ served' = answered[dversion]
        /\ UNCHANGED <<dstep, dfirst, dagg, dprior, dversion, downer, answered>>

ChangeNext ==
    \/ \E s \in Steps, p \in Proposals : ChangeServe(s, p)
    \/ \E v \in Versions : LearnInstance(v)
    \/ PersistHost
    \/ PersistInstanceAlone
    \/ PersistRegisterAlone
    \/ AnswerRequest
    \/ CrashHost

ChangeSpec == ChangeInit /\ [][ChangeNext]_changeVars

ChangeTypeOK ==
    /\ TypeOK
    /\ version \in Versions
    /\ dversion \in Versions
    /\ owner \in Versions
    /\ downer \in Versions
    /\ answered \in [Versions -> [Steps -> Answers \union {NoAnswer}]]
    /\ served = answered[version]
    /\ dversion =< version

\* A host that has answered for an instance never stands at an earlier one. An
\* answer for an instance says that the version before it is decided, and a host
\* back at the earlier instance would record for a version it had left.
NoReturnBeforeAnAnsweredInstance ==
    \A v \in Versions : answered[v] # NothingAnswered => version >= v

\* The register a host serves from holds only proposals of the instance it is
\* serving.
RegisterBelongsToItsInstance == step # StepZero => owner = version

\* The step-zero premise of a versioned host. An unwritten register on the disk
\* has answered nothing for the instance stored beside it, so rebuilding it takes
\* nothing back.
UnwrittenDurableInstanceWasNeverServed ==
    dstep = StepZero => answered[dversion] = NothingAnswered

(* The reachability witness, checked as a deliberate red. The change only matters
   where the host has answered for the instance on its disk and has already
   recorded something for the next one in memory, because that is where a crash
   between the two loses the later one and keeps the earlier. *)
NoChangeIsPendingOverAnAnswer ==
    ~(/\ dversion < version
      /\ answered[dversion] # NothingAnswered
      /\ step # StepZero)

=============================================================================
