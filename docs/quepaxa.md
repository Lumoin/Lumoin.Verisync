# QuePaxa: choosing the register, and operating its membership

Verisync ships two consensus registers over a single value: `QuePaxaVersionedRegister<TValue>` and the Fast
CASPaxos register. This is the choice between them, and the procedures for a QuePaxa register whose membership
changes while it serves.

## 1. Choosing between the two registers

### Semantics decide before latency does

CASPaxos applies the caller's change function inside the round — the round recovers a value, the change is
applied to that value, and the result is accepted — so intent survives contention. QuePaxa decides among
whole proposed values, so a proposer that loses has its proposal discarded and must re-read and re-propose:
`WriteAsync` is that retry loop, adopting the winner's record and recomputing the update against it, outside
the round. The two are interchangeable only for idempotent, monotone or explicitly abort-on-lose updates;
linearizable read-modify-write inside the round remains the CASPaxos registers' claim.

### What one write call guarantees

One call to `WriteAsync`, `TryWriteAsync` or `ReconfigureAsync` applies its update to the chain at most once. An
attempt that misses its quorum leaves a proposal another proposer can still carry and have decided, so a call
remembers every record it proposed. It computes the update again at a later version only when the earlier version
is known to have been decided as another record, and it reports `Committed` when the record decided there is one
it proposed, whether its own round decided it or the register learned it through `Learn` or `ReadAsync` meanwhile.
The one other `Committed` is a reconfiguration whose change asks for the membership already installed. It names the
record carrying that membership. It is reported only when no record the call proposed can still be decided: a change
that asks for nothing after an earlier attempt was left open ends as that attempt does, undecided with its record in
`Proposed`.

Every record names the attempt that proposed it. It carries its writer, the writer's `ProposerEpoch` and the lane
the attempt ran on, and a register never uses one lane twice at one version, within one call or across calls. Two
attempts that compute the same value at the same version therefore propose two unequal records, and one of them can
be decided while the other is not. A call that finds the version decided as an earlier call's record of the same
value reports `Superseded`, because its own update is not in the chain.

An attempt checks the register again before its first send, after the update has run and any hedging delay has
ended. If the register has meanwhile learned that version or a later one, the attempt sends nothing at the
closed version. It spends one attempt of the budget, and the next one recomputes from the later record. A call
with no attempt left, `TryWriteAsync` included, then reports `Undecided` with nothing in `Proposed` for that
attempt. `Attempts` counts what the budget spent, so it counts such an attempt, and `Activated` says whether any
attempt proposed.

| status | what is known | what a caller does |
|---|---|---|
| `Committed` | the record in the outcome is decided and carries the update | nothing |
| `Superseded` | the version was decided as another record, and this call's update is not in the chain | recompute from the record in the outcome |
| `Undecided` | nothing; a record in `Proposed` may still be decided later | read before calling again |
| `OutsideConfiguration` | this replica is not a member at that version, and this call's update is not in the chain | wait for a membership change |
| `Indeterminate` | the register moved past `Version` without learning its record, so the update was applied once or not at all | read, then decide |

The guarantee ends with the call. A second call remembers nothing of the first, so calling again after
`Undecided`, `Indeterminate` or an exception accepts that a non-idempotent update may be applied twice. The way
to avoid that is to resolve the first call. `Proposed` carries the records the call left open at `Version`, and
the update was applied exactly when the record decided at that version equals one of them. The comparison is over
the whole record, epoch and lane included; an equal value alone proves nothing, because another call can have
written it. It rests on the epoch rule below: a reused `ProposerEpoch` can make two attempts equal. A register and a
host keep their latest record only, so a deployment that needs that comparison keeps a history of the records it is
offered, or carries an operation identity in the value so that the committed value itself shows whether the update is
in it.

### Quorum arithmetic

| replicas | QuePaxa majority | Fast CASPaxos fast quorum | consequence |
|---|---|---|---|
| 3 | 2 of 3 | 3 of 3 | the fast quorum is unanimous and tolerates no failure |
| 4 | 3 of 4 | 3 of 4 | the quorums coincide and the contrast vanishes |
| 5 | 3 of 5 | 4 of 5 | QuePaxa's fast path survives one failure; the fast quorum then needs every survivor |
| 7 | 4 of 7 | 6 of 7 | the fast quorum reaches the second-farthest replica |

QuePaxa's per-instance leader — the register instance that wrote the previous version, derived and never
elected — commits in one round trip at the majority radius; a non-leader pays three such trips. Fast CASPaxos commits in one round
trip from any replica when uncontended but at the fast-quorum radius, falling back under contention to a
classic recovery round at the majority radius. The argument is about quorum radius, not link length.

### What was measured

A discrete-event simulation on a virtual clock, not a production benchmark: four replica counts by five
topology tiers by four writer counts, 80 cells, each swept at three arrival spreads over 2000 trials per
configuration row and re-measured at a second, disjoint seed base. Inter-region delays come from published
median profiles of one cloud provider halved to one way; the co-located and availability-zone delays are
modelling choices a real deployment's processing cost is comparable with, so the signal at those two tiers is
round structure rather than latency. A verdict is the argmin of the representative writer's p95 commit
latency, with a ten-percent band inside which the cell is published as "either" rather than as a winner. No
cell exercises a failed replica.

### Verdicts for mergeable update shapes

| tier | QuePaxa outright | Fast CASPaxos outright | either, QuePaxa preferred | either, Fast preferred | void |
|---|---|---|---|---|---|
| co-located | 8 | 4 | 24 | 12 | 0 |
| multi-az | 16 | 1 | 19 | 12 | 0 |
| multi-region | 32 | 0 | 16 | 0 | 0 |
| global | 37 | 0 | 10 | 1 | 0 |
| clustered-majority | 13 | 0 | 35 | 0 | 0 |
| all tiers | 106 | 5 | 104 | 25 | 0 |

QuePaxa is named in 210 of the 240 verdicts and Fast CASPaxos in 30, every one of the 30 at the co-located
tier, the multi-availability-zone tier, or one global cell; the five outright Fast CASPaxos wins are all at
two writers and the widest arrival spread.

### Read-modify-write

A second measurement ran a genuine read-modify-write workload over 70 of the 80 cells — the missing ten have
more writers than replicas, which cannot exist because a non-member's write reports `OutsideConfiguration`
without proposing — as 140 cell runs and 2940 measured rows, over which an oracle reading the replicas' own
values rejected no trial. Both its readings are given here, because which governs is a fact about the
workload rather than about either protocol: the inert reading is the raw argmin, which is what an idempotent,
monotone or abort-on-lose shape gets, and the retry-ceiling reading removes any QuePaxa configuration whose
measured conflict rate is above 0.10, which is what a non-mergeable shape imposes once retries are budgeted.

A QuePaxa read-modify-write conflicts whenever another writer's instance closes the version first, so under
simultaneous arrival exactly one writer of W wins and the rate sits at (W-1)/W. The 120 one-writer rows read
0.000; across the 1200 multi-writer rows the rate never falls below 0.411 and reaches 0.859, so not one sits
at or below 0.10 and the ceiling removes every QuePaxa configuration in every multi-writer cell. Of 420
verdicts pooled over both seed bases:

| inert reading names | retry-ceiling reading names | verdicts |
|---|---|---|
| QuePaxa | Fast CASPaxos | 181 |
| QuePaxa | void | 1 |
| QuePaxa | QuePaxa | 72 |
| Fast CASPaxos | Fast CASPaxos | 166 |

QuePaxa goes from 254 verdicts to 72 and Fast CASPaxos from 166 to 347, and the 72 survivors are exactly the
one-writer verdicts, 36 at each base: under the retry-ceiling reading no multi-writer verdict names QuePaxa
anywhere. Under a retry ceiling the difference is therefore a protocol switch and not a tuning knob. Raw
latency often still favours QuePaxa even so, which is why both readings are published rather than one. The
caveat runs the other way as well: of the 2940 rows, 389 carry a write that never committed inside its
attempt budget, 381 of them Fast CASPaxos rows and 8 QuePaxa rows.

### Choosing

- Idempotent, monotone or abort-on-lose updates on a placement wider than one availability zone: QuePaxa,
  named in every multi-region and every clustered-majority verdict.
- Contended, non-mergeable read-modify-write on one key: Fast CASPaxos, or move that state onto a replicated
  data type. A consensus register holds the state that must be agreed, not the state that is hot.
- One writer per key: either, since the 120 one-writer verdicts are identical under both readings.
- Co-located and uncontended, or four replicas where the quorums coincide: either, on semantics alone.

## 2. Operating a QuePaxa register's membership

### Genesis, chain identity, and the derived membership

A membership is a field of the committed record and not configuration the hosts are told: the membership
governing one version is the next membership named by the record at the version before it, so every host
holding that record derives the same recorder set, quorum, hedging order and leader without exchanging a
message. Genesis is the base case — `QuePaxaConfiguration.CreateGenesis` mints the chain identity as an
order-sensitive digest of the founding member list, carried unchanged by every later membership, and two
hosts given different genesis lists mint different identities and decline each other forever. A member of
that list is a `HostId`: the replica id, which is a role, beside the store incarnation admitted to answer for
it. The digest covers both halves, so a genesis formed over the same replicas but different stores is a
different chain. A change is an
ordinary write whose record names a different membership, decided entirely under the membership that existed
before it while the new one governs the version after, so no joint consensus is needed. `ReconfigureAsync` is
that path, and it refuses before a chain's first write because a change carries the committed value forward
and there is none: bootstrap by writing once under genesis. A change that computes a membership of another chain
is refused with an `ArgumentException` naming both chains, and nothing is proposed.

### What a host wires

Each host runs a `QuePaxaVersionedNode<TValue>` over the genesis membership and its own `HostId`, driven by
a `QuePaxaVersionedRunner<TValue>` whose loop requires a persist delegate and an `ObserveLoopEndDelegate`, which
is told how the loop ended. A host that need not survive a restart says so by passing
`EphemeralPersistence.VersionedNode<TValue>()`, and nothing it holds survives one.
The constructor is the only place a store incarnation is taken on a deployment's word, and a deployment owes
it the one its store was created under. Every later start goes through `FromState`, which refuses a snapshot written by a host other than the
one restoring it, so a restart that restates anything else -- the value the membership admits, or a replica
the store never served -- is refused rather than served. A register also requires a proposer epoch its replica
has never used on this chain, a recorder endpoint resolver, a priority source, a clock and an
attempts-per-recorder bound. Only the bootstrap leader's very first register, started under
`ProposerEpoch.First`, can commit a chain's first version on the fast path. Four seams are optional.

| optional seam | what is lost by omitting it |
|---|---|
| committed-version observer | a delayed writer cannot stand down on a version already closed, so every scheduled writer activates on its delay |
| per-member record reader | `ReadAsync` reports only what this replica already holds and cannot catch up, and its deadline argument governs nothing |
| committed-record publisher | decided records are retained but never disseminated, so the next version stays unservable until a host learns the current one by another route |
| per-member version query | `ReadReadinessAsync` refuses rather than reporting nothing, because a report of nothing is also what a silent cluster produces |

The endpoint map from member id to address is the deployment's. The register resolves each member separately
and builds its endpoint array in the membership's own order, and a member the map cannot resolve keeps its
slot: a quorum is counted over the slots built, so dropping one would shrink the majority, not reachability.

### Provisioning is two-phase

A store mints its own incarnation when it is created, and the membership admits the store rather than the
role, so a genesis list cannot be written before the stores it names exist. Create each host's empty store,
read the incarnation out of it, form the genesis list from the pairs, and only then start the hosts under
that list. The same order holds for a joiner.

The cost of getting it wrong is visible rather than silent. A host started under an incarnation the
membership does not admit declines every record request with
`ConsensusRefusal.StoreNotAdmittedForMember`, and a writer that reaches it refuses the answer instead of
counting it, so the deployment fails loudly at the first write rather than agreeing with itself twice later.

### Admitting a member

1. Create the joiner's store, read its incarnation, and provision the host with the same genesis membership
   and that `HostId`. It holds no record and is not yet a member.
2. Update the endpoint map so every member resolves the joiner and the joiner resolves everyone, before the
   change — otherwise the joiner is a member of the quorum arithmetic and of nothing else.
3. Read readiness over the membership the change would install. `ReadReadinessAsync` takes a membership, so
   the incoming side is observable while no register yet runs under it.
4. Call `ReconfigureAsync` with the delta "with this member". The write runs under the outgoing membership,
   so the joiner neither counts toward the quorum nor needs to be reachable for it to commit.
5. The joiner learns the installing record by its own catch-up read and by the writer's push, which at a
   membership boundary is addressed to the union of the deciding and the installed memberships.
6. Read readiness again, and gate the next step on a quorum of the new membership having learned that record.
   Until it holds, fault tolerance has decreased, because the quorum rose while the joiner was cold.

Grow one member at a time. Slack at a boundary is the intersection's size minus the new quorum: zero for
three to four, zero for three to five in one step with a further fault wedging progress, and (*n*-3)/2 from
odd *n* to *n*+1.

### Retiring a member

1. Stop directing client writes at the host. Draining is a client-routing act the protocol has no notion of.
2. Call `ReconfigureAsync` with the delta "without that member". The write runs under the membership that
   still includes it, so the retiring host may be counted in the quorum that removes it.
3. The retired host learns the installing record through the boundary push, computes that it is not in its
   own active membership, and declines every later record request. Its own writes then report
   `OutsideConfiguration`, spending no attempt and throwing nothing.
4. The gate: confirm through a readiness report that a quorum of the new membership, not counting the host
   being retired, has learned that record. Only then stop the host or destroy its store.

**Replacing a member's store is a retirement and an admission, and not one change.** A store carries its
incarnation for as long as its contents survive, so a rebuilt or wiped store is a different store and the
configuration naming the old one refuses it. `With` refuses an addition naming a listed replica under
another incarnation for that reason: retire the member, then admit the replacement, whether or not the
replica id is reused.

The gate is safety and not hygiene. If the host is stopped first and the remaining holders of that record
then crash, no live host serves the next instance and none can prove what the record was; there is no
documented recovery. A change to a membership disjoint from the current one is the extreme case, every holder
of the installing record being an outgoing host. Shrinking is otherwise benign: no cold members, and the
quorum falls. There is no minimum size — the library refuses only the empty membership and duplicate members,
the latter because a member listed twice would answer twice and count twice toward a quorum. A leader that
removes itself costs one leaderless instance, which is one extra round.

### Reading a readiness report

`RegisterReadiness` names every member of the membership it was measured over, in that membership's order,
with the version each one answered. Reachability is counted beside the versions because the two fail
differently: a membership answering an old version is behind, one that does not answer is unavailable, and an
operator waiting out the first would wait forever on the second. An unreachable member reports no version at
all rather than reporting that it has learned nothing, and `QuorumHasLearned` asks the quorum question of the
report rather than leaving it to be inferred. A report is separate answers and not a consistent cut, which is
what a gate needs: a host that has learned a version does not unlearn it.

Each answer is a `MemberVersionReport` naming the host that produced it, and the register refuses one that
is not the admitted host. Two refusals, because two situations: an answer from another replica is a wiring
error in the endpoint map — two routes landing on one host would let one replica fill two slots and clear a
decommission gate on fewer distinct replicas than it claims — and an answer under the right replica from
another store is the store that replaced the one being measured, reporting on the gate that would retire it.
Neither is a fault of the member. The identity is the host's own claim rather than authentication.

`ReadReadinessAsync` takes a per-member deadline, and so does the catch-up `ReadAsync`. It is a required
argument rather than a setting, because an operator's sweep and an automated gate want different patience and
neither should inherit a value nobody chose. A member that answers nothing before its deadline is reported
unreachable — the same entry a member that faults produces, because a gate asking whether a named replica has
learned a version cannot act differently on the two. The probe is raced against the deadline and not merely
told about it, so a query that never returns costs one member's entry rather than the whole report; the
abandoned query keeps running until it finishes on its own. The deadline is spent per member, so a wholly
silent membership costs it once per member. `Timeout.InfiniteTimeSpan` waits without bound and is the one way
to ask for that; zero and negative spans are refused, because a report in which nothing answered is what a
silent cluster produces and a gate cannot tell those apart.

A catch-up answer that is a record of another chain is not an unavailable member. `ReadAsync` adopts nothing
from it and fails with `ConsensusRefusal.CatchUpAnsweredByAnotherChain`, keeping what earlier members in the
same read taught it. `QuePaxaVersionedRegister.Learn` refuses such a record with an `ArgumentException`, and
`DeclinesLearn` asks the question without raising it. `Learn` may be called from any thread, concurrently with
itself and with a write in flight: the record, the membership and the leader derivation move as one value, and
only to a higher version.

Pick a deadline above the round trip a probe actually takes, remembering that a host answers a probe through
its runner and makes its state durable first, so the store's latency is inside it. This is the same
conservative tuning a timeout has always needed, and it is not the hedging delay, which may be zero and is not
a timeout at all.

### What the register reports to a monitoring system

The library publishes one meter and one activity source, both named `Lumoin.Verisync`. Subscribe with
`AddMeter("Lumoin.Verisync")` and `AddSource("Lumoin.Verisync")`; the names are a published contract and are
pinned by test against what is actually emitted.

| instrument | kind | dimensions |
|---|---|---|
| `verisync.consensus.writes` | counter | chain, write status, fast path |
| `verisync.consensus.write.attempts` | histogram | chain, write status |
| `verisync.consensus.membership.size` | gauge | chain |
| `verisync.consensus.membership.quorum` | gauge | chain |
| `verisync.consensus.probes` | counter | chain, member, probe outcome |

The fast-path rate is the write counter's own ratio rather than an instrument of its own, because a rate
computed in the library would fix the window it is averaged over. The membership gauges are recorded where a
register is built and wherever a record moves the membership, which are the only two places it changes, so a
cluster that never reconfigures still reports its size and quorum. The quorum is the membership's own
arithmetic, which is the number the procedures above reason with. The attempts histogram records what a call spent
of its budget, an attempt that stood down without proposing included.

`verisync.consensus.probes` is the one place a member that answered nothing is told apart from one that
faulted: its outcome dimension is `answered`, `faulted` or `timed_out`, where a readiness report deliberately
reports both failures as the same unreachable entry. It counts probes and not cluster state — readiness is
measured only when a caller asks for it, so a deployment that never reads readiness emits nothing here.

Two spans are raised, `verisync.consensus.write` and `verisync.consensus.readiness`, carrying what the call
established and what the report measured. A write that throws leaves its span marked an error.

### When a learned record is made durable

A host that learns under `LearnDurability.Durable` stores the record before the learn completes. One that learns
under `LearnDurability.InMemory` stores it with the first reply that depends on it, except where the learn owes a
write of its own. It owes one when the record carries another membership than the host runs under, and when its
version is not the one directly after the version the host holds. The learn then completes only once the store has
it. A skip counts because a version the host never saw can have changed the membership and the learned one changed
it back, so equal memberships across a skip do not show that nothing was installed. A host that holds no record
runs under genesis and takes version one as its next version, and any later version is a skip.

The reason is the gate that retiring a member waits on. A member that answers for the installing record must not lose it in a
restart, or the gate could clear on holders that no longer hold. A write that fails stays owed, and every later
learn makes it before completing. A learn of the next version under an unchanged membership costs no write.

A failed write also ends the runner's loop, and the host serves nothing until it runs a fresh runner over the same
node. The `ObserveLoopEndDelegate` that `RunAsync` requires is where the host says what happens then: start a fresh
runner, raise an alarm or stop. It is called once on every end, with the status the loop ended with, after the
runner has released its claim on the node and before the calls still open are completed. It runs on the thread that
ends the loop and should return promptly. If it throws, `RunAsync` reports its exception together with the one the
loop ended on.

`QuePaxaVersionedRunner.LoopStatus` says the same at any time and from any thread: it reads `Faulted` with the store's
own exception after a failed write, `Cancelled` after the runner's token stopped the loop and `Completed` after a
drained queue. Once it reads any of the three, this runner holds no claim on the node, so a fresh runner is not
refused on its account. A call that a failed loop leaves open faults with a `LoopEndedException`, whose `Status` is
that ended status and whose inner exception is the failure; one that the runner's token leaves open is cancelled.

### Restart and rejoin

A host restarts from its own durable store, restoring the node from the genesis membership, its own replica
id and the stored state. A torn snapshot refuses to start where the tear shows: a stored leader, version or
membership that disagrees with the stored record, or a register carrying a proposal of another version or
another chain, or one whose key and record name different proposers. An old record beside the empty register
of a newer instance does not show, because it is exactly the state of a host that has just learned the
old record, and neither does every mix of two registers of one instance. No rule over the stored fields can
refuse those, so the write lands whole or not at all, or the stored document is self-checking so that
a torn one is refused rather than restored.

A store that hands back an older state it once acknowledged, such as a restored backup or a write the store
reported durable and lost, is indistinguishable to the library from a healthy store, and the protocol's safety
rests on the host's store not doing that. A host whose store holds the last state it acknowledged may still be
behind the others: it starts, serves an old version, and catches up by learning. Two restore checks are membership checks: the stored active membership must agree with
the one derived from the stored record, and the stored membership must name the chain the host's genesis
names. After an outage the live membership is whatever the highest surviving record says, so the operator's
job is to find that record and get it to a quorum of the membership it names. A replica removed by mistake
rejoins by being admitted again, which is not a rollback: it joins an instance that did not exist while it
was out.

That is the recorder's side, and the register has one of its own. A register counts the lanes it proposes on in
memory, so a register built after a restart cannot know which it has already used, and a proposal from before
the restart may still be standing at a recorder. The host therefore gives every register it builds a
`ProposerEpoch` that no register of that replica has carried on that chain. The library stores no epoch and
detects no reuse. There are two ways to supply one:

- Keep a counter in the host's own store, and make the advanced count durable before the register that carries
  it proposes. A count that is advanced afterwards is reused by a crash in between.
- Mint one with `ProposerEpoch.Generate` for every register, which needs no storage. A host whose store lost its
  contents, or was restored from an older copy, cannot know its counter and mints.

`ProposerEpoch.First` is only for a register the host knows to be the first that replica ever started on the
chain. A host that cannot tell mints.

A restart costs the reserved priority until the new register's own record is decided. The leader of an instance
is the exact register instance that wrote the version before it, so a rebuilt register does not lead the
instance it restarts into, and its first write takes the ordinary phases rather than one round trip. When that
write is decided the new register leads the next version and the fast path is back. A proposal the old register
left behind can still be decided through another proposer, which reports the new register's write as superseded
by a record naming its own replica under the old epoch; the version after that record has a leader that no longer
runs, and it takes the ordinary phases too.

### What a governance layer may do to this traffic

A deployment that paces, admits, denies or drops Verisync traffic — an application-level shaper, an
admission controller, a kernel enforcer — is exercising a guarantee rather than testing one.

**Delay, denial and loss cannot cost agreement.** The protocol is safe under asynchrony, so a request that
arrives late, never arrives, or is refused before it leaves costs an attempt one recorder. What that costs is
availability. Only a quorum counted over fewer replicas than the membership names could cost agreement, and
nothing a governance layer does to traffic can shrink a membership: a member the endpoint map cannot resolve
keeps its slot precisely so a majority stays a majority of what the membership claims.

**The one thing outside the guarantee is misdelivery.** Answering one call with another call's reply is a
correlation defect rather than asynchrony, and no shaper does it, but it is worth naming as the boundary. The
register checks the instance and the answering member on every reply — including on retransmissions — and
refuses a mismatch rather than counting it.

**Shed from the record path before the dissemination path.** Both are safe to interfere with, but they cost
differently. Starving record requests slows writes. Starving dissemination leaves the next version
unservable until some host learns the current record another way, so sustained interference there wedges a
chain that remains perfectly safe. If a shaper must classify, dissemination is the class it protects.

**Interference makes readiness gates refuse, never clear.** A probe a shaper delays past its deadline or
drops reports its member unreachable, and an unreachable member does not count toward a quorum-has-learned
gate. Governance can therefore cost an operator a gate that will not open; it cannot open one that should
have stayed shut.

**The rateless tier is loss- and order-tolerant by construction.** Symbols are independent and linear over
GF(2), so a peer that loses them absorbs more and one that receives them out of order decodes the same set.
It also has no operation-level size to declare: how many symbols an exchange needs tracks the symmetric
difference, which neither side knows in advance. A shaper sizes a batch, which it can do exactly — item
width plus checksum width per symbol, times the symbol count the sender chose for that batch.

### Rules an operator can break from outside

| act | consequence |
|---|---|
| reuse a replica id across a wipe | refused rather than undetectable: the wiped store is a new store and cannot present the incarnation the membership admits, so it declines every request and no writer counts its answers. Reusing the id is free; presenting the old store's incarnation from a store that lost it is the lie nothing here can catch |
| reuse a proposer epoch for a second register of one replica on one chain, `ProposerEpoch.First` after a restart included | undetectable, and it can cost agreement: both registers propose on the same lanes, so one proposal key can name two values and one version can end with two decided records. Mint an epoch whenever the last one used is not known for certain |
| decommission before a quorum of the new membership holds the installing record | the register can be wedged, with no documented recovery |
| start two hosts from different genesis lists | different chain identities, declining each other forever; the chain never commits its first version |
| wire a catch-up reader to a host of another chain | refused: a record from that host fails the read and is not adopted, until the wiring is corrected |
| express a change as an absolute set instead of a delta | a change re-applied after losing its instance reinstates whatever the concurrent winner removed. `With` and `Without` are idempotent so that the retry is safe |
| change to a membership the caller cannot reach | safe and immediately unavailable. The library cannot evaluate reachability and does not refuse it, so the pre-flight readiness read is the operator's |
