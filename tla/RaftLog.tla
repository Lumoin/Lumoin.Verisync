------------------------------ MODULE RaftLog ------------------------------
(*
Raft's log rules: the Figure 8 commit restriction, the persist-before-reply
obligation, and the follower's refusal to remove an entry it knows committed.
The configurations run five servers, which is the membership of the paper's
Figure 8, or four, which have the same quorum of three. The hazards can be
written at three servers as well; what the Figure 8 hazard cannot do without is a
fourth term.

Elections are abstracted to a single Elect action that raises the term and
requires the paper's election restriction against a quorum, rather than being
run message by message. That abstraction is sound for the statements of this
module, which read the leader and the logs and never a vote: the restriction is
what a real election enforces through votes, and running the votes explicitly
would only add interleavings that reach the same leader states.
RaftElection carries the message-level election, including the sender identity
the vote tally must filter, which this module does not model.

Replication gives the follower the leader's whole log in one step, on the splice
rule of RaftNode.HandleAppendEntries: a follower that lacks an entry or holds a
conflicting one ends with the leader's log, and a follower whose log already
extends the leader's is left alone, because only a conflicting term truncates.
The same step carries the leader's commit index, so the follower comes to know
committed what the leader knows committed. The probing that finds the common
prefix one index at a time is not modelled, and neither is a request that
arrives after its leader's log has grown or its term has passed.

known[s] is the prefix server s knows committed, which is RaftNode.CommitIndex
kept with the entries it covered when s learned of them. The entries are the
ghost half: they are what a later log is compared with. The index is volatile by
Figure 2, and RaftNode.FromState restores it at zero, so a crash empties it.

Durability is content rather than a length. disk[s] is the log a crash restores,
and it changes only when Persist runs, so a follower whose entries are
overwritten in memory still has the old entries on disk and does not count as
holding the new ones durably. RaftRunner.HandleEnvelopeAsync persists the whole
state before it sends the reply, which is what lets a leader read a successful
reply as an entry on that follower's disk.

The three rules are constants because the model is what says they are
load-bearing rather than tidy.

CommitRequiresCurrentTerm is Figure 8. A leader may count replicas to commit an
entry only when that entry was created in the leader's own term. Withdrawing it
lets a leader commit an inherited entry that a quorum happens to hold, after
which a server that never held it can still win an election and overwrite it.

CountsOnlyPersistedReplicas is the persist-before-reply obligation. A follower
that has appended an entry but not made it durable has answered on state it can
lose. Withdrawing it lets a commit rest on a replica that a crash rolls back,
and the committed entry then exists nowhere a later leader must carry it.

FollowerKeepsCommittedEntries is the committed-entry conflict of
RaftNode.HandleAppendEntries. A follower refuses, whole and with its log and its
commit index as they were, an append that disagrees with an entry it knows
committed. The term rule precedes the refusal, so the follower's term, role and
observed leader may still move, and this module does not model that. Withdrawing
it lets a leader that lacks a committed entry remove that entry from a server
that has it. The rule is a last line rather than part of what makes the log
safe: while the first two rules hold, every leader has every committed entry and
no follower ever refuses. It decides something only where a replica answered on
state it then lost.

What the leader does with the refusal is not modelled. RaftRunner stops sending
to a follower that refused this way until a later reply of it succeeds or the
leadership ends, which only removes steps from this model. The other refusal of
the same kind, a run of entries whose terms decrease or exceed the request's, is
not a guard here either: EntryTermsAdmissible says that no log a leader could
send is such a run.

LeaderCompleteness is the property the first two rules protect: every committed
entry is present, at the same index and term, in the log of the leader of the
current term, whichever server that is. It is the invariant the paper's Figure 8
discussion exists to preserve, and a violation of it is the point at which an
applied command can be taken back. A deposed leader that still believes it leads
is not in the module, so nothing is said of one.

The third rule protects a weaker property, which takes two statements: a server
that keeps running never loses an entry it knows committed.
CommittedEntriesStay says it of one state, where the log holds every entry the
server knows committed, and KnownCommittedOnlyGrows says it of a step, which adds
to what the server knows committed and changes none of it unless the server
restarts. Neither says anything about two servers agreeing on what is committed.
*)
EXTENDS Naturals, Sequences, FiniteSets, TLC

CONSTANTS
    Servers,                     \* The fixed cluster membership.
    MaxTerm,                     \* The highest term a leader may be elected at.
    MaxLogLength,                \* The longest log a server may hold.
    CommitRequiresCurrentTerm,   \* Figure 8: count replicas only for an entry of the leader's own term.
    CountsOnlyPersistedReplicas, \* Durability: count a replica only where the entry is durable there.
    FollowerKeepsCommittedEntries, \* Refusal: a follower refuses an append that conflicts with an entry it knows committed.
    CrashesEnabled,              \* Whether a server may lose everything it has not persisted.
    NoLeader                     \* The sentinel for a term with no leader yet.

ASSUME Servers # {}
ASSUME NoLeader \notin Servers
ASSUME MaxTerm \in Nat
ASSUME MaxLogLength \in Nat
ASSUME CommitRequiresCurrentTerm \in BOOLEAN
ASSUME CountsOnlyPersistedReplicas \in BOOLEAN
ASSUME FollowerKeepsCommittedEntries \in BOOLEAN
ASSUME CrashesEnabled \in BOOLEAN

(* The servers are interchangeable here. Every action and every invariant reads
   a server only through equality, set membership, or a cardinality over a set
   comprehension; a log entry carries the term that created it rather than the
   server that appended it; and nothing chooses a server. Permuting the
   membership therefore carries every behaviour to a behaviour and every
   invariant to itself, so quotienting by it is sound.

   The declaration covers the invariants these configurations check and
   KnownCommittedOnlyGrows, which speaks of one step at a time and reads a server
   as the actions do, so a step breaks it exactly when the permuted step does. A
   liveness property needs the declaration withdrawn, because the quotient can hide
   the temporal counterexample rather than report it.

   Init gives every server the same empty log in memory and on disk and the
   same empty committed prefix, which is closed under the permutation. A
   configuration that pinned an asymmetric
   starting state and kept the declaration would be unsound and would not
   announce itself. *)
ServerSymmetry == Permutations(Servers)

VARIABLES
    logs,          \* logs[s], the sequence of terms server s holds. The command is the term that created it.
    disk,          \* disk[s], the log server s last made durable and a crash restores.
    term,          \* The current term. Monotone, and elections are the only thing that raises it.
    leader,        \* The leader of the current term, or NoLeader.
    committedLog,  \* The prefix some leader has declared committed. Ghost state for LeaderCompleteness.
    known          \* known[s], the prefix server s knows committed since it last started.

vars == <<logs, disk, term, leader, committedLog, known>>

(* The state without what each server knows committed. A configuration may take
   it as its VIEW, which identifies states that differ in known alone, where
   LeaderCompleteness is an invariant it checks. There known[s] is always a
   prefix of committedLog, by induction over Commit and Replicate, so an elected
   leader's log agrees with it, Refuses is never true, and a commit past
   committedLog is past known as well. Nothing known can then change which steps
   are possible or what they do to the rest of the state. The view is unsound
   where LeaderCompleteness fails, and a configuration that takes it checks
   nothing about known itself. *)
WithoutKnown == <<logs, disk, term, leader, committedLog>>

Quorum == (Cardinality(Servers) \div 2) + 1

\* The term of a log's last entry, and zero for an empty log.
LastTerm(l) == IF Len(l) = 0 THEN 0 ELSE l[Len(l)]

\* Raft's election restriction: a candidate's log must be at least as up to date
\* as the voter's, by last term first and length second.
AtLeastAsUpToDate(a, b) ==
    \/ LastTerm(a) > LastTerm(b)
    \/ (LastTerm(a) = LastTerm(b) /\ Len(a) >= Len(b))

IsPrefix(short, long) ==
    IF Len(short) <= Len(long)
    THEN \A i \in 1..Len(short) : short[i] = long[i]
    ELSE FALSE

\* Whether server f counts toward a commit of index i under the leader's log.
\* The durability clause is the persist-before-reply obligation: the follower's
\* disk must hold the leader's own entries up to i, because an entry a follower
\* can still lose is not replicated for the purpose of committing. Commit keeps
\* i within the leader's log.
Counts(f, leaderLog, i) ==
    LET prefix == SubSeq(leaderLog, 1, i)
    IN
        /\ IsPrefix(prefix, logs[f])
        /\ IF CountsOnlyPersistedReplicas THEN IsPrefix(prefix, disk[f]) ELSE TRUE

\* Whether an append of the leader's log disagrees with an entry the follower
\* knows committed, whether the entry the request carries for that index or the
\* preceding entry it is anchored at.
ConflictsWithACommittedEntry(s, f) ==
    \E i \in 1..Len(known[f]) :
        IF i <= Len(logs[s]) THEN logs[s][i] # known[f][i] ELSE FALSE

\* Whether the follower refuses that append under the rules in force.
Refuses(s, f) == FollowerKeepsCommittedEntries /\ ConflictsWithACommittedEntry(s, f)


Init ==
    /\ logs = [s \in Servers |-> <<>>]
    /\ disk = [s \in Servers |-> <<>>]
    /\ term = 0
    /\ leader = NoLeader
    /\ committedLog = <<>>
    /\ known = [s \in Servers |-> <<>>]


\* A server wins the next term from a quorum whose logs it is at least as up to
\* date as. The votes themselves are not modelled; the restriction they enforce
\* is what matters here.
Elect(s) ==
    /\ term < MaxTerm
    /\ \E voters \in SUBSET Servers :
        /\ Cardinality(voters) >= Quorum
        /\ \A f \in voters : AtLeastAsUpToDate(logs[s], logs[f])
    /\ term' = term + 1
    /\ leader' = s
    /\ UNCHANGED <<logs, disk, committedLog, known>>


\* The leader appends a command of its own term. Nothing is durable until
\* Persist runs, which is what lets a crash take it back.
AppendEntry(s) ==
    /\ leader = s
    /\ Len(logs[s]) < MaxLogLength
    /\ logs' = [logs EXCEPT ![s] = Append(logs[s], term)]
    /\ UNCHANGED <<disk, term, leader, committedLog, known>>


\* A server makes what it holds durable. The whole log is written, which is what
\* RaftRunner.PersistAsync hands the host.
Persist(s) ==
    /\ disk[s] # logs[s]
    /\ disk' = [disk EXCEPT ![s] = logs[s]]
    /\ UNCHANGED <<logs, term, leader, committedLog, known>>


\* The leader brings a follower's log to its own and tells it what is committed.
\* A follower that already holds every entry the leader does keeps its log as it
\* is, longer tail included, because the splice finds no conflict, and may still
\* learn of a commit. The commit index only rises. The step is disabled where the
\* follower refuses, because a refused append changes neither the log nor what is
\* known committed, and where neither half would change anything. The follower's
\* disk is untouched until Persist runs. What it learns stops at the end of the
\* leader's log, which is below what the leader knows committed only where
\* CommittedEntriesStay fails.
Replicate(s, f) ==
    LET spliced == IF IsPrefix(logs[s], logs[f]) THEN logs[f] ELSE logs[s]
        shown == IF Len(known[s]) <= Len(logs[s]) THEN Len(known[s]) ELSE Len(logs[s])
        learned == IF shown > Len(known[f]) THEN SubSeq(logs[s], 1, shown) ELSE known[f]
    IN
        /\ leader = s
        /\ s # f
        /\ ~Refuses(s, f)
        /\ spliced # logs[f] \/ learned # known[f]
        /\ logs' = [logs EXCEPT ![f] = spliced]
        /\ known' = [known EXCEPT ![f] = learned]
        /\ UNCHANGED <<disk, term, leader, committedLog>>


\* The leader declares a prefix committed, above what it knows committed itself.
\* The first two rules gate this and nothing else. A leader that inherits an entry
\* another leader committed learns of it here, and the ghost prefix grows only
\* where the commit reaches past it.
Commit(s, i) ==
    /\ leader = s
    /\ i <= Len(logs[s])
    /\ i > Len(known[s])
    /\ (CommitRequiresCurrentTerm => logs[s][i] = term)
    /\ Cardinality({f \in Servers : Counts(f, logs[s], i)}) >= Quorum
    /\ known' = [known EXCEPT ![s] = SubSeq(logs[s], 1, i)]
    /\ committedLog' = IF i > Len(committedLog) THEN SubSeq(logs[s], 1, i) ELSE committedLog
    /\ UNCHANGED <<logs, disk, term, leader>>


\* A crash replaces the server's log with the one on its disk, forgets what the
\* server knew committed, and restarts it as a follower. The role is volatile by
\* Figure 2 and RaftNode.FromState restores a follower, so a crash of the leader
\* leaves the term without one until a fresh election. Leaving it leading would
\* let a server that lost its own uncommitted tail keep replicating and
\* committing on it, which is a state no deployment reaches.
\*
\* The guard admits only a crash that changes the log or the known prefix. Any
\* other crash could only clear the leadership. A state without a leader satisfies
\* LeaderCompleteness and allows no step that the same state with its leader
\* does not, because Elect does not require the term to be leaderless, so leaving
\* such a crash out hides no violation.
Crash(s) ==
    /\ CrashesEnabled
    /\ disk[s] # logs[s] \/ known[s] # <<>>
    /\ logs' = [logs EXCEPT ![s] = disk[s]]
    /\ known' = [known EXCEPT ![s] = <<>>]
    /\ leader' = IF leader = s THEN NoLeader ELSE leader
    /\ UNCHANGED <<disk, term, committedLog>>


Next ==
    \/ \E s \in Servers : Elect(s)
    \/ \E s \in Servers : AppendEntry(s)
    \/ \E s \in Servers : Persist(s)
    \/ \E s, f \in Servers : Replicate(s, f)
    \/ \E s \in Servers, i \in 1..MaxLogLength : Commit(s, i)
    \/ \E s \in Servers : Crash(s)


Spec == Init /\ [][Next]_vars


TypeOK ==
    /\ term \in 0..MaxTerm
    /\ leader \in Servers \union {NoLeader}
    /\ Len(committedLog) <= MaxLogLength
    /\ \A s \in Servers :
        /\ Len(logs[s]) <= MaxLogLength
        /\ Len(disk[s]) <= MaxLogLength
        /\ \A i \in 1..Len(logs[s]) : logs[s][i] \in 1..MaxTerm
        /\ \A i \in 1..Len(disk[s]) : disk[s][i] \in 1..MaxTerm
        /\ Len(known[s]) <= MaxLogLength
        /\ \A i \in 1..Len(known[s]) : known[s][i] \in 1..MaxTerm


\* The log of the current term's leader opens with the longest prefix any leader
\* has declared committed, at the same indices and terms. A leader that lacks a
\* committed entry is a leader that can overwrite it, which is the point an applied
\* command is taken back. The ghost prefix changes only when a longer one is
\* committed, and a leader about to commit something that conflicts with it breaks
\* this invariant before it commits.
LeaderCompleteness ==
    leader = NoLeader \/ IsPrefix(committedLog, logs[leader])


\* Every entry a server knows committed is in its log, at the same index and term.
\* A restart empties what the server knows, so the invariant speaks of the time
\* since the server last started and of nothing before it. It compares two parts of
\* one state, so an append that replaced the entry in both would pass it, and
\* KnownCommittedOnlyGrows is what such a step breaks.
CommittedEntriesStay ==
    \A s \in Servers : IsPrefix(known[s], logs[s])


\* What a server knows committed only grows: a step leaves every entry of it at the
\* same index and term, or empties it, which only a crash does.
KnownCommittedOnlyGrows ==
    [][\A s \in Servers : known'[s] = <<>> \/ IsPrefix(known[s], known'[s])]_vars


\* The terms of every log in memory never decrease along it and never exceed the
\* current term, so no append any leader here could send is refused for its entry
\* terms. No configuration breaks it, because it rests on no rule that a constant
\* withdraws: the term never falls, and a leader appends at the current one.
EntryTermsAdmissible ==
    \A s \in Servers : \A i \in 1..Len(logs[s]) :
        /\ logs[s][i] <= term
        /\ IF i > 1 THEN logs[s][i - 1] <= logs[s][i] ELSE TRUE


\* No follower is in a position to refuse the leader's append. It holds while the
\* first two rules do, and a configuration that withdraws the second is required to
\* break it: the state it reaches is one where an append is due to a follower and
\* refused, which is why the refusal needs no step of its own. A committed entry
\* past the end of the leader's log is no conflict, and with the refusal withdrawn
\* nothing is refused and the statement is empty.
NoFollowerRefuses ==
    \A f \in Servers : IF leader = NoLeader THEN TRUE ELSE ~Refuses(leader, f)


\* Every committed entry is on the disks of a quorum, which is what makes it
\* survive any set of crashes: a crash restores a disk and changes none. It is
\* the persist-before-reply obligation stated of the commit itself, so it fails
\* at the commit that rests on memory, and LeaderCompleteness only once a crash
\* and an election have followed. MCRaftLogVolatileCommit pins the first and
\* MCRaftLogVolatileReplicas the second.
CommittedIsDurableAtAQuorum ==
    Cardinality({f \in Servers : IsPrefix(committedLog, disk[f])}) >= Quorum

=============================================================================
