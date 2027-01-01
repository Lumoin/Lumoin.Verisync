--------------------------- MODULE PartedTransfer ---------------------------
(*
The data plane of a remove-aware anti-entropy exchange whose transfers travel
in parts, at the level of dots and version-vector contexts. It stands for the
remove-aware exchange of src/Lumoin.Verisync.Core/AntiEntropySession.cs, and
the rule it checks is this one.

A transfer travels in ascending dot order, replica first and then counter.
After each part the receiver folds, in the same step as the entries, the
context its peer sent for every replica below the replica of the part's last
entry, and the counter of that entry for its own replica. It folds nothing for
a replica above. It folds the peer's whole context once the transfer is whole.

The members of AntiEntropySession.cs the module corresponds to are ClassifyPart,
which checks the order of a received part and separates the additions from the
tombstones (AnswerPart and PushPart), PrefixContext, which is PartFold in its
"prefix" mode, FinishReceivingAsync, which folds the whole context at the
initiator (AnswerDone), and HandleCompletionAsync, which folds it at the
responder (Complete).

Two ends hold dotted entries under a context. The initiator drops the entries
the responder has seen removed, then receives the answer to its fetch one entry
at a time, tells the responder to drop each fetched entry its own sent context
covers, then pushes one entry at a time, and the completion has the responder
fold the initiator's whole context. An exchange may be cut off after any step,
so the invariants are checked in every reachable state: each end's context
covers what the end holds, and no context covers the dot of a standing entry
its end does not hold. A completed exchange leaves both ends equal.

The initial states are all pairs of consistent ends over every set of removed
dots. Every dot is taken as issued, because a dot nobody issued behaves as one
that is removed and held by no end.

What is abstracted away:
 - A part carries one entry. A longer part applied in one step folds what its
   last entry folds, so it reaches only states the one-entry steps reach.
 - An entry is its dot. Values, items and the decoding that names the two
   differences are not modelled: the differences are read off the two ends.
 - The frames that ask for a part, the fetch itself, the drop frames and the
   done signal are not modelled. A drop may reach the responder at any later
   step before the completion, in any order.

What the module does not range over:
 - Local writes and removes during an exchange. The removed dots are fixed, and
   no new dot is issued.
 - A third replica taking part. NumReplicas bounds the dot issuers, and there
   are two ends.
 - Two sessions of one end at once.
 - A peer that breaks the rules, so no refusal is modelled.
 - The turn-taking of the frames, which SessionPair covers.
 - The add-only exchange, which has no context to fold.

Negative models are made by two constants. The rule is FoldMode = "prefix"
with Ordered = TRUE.
 - FoldMode = "full": a part folds the peer's whole context.
 - FoldMode = "wholeReplica": a part folds every replica up to and including
   the one of its last entry, to the peer's counter.
 - FoldMode = "atEnd": a part folds nothing, and the whole context is folded
   once the transfer is whole.
 - FoldMode = "partsOnly": each part folds its prefix, and the whole context is
   not folded once the transfer is whole.
 - Ordered = FALSE: the entries of a transfer arrive in any order.
*)
EXTENDS Naturals, FiniteSets

CONSTANTS
    NumReplicas,    \* The dot issuers are 1..NumReplicas, ordered as numbers.
    MaxCounter,     \* The counters are 1..MaxCounter.
    FoldMode,       \* "prefix" is the rule, and each other mode names what is folded instead.
    Ordered         \* TRUE when a transfer travels in ascending dot order.

ASSUME FoldMode \in {"prefix", "wholeReplica", "full", "atEnd", "partsOnly"}
ASSUME Ordered \in BOOLEAN

Replicas == 1..NumReplicas
Dots == Replicas \X (1..MaxCounter)
Contexts == [Replicas -> 0..MaxCounter]

Covers(c, d) == c[d[1]] >= d[2]
Covered(c) == {d \in Dots : Covers(c, d)}
Join(c1, c2) == [r \in Replicas |-> IF c1[r] >= c2[r] THEN c1[r] ELSE c2[r]]
Precedes(d1, d2) == d1[1] < d2[1] \/ (d1[1] = d2[1] /\ d1[2] < d2[2])
Least(s) == CHOOSE d \in s : \A e \in s : e = d \/ Precedes(d, e)

\* What the receiver folds once the entry of dot d has arrived from a sender whose context is c.
PartFold(c, d) ==
    CASE FoldMode = "full" -> c
      [] FoldMode = "wholeReplica" -> [r \in Replicas |-> IF r <= d[1] THEN c[r] ELSE 0]
      [] FoldMode = "atEnd" -> [r \in Replicas |-> 0]
      [] OTHER -> [r \in Replicas |-> IF r < d[1] THEN c[r] ELSE IF r = d[1] THEN d[2] ELSE 0]

\* What the receiver folds once a transfer from a sender whose context is c is whole.
WholeFold(c) == IF FoldMode = "partsOnly" THEN [r \in Replicas |-> 0] ELSE c

\* The entries of a transfer that may arrive next.
Arriving(s) == IF Ordered THEN {Least(s)} ELSE s

VARIABLES
    removed,        \* The dots some replica has removed.
    entriesI,       \* The initiator's entries.
    contextI,       \* The initiator's context.
    entriesR,       \* The responder's entries.
    contextR,       \* The responder's context.
    sentI,          \* The context the initiator sent when the exchange opened.
    sentR,          \* The context the responder sent when the exchange opened.
    phase,          \* "start", "answer", "push" or "done".
    answerLeft,     \* The fetched entries not yet delivered to the initiator.
    pushLeft,       \* The pushed entries not yet delivered to the responder.
    dropLeft        \* The dots the initiator told the responder to drop, not yet applied.

vars == <<removed, entriesI, contextI, entriesR, contextR, sentI, sentR, phase,
          answerLeft, pushLeft, dropLeft>>

\* The entry sets an end of context c can hold: every standing dot c covers, and
\* any of the removed ones it has not yet heard are removed.
EntrySets(c, gone) == {(Covered(c) \ gone) \cup x : x \in SUBSET (Covered(c) \cap gone)}

Init ==
    /\ removed \in SUBSET Dots
    /\ contextI \in Contexts
    /\ entriesI \in EntrySets(contextI, removed)
    /\ contextR \in Contexts
    /\ entriesR \in EntrySets(contextR, removed)
    /\ sentI = contextI
    /\ sentR = contextR
    /\ phase = "start"
    /\ answerLeft = {}
    /\ pushLeft = {}
    /\ dropLeft = {}

\* The decode: the initiator drops what the responder has seen removed, and the two transfers are named.
Resolve ==
    /\ phase = "start"
    /\ entriesI' = entriesI \ {d \in entriesI \ entriesR : Covers(contextR, d)}
    /\ answerLeft' = entriesR \ entriesI
    /\ pushLeft' = {d \in entriesI \ entriesR : ~Covers(contextR, d)}
    /\ phase' = "answer"
    /\ UNCHANGED <<removed, contextI, entriesR, contextR, sentI, sentR, dropLeft>>

\* One entry of the fetch answer arrives. It is a tombstone when the context the initiator sent covers it.
AnswerPart ==
    /\ phase = "answer"
    /\ answerLeft # {}
    /\ \E d \in Arriving(answerLeft) :
        /\ IF Covers(sentI, d)
              THEN /\ entriesI' = entriesI
                   /\ dropLeft' = dropLeft \cup {d}
              ELSE /\ entriesI' = entriesI \cup {d}
                   /\ dropLeft' = dropLeft
        /\ contextI' = Join(contextI, PartFold(sentR, d))
        /\ answerLeft' = answerLeft \ {d}
    /\ UNCHANGED <<removed, entriesR, contextR, sentI, sentR, phase, pushLeft>>

\* The answer is whole, and the initiator folds the responder's whole context.
AnswerDone ==
    /\ phase = "answer"
    /\ answerLeft = {}
    /\ contextI' = Join(contextI, WholeFold(sentR))
    /\ phase' = "push"
    /\ UNCHANGED <<removed, entriesI, entriesR, contextR, sentI, sentR, answerLeft, pushLeft, dropLeft>>

\* The responder applies one dropped dot. A drop folds nothing.
ApplyDrop ==
    /\ dropLeft # {}
    /\ \E d \in dropLeft :
        /\ entriesR' = entriesR \ {d}
        /\ dropLeft' = dropLeft \ {d}
    /\ UNCHANGED <<removed, entriesI, contextI, contextR, sentI, sentR, phase, answerLeft, pushLeft>>

\* One pushed entry arrives at the responder.
PushPart ==
    /\ phase = "push"
    /\ pushLeft # {}
    /\ \E d \in Arriving(pushLeft) :
        /\ entriesR' = entriesR \cup {d}
        /\ contextR' = Join(contextR, PartFold(sentI, d))
        /\ pushLeft' = pushLeft \ {d}
    /\ UNCHANGED <<removed, entriesI, contextI, sentI, sentR, phase, answerLeft, dropLeft>>

\* The completion frame: the responder folds the initiator's whole context.
Complete ==
    /\ phase = "push"
    /\ pushLeft = {}
    /\ dropLeft = {}
    /\ contextR' = Join(contextR, WholeFold(sentI))
    /\ phase' = "done"
    /\ UNCHANGED <<removed, entriesI, contextI, entriesR, sentI, sentR, answerLeft, pushLeft, dropLeft>>

Next == Resolve \/ AnswerPart \/ AnswerDone \/ ApplyDrop \/ PushPart \/ Complete

Spec == Init /\ [][Next]_vars

----------------------------------------------------------------------------

\* Every reachable state is one a cut-off can leave behind, so these hold at every cut.

\* Each end's context covers every entry the end holds.
HeldCovered ==
    /\ entriesI \subseteq Covered(contextI)
    /\ entriesR \subseteq Covered(contextR)

\* A dot a context covers and its end does not hold is a removed one, so no peer is told to drop a standing entry.
NoFalseDrop ==
    /\ (Covered(contextI) \ entriesI) \subseteq removed
    /\ (Covered(contextR) \ entriesR) \subseteq removed

\* A completed exchange leaves both ends equal.
Converged == phase = "done" => (entriesI = entriesR /\ contextI = contextR)

=============================================================================
