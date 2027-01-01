---------------------------- MODULE SessionPair ----------------------------
(*
The anti-entropy session pair as two communicating finite-phase roles over
directed, ordered FIFO channels: the turn-taking of transfers that travel in
parts, the completion frame and the answer the serving end gives it. The model
follows src/Lumoin.Verisync.Core/AntiEntropySession.cs, cited below by the name
of the member a step models. It covers both modes: the remove-aware exchange,
which trades causal contexts and folds them, and the add-only exchange, which
sends the same frames without the context and folds nothing
(RemoveAware = FALSE).

The turn-taking. After the done signal the initiator sends its fetch in parts,
the responder asking for each further one with a continue frame. The responder
sends its answer in parts, the initiator asking for each further one with a
continue frame after the drop frames the part gave rise to. Then the initiator
sends its push in parts, the responder asking for each further one, and
directly after the last the completion frame, whose count is the push parts
plus the drop frames. Either transfer may be absent.

The folds. An applied part is folded in the same step as its entries, by the
side that applied it, and is counted here as one partial fold. The peer's whole
context is merged once: by the initiator when its answer is whole, or straight
after the decode when it fetches nothing, and by the responder at a completion
frame whose count agrees. A drop folds nothing, on either side. What a partial
fold covers is the subject of PartedTransfer.

The abstraction cuts:
 (a) The symbols phase collapses to one step. Decode fires spontaneously once
     the initiator is Reconciling with the peer context captured, and the
     difference it reveals is a ground truth chosen in the initial state: how
     many parts each transfer takes, how many drop frames follow each answer
     part, and whether there are local drops. The code finds the number of
     parts as it goes, because a frame that is too large halves the part, and
     every number up to the bound is an initial state here.
 (b) Entries, dots and contexts are not modelled. A part is a number, and the
     state records how many parts and drops each side has applied, how many
     partial folds it has made and how often it has merged the whole context.
 (c) Wind-down and crash are enabled at every control point. Wind-down closes
     a role's inbound channel one-shot; queued frames still dispatch, the
     running handler's micro-steps run to completion, and the drain epilogue
     fires when the closed channel is empty. Crash stops a role dead at any
     micro-step boundary, which is a hook fault or a process death at an
     await, leaving its control state frozen: the faulted third condition.
     Sends into a closed channel are lost silently, which is the socket
     transport's view; the in-process throw is covered by the crash action.
 (d) A cut (AllowCut) ends the connection after any frame. Each end receives
     some prefix of what was under way to it, everything sent later is lost,
     and both hosts wind their sessions down.

The refusals. The serving end's host may refuse an elements part, a drop or the
merge (AllowRefusal). The serving end then answers at once, ends Refused and
ignores the transfer frames that still arrive. Either end may have a frame its
channel cannot carry (AllowUnsendable, SendFrameAsync): it sends a refusal in
the frame's place, ends Refused and faults. The refusal is the same frame in
both directions, is legal at the other end in every phase before its own end,
ends that side Refused as well, and is never answered. The send of a refusal
can itself fail, and that lost arm needs AllowCrash, because it is the
connection that failed.

A refusal can cross another: the initiator, told nothing yet, refuses a push
part it cannot send while the serving end's own refusal is on its way. The
serving end is Refused by then and ignores the frame like the transfer frames.

The stray frame. An honest peer sends a continue frame only for a part it has
received. AllowStray puts one unasked continue frame into either channel at any
moment, which is what the continue frame's guard is exercised against.

Left to the unit suite are a contract mismatch, because the offers here carry
no contract, and what a dishonest peer can put into a fetch, a part or a drop.
An initiator past the symbol limit and either end past the counter-advance
limit fault without telling the peer anything, which is what the crash action
does to them. A landed answer the channel cannot carry leaves the serving end
Completed and faulted with nothing sent, which is the lost arm of
ResponderReceiveCompletion.

Negative models. Defect names the one rule that is off, and is "none" for the
shipped protocol:
 - "drainMerges": the drain epilogue merges the peer context on a wind-down.
 - "localDropsMerge": the local drops merge the peer's whole context, with the
   fetch still to be answered.
 - "everyPartMerges": each applied part merges the peer's whole context.
 - "doneMerges": the serving end merges the whole context at the done signal.
 - "dropFolds": the serving end folds at a drop.
 - "unansweredConverges": the initiator is converged and completed as soon as
   its last frame is sent, without the serving end's answer.
 - "drainConverges": a serving end wound down after the done signal and before
   the completion frame is completed and converged.
 - "countsPushOnly": the completion frame counts the push parts and no drops.
 - "refusedApplies": a serving end that refused goes on applying.
 - "anyContinue": a continue frame is accepted in every phase, and an initiator
   that is still owed an answer takes it as the turn to push.
 - "pushUnasked": the initiator sends each push part without waiting to be
   asked for it.
 - "crossingRejected": a serving end that refused takes the initiator's
   crossing refusal for a frame out of turn, and faults.
 - "neverAsks": the serving end applies a part of the push and sends no
   continue frame, so each end waits for the other.
 - "landedUnsent": the serving end completes and does not send its answer.
 - "silentRefusal": an end that refuses ends Refused and tells its peer
   nothing.
 - "lastPartConverges": the serving end reports converged on the last part of
   the push, while it still awaits the completion frame.
 - "sentConverges": the initiator reports converged once its last frame is
   sent, while it still awaits the answer.
 - "drainRefuses": an initiator wound down before its answer ends Refused.
 - "localDropsFold": the initiator makes a partial fold at its local drops.
 - "earlyRefusalRejected": the initiator takes a refusal for a frame out of
   turn anywhere but where it awaits the answer, and faults.
*)
EXTENDS Naturals, Sequences

CONSTANTS
    RemoveAware,              \* When true, contexts are exchanged and folded; when false the exchange is add-only.
    Defect,                   \* The one rule that is off, or "none".
    MaxParts,                 \* The most parts a fetch, an answer or a push travels in.
    MaxDrops,                 \* The most drop frames one answer part gives rise to.
    AllowRefusal,             \* When true, the serving end's host may refuse a part, a drop or the merge.
    AllowUnsendable,          \* When true, either end may refuse the exchange in place of a frame its channel cannot carry.
    AllowCrash,               \* When true, the crash action is enabled.
    AllowWindDown,            \* When true, the wind-down action is enabled.
    AllowCut,                 \* When true, the connection may end after any frame.
    AllowStray                \* When true, one continue frame that no received part gave rise to may enter either channel.

Defects == {"none", "drainMerges", "localDropsMerge", "everyPartMerges", "doneMerges", "dropFolds",
            "unansweredConverges", "drainConverges", "countsPushOnly", "refusedApplies", "anyContinue",
            "pushUnasked", "crossingRejected", "neverAsks", "landedUnsent", "silentRefusal",
            "lastPartConverges", "sentConverges", "drainRefuses", "localDropsFold", "earlyRefusalRejected"}

ASSUME Defect \in Defects
ASSUME MaxParts \in 1..9 /\ MaxDrops \in 0..9

VARIABLES
    fetchParts,         \* Ground truth: the parts the initiator's fetch takes, zero when it fetches nothing.
    answerParts,        \* Ground truth: the parts the answer takes, zero exactly when the fetch is absent.
    pushParts,          \* Ground truth: the parts the push takes, zero when it is absent.
    dropsAfter,         \* Ground truth: the drop frames each answer part gives rise to.
    localDrops,         \* Ground truth: the resolver classifies local drops at the initiator.
    cIR,                \* The initiator-to-responder channel as a sequence of frames.
    cRI,                \* The responder-to-initiator channel as a sequence of frames.
    irClosed,           \* True once the responder's inbound is closed.
    riClosed,           \* True once the initiator's inbound is closed.
    strayed,            \* True once the stray continue frame has been spent.
    i,                  \* The initiator's role record.
    r                   \* The responder's role record.

truth == <<fetchParts, answerParts, pushParts, dropsAfter, localDrops>>
wires == <<cIR, cRI, irClosed, riClosed, strayed>>
vars == <<truth, wires, i, r>>

RECURSIVE SumTo(_, _)
SumTo(f, n) == IF n = 0 THEN 0 ELSE f[n] + SumTo(f, n - 1)
TotalDrops == SumTo(dropsAfter, MaxParts)
MostTransfers == MaxParts + MaxParts * MaxDrops

InitiatorStates == {"Pinning", "Reconciling", "Resolving", "Completing", "Completed", "Refused", "Unanswered", "Incomplete", "Interrupted"}
ResponderStates == {"Pinning", "Reconciling", "Resolving", "Completed", "Refused", "Incomplete", "Interrupted"}

\* The initiator's and the responder's values of TransferPhase.
InitiatorPhases == {"None", "SendingFetch", "AwaitingAnswer", "SendingPush"}
ResponderPhases == {"None", "ReceivingFetch", "SendingAnswer", "AnswerSent", "ReceivingPush", "PushReceived"}

\* Where a running initiator handler stands; every boundary between two of them is an await in the code.
InitiatorSteps == {"idle", "localDrops", "fetch", "drops", "ask", "merge", "push", "completion"}

(* A fetch or an elements frame carries one when it is its transfer's last part
   and zero otherwise, a drop the answer part it follows, a completion frame its
   count, and an answer one for landed and zero for refused. *)
FrameTypes == {"offer", "context", "done", "fetch", "elements", "continue", "drop", "completion", "answer"}
Frames == [t: FrameTypes, n: 0..MostTransfers]
Frame(kind, number) == [t |-> kind, n |-> number]
Part(kind, isLast) == Frame(kind, IF isLast THEN 1 ELSE 0)
Continue == Frame("continue", 0)
Landed == Frame("answer", 1)
\* A refusal is the refused answer whichever end sends it and whatever frame it stands in for.
Refusal == Frame("answer", 0)

ToResponder(frame) == IF irClosed THEN cIR ELSE Append(cIR, frame)
ToInitiator(frame) == IF riClosed THEN cRI ELSE Append(cRI, frame)

\* The channels once an end has told its peer its refusal, which the "silentRefusal" defect leaves out.
RefusalToResponder == IF Defect = "silentRefusal" THEN cIR ELSE ToResponder(Refusal)
RefusalToInitiator == IF Defect = "silentRefusal" THEN cRI ELSE ToInitiator(Refusal)

\* What an answer frame has told the initiator.
Words == {"nothing", "landed", "refused"}

TypeOK ==
    /\ fetchParts \in 0..MaxParts /\ answerParts \in 0..MaxParts /\ pushParts \in 0..MaxParts
    /\ dropsAfter \in [1..MaxParts -> 0..MaxDrops] /\ localDrops \in BOOLEAN
    /\ cIR \in Seq(Frames) /\ cRI \in Seq(Frames)
    /\ irClosed \in BOOLEAN /\ riClosed \in BOOLEAN /\ strayed \in BOOLEAN
    /\ i \in [st: InitiatorStates, ph: InitiatorPhases, pc: InitiatorSteps,
              asked: 0..MaxParts, applied: 0..MaxParts, left: 0..MaxDrops, pushed: 0..MaxParts,
              cnt: 0..MostTransfers, dropped: BOOLEAN, partial: 0..MaxParts, merges: 0..(MaxParts + 2),
              conv: BOOLEAN, captured: BOOLEAN, refused: BOOLEAN, told: Words, rejected: BOOLEAN,
              stopped: BOOLEAN]
    /\ r \in [st: ResponderStates, ph: ResponderPhases,
              served: 0..MaxParts, applied: 0..MaxParts, drops: 0..(MaxParts * MaxDrops),
              cnt: 0..MostTransfers, partial: 0..MostTransfers, merges: 0..(MaxParts + 2),
              conv: BOOLEAN, captured: BOOLEAN, refused: BOOLEAN, held: Nat, finished: BOOLEAN,
              rejected: BOOLEAN, stopped: BOOLEAN]

(* Both prologues have run (ExchangeAsync), so an offer is already on each outbound
   queue, followed by a context frame in a remove-aware exchange. An add-only
   exchange needs no context, which the captured flag states by starting true;
   it carries no drops either, so the ground truth has none. *)
Prologue == IF RemoveAware THEN <<Frame("offer", 0), Frame("context", 0)>> ELSE <<Frame("offer", 0)>>

(* What an end's prologue leaves on its outbound queue. An end that cannot send
   one of its prologue frames has sent those before it, and a refusal in its
   place or nothing where that refusal is lost, and it has ended Refused. The
   refused field of either record says that this end refused, as distinct from
   having been told a refusal, which the told field shows at the initiator and
   only the state shows at the responder. The responder's finished field says
   that it has accepted the completion frame. *)
Openings ==
    {[frames |-> Prologue, refused |-> FALSE]}
    \cup (IF AllowUnsendable
          THEN {[frames |-> SubSeq(Prologue, 1, sent) \o tail, refused |-> TRUE] :
                    sent \in 0..(Len(Prologue) - 1),
                    tail \in {IF Defect = "silentRefusal" THEN <<>> ELSE <<Refusal>>}
                             \cup (IF AllowCrash THEN {<<>>} ELSE {})}
          ELSE {})

Init ==
    /\ fetchParts \in 0..MaxParts
    /\ answerParts \in (IF fetchParts = 0 THEN {0} ELSE 1..MaxParts)
    /\ pushParts \in 0..MaxParts
    /\ dropsAfter \in {f \in [1..MaxParts -> 0..(IF RemoveAware THEN MaxDrops ELSE 0)] :
                           \A part \in 1..MaxParts : part > answerParts => f[part] = 0}
    /\ localDrops \in (IF RemoveAware THEN BOOLEAN ELSE {FALSE})
    /\ irClosed = FALSE /\ riClosed = FALSE /\ strayed = FALSE
    /\ \E own \in Openings, peer \in Openings :
        /\ cIR = own.frames
        /\ cRI = peer.frames
        /\ i = [st |-> IF own.refused THEN "Refused" ELSE "Pinning", ph |-> "None", pc |-> "idle",
                asked |-> 0, applied |-> 0, left |-> 0, pushed |-> 0,
                cnt |-> 0, dropped |-> FALSE, partial |-> 0, merges |-> 0,
                conv |-> FALSE, captured |-> ~RemoveAware, refused |-> own.refused, told |-> "nothing",
                rejected |-> FALSE, stopped |-> own.refused]
        /\ r = [st |-> IF peer.refused THEN "Refused" ELSE "Pinning", ph |-> "None",
                served |-> 0, applied |-> 0, drops |-> 0,
                cnt |-> 0, partial |-> 0, merges |-> 0,
                conv |-> FALSE, captured |-> ~RemoveAware, refused |-> peer.refused, held |-> 0,
                finished |-> FALSE, rejected |-> FALSE, stopped |-> peer.refused]

-----------------------------------------------------------------------------
(* Initiator frame receipt. The consumer is serial: a frame dispatches only
   between handlers (pc = idle), and an initiator that has its answer returned
   from the loop and never dispatches again (ExchangeAsync). *)

InitiatorReceiveEnabled == ~i.stopped /\ i.pc = "idle" /\ cRI # <<>>

(* The phase guards of the initiator's handlers. The last flag of an answer part
   has to agree with what is outstanding (SettleOutstanding). *)
InitiatorLegalFrame(f) ==
    CASE f.t = "offer" -> i.st = "Pinning"
      [] f.t = "context" -> i.st \in {"Pinning", "Reconciling"} /\ ~i.captured
      [] f.t = "elements" -> /\ i.st = "Resolving" /\ i.ph = "AwaitingAnswer"
                             /\ i.applied < answerParts
                             /\ (f.n = 1) = (i.applied + 1 = answerParts)
      [] f.t = "continue" -> \/ i.st = "Resolving" /\ i.ph \in {"SendingFetch", "SendingPush"}
                             \/ Defect = "anyContinue"
      [] f.t = "answer" -> \/ i.st = "Completing"
                           \/ /\ f.n = 0 /\ i.st \notin {"Completed", "Refused"}
                              /\ Defect # "earlyRefusalRejected"
      [] OTHER -> FALSE

InitiatorReceives(kind) ==
    /\ InitiatorReceiveEnabled /\ Head(cRI).t = kind /\ InitiatorLegalFrame(Head(cRI))
    /\ cRI' = Tail(cRI)
    /\ UNCHANGED <<truth, cIR, irClosed, riClosed, strayed, r>>

InitiatorReceiveOffer ==
    /\ InitiatorReceives("offer")
    /\ i' = [i EXCEPT !.st = "Reconciling"]

InitiatorReceiveContext ==
    /\ InitiatorReceives("context")
    /\ i' = [i EXCEPT !.captured = TRUE]

(* One part of the answer (HandleElementsAsync). The entries and the partial
   fold they account for go to the host in one call. *)
InitiatorReceiveElements ==
    /\ InitiatorReceives("elements")
    /\ i' = [i EXCEPT !.pc = "drops",
                      !.applied = @ + 1,
                      !.left = dropsAfter[i.applied + 1],
                      !.partial = IF RemoveAware THEN @ + 1 ELSE @,
                      !.merges = IF RemoveAware /\ Defect = "everyPartMerges" THEN @ + 1 ELSE @]

(* The next part of the transfer that waits (HandleContinueAsync). A stray frame
   that the "anyContinue" defect lets through moves an initiator that is owed an
   answer on to its push and is otherwise dropped. *)
InitiatorReceiveContinue ==
    /\ InitiatorReceives("continue")
    /\ i' = [i EXCEPT !.pc = IF i.st = "Resolving" /\ i.ph = "SendingFetch" THEN "fetch"
                             ELSE IF /\ i.st = "Resolving" /\ i.ph \in {"SendingPush", "AwaitingAnswer"}
                                     /\ i.pushed < pushParts THEN "push"
                             ELSE "idle"]

(* The answer (HandleCompletionAnswer). Landed is legal only while completing
   and is the only step that converges a shipped initiator. Refused is legal in
   every phase before the end and is an end of its own. Either way the loop
   returns. *)
InitiatorReceiveAnswer ==
    /\ InitiatorReceives("answer")
    /\ i' = IF Head(cRI).n = 1
            THEN [i EXCEPT !.st = "Completed", !.conv = TRUE, !.told = "landed", !.stopped = TRUE]
            ELSE [i EXCEPT !.st = "Refused", !.told = "refused", !.stopped = TRUE]

\* A frame the guards reject ends the loop loudly with the control state frozen.
InitiatorFailClosed ==
    /\ InitiatorReceiveEnabled /\ ~InitiatorLegalFrame(Head(cRI))
    /\ i' = [i EXCEPT !.rejected = TRUE, !.stopped = TRUE]
    /\ UNCHANGED <<truth, wires, r>>

-----------------------------------------------------------------------------
(* The initiator's micro-steps after the decode (CompleteDecodeAsync,
   FinishAnswerPartAsync, FinishReceivingAsync, SendPushPartAsync). *)

InitiatorRuns(step) ==
    /\ ~i.stopped /\ i.pc = step
    /\ UNCHANGED <<truth, cRI, irClosed, riClosed, strayed, r>>

\* The done signal precedes every transfer, and the initiator is resolving once it is sent.
InitiatorDecode ==
    /\ InitiatorRuns("idle") /\ i.st = "Reconciling" /\ i.captured
    /\ cIR' = ToResponder(Frame("done", 0))
    /\ i' = [i EXCEPT !.st = "Resolving", !.pc = "localDrops"]

\* The local drops are applied before the first transfer and fold nothing.
InitiatorLocalDrops ==
    /\ InitiatorRuns("localDrops")
    /\ i' = [i EXCEPT !.pc = IF fetchParts = 0 THEN "merge" ELSE "fetch",
                      !.dropped = localDrops,
                      !.partial = IF localDrops /\ Defect = "localDropsFold" THEN @ + 1 ELSE @,
                      !.merges = IF localDrops /\ Defect = "localDropsMerge" THEN @ + 1 ELSE @]
    /\ UNCHANGED cIR

InitiatorSendFetchPart ==
    /\ InitiatorRuns("fetch")
    /\ LET isLast == i.asked + 1 = fetchParts
       IN /\ cIR' = ToResponder(Part("fetch", isLast))
          /\ i' = [i EXCEPT !.pc = "idle", !.asked = @ + 1,
                            !.ph = IF isLast THEN "AwaitingAnswer" ELSE "SendingFetch"]

\* The drop frames of an applied answer part, one at a time, and then whatever the part leads to.
InitiatorSendDrop ==
    /\ InitiatorRuns("drops") /\ i.left > 0
    /\ cIR' = ToResponder(Frame("drop", i.applied))
    /\ i' = [i EXCEPT !.left = @ - 1, !.cnt = IF Defect = "countsPushOnly" THEN @ ELSE @ + 1]

InitiatorDropsSent ==
    /\ InitiatorRuns("drops") /\ i.left = 0
    /\ i' = [i EXCEPT !.pc = IF i.applied = answerParts THEN "merge" ELSE "ask"]
    /\ UNCHANGED cIR

InitiatorAsk ==
    /\ InitiatorRuns("ask")
    /\ cIR' = ToResponder(Continue)
    /\ i' = [i EXCEPT !.pc = "idle"]

InitiatorMerge ==
    /\ InitiatorRuns("merge")
    /\ i' = [i EXCEPT !.pc = IF pushParts = 0 THEN "completion" ELSE "push",
                      !.merges = IF RemoveAware THEN @ + 1 ELSE @]
    /\ UNCHANGED cIR

InitiatorSendPushPart ==
    /\ InitiatorRuns("push")
    /\ LET isLast == i.pushed + 1 = pushParts
       IN /\ cIR' = ToResponder(Part("elements", isLast))
          /\ i' = [i EXCEPT !.pushed = @ + 1, !.cnt = @ + 1,
                            !.ph = IF isLast THEN @ ELSE "SendingPush",
                            !.pc = IF isLast THEN "completion"
                                   ELSE IF Defect = "pushUnasked" THEN "push" ELSE "idle"]

(* With the completion frame sent the initiator awaits its answer and says
   nothing of convergence yet (SendCompletionAsync). *)
InitiatorSendCompletion ==
    /\ InitiatorRuns("completion")
    /\ cIR' = ToResponder(Frame("completion", i.cnt))
    /\ i' = IF Defect = "unansweredConverges"
            THEN [i EXCEPT !.pc = "idle", !.st = "Completed", !.conv = TRUE, !.stopped = TRUE]
            ELSE [i EXCEPT !.pc = "idle", !.st = "Completing", !.conv = @ \/ Defect = "sentConverges"]

(* The frame at the initiator's next send does not fit its channel
   (SendFrameAsync). The initiator ends Refused, sends the refusal in the
   frame's place and faults. A part of several entries is made smaller instead
   (SendPartAsync), so for a transfer this is the entry that fits no frame. The
   lost arm is the refusal whose own send failed. *)
InitiatorAtSend ==
    \/ i.pc = "idle" /\ i.st = "Reconciling" /\ i.captured
    \/ i.pc = "drops" /\ i.left > 0
    \/ i.pc \in {"fetch", "ask", "push", "completion"}

InitiatorRefuseSend(lost) ==
    /\ AllowUnsendable /\ ~i.stopped /\ InitiatorAtSend
    /\ lost => AllowCrash
    /\ i' = [i EXCEPT !.st = "Refused", !.refused = TRUE, !.stopped = TRUE]
    /\ cIR' = IF lost THEN cIR ELSE RefusalToResponder
    /\ UNCHANGED <<truth, cRI, irClosed, riClosed, strayed, r>>

(* The drain epilogue (ExchangeAsync, DrainState): the loop exits once the closed
   inbound is empty. It folds nothing. *)
InitiatorDrain ==
    /\ ~i.stopped /\ i.pc = "idle" /\ riClosed /\ cRI = <<>>
    /\ i' = [i EXCEPT !.st = CASE i.st = "Resolving" -> "Incomplete"
                               [] i.st = "Completing" ->
                                      IF Defect = "drainRefuses" THEN "Refused" ELSE "Unanswered"
                               [] OTHER -> "Interrupted",
                      !.merges = IF Defect = "drainMerges" /\ RemoveAware /\ i.captured /\ @ = 0 THEN 1 ELSE @,
                      !.stopped = TRUE]
    /\ UNCHANGED <<truth, wires, r>>

-----------------------------------------------------------------------------
(* Responder handlers. A handler is one apply or none, followed by one send or
   none, and it is one step here: a stop between the two is an arm of the send. *)

ResponderReceiveEnabled == ~r.stopped /\ cIR # <<>>

(* What the responder holds of the exchange, as one number that every apply and
   every fold raises. The held field keeps it as it was at this end's refusal. *)
Held(role) == role.applied + role.drops + role.partial + role.merges
RefusingNow(role) == [role EXCEPT !.st = "Refused", !.refused = TRUE, !.held = Held(role)]

(* A send that ends a responder's handler. The frame goes out and the handler
   ends as sent. Or the send never happens, because the responder stops first.
   Or the frame does not fit its channel (SendFrameAsync), so the responder ends
   Refused with the refusal sent in the frame's place, or lost. In both of the
   last two the responder is left as unsent. *)
ResponderSends(frame, sent, unsent) ==
    \/ /\ r' = sent
       /\ cRI' = ToInitiator(frame)
    \/ /\ AllowCrash
       /\ r' = [unsent EXCEPT !.stopped = TRUE]
       /\ UNCHANGED cRI
    \/ /\ AllowUnsendable
       /\ r' = [RefusingNow(unsent) EXCEPT !.stopped = TRUE]
       /\ \/ cRI' = RefusalToInitiator
          \/ AllowCrash /\ UNCHANGED cRI

(* The host refuses what it was handed (RefuseTransferAsync). The state is
   terminal before the answer goes out. A refusal that does not fit is sent once
   more in other words before the responder faults, and the lost arm is the
   stop between the state and the send. *)
ResponderHostRefuses ==
    /\ AllowRefusal
    /\ \/ /\ r' = RefusingNow(r)
          /\ cRI' = RefusalToInitiator
       \/ /\ AllowUnsendable
          /\ r' = [RefusingNow(r) EXCEPT !.stopped = TRUE]
          /\ cRI' = RefusalToInitiator
       \/ /\ AllowCrash
          /\ r' = [RefusingNow(r) EXCEPT !.stopped = TRUE]
          /\ UNCHANGED cRI

(* What a responder that refused ignores: the initiator may have sent it before
   the refusal arrived (HandleEnvelopeAsync). *)
IgnoredAfterRefusal(f) ==
    /\ r.refused
    /\ \/ f.t \in {"fetch", "elements", "drop", "continue", "completion"}
       \/ f.t = "answer" /\ f.n = 0 /\ Defect # "crossingRejected"

(* The phase guards of the responder's handlers. A drop may name only what this
   side has served, and a completion frame's count must be the count of the
   transfers applied here. *)
ResponderLegalFrame(f) ==
    CASE f.t = "offer" -> r.st = "Pinning"
      [] f.t = "context" -> r.st \in {"Pinning", "Reconciling"} /\ ~r.captured
      [] f.t = "done" -> r.st = "Reconciling" /\ r.captured
      [] f.t = "fetch" -> r.st = "Resolving" /\ r.ph \in {"None", "ReceivingFetch"}
      [] f.t = "elements" -> r.st = "Resolving" /\ r.ph \in {"None", "AnswerSent", "ReceivingPush"}
      [] f.t = "continue" -> \/ r.st = "Resolving" /\ r.ph = "SendingAnswer"
                             \/ Defect = "anyContinue"
      [] f.t = "drop" -> /\ RemoveAware /\ r.st = "Resolving"
                         /\ r.ph \notin {"ReceivingPush", "PushReceived"}
                         /\ f.n <= r.served
      [] f.t = "completion" -> /\ r.st = "Resolving" /\ r.ph \in {"None", "AnswerSent", "PushReceived"}
                               /\ f.n = r.cnt
      [] f.t = "answer" -> f.n = 0 /\ r.st \notin {"Completed", "Refused"}
      [] OTHER -> FALSE

ResponderReceives(kind) ==
    /\ ResponderReceiveEnabled /\ Head(cIR).t = kind
    /\ ~IgnoredAfterRefusal(Head(cIR)) /\ ResponderLegalFrame(Head(cIR))
    /\ cIR' = Tail(cIR)
    /\ UNCHANGED <<truth, irClosed, riClosed, strayed, i>>

ResponderReceiveOffer ==
    /\ ResponderReceives("offer")
    /\ r' = [r EXCEPT !.st = "Reconciling"]
    /\ UNCHANGED cRI

ResponderReceiveContext ==
    /\ ResponderReceives("context")
    /\ r' = [r EXCEPT !.captured = TRUE]
    /\ UNCHANGED cRI

\* Done attests the decode alone, so nothing folds or converges here: the transfers are still to come (HandleDone).
ResponderReceiveDone ==
    /\ ResponderReceives("done")
    /\ r' = [r EXCEPT !.st = "Resolving",
                      !.merges = IF RemoveAware /\ Defect = "doneMerges" THEN @ + 1 ELSE @]
    /\ UNCHANGED cRI

\* The next part of the answer (SendAnswerPartAsync).
ResponderSendsAnswerPart ==
    LET isLast == r.served + 1 = answerParts
    IN ResponderSends(Part("elements", isLast),
                      [r EXCEPT !.served = @ + 1, !.ph = IF isLast THEN "AnswerSent" ELSE "SendingAnswer"],
                      r)

\* A part of the fetch is asked after, and the last one is answered (HandleFetchAsync).
ResponderReceiveFetch ==
    /\ ResponderReceives("fetch")
    /\ IF Head(cIR).n = 1
       THEN ResponderSendsAnswerPart
       ELSE LET kept == [r EXCEPT !.ph = "ReceivingFetch"] IN ResponderSends(Continue, kept, kept)

\* The continue frame asks for the next part of the answer (HandleContinueAsync).
ResponderReceiveContinue ==
    /\ ResponderReceives("continue")
    /\ IF r.st = "Resolving" /\ r.ph = "SendingAnswer"
       THEN ResponderSendsAnswerPart
       ELSE UNCHANGED <<r, cRI>>

\* One part of the push, applied and folded in one call and asked after unless it is the last (HandleElementsAsync).
ResponderReceiveElements ==
    /\ ResponderReceives("elements")
    /\ LET isLast == Head(cIR).n = 1
           applied == [r EXCEPT !.applied = @ + 1, !.cnt = @ + 1,
                                !.partial = IF RemoveAware THEN @ + 1 ELSE @,
                                !.merges = IF RemoveAware /\ Defect = "everyPartMerges" THEN @ + 1 ELSE @,
                                !.ph = IF isLast THEN "PushReceived" ELSE "ReceivingPush",
                                !.conv = @ \/ (isLast /\ Defect = "lastPartConverges")]
           asks == ~isLast /\ Defect # "neverAsks"
       IN \/ ResponderHostRefuses
          \/ ~asks /\ r' = applied /\ UNCHANGED cRI
          \/ asks /\ ResponderSends(Continue, applied, applied)

\* A drop is applied and counted, and folds nothing (HandleDropAsync).
ResponderReceiveDrop ==
    /\ ResponderReceives("drop")
    /\ \/ ResponderHostRefuses
       \/ /\ r' = [r EXCEPT !.drops = @ + 1, !.cnt = @ + 1,
                            !.partial = IF Defect = "dropFolds" THEN @ + 1 ELSE @]
          /\ UNCHANGED cRI

(* The completion frame and its answer (HandleCompletionAsync). The phase and
   count checks are the license for the merge. The responder merges, converges,
   completes and answers landed, and no other shipped step converges it. A host
   that refuses the merge, which only a remove-aware exchange has, refuses the
   exchange. The lost arm is the stop between the terminal state and the send:
   the state stands and no answer leaves. *)
ResponderReceiveCompletion ==
    /\ ResponderReceives("completion")
    /\ \/ RemoveAware /\ ResponderHostRefuses
       \/ \E lost \in BOOLEAN :
            /\ lost => AllowCrash
            /\ r' = [r EXCEPT !.merges = IF RemoveAware THEN @ + 1 ELSE @,
                              !.conv = TRUE, !.st = "Completed", !.finished = TRUE, !.stopped = lost]
            /\ cRI' = IF lost \/ Defect = "landedUnsent" THEN cRI ELSE ToInitiator(Landed)

(* The initiator's refusal (HandleCompletionAnswer). The responder ends Refused
   and answers nothing; its loop runs on until its host winds it down. *)
ResponderReceiveRefusal ==
    /\ ResponderReceives("answer")
    /\ r' = [r EXCEPT !.st = "Refused"]
    /\ UNCHANGED cRI

(* A frame that reaches a responder which has refused is taken and nothing comes
   of it. The "refusedApplies" defect applies a part or a drop all the same. *)
ResponderIgnore ==
    /\ ResponderReceiveEnabled /\ IgnoredAfterRefusal(Head(cIR))
    /\ r' = IF Defect = "refusedApplies" /\ Head(cIR).t = "elements"
            THEN [r EXCEPT !.applied = @ + 1, !.partial = IF RemoveAware THEN @ + 1 ELSE @]
            ELSE IF Defect = "refusedApplies" /\ Head(cIR).t = "drop"
            THEN [r EXCEPT !.drops = @ + 1]
            ELSE r
    /\ cIR' = Tail(cIR)
    /\ UNCHANGED <<truth, cRI, irClosed, riClosed, strayed, i>>

(* One symbol does not fit the responder's channel. Symbols go out on a host
   trigger at any time while reconciling (HandleTriggerAsync). A frame of more
   than one symbol is made smaller instead, and how many frames a run takes is
   part of the symbols phase that is one step here. *)
ResponderRefuseBatch(lost) ==
    /\ AllowUnsendable /\ ~r.stopped /\ r.st = "Reconciling"
    /\ lost => AllowCrash
    /\ r' = [RefusingNow(r) EXCEPT !.stopped = TRUE]
    /\ cRI' = IF lost THEN cRI ELSE RefusalToInitiator
    /\ UNCHANGED <<truth, cIR, irClosed, riClosed, strayed, i>>

\* Count drift, misordered frames and duplicate completions fail closed before any fold runs.
ResponderFailClosed ==
    /\ ResponderReceiveEnabled
    /\ ~IgnoredAfterRefusal(Head(cIR)) /\ ~ResponderLegalFrame(Head(cIR))
    /\ r' = [r EXCEPT !.rejected = TRUE, !.stopped = TRUE]
    /\ UNCHANGED <<truth, wires, i>>

(* The responder's drain (DrainState): a terminal state reached before it is
   preserved, past done without the completion frame it ends Incomplete, and
   otherwise it is interrupted. It folds nothing and converges nothing. *)
ResponderDrain ==
    /\ ~r.stopped /\ irClosed /\ cIR = <<>>
    /\ LET vouches == r.st = "Resolving" /\ Defect = "drainConverges"
           merges == /\ Defect = "drainMerges" /\ RemoveAware /\ r.captured /\ r.merges = 0
                     /\ r.st \notin {"Completed", "Refused"}
       IN r' = [r EXCEPT !.st = CASE r.st \in {"Completed", "Refused"} -> r.st
                                  [] r.st = "Resolving" -> IF vouches THEN "Completed" ELSE "Incomplete"
                                  [] OTHER -> "Interrupted",
                         !.conv = @ \/ vouches,
                         !.merges = IF merges THEN 1 ELSE @,
                         !.stopped = TRUE]
    /\ UNCHANGED <<truth, wires, i>>

-----------------------------------------------------------------------------
(* The host's and the connection's actions. *)

WindDownInitiator ==
    /\ AllowWindDown /\ ~riClosed
    /\ riClosed' = TRUE
    /\ UNCHANGED <<truth, cIR, cRI, irClosed, strayed, i, r>>

WindDownResponder ==
    /\ AllowWindDown /\ ~irClosed
    /\ irClosed' = TRUE
    /\ UNCHANGED <<truth, cIR, cRI, riClosed, strayed, i, r>>

\* The connection ends with any prefix of the frames under way delivered in either direction.
CutConnection ==
    /\ AllowCut /\ ~(irClosed /\ riClosed)
    /\ irClosed' = TRUE /\ riClosed' = TRUE
    /\ \E there \in 0..Len(cIR), back \in 0..Len(cRI) :
        /\ cIR' = SubSeq(cIR, 1, there)
        /\ cRI' = SubSeq(cRI, 1, back)
    /\ UNCHANGED <<truth, strayed, i, r>>

CrashInitiator ==
    /\ AllowCrash /\ ~i.stopped
    /\ i' = [i EXCEPT !.stopped = TRUE]
    /\ UNCHANGED <<truth, wires, r>>

CrashResponder ==
    /\ AllowCrash /\ ~r.stopped
    /\ r' = [r EXCEPT !.stopped = TRUE]
    /\ UNCHANGED <<truth, wires, i>>

StrayToResponder ==
    /\ AllowStray /\ ~strayed /\ ~irClosed
    /\ strayed' = TRUE /\ cIR' = Append(cIR, Continue)
    /\ UNCHANGED <<truth, cRI, irClosed, riClosed, i, r>>

StrayToInitiator ==
    /\ AllowStray /\ ~strayed /\ ~riClosed
    /\ strayed' = TRUE /\ cRI' = Append(cRI, Continue)
    /\ UNCHANGED <<truth, cIR, irClosed, riClosed, i, r>>

-----------------------------------------------------------------------------

Next ==
    \/ InitiatorReceiveOffer \/ InitiatorReceiveContext \/ InitiatorReceiveElements
    \/ InitiatorReceiveContinue \/ InitiatorReceiveAnswer \/ InitiatorFailClosed
    \/ InitiatorDecode \/ InitiatorLocalDrops \/ InitiatorSendFetchPart \/ InitiatorSendDrop
    \/ InitiatorDropsSent \/ InitiatorAsk \/ InitiatorMerge \/ InitiatorSendPushPart \/ InitiatorSendCompletion
    \/ (\E lost \in BOOLEAN : InitiatorRefuseSend(lost) \/ ResponderRefuseBatch(lost))
    \/ InitiatorDrain
    \/ ResponderReceiveOffer \/ ResponderReceiveContext \/ ResponderReceiveDone \/ ResponderReceiveFetch
    \/ ResponderReceiveContinue \/ ResponderReceiveElements \/ ResponderReceiveDrop
    \/ ResponderReceiveCompletion \/ ResponderReceiveRefusal \/ ResponderIgnore
    \/ ResponderFailClosed \/ ResponderDrain
    \/ WindDownInitiator \/ WindDownResponder \/ CutConnection \/ CrashInitiator \/ CrashResponder
    \/ StrayToResponder \/ StrayToInitiator

Spec == Init /\ [][Next]_vars

FairSpec == Spec /\ WF_vars(Next)

-----------------------------------------------------------------------------
(* What each side is owed, against the ground truth. *)

\* The answer is whole at the initiator, which it is from the start when nothing is fetched.
AnswerWhole == i.applied = answerParts

\* Every push part and every drop is applied at the responder.
PushWhole == r.applied = pushParts /\ r.drops = TotalDrops

(* The pinned contracts of AntiEntropySessionState.cs. *)

\* A side wound down before the done signal has applied no part and no drop, and folded nothing.
InterruptedAppliedNothing ==
    /\ i.st = "Interrupted" => i.applied = 0 /\ ~i.dropped /\ i.partial = 0 /\ i.merges = 0
    /\ r.st = "Interrupted" => Held(r) = 0

(* A side wound down after the done signal keeps the parts it applied. A
   responder has not merged the whole context, and an initiator has only if its
   answer was whole. *)
IncompleteMergedBehindAnswer ==
    /\ i.st = "Incomplete" => (i.merges > 0 => AnswerWhole)
    /\ r.st = "Incomplete" => r.merges = 0

\* Convergence is reported at Completed and in no other state, on either role.
TerminalConverged ==
    /\ i.st = "Completed" <=> i.conv
    /\ r.st = "Completed" <=> r.conv

(* No side has merged the peer's whole context unless its incoming transfer was
   whole. Every reachable state is one that a cut can leave behind. *)
MergedOnlyWhole ==
    /\ i.merges > 0 => AnswerWhole
    /\ r.merges > 0 => PushWhole

MergedAtMostOnce == i.merges <= 1 /\ r.merges <= 1

\* An applied part is one fold in a remove-aware exchange and none in an add-only one, and a drop is none in either.
OneFoldPerPart ==
    /\ i.partial = IF RemoveAware THEN i.applied ELSE 0
    /\ r.partial = IF RemoveAware THEN r.applied ELSE 0

(* A side that completed stands behind an exchange whose every part was applied
   at both ends, and whose contexts both ends merged. *)
CompletedHoldsTransfers ==
    (i.st = "Completed" \/ r.st = "Completed") =>
        /\ AnswerWhole /\ PushWhole /\ i.dropped = localDrops
        /\ RemoveAware => i.merges = 1 /\ r.merges = 1

(* The answered completion. An initiator that says converged has been told that
   the exchange landed, and stands behind a serving end that completed with every
   transfer applied and nothing refused. *)
ConvergedBehindLanded ==
    i.conv => i.told = "landed" /\ r.st = "Completed" /\ ~r.refused /\ PushWhole

(* The serving end's half: one that says converged has accepted the completion
   frame, has applied everything its peer had to transfer and has refused none of
   it. The done signal cannot carry this, because it precedes every transfer. *)
ServingConvergedHoldsTransfers == r.conv => r.finished /\ ~r.refused /\ PushWhole

\* An exchange either end refused is converged at neither.
RefusedNeverConverged == (i.refused \/ r.refused) => (~i.conv /\ ~r.conv)

\* No end is Refused unless one of the two refused.
RefusedBehindRefusal == (i.st = "Refused" \/ r.st = "Refused") => (i.refused \/ r.refused)

(* A converged initiator never stands beside a serving end that has stopped
   short of a transfer. It follows from ConvergedBehindLanded and is stated on
   its own because it is not transient: the unanswered protocol breaks it only
   by losing a transfer for good, never by merely running ahead of the peer. *)
ConvergedNeverStranded == (i.conv /\ r.stopped) => PushWhole

\* A responder that refused applies and folds nothing more, whatever is still on its way.
RefusedAppliesNothingMore == r.refused => Held(r) = r.held

(* The turn-taking. A part and the continue frame that asks for the next one
   share one turn, so at most one of them is under way, counted over both
   directions together. *)
TurnFrames(channel) == Len(SelectSeq(channel, LAMBDA f : f.t \in {"fetch", "elements", "continue"}))
OnePartInFlight == TurnFrames(cIR) + TurnFrames(cRI) <= 1

\* The push begins only once the answer is whole.
PushBehindAnswer == i.pushed > 0 => AnswerWhole

(* No guard has rejected a frame: every frame arrives in a phase its handler
   accepts or after a refusal that has it ignored, and every completion frame's
   count agrees. That both ends are honest is AllowStray = FALSE. *)
NoHonestFrameRejected == ~i.rejected /\ ~r.rejected

(* What a state without a successor has to be. The initiator has stopped, in a
   state that ends its session, on a frame it rejected or in a crash. The serving
   end is in a state that ends its session, or has stopped in one of the other
   two ways, and unless it has stopped nothing is on its way to it. Where nothing
   can cut the exchange short, both ends are Completed or both are Refused. *)
StopsOnlyAtRest ==
    \/ ENABLED Next
    \/ /\ i.stopped
       /\ \/ i.st \in {"Completed", "Refused", "Unanswered", "Incomplete", "Interrupted"}
          \/ i.rejected \/ AllowCrash
       /\ \/ r.st \in {"Completed", "Refused", "Incomplete", "Interrupted"}
          \/ r.stopped /\ (r.rejected \/ AllowCrash)
       /\ r.stopped \/ cIR = <<>>
       /\ \/ AllowCrash \/ AllowWindDown \/ AllowCut \/ AllowStray
          \/ i.st = r.st /\ i.st \in {"Completed", "Refused"}

(* The reachability witnesses. Each denies that an end occurs, so its run is
   required to be red. The first is the drain that finds the done signal and no
   completion frame. The second is a serving end told a refusal it did not
   itself make. The last two are an end cut off between two parts of its
   incoming transfer, with the first applied and folded. *)
NobodyEndsIncomplete == r.st # "Incomplete"

NoRefusalReachesTheServingEnd == ~(r.st = "Refused" /\ ~r.refused)

NoServingEndCutBetweenParts ==
    ~(r.st = "Incomplete" /\ r.applied > 0 /\ r.applied < pushParts /\ r.partial > 0)

NoInitiatorCutBetweenParts ==
    ~(i.st = "Incomplete" /\ i.applied > 0 /\ i.applied < answerParts /\ i.partial > 0)

(* A merge that covers a transfer is sound only if that transfer is eventually
   applied by the merging side. Checked under fairness; a dead session that
   merged early violates it. *)
FoldImpliesDelivery ==
    /\ []((r.merges > 0) => <>PushWhole)
    /\ []((i.merges > 0) => <>AnswerWhole)

(* Crash-free, wind-down-free, refusal-free liveness: one session converges
   both members, with both contexts merged when the exchange is remove-aware. *)
Convergence ==
    <>(/\ i.st = "Completed" /\ r.st = "Completed"
       /\ i.conv /\ r.conv
       /\ RemoveAware => (i.merges = 1 /\ r.merges = 1))

(* Crash-free, wind-down-free liveness of the answer: every exchange that the
   initiator does not refuse itself ends there with the serving end's word, a
   landed exchange is told as converged and a refused one as refused. *)
ExchangeAnswered == <>(i.refused \/ (i.st \in {"Completed", "Refused"} /\ i.told # "nothing"))

LandedToldConverged == (r.st = "Completed") ~> (i.st = "Completed" /\ i.conv)

RefusedToldRefused == r.refused ~> (i.st = "Refused")

\* The other direction: the initiator's refusal ends the serving end Refused.
InitiatorRefusalTold == i.refused ~> (r.st = "Refused")

=============================================================================
