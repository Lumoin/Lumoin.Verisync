------------------------- MODULE SessionPairTraces -------------------------
(*
What two real ends of AntiEntropySession say to each other, one operator for
each scenario. This file is generated and is not edited by hand. The test
TheCommittedTracesAreWhatTheSessionsSay of SessionTraceTests writes it and
fails when the sessions say anything else. To write it again, run this from
the root of the repository:

    dotnet run --project test/Lumoin.Verisync.Tests/Lumoin.Verisync.Tests.csproj -c Debug -- --filter "FullyQualifiedName~SessionTrace" --test-parameter WriteSessionTraces=true

The test judges only that the file is what the code says. Whether the model
allows it is what the configurations of SessionPairTrace.tla check, so a file
written again counts for nothing until they have run.

A frame has the model's type and number, and after, the number of frames that
its sender had been handed when it sent the frame, the one it was handling
included. Frames of symbols are neither recorded nor counted. An end has
the fields of its role record in SessionPair.tla that can be observed from
outside the session.
*)
EXTENDS Naturals, Sequences

Said(kind, number, received) == [t |-> kind, n |-> number, after |-> received]

RecordedWhole ==
    [toResponder |-> <<
        Said("offer", 0, 0),
        Said("context", 0, 0),
        Said("done", 0, 2),
        Said("fetch", 1, 2),
        Said("drop", 1, 3),
        Said("elements", 1, 3),
        Said("completion", 2, 3)>>,
     toInitiator |-> <<
        Said("offer", 0, 0),
        Said("context", 0, 0),
        Said("elements", 1, 4),
        Said("answer", 1, 7)>>,
     initiator |-> [st |-> "Completed", conv |-> TRUE, refused |-> FALSE, rejected |-> FALSE, applied |-> 1, partial |-> 1, merges |-> 1, dropped |-> FALSE],
     responder |-> [st |-> "Completed", conv |-> TRUE, refused |-> FALSE, rejected |-> FALSE, applied |-> 1, partial |-> 1, merges |-> 1, drops |-> 1]]

RecordedParted ==
    [toResponder |-> <<
        Said("offer", 0, 0),
        Said("context", 0, 0),
        Said("done", 0, 2),
        Said("fetch", 0, 2),
        Said("fetch", 1, 3),
        Said("drop", 1, 4),
        Said("drop", 1, 4),
        Said("continue", 0, 4),
        Said("drop", 2, 5),
        Said("drop", 2, 5),
        Said("elements", 0, 5),
        Said("elements", 1, 6),
        Said("completion", 6, 6)>>,
     toInitiator |-> <<
        Said("offer", 0, 0),
        Said("context", 0, 0),
        Said("continue", 0, 4),
        Said("elements", 0, 5),
        Said("elements", 1, 8),
        Said("continue", 0, 11),
        Said("answer", 1, 13)>>,
     initiator |-> [st |-> "Completed", conv |-> TRUE, refused |-> FALSE, rejected |-> FALSE, applied |-> 2, partial |-> 2, merges |-> 1, dropped |-> TRUE],
     responder |-> [st |-> "Completed", conv |-> TRUE, refused |-> FALSE, rejected |-> FALSE, applied |-> 2, partial |-> 2, merges |-> 1, drops |-> 4]]

RecordedPushOnly ==
    [toResponder |-> <<
        Said("offer", 0, 0),
        Said("context", 0, 0),
        Said("done", 0, 2),
        Said("elements", 1, 2),
        Said("completion", 1, 2)>>,
     toInitiator |-> <<
        Said("offer", 0, 0),
        Said("context", 0, 0),
        Said("answer", 1, 5)>>,
     initiator |-> [st |-> "Completed", conv |-> TRUE, refused |-> FALSE, rejected |-> FALSE, applied |-> 0, partial |-> 0, merges |-> 1, dropped |-> FALSE],
     responder |-> [st |-> "Completed", conv |-> TRUE, refused |-> FALSE, rejected |-> FALSE, applied |-> 1, partial |-> 1, merges |-> 1, drops |-> 0]]

RecordedAddOnly ==
    [toResponder |-> <<
        Said("offer", 0, 0),
        Said("done", 0, 1),
        Said("fetch", 0, 1),
        Said("fetch", 1, 2),
        Said("continue", 0, 3),
        Said("completion", 0, 4)>>,
     toInitiator |-> <<
        Said("offer", 0, 0),
        Said("continue", 0, 3),
        Said("elements", 0, 4),
        Said("elements", 1, 5),
        Said("answer", 1, 6)>>,
     initiator |-> [st |-> "Completed", conv |-> TRUE, refused |-> FALSE, rejected |-> FALSE, applied |-> 2, partial |-> 0, merges |-> 0, dropped |-> FALSE],
     responder |-> [st |-> "Completed", conv |-> TRUE, refused |-> FALSE, rejected |-> FALSE, applied |-> 0, partial |-> 0, merges |-> 0, drops |-> 0]]

RecordedRefusedDrop ==
    [toResponder |-> <<
        Said("offer", 0, 0),
        Said("context", 0, 0),
        Said("done", 0, 2),
        Said("fetch", 0, 2),
        Said("fetch", 1, 3),
        Said("drop", 1, 4),
        Said("continue", 0, 4)>>,
     toInitiator |-> <<
        Said("offer", 0, 0),
        Said("context", 0, 0),
        Said("continue", 0, 4),
        Said("elements", 0, 5),
        Said("answer", 0, 6)>>,
     initiator |-> [st |-> "Refused", conv |-> FALSE, refused |-> FALSE, rejected |-> FALSE, applied |-> 1, partial |-> 1, merges |-> 0, dropped |-> FALSE],
     responder |-> [st |-> "Refused", conv |-> FALSE, refused |-> TRUE, rejected |-> FALSE, applied |-> 0, partial |-> 0, merges |-> 0, drops |-> 0]]

RecordedInitiatorRefuses ==
    [toResponder |-> <<
        Said("offer", 0, 0),
        Said("context", 0, 0),
        Said("done", 0, 2),
        Said("answer", 0, 2)>>,
     toInitiator |-> <<
        Said("offer", 0, 0),
        Said("context", 0, 0)>>,
     initiator |-> [st |-> "Refused", conv |-> FALSE, refused |-> TRUE, rejected |-> FALSE, applied |-> 0, partial |-> 0, merges |-> 1, dropped |-> FALSE],
     responder |-> [st |-> "Refused", conv |-> FALSE, refused |-> FALSE, rejected |-> FALSE, applied |-> 0, partial |-> 0, merges |-> 0, drops |-> 0]]

RecordedCrossing ==
    [toResponder |-> <<
        Said("offer", 0, 0),
        Said("context", 0, 0),
        Said("done", 0, 2),
        Said("fetch", 1, 2),
        Said("drop", 1, 3),
        Said("answer", 0, 3)>>,
     toInitiator |-> <<
        Said("offer", 0, 0),
        Said("context", 0, 0),
        Said("elements", 1, 4),
        Said("answer", 0, 5)>>,
     initiator |-> [st |-> "Refused", conv |-> FALSE, refused |-> TRUE, rejected |-> FALSE, applied |-> 1, partial |-> 1, merges |-> 1, dropped |-> FALSE],
     responder |-> [st |-> "Refused", conv |-> FALSE, refused |-> TRUE, rejected |-> FALSE, applied |-> 0, partial |-> 0, merges |-> 0, drops |-> 0]]

RecordedCut ==
    [toResponder |-> <<
        Said("offer", 0, 0),
        Said("context", 0, 0),
        Said("done", 0, 2),
        Said("elements", 0, 2)>>,
     toInitiator |-> <<
        Said("offer", 0, 0),
        Said("context", 0, 0),
        Said("continue", 0, 4)>>,
     initiator |-> [st |-> "Incomplete", conv |-> FALSE, refused |-> FALSE, rejected |-> FALSE, applied |-> 0, partial |-> 0, merges |-> 1, dropped |-> FALSE],
     responder |-> [st |-> "Incomplete", conv |-> FALSE, refused |-> FALSE, rejected |-> FALSE, applied |-> 1, partial |-> 1, merges |-> 0, drops |-> 0]]

Recorded(scenario) ==
    CASE scenario = "whole" -> RecordedWhole
      [] scenario = "parted" -> RecordedParted
      [] scenario = "pushOnly" -> RecordedPushOnly
      [] scenario = "addOnly" -> RecordedAddOnly
      [] scenario = "refusedDrop" -> RecordedRefusedDrop
      [] scenario = "initiatorRefuses" -> RecordedInitiatorRefuses
      [] scenario = "crossing" -> RecordedCrossing
      [] scenario = "cut" -> RecordedCut

=============================================================================
