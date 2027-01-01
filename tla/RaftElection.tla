--------------------------- MODULE RaftElection ---------------------------
(*
Raft's leader election over a fixed membership, on an asynchronous network
where a message once sent is never withdrawn, so the adversary chooses
delivery order and may redeliver anything at any time.

The module follows RaftNode and RaftRunner in src/Lumoin.Verisync.Core. It
exists first for a hazard no conventional Raft specification can express. Raft
specifications quantify messages over the server set, so every sender is a
member by construction and the question of a message from somewhere else cannot
be asked. A deployment cannot make that assumption: the sender identity arrives
from the wire, and a codec that validates field shapes does not know the
membership. Outsiders is the set of identities outside the membership that may
inject a well-formed message, and it is empty in the configurations that model
the closed cluster.

A vote request carries two identities, and the two filters read one each. The
envelope says who sent it, which the transport attests; the payload says which
candidate asks for the vote, which the sender writes. RaftNode sees the payload
alone. A vote reply carries only the envelope's identity.

FilterNonMembers is RaftNode's own defence: a request naming a candidate outside
the membership and a reply from outside it are discarded. Without it a tally
counting a reply from any sender lets a candidate reach a majority of the
membership without a majority of the membership having granted it, and two
candidates in one term each complete a quorum.

FilterBeforeTermRule is a separate constant because the two placements answer
different questions. Raft's term rule says a message carrying a higher term
makes the receiver adopt it and step down, and that rule is about the cluster
rather than about the sender, so placing the filter after it keeps the rule
universal at the cost of letting an outsider move a member's term. Placing the
filter first denies the outsider that lever and makes the term rule conditional
on membership. NoTermInflation is what tells the two apart: it holds exactly
when every member's term is zero or a term some member campaigned at.

RunnerBindsSender is the second layer, in RaftRunner.HandleEnvelopeAsync: an
envelope from outside the membership is dropped, and so is a request whose
payload names someone other than its sender. The node's filter cannot stand in
for it, because an outsider that names a member passes a test on the name. The
rule's two halves cannot be told apart here, because the only sender in this
module that names someone else is an outsider.

TallyChecksTerm and CandidacyClearsVotes keep the votes of one candidacy out of
the next one. RaftNode.ReceiveVote counts a grant only in the term it answers,
and RaftNode.StartElection clears the tally. Both need a second term to matter.

PersistsBeforeReply is the durability rule. Handling an item changes memory and
leaves what is to be sent in the outbox; Persist writes the term and the vote,
and Release sends. With the rule in force Release waits until the server owes no
write, as RaftRunner awaits the persist delegate before every send. Restart
replaces memory with the disk, as RaftNode.FromState does, and loses the role,
the tally and whatever was not yet sent.

owes is RaftNode.OwesDurableWrite: a change of the term or the vote sets it, and a
write that completes clears it. FailWrite is the other end of a write. The persist
delegate throws, the runner's loop ends, what was to be sent is dropped, and a
fresh runner goes on over the same node, whose memory is ahead of the disk. The
role and the tally stay, because the node object does. DebtOutlivesTheLoop is the
rule that the debt is the node's and stays as well. Withdrawn, the fresh runner
owes only what its own items change, so a repeated request that changes nothing is
answered on a vote no disk holds. A send that fails ends the loop too. It is not a
step here, because the messages it drops are among those that are sent and never
delivered.

Logs and AppendEntries are not modelled. Election safety follows from one vote
per term and majority intersection alone, and the election restriction that
compares logs only ever REFUSES votes, so a model without it admits every
interleaving a model with it admits and more. An AppendEntries request makes its
receiver a follower or raises its term, and grants nothing. The sender rule
covers its leader identity as it covers the candidate of a vote request, and
only the vote request is checked here. A separate module carries the log rules.

Terms are bounded by MaxTerm, which is what makes the state space finite.
Outsiders may name one term above that bound, because an outsider restricted to
terms the members can reach could not demonstrate inflation at all.
*)
EXTENDS Naturals, FiniteSets

CONSTANTS
    Servers,               \* The fixed cluster membership.
    Outsiders,             \* Identities outside the membership that may inject messages.
    MaxTerm,               \* The highest term a member may campaign at.
    FilterNonMembers,      \* Defence: the node discards a non-member candidate and a non-member's reply.
    FilterBeforeTermRule,  \* Whether the node's filter runs before the term rule or after it.
    RunnerBindsSender,     \* Defence: the runner drops an outsider's envelope and a request not naming its sender.
    TallyChecksTerm,       \* Defence: a vote counts only in the term it was granted for.
    CandidacyClearsVotes,  \* Defence: a new candidacy starts from the candidate's own vote alone.
    PersistsBeforeReply,   \* Defence: nothing is sent until the term and the vote it rests on are on disk.
    RestartsEnabled,       \* Whether a server may restart from its disk.
    WritesMayFail,         \* Whether a write may fail, after which a fresh runner drives the same node.
    DebtOutlivesTheLoop,   \* Defence: a write that failed stays owed under the runner that follows.
    InjectsReplies,        \* Whether an outsider may inject a granted vote reply.
    InjectsRequests,       \* Whether an outsider may inject a vote request.
    OutsidersNameMembers,  \* Whether an injected request may name a member as its candidate.
    Nil                    \* The sentinel for a server that has not voted.

ASSUME Servers # {}
ASSUME Outsiders \intersect Servers = {}
ASSUME Nil \notin Servers
ASSUME Nil \notin Outsiders
ASSUME MaxTerm \in Nat
ASSUME FilterNonMembers \in BOOLEAN
ASSUME FilterBeforeTermRule \in BOOLEAN
ASSUME RunnerBindsSender \in BOOLEAN
ASSUME TallyChecksTerm \in BOOLEAN
ASSUME CandidacyClearsVotes \in BOOLEAN
ASSUME PersistsBeforeReply \in BOOLEAN
ASSUME RestartsEnabled \in BOOLEAN
ASSUME WritesMayFail \in BOOLEAN
ASSUME DebtOutlivesTheLoop \in BOOLEAN
ASSUME InjectsReplies \in BOOLEAN
ASSUME InjectsRequests \in BOOLEAN
ASSUME OutsidersNameMembers \in BOOLEAN

VARIABLES
    currentTerm,  \* currentTerm[s], the latest term server s has seen.
    votedFor,     \* votedFor[s], the candidate s voted for in currentTerm[s], or Nil.
    role,         \* role[s], one of Follower, Candidate or Leader.
    votes,        \* votes[s], the identities that granted s a vote in its current candidacy.
    disk,         \* disk[s], the term and the vote server s last made durable and a restart restores.
    owes,         \* owes[s], whether server s holds a term or a vote whose write is still owed.
    outbox,       \* outbox[s], the messages s has produced and not yet sent.
    msgs,         \* Every message a member ever sent. Nothing is removed, so redelivery is always admitted.
    campaigned,   \* The terms at which some member started an election. Ghost state for NoTermInflation.
    elected       \* Every server and term that ever led together. Ghost state for ElectionSafety.

vars == <<currentTerm, votedFor, role, votes, disk, owes, outbox, msgs, campaigned, elected>>

Roles == {"Follower", "Candidate", "Leader"}

\* A quorum is a strict majority of the membership, which is what makes the
\* filter load-bearing: the count must be over members for the majority
\* intersection argument to hold.
Quorum == (Cardinality(Servers) \div 2) + 1

\* The terms an outsider may name. One above the members' bound, so that a term
\* no member campaigned at is expressible.
OutsiderTerms == 1..(MaxTerm + 1)

\* The candidates an outsider may name in a request it sends.
NamedCandidates(o) == IF OutsidersNameMembers THEN Servers \union {o} ELSE {o}

\* What outsiders can put on the wire. An outsider may send any of it at any
\* moment, so the set stands beside msgs rather than entering it one message at a
\* time: which of these were sent already is a distinction no server can observe.
Injected ==
    (IF InjectsReplies
     THEN {[type |-> "VoteReply", term |-> t, from |-> o, dest |-> d, granted |-> TRUE] :
              o \in Outsiders, d \in Servers, t \in OutsiderTerms}
     ELSE {})
    \union
    (IF InjectsRequests
     THEN UNION {{[type |-> "RequestVote", term |-> t, from |-> o, cand |-> c, dest |-> d] :
              c \in NamedCandidates(o), d \in Servers, t \in OutsiderTerms} : o \in Outsiders}
     ELSE {})

\* Whether the node acts on a message carrying this identity at all.
Admits(id) == (~FilterNonMembers) \/ (id \in Servers)

\* Whether the runner hands this message to the node.
RunnerAdmits(m) ==
    RunnerBindsSender =>
        /\ m.from \in Servers
        /\ IF m.type = "RequestVote" THEN m.cand = m.from ELSE TRUE

\* The durable pair as memory holds it.
Volatile(s) == [term |-> currentTerm[s], vote |-> votedFor[s]]

\* What an item that leaves this term and this vote in memory adds to the debt. An
\* item that changes neither adds nothing and discharges nothing.
Incurs(s, term, vote) ==
    owes' = [owes EXCEPT ![s] = @ \/ [term |-> term, vote |-> vote] # Volatile(s)]


Init ==
    /\ currentTerm = [s \in Servers |-> 0]
    /\ votedFor = [s \in Servers |-> Nil]
    /\ role = [s \in Servers |-> "Follower"]
    /\ votes = [s \in Servers |-> {}]
    /\ disk = [s \in Servers |-> [term |-> 0, vote |-> Nil]]
    /\ owes = [s \in Servers |-> FALSE]
    /\ outbox = [s \in Servers |-> {}]
    /\ msgs = {}
    /\ campaigned = {}
    /\ elected = {}


\* The runner is single-consumer: it takes up nothing new while it still has
\* something of the last item to send.
Idle(s) == outbox[s] = {}


\* What a handled item leaves to be sent. A message already sent is left out,
\* because sending it again changes nothing on a network that redelivers.
Produces(s, produced) == outbox' = [outbox EXCEPT ![s] = produced \ msgs]


\* A server becomes leader exactly when its tally reaches a quorum.
Tally(s, term, tallied) ==
    /\ votes' = [votes EXCEPT ![s] = tallied]
    /\ role' = [role EXCEPT ![s] = IF Cardinality(tallied) >= Quorum THEN "Leader" ELSE "Candidate"]
    /\ elected' = IF Cardinality(tallied) >= Quorum
                  THEN elected \union {[server |-> s, term |-> term]}
                  ELSE elected


\* A member campaigns in any role: it raises its term, votes for itself, and asks
\* every other member for a vote.
StartElection(s) ==
    /\ Idle(s)
    /\ currentTerm[s] < MaxTerm
    /\ LET t == currentTerm[s] + 1
           kept == IF CandidacyClearsVotes THEN {} ELSE votes[s]
       IN
        /\ currentTerm' = [currentTerm EXCEPT ![s] = t]
        /\ votedFor' = [votedFor EXCEPT ![s] = s]
        /\ Tally(s, t, kept \union {s})
        /\ Incurs(s, t, s)
        /\ campaigned' = campaigned \union {t}
        /\ Produces(s,
            {[type |-> "RequestVote", term |-> t, from |-> s, cand |-> s, dest |-> d] : d \in Servers \ {s}})
        /\ UNCHANGED <<disk, msgs>>


\* Whether the receiver looks at this request at all. With the node's filter
\* placed before the term rule a request naming a candidate outside the
\* membership is discarded whole; with it placed after, the term rule still runs
\* on it.
RequestVoteVisible(s, m) ==
    /\ m.type = "RequestVote"
    /\ m.dest = s
    /\ RunnerAdmits(m)
    /\ (FilterBeforeTermRule => Admits(m.cand))


\* A reply goes to the sender of the request rather than to the candidate it
\* names. A reply to an outsider reaches no member, so it is not kept.
ReplyTo(s, m, term, granted) ==
    IF m.from \in Servers
    THEN {[type |-> "VoteReply", term |-> term, from |-> s, dest |-> m.from, granted |-> granted]}
    ELSE {}


\* The term rule, then the vote.
HandleRequestVote(s, m) ==
    /\ Idle(s)
    /\ RequestVoteVisible(s, m)
    /\ m.term >= currentTerm[s]
    /\ LET adopt == m.term > currentTerm[s]
           heldVote == IF adopt THEN Nil ELSE votedFor[s]
           grant == (heldVote = Nil \/ heldVote = m.cand) /\ Admits(m.cand)
           vote == IF grant THEN m.cand ELSE heldVote
       IN
        /\ currentTerm' = [currentTerm EXCEPT ![s] = m.term]
        /\ role' = IF adopt THEN [role EXCEPT ![s] = "Follower"] ELSE role
        /\ votes' = IF adopt THEN [votes EXCEPT ![s] = {}] ELSE votes
        /\ votedFor' = [votedFor EXCEPT ![s] = vote]
        /\ Incurs(s, m.term, vote)
        /\ Produces(s, ReplyTo(s, m, m.term, grant))
        /\ UNCHANGED <<disk, msgs, campaigned, elected>>


\* A request below the receiver's term is refused with the receiver's own term,
\* and nothing of the receiver changes.
RefuseStaleRequest(s, m) ==
    /\ Idle(s)
    /\ RequestVoteVisible(s, m)
    /\ m.term < currentTerm[s]
    /\ Produces(s, ReplyTo(s, m, currentTerm[s], FALSE))
    /\ UNCHANGED <<currentTerm, votedFor, role, votes, disk, owes, msgs, campaigned, elected>>


\* Whether the receiver looks at this reply at all, on the same rule as a request.
VoteReplyVisible(s, m) ==
    /\ m.type = "VoteReply"
    /\ m.dest = s
    /\ RunnerAdmits(m)
    /\ (FilterBeforeTermRule => Admits(m.from))


\* A reply carrying a higher term forces a step-down and counts no vote. This is
\* the arm an outsider reaches when the filter sits after the term rule.
StepDownOnReply(s, m) ==
    /\ Idle(s)
    /\ VoteReplyVisible(s, m)
    /\ m.term > currentTerm[s]
    /\ currentTerm' = [currentTerm EXCEPT ![s] = m.term]
    /\ role' = [role EXCEPT ![s] = "Follower"]
    /\ votedFor' = [votedFor EXCEPT ![s] = Nil]
    /\ votes' = [votes EXCEPT ![s] = {}]
    /\ Incurs(s, m.term, Nil)
    /\ UNCHANGED <<disk, outbox, msgs, campaigned, elected>>


\* The tally. Admits is read here whichever placement is configured, because a
\* filter placed after the term rule still filters the vote itself; that is the
\* whole of the defence against a forged quorum. A higher term never reaches the
\* tally, whatever TallyChecksTerm says, because StepDownOnReply takes it.
TallyVote(s, m) ==
    /\ Idle(s)
    /\ VoteReplyVisible(s, m)
    /\ m.term <= currentTerm[s]
    /\ (TallyChecksTerm => m.term = currentTerm[s])
    /\ m.granted
    /\ role[s] = "Candidate"
    /\ Admits(m.from)
    /\ Tally(s, currentTerm[s], votes[s] \union {m.from})
    /\ UNCHANGED <<currentTerm, votedFor, disk, owes, outbox, msgs, campaigned>>


\* The runner writes the term and the vote. The two reach the disk together,
\* because the persist delegate receives the whole durable state. RaftRunner writes
\* after every envelope, whether it changed anything or not, and a write with
\* nothing owed is left out because it leaves the disk as it is.
Persist(s) ==
    /\ owes[s]
    /\ disk' = [disk EXCEPT ![s] = Volatile(s)]
    /\ owes' = [owes EXCEPT ![s] = FALSE]
    /\ UNCHANGED <<currentTerm, votedFor, role, votes, outbox, msgs, campaigned, elected>>


\* The write the server owes fails. The loop ends with nothing sent, and a fresh
\* runner takes up the same node, which keeps everything it holds in memory.
FailWrite(s) ==
    /\ WritesMayFail
    /\ owes[s]
    /\ outbox' = [outbox EXCEPT ![s] = {}]
    /\ owes' = [owes EXCEPT ![s] = DebtOutlivesTheLoop]
    /\ UNCHANGED <<currentTerm, votedFor, role, votes, disk, msgs, campaigned, elected>>


\* The runner sends what the last item produced. Several requests leave in one
\* step, because a request that is sent and never delivered covers one that was
\* not sent.
Release(s) ==
    /\ ~Idle(s)
    /\ (PersistsBeforeReply => ~owes[s])
    /\ msgs' = msgs \union outbox[s]
    /\ outbox' = [outbox EXCEPT ![s] = {}]
    /\ UNCHANGED <<currentTerm, votedFor, role, votes, disk, owes, campaigned, elected>>


\* A server restarts from its disk as a follower with an empty tally. What came
\* from the disk is durable, so it owes nothing.
Restart(s) ==
    /\ RestartsEnabled
    /\ currentTerm' = [currentTerm EXCEPT ![s] = disk[s].term]
    /\ votedFor' = [votedFor EXCEPT ![s] = disk[s].vote]
    /\ role' = [role EXCEPT ![s] = "Follower"]
    /\ votes' = [votes EXCEPT ![s] = {}]
    /\ outbox' = [outbox EXCEPT ![s] = {}]
    /\ owes' = [owes EXCEPT ![s] = FALSE]
    /\ UNCHANGED <<disk, msgs, campaigned, elected>>


Next ==
    \/ \E s \in Servers : StartElection(s)
    \/ \E s \in Servers, m \in msgs \union Injected : HandleRequestVote(s, m)
    \/ \E s \in Servers, m \in msgs \union Injected : RefuseStaleRequest(s, m)
    \/ \E s \in Servers, m \in msgs \union Injected : StepDownOnReply(s, m)
    \/ \E s \in Servers, m \in msgs \union Injected : TallyVote(s, m)
    \/ \E s \in Servers : Persist(s)
    \/ \E s \in Servers : FailWrite(s)
    \/ \E s \in Servers : Release(s)
    \/ \E s \in Servers : Restart(s)


Spec == Init /\ [][Next]_vars


TypeOK ==
    /\ currentTerm \in [Servers -> 0..(MaxTerm + 1)]
    /\ votedFor \in [Servers -> Servers \union Outsiders \union {Nil}]
    /\ role \in [Servers -> Roles]
    /\ votes \in [Servers -> SUBSET (Servers \union Outsiders)]
    /\ disk \in [Servers -> [term : 0..(MaxTerm + 1), vote : Servers \union Outsiders \union {Nil}]]
    /\ owes \in [Servers -> BOOLEAN]
    /\ campaigned \subseteq 1..MaxTerm
    /\ elected \subseteq [server : Servers, term : 1..MaxTerm]


\* Raft's election safety: at most one server is ever elected in a term. It reads
\* every election rather than the leaders standing now, because a leader that
\* restarted or moved to a higher term was still elected in the earlier one.
ElectionSafety ==
    \A e1, e2 \in elected : e1.term = e2.term => e1.server = e2.server


\* Every member's term is zero or a term some member campaigned at. This separates
\* the two filter placements: with the filter after the term rule an outsider moves
\* a member's term to one no member campaigned at. It reads the term in memory.
NoTermInflation ==
    \A s \in Servers : currentTerm[s] = 0 \/ currentTerm[s] \in campaigned


\* The vote a member holds in memory names a member or nobody. The disk only ever
\* receives a vote that stood in memory, so the durable-state restore path, which
\* refuses to load a vote naming a non-member, finds none there.
VoteNamesAMember ==
    \A s \in Servers : votedFor[s] = Nil \/ votedFor[s] \in Servers


\* A server owes a write exactly while its memory and its disk differ, so waiting
\* for the debt is waiting for the disk to hold what memory holds.
DebtIsWhatTheDiskLacks ==
    \A s \in Servers : owes[s] <=> disk[s] # Volatile(s)


\* The four predicates below are reachability witnesses and are false of the
\* guarded models. A configuration that lists one must be red, and the red is
\* what shows that the green beside it is not green for want of an election.

\* Nothing was elected.
NobodyElected == elected = {}

\* No server led a term above one it campaigned in while a grant for the earlier
\* term, from a voter outside its tally, was there to be counted.
NoLeaderBesideAStaleGrant ==
    \A s \in Servers, m \in msgs :
        IF m.type = "VoteReply"
        THEN ~(/\ role[s] = "Leader"
               /\ m.dest = s
               /\ m.granted
               /\ m.term < currentTerm[s]
               /\ m.from \notin votes[s])
        ELSE TRUE

\* No candidate restarted with its own vote intact while another server was
\* elected in the term of that vote. A follower holding a vote for itself exists
\* only through Restart.
NoElectionBesideARestartedCandidate ==
    \A s \in Servers :
        ~(/\ role[s] = "Follower"
          /\ votedFor[s] = s
          /\ \E e \in elected : e.term = currentTerm[s] /\ e.server # s)

\* No candidate was elected while a server that voted for it still owed the write
\* of that vote and had no reply left to send. Handling the request leaves a reply,
\* and Release needs the write first, so such a server exists only through
\* FailWrite.
NoElectionBesideAFailedWrite ==
    \A s \in Servers :
        ~(/\ owes[s]
          /\ Idle(s)
          /\ \E e \in elected :
                /\ e.term = currentTerm[s]
                /\ e.server = votedFor[s]
                /\ e.server # s)

=============================================================================
