---------------------------- MODULE RunnerLoopEnd ----------------------------
(*
The end of a runner's loop. QuePaxaVersionedRunner and RaftRunner drive one node
each, and a node is driven by one running loop at a time. The rule under test is
the order in which a loop that ends lets go of the node and says that it has ended,
because whoever learns of the end may put a fresh runner over the same node at
once.

One node and several runners over it. A run starts with the claim on the node,
which is one atomic exchange, and a claim on an owned node is refused. The claim is
one flag in the code and records nobody: a release clears it whoever holds it.
holder names the runner whose claim stands, which is ghost knowledge, and every
release clears it as the code's does.

An end is EndOrder, a sequence over four kinds of step, and ShippedOrder is the
sequence EndRun takes in both runners. It releases the claim, publishes the status,
tells the host and completes the calls still open, and then the task of RunAsync
completes. Each step is a step of the model, so another runner can act between any
two. The host is told through a delegate, which the model enters and leaves in
separate steps, because the host may start a fresh runner from inside it. A runner
can also be started from elsewhere at any time.

A run can fail before its loop does. A refused runner and one started with a
delegate missing end as faulted by the same steps. Neither holds the claim, so
neither releases it.

The calls of a runner are one here, which its loop answers or its end completes. A
queue that has drained leaves no call open, so a loop ends as completed only where
its call is answered.

Three rules beside the order are constants. RefusedRunnerReleasesNothing leaves the
owner's claim alone when another runner is refused. TellsARefusedRunnersHost has the
refused runner's host told as any other. CompletesAfterAHostFailure has the calls
completed although the delegate threw.

HostWaitsForTheCall is a rule for the host rather than for the runner, and it is
FALSE where the host keeps to it. The remarks of ObserveLoopEndDelegate say that
waiting inside the delegate for a call the end leaves open never ends, because the
call is completed only after the delegate is left. With the constant TRUE the
delegate is left only once the call is no longer open.

Spec says what may happen and not that anything does. FairSpec adds weak fairness
of the whole next-state relation: while some step is possible, some step is taken.
Every step moves one runner forward, so that is enough for each run to return. It
takes for granted that a loop ends and that a host leaves its delegate when it can,
which is not the runners' to bring about.

Four things are outside the module. A second RunAsync on one runner is refused
before it touches the claim, the status or a call. A run started without the very
delegate that is told of the end has nobody to tell, and completes its calls
without. What the loop does with its items, and what the node owes when a write
failed, is RaftElection's subject and QuePaxaMembershipRestart's. And the fault a
completed call carries is the unit suite's.
*)
EXTENDS Naturals, Sequences, FiniteSets

CONSTANTS
    Runners,                       \* The runners a host may build over the one node.
    EndOrder,                      \* The steps of an end, in the order they are taken.
    RefusedRunnerReleasesNothing,  \* Rule: a runner refused its node leaves the owner's claim alone.
    TellsARefusedRunnersHost,      \* Rule: a runner refused its node tells its host as any other.
    CompletesAfterAHostFailure,    \* Rule: a delegate that throws does not stop the end.
    HostWaitsForTheCall,           \* Whether the host waits inside the delegate for the call its runner has open.
    NoRunner                       \* The sentinel for a node nobody owns and a start nobody caused.

\* The order of EndRun.
ShippedOrder == <<"release", "publish", "tell", "complete">>

\* The orders of the negative models. Each moves one step or repeats one.
ReleasesLastOrder == <<"publish", "tell", "complete", "release">>
CompletesBeforeTellingOrder == <<"release", "publish", "complete", "tell">>
TellsBeforePublishingOrder == <<"release", "tell", "publish", "complete">>
TellsBeforeReleasingOrder == <<"publish", "tell", "release", "complete">>
ReleasesTwiceOrder == <<"release", "publish", "tell", "complete", "release">>
TellsTwiceOrder == <<"release", "publish", "tell", "tell", "complete">>

ASSUME Runners # {}
ASSUME NoRunner \notin Runners
ASSUME EndOrder \in Seq({"release", "publish", "tell", "complete"})
ASSUME RefusedRunnerReleasesNothing \in BOOLEAN
ASSUME TellsARefusedRunnersHost \in BOOLEAN
ASSUME CompletesAfterAHostFailure \in BOOLEAN
ASSUME HostWaitsForTheCall \in BOOLEAN

VARIABLES
    holder,     \* The runner whose claim on the node stands, or NoRunner.
    place,      \* place[r], where runner r is in its life.
    start,      \* start[r], how the run of r began.
    next,       \* next[r], the step of EndOrder that r takes next, and zero before its end.
    outcome,    \* outcome[r], how the run of r ended, known to r before it is published.
    status,     \* status[r], what the status of r reads.
    told,       \* told[r], how often the host was told of the end of r.
    inHost,     \* inHost[r], whether the host is inside the delegate that r called.
    call,       \* call[r], the call on r: open, answered by its loop, or completed by its end.
    startedBy,  \* Ghost state: startedBy[r], the runner whose told host started r, or NoRunner.
    blockedBy   \* Ghost state: blockedBy[r], the runner whose claim had r refused, or NoRunner.

vars == <<holder, place, start, next, outcome, status, told, inHost, call, startedBy, blockedBy>>

Places == {"idle", "claimed", "running", "ending", "returned"}

Starts == {"none", "claimed", "refused", "invalid"}

Ends == {"completed", "cancelled", "faulted"}

Init ==
    /\ holder = NoRunner
    /\ place = [r \in Runners |-> "idle"]
    /\ start = [r \in Runners |-> "none"]
    /\ next = [r \in Runners |-> 0]
    /\ outcome = [r \in Runners |-> "none"]
    /\ status = [r \in Runners |-> "not started"]
    /\ told = [r \in Runners |-> 0]
    /\ inHost = [r \in Runners |-> FALSE]
    /\ call = [r \in Runners |-> "open"]
    /\ startedBy = [r \in Runners |-> NoRunner]
    /\ blockedBy = [r \in Runners |-> NoRunner]


\* Who may start a run now: the host inside a delegate, or anybody else.
Starters == {NoRunner} \union {q \in Runners : inHost[q]}


(* A run that is over before its loop begins takes the steps of an end, as
   faulted. *)
FailsToStart(r, how) ==
    /\ place' = [place EXCEPT ![r] = "ending"]
    /\ start' = [start EXCEPT ![r] = how]
    /\ next' = [next EXCEPT ![r] = 1]
    /\ outcome' = [outcome EXCEPT ![r] = "faulted"]


(* A run starts and takes the claim, which is one step with finding the node
   free. *)
Claim(r, by) ==
    /\ place[r] = "idle"
    /\ holder = NoRunner
    /\ holder' = r
    /\ place' = [place EXCEPT ![r] = "claimed"]
    /\ start' = [start EXCEPT ![r] = "claimed"]
    /\ startedBy' = [startedBy EXCEPT ![r] = by]
    /\ UNCHANGED <<next, outcome, status, told, inHost, call, blockedBy>>


(* A run starts over a node another runner owns and is refused. *)
Refused(r, by) ==
    /\ place[r] = "idle"
    /\ holder # NoRunner
    /\ FailsToStart(r, "refused")
    /\ startedBy' = [startedBy EXCEPT ![r] = by]
    /\ blockedBy' = [blockedBy EXCEPT ![r] = holder]
    /\ UNCHANGED <<holder, status, told, inHost, call>>


(* A run starts with a delegate missing and fails before it asks for the claim. *)
Invalid(r, by) ==
    /\ place[r] = "idle"
    /\ FailsToStart(r, "invalid")
    /\ startedBy' = [startedBy EXCEPT ![r] = by]
    /\ UNCHANGED <<holder, status, told, inHost, call, blockedBy>>


(* The status reads running once the claim is taken. *)
PublishRunning(r) ==
    /\ place[r] = "claimed"
    /\ place' = [place EXCEPT ![r] = "running"]
    /\ status' = [status EXCEPT ![r] = "running"]
    /\ UNCHANGED <<holder, start, next, outcome, told, inHost, call, startedBy, blockedBy>>


Answer(r) ==
    /\ place[r] = "running"
    /\ call[r] = "open"
    /\ call' = [call EXCEPT ![r] = "answered"]
    /\ UNCHANGED <<holder, place, start, next, outcome, status, told, inHost, startedBy, blockedBy>>


(* The loop ends. Nothing outside the runner can tell until the steps of the end
   are taken. *)
LoopEnds(r, how) ==
    /\ place[r] = "running"
    /\ how = "completed" => call[r] = "answered"
    /\ place' = [place EXCEPT ![r] = "ending"]
    /\ next' = [next EXCEPT ![r] = 1]
    /\ outcome' = [outcome EXCEPT ![r] = how]
    /\ UNCHANGED <<holder, start, status, told, inHost, call, startedBy, blockedBy>>


\* Whether runner r takes this step of its end now.
Takes(r, step) ==
    IF place[r] = "ending" THEN EndOrder[next[r]] = step ELSE FALSE

\* The runner goes on to the next step, and its task completes after the last.
GoesOn(r) ==
    /\ next' = [next EXCEPT ![r] = @ + 1]
    /\ place' = [place EXCEPT ![r] = IF next[r] = Len(EndOrder) THEN "returned" ELSE @]


\* Whether the release step of this end clears the claim. A run that never took the
\* claim passes over it.
Releases(r) ==
    CASE start[r] = "claimed" -> TRUE
      [] start[r] = "refused" -> ~RefusedRunnerReleasesNothing
      [] OTHER -> FALSE


Release(r) ==
    /\ Takes(r, "release")
    /\ holder' = IF Releases(r) THEN NoRunner ELSE holder
    /\ GoesOn(r)
    /\ UNCHANGED <<start, outcome, status, told, inHost, call, startedBy, blockedBy>>


Publish(r) ==
    /\ Takes(r, "publish")
    /\ status' = [status EXCEPT ![r] = outcome[r]]
    /\ GoesOn(r)
    /\ UNCHANGED <<holder, start, outcome, told, inHost, call, startedBy, blockedBy>>


\* Whether this end tells its host at all.
Tells(r) == start[r] = "refused" => TellsARefusedRunnersHost


(* The runner calls the host's delegate, and the host is inside it. *)
Tell(r) ==
    /\ Takes(r, "tell")
    /\ Tells(r)
    /\ ~inHost[r]
    /\ told' = [told EXCEPT ![r] = @ + 1]
    /\ inHost' = [inHost EXCEPT ![r] = TRUE]
    /\ UNCHANGED <<holder, place, start, next, outcome, status, call, startedBy, blockedBy>>


SkipTelling(r) ==
    /\ Takes(r, "tell")
    /\ ~Tells(r)
    /\ GoesOn(r)
    /\ UNCHANGED <<holder, start, outcome, status, told, inHost, call, startedBy, blockedBy>>


\* Whether the host can leave the delegate now, by returning or by throwing.
CanLeave(r) == HostWaitsForTheCall => call[r] # "open"


HostReturns(r) ==
    /\ inHost[r]
    /\ CanLeave(r)
    /\ inHost' = [inHost EXCEPT ![r] = FALSE]
    /\ GoesOn(r)
    /\ UNCHANGED <<holder, start, outcome, status, told, call, startedBy, blockedBy>>


(* The host's delegate throws. The runner catches it, takes the steps that are
   left, and throws at the end, so with the rule in force this step and
   HostReturns lead to one state. Withdrawn, the exception leaves at once and takes
   the rest of the end with it. *)
HostFails(r) ==
    /\ inHost[r]
    /\ CanLeave(r)
    /\ inHost' = [inHost EXCEPT ![r] = FALSE]
    /\ IF CompletesAfterAHostFailure
       THEN GoesOn(r)
       ELSE /\ place' = [place EXCEPT ![r] = "returned"]
            /\ UNCHANGED next
    /\ UNCHANGED <<holder, start, outcome, status, told, call, startedBy, blockedBy>>


(* The runner stops accepting work and completes the call it still has open. *)
CompleteCall(r) ==
    /\ Takes(r, "complete")
    /\ call' = [call EXCEPT ![r] = IF @ = "open" THEN "ended" ELSE @]
    /\ GoesOn(r)
    /\ UNCHANGED <<holder, start, outcome, status, told, inHost, startedBy, blockedBy>>


Next ==
    \/ \E r \in Runners, by \in Starters : Claim(r, by)
    \/ \E r \in Runners, by \in Starters : Refused(r, by)
    \/ \E r \in Runners, by \in Starters : Invalid(r, by)
    \/ \E r \in Runners : PublishRunning(r)
    \/ \E r \in Runners : Answer(r)
    \/ \E r \in Runners, how \in Ends : LoopEnds(r, how)
    \/ \E r \in Runners : Release(r)
    \/ \E r \in Runners : Publish(r)
    \/ \E r \in Runners : Tell(r)
    \/ \E r \in Runners : SkipTelling(r)
    \/ \E r \in Runners : HostReturns(r)
    \/ \E r \in Runners : HostFails(r)
    \/ \E r \in Runners : CompleteCall(r)


Spec == Init /\ [][Next]_vars

FairSpec == Spec /\ WF_vars(Next)


TypeOK ==
    /\ holder \in Runners \union {NoRunner}
    /\ place \in [Runners -> Places]
    /\ start \in [Runners -> Starts]
    /\ next \in [Runners -> 0..(Len(EndOrder) + 1)]
    /\ outcome \in [Runners -> Ends \union {"none"}]
    /\ status \in [Runners -> Ends \union {"not started", "running"}]
    /\ told \in [Runners -> 0..Len(EndOrder)]
    /\ inHost \in [Runners -> BOOLEAN]
    /\ call \in [Runners -> {"open", "answered", "ended"}]
    /\ startedBy \in [Runners -> Runners \union {NoRunner}]
    /\ blockedBy \in [Runners -> Runners \union {NoRunner}]


\* Whether the status of a runner reads one of the three ended values.
ReadsEnded(r) == status[r] \in Ends


\* At most one loop runs over the node. A loop counts from its claim until it ends.
OneLoopRuns == Cardinality({r \in Runners : place[r] \in {"claimed", "running"}}) <= 1


\* Whoever reads an ended status finds that the runner has let go of the node.
EndedRunnerHoldsNoClaim == \A r \in Runners : ReadsEnded(r) => holder # r


\* A host that is told reads the end in the status and finds the node let go of.
ToldHostSeesTheEnd ==
    \A r \in Runners : told[r] > 0 => (ReadsEnded(r) /\ holder # r)


\* An end completes a call only after its host was told and has left the delegate,
\* by returning or by throwing. With the two above, whoever learns of the end from a
\* call finds the rest of it done. A call the loop answered says nothing of the end.
CallsEndAfterTheHost ==
    \A r \in Runners : call[r] = "ended" => (told[r] > 0 /\ ~inHost[r])


\* No host is told twice of the end of one runner. This and the next are the two
\* halves of a host being told exactly once, and different defects break them.
NoHostIsToldTwice == \A r \in Runners : told[r] <= 1


\* A runner whose task has completed has told its host.
ReturnedRunnerToldItsHost == \A r \in Runners : place[r] = "returned" => told[r] > 0


\* A runner whose task has completed leaves no call open.
NoCallIsLeftOpen == \A r \in Runners : place[r] = "returned" => call[r] # "open"


\* A runner that a host starts from inside the delegate is never refused over the
\* claim of the runner the host is being told about. Another runner may have taken
\* the node in between, and a refusal over that one is lawful. A runner started
\* after the host left the delegate counts as started from elsewhere, and
\* ToldHostSeesTheEnd is what says that the claim is gone by then as well.
FreshRunnerIsNotRefused ==
    \A r \in Runners : startedBy[r] # NoRunner => blockedBy[r] # startedBy[r]


\* A state from which no step is possible is one where every runner has returned.
NothingIsStuck == (ENABLED Next) \/ \A r \in Runners : place[r] = "returned"


\* A run that has started comes to its end and its task completes. This is checked
\* under FairSpec.
EveryStartedRunReturns ==
    \A r \in Runners : (place[r] # "idle") ~> (place[r] = "returned")


\* A reachability witness, false of the shipped order. The configuration that lists
\* it must be red, and the red shows a fresh runner that a told host started, running
\* over the node while the runner that ran there before it still has its call to
\* complete. A runner that never took the claim does not count as the one before.
NoFreshRunnerRunsBesideAnEnd ==
    \A r \in Runners :
        IF startedBy[r] = NoRunner
        THEN TRUE
        ELSE ~(/\ place[r] = "running"
               /\ start[startedBy[r]] = "claimed"
               /\ call[startedBy[r]] = "open")

=============================================================================
