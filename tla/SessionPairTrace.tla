-------------------------- MODULE SessionPairTrace --------------------------
(*
A recording of two real session ends as a question to SessionPair: is there a
behaviour of the model that says exactly these frames and leaves both ends as
the code left them. The recordings are in SessionPairTraces, which a test of the
code generates and compares.

A recording is one sequence of frames in each direction, and the fields of each
end's role record that can be observed from outside the session. The model is
held to it one send at a time. A step that puts a frame on a channel is allowed
only when the frame is the next one recorded for that direction. Every step that
sends nothing is free: the decode, the local drops, the merge and a receipt with
no reply. The ground truth is free too, so TLC looks for the numbers of parts and
drops among the initial states.

What after means. Two sequences alone lose the turn-taking, because an initiator
that pushes its second part unasked says the same frames in the same order. So
each frame carries the number of frames its sender had received when it sent it.
In the code that is the number of frames, symbol frames left out, that had been
handed to the sending session, the frame whose handling sends this one included.
In the model it is the number of frames ever put on the sender's inbound channel
less those still on it after the step that sends. The two agree on a reply: the
code counts a frame before it is handled, and the responder's step that takes a
frame and answers it has taken the frame off its channel in the state the step
leads to. A frame that is queued and not taken counts on neither side.

What the counting relies on. No step of SessionPair puts more than one frame on a
channel, and none takes a frame off a channel it also puts one on, so a channel
that has grown has grown by its last frame. Frames leave a channel otherwise than
by a receipt only at a cut.

The cut. Once a channel is closed the model loses what is sent into it, and a
send that leaves no frame would pass unseen here. A cut is therefore taken only
when everything recorded has been said, it loses all that is under way, and
nothing but the two drains follows it. Wind-down, crash and the stray frame are
assumed away for the same reason.

The invariants are asked as witnesses. RecordingIsNoBehaviour denies that the
recording is a behaviour, so a red run is the behaviour itself. The edited
recordings are the controls. Each changes one number of one frame of the parted
recording and stops at that frame, so that nothing after it can be what the model
refuses. EditedRecordingIsNoBehaviour then holds of the shipped protocol and is
broken once Defect switches off the one rule the edited frame offends.
*)
EXTENDS SessionPair, SessionPairTraces

CONSTANTS
    Scenario,                 \* The name of the recording.
    Edit                      \* "none", "count" for a wrong completion count, or "unasked" for a push part sent a turn early.

VARIABLES
    sentIR,                   \* The frames the initiator has sent, which are the first of the recorded ones.
    sentRI                    \* The frames the responder has sent, which are the first of the recorded ones.

ASSUME ~AllowCrash /\ ~AllowWindDown /\ ~AllowStray
ASSUME Edit \in {"none", "count", "unasked"}
ASSUME Edit # "none" => Scenario = "parted"

Genuine == Recorded(Scenario)

\* The initiator's frames end with the last push part and the completion frame, and the responder's with its answer.
LastSaid == Len(Genuine.toResponder)
PushPartsSaid == Len(SelectSeq(Genuine.toResponder, LAMBDA said : said.t = "elements"))
UpToTheLastPart == SubSeq(Genuine.toResponder, 1, LastSaid - 1)

ToR == CASE Edit = "none" -> Genuine.toResponder
         [] Edit = "count" -> [Genuine.toResponder EXCEPT ![LastSaid].n = PushPartsSaid]
         [] Edit = "unasked" -> [UpToTheLastPart EXCEPT ![LastSaid - 1].after = @ - 1]

ToI == IF Edit = "none" THEN Genuine.toInitiator
       ELSE SubSeq(Genuine.toInitiator, 1, Len(Genuine.toInitiator) - 1)

\* An edit changes the frame it is meant for, and it does change it.
ASSUME Edit # "none" =>
    /\ Genuine.toResponder[LastSaid].t = "completion" /\ Genuine.toResponder[LastSaid].n # PushPartsSaid
    /\ Genuine.toResponder[LastSaid - 1].t = "elements" /\ PushPartsSaid > 1
    /\ Genuine.toInitiator[Len(Genuine.toInitiator)].t = "answer"

\* The frame is the recorded one, sent by an end that has received as many frames as the recording says.
Says(frame, said, received) == frame.t = said.t /\ frame.n = said.n /\ received = said.after

\* The frames an end opens with are sent before anything is received.
Opens(channel, said) ==
    /\ Len(channel) <= Len(said)
    /\ \A k \in 1..Len(channel) : Says(channel[k], said[k], 0)

TraceInit ==
    /\ Init
    /\ sentIR = Len(cIR) /\ sentRI = Len(cRI)
    /\ Opens(cIR, ToR) /\ Opens(cRI, ToI)

FollowIR ==
    IF Len(cIR') > Len(cIR)
    THEN /\ sentIR < Len(ToR)
         /\ Says(cIR'[Len(cIR')], ToR[sentIR + 1], sentRI - Len(cRI'))
         /\ sentIR' = sentIR + 1
    ELSE sentIR' = sentIR

FollowRI ==
    IF Len(cRI') > Len(cRI)
    THEN /\ sentRI < Len(ToI)
         /\ Says(cRI'[Len(cRI')], ToI[sentRI + 1], sentIR - Len(cIR'))
         /\ sentRI' = sentRI + 1
    ELSE sentRI' = sentRI

AllSent == sentIR = Len(ToR) /\ sentRI = Len(ToI)

CutLast ==
    /\ (irClosed' # irClosed) => (AllSent /\ cIR' = <<>> /\ cRI' = <<>>)
    /\ irClosed => (InitiatorDrain \/ ResponderDrain)

TraceNext == Next /\ FollowIR /\ FollowRI /\ CutLast

TraceSpec == TraceInit /\ [][TraceNext]_<<vars, sentIR, sentRI>>

(* Both ends are at rest as the code left them: the initiator has stopped, the
   responder has stopped or has nothing left to take, and every recorded field of
   either role record has its recorded value. *)
Ends ==
    /\ i.stopped /\ (r.stopped \/ cIR = <<>>)
    /\ \A field \in DOMAIN Genuine.initiator : i[field] = Genuine.initiator[field]
    /\ \A field \in DOMAIN Genuine.responder : r[field] = Genuine.responder[field]

RecordingIsNoBehaviour == ~(AllSent /\ Ends)

EditedRecordingIsNoBehaviour == ~AllSent

=============================================================================
