# Anti-entropy sessions: the limits a host sets

An `AntiEntropySession<TElement>` reconciles two replicas over one connection. The initiator absorbs coded symbols
until the difference decodes, fetches what it lacks and pushes what the peer lacks; the responder streams the
symbols and answers. This is how an exchange runs, what a host supplies to it and chooses for it, and how a session
ends.

A session is add-only by default. It is remove-aware when it is constructed with a local causal context, and then
both sides exchange their contexts and propagate observed removes. Both ends of a connection use the same mode.

## 1. The exchange

| order | frame | from | when |
|---:|---|---|---|
| 1 | `offer` | each side | At the start of `RunAsync`. |
| 2 | `context` | each side | Right after the offer, in a remove-aware session. |
| 3 | `symbols` | responder | One run for each `TriggerBatchAsync` of its host, in one or more frames, until the done signal arrives. |
| 4 | `done` | initiator | The difference has decoded. |
| 5 | `fetch` | initiator | One frame for each part of the items it lacks. |
| 6 | `elements` | responder | One frame for each part of the answer to the whole fetch. |
| 7 | `drop` | initiator | After it has applied an answer part that held entries it had observed and removed. |
| 8 | `elements` | initiator | One frame for each part of the push, after the whole answer. |
| 9 | `completion` | initiator | Directly after its last transfer. |
| 10 | `completionAnswer` | responder | The exchange landed. A refusal travels in the same frame, from either side, at any earlier point. |

A `continue` frame goes the opposite way to a transfer and asks for its next part. It carries nothing, and in the
JSON codec it is `{"type":"continue","payload":{}}`.

After the done signal the exchange moves in one direction at a time. The initiator calls its difference resolver,
applies the drops the resolver found for this side, and then sends the fetch. An initiator that lacks nothing goes
from there to the push, and one with nothing to push goes to the completion frame.

### Runs of symbols

A responder streams symbols only when its host calls `TriggerBatchAsync`, and each call says how many symbols the run
has, at least one. The runs of an exchange may differ in width: a host can start narrow, for a small difference, and
widen while no done signal arrives. The initiator needs no notice of a width, because each `symbols` frame names the
index of its first symbol and the next one goes on where it ended.

A run is one frame when the frame fits the channel, and several consecutive frames when it does not; see
[the frame limit](#5-part-size-and-the-frame-limit). A responder built over an enumeration makes one pass over its
snapshot for each run, and an initiator built over one makes a pass for each frame it receives.

The `symbolCapacityHint` of both session constructors is not a width. It is the number of symbols whose cells the
encoder and the decoder reserve in advance, at least one, and they grow past it as needed.

### Parts

A fetch, the answer to it, and a push each travel in parts. A `fetch` frame and an `elements` frame each carry a
boolean `last`, true on the final part of its transfer. The receiver of any other part asks for the next one with a
`continue` frame, so one part is in flight at a time. In an answer it sends that `continue` after the drops of the
part. The responder starts its answer only when it has the whole fetch, and the initiator starts its push only when it
has the whole answer.

The completion frame carries the number of transfer frames the initiator sent: the parts of its push and its drop
frames. A responder whose own count differs throws `PeerProtocolException` with `TransferCountMismatch` and folds
nothing more.

### What a remove-aware part folds

The entries of an answer and of a push ascend by dot: the replica id first, compared as unsigned bytes, and then the
counter. With each part the host receives, in one call, the entries to add and the part of the peer's context the
part accounts for, which is taken from the part's last entry:

- the peer's whole entry for every replica ordered below that entry's replica,
- that entry's counter for its own replica, and
- nothing for a replica above it.

The peer's whole context is merged exactly once on each side, through `mergeContext`, when that side's incoming
transfer is whole: on an initiator after the last part of the answer, or after the decode when it fetches nothing,
and on a responder at the completion frame. A drop folds no context.

The host therefore never holds a context that covers an entry which has not arrived. An exchange that is cut off
between two parts keeps what it applied, and the next exchange does not transfer the entries it added again. An
add-only transfer travels in the same parts, with no order by dot and no fold.

## 2. What the host supplies

`RunAsync` takes the host's delegates. It calls them from its single loop, so they need no synchronization between
themselves. The entries and dots a session asks for are read from the snapshot it pinned, which must stay readable for
as long as the exchange runs, also while the host applies to its replica what the same exchange brings.

| parameter | delegate type | needed by | what it does |
|---|---|---|---|
| `send` | `SendReconciliationEnvelopeDelegate<TElement>` | both roles, both modes | Sends one envelope. Throws `MessageTooLargeException`, having written nothing, for one that does not fit a frame. |
| `resolveDifference` | `ResolveReconciliationDifferenceDelegate` | initiator | Splits the decoded items into the items to fetch, the items to push, and, when remove-aware, the dots to drop here. It reads no values. |
| `readEntries` | `ReadReconciliationEntriesDelegate<TElement>` | both roles, both modes | Returns one place for each item of one part of an answer or a push, in the order given: the entry, or `null` for an item the snapshot does not hold. |
| `readItemDot` | `ReadReconciliationItemDotDelegate` | both roles, remove-aware | Returns the dot of a held item without reading its value, or `null` for an item the snapshot does not hold. No two items share a dot. |
| `readElementDot` | `ReadReconciliationElementDotDelegate<TElement>` | both roles, remove-aware | Returns the dot an element carries, as it is. |
| `applyElements` | `ApplyReconciliationElementsDelegate<TElement>` | both roles when remove-aware; a side that receives entries when add-only | Adds the entries of one part and folds `foldContext`, in one durable step. The list can be empty while the context still advances. |
| `applyDrops` | `ApplyReconciliationDropsDelegate` | both roles, remove-aware | Removes the present entry of each dot and leaves the context as it is. A dot no longer held is not a fault. |
| `mergeContext` | `MergeReconciliationContextDelegate` | both roles, remove-aware | Folds the peer's whole context. |

A delegate that a remove-aware session or an initiator needs and does not get makes `RunAsync` throw
`ArgumentNullException`, as does a missing `send` or `readEntries`. An add-only session that receives entries without
an `applyElements` throws `InvalidOperationException`.

### Whose fault a failure is

A defect of this host ends `RunAsync` with an `InvalidOperationException`:

- a resolver that returns `null`, or local drops in an add-only session,
- an entries reader that returns `null`, the wrong number of places, entries out of order, or a `null` place for an
  item this side is known to hold,
- an item dot reader that returns `null` for an item this side resolved to push, a malformed dot, or one dot for two
  items, and
- an element dot reader that returns no dot or a malformed replica, or, for an element about to be sent, a dot that is
  not the one its item has.

What the peer gets wrong ends it with a `PeerProtocolException`, whose `Violation` names the rule. The session decides
which answered entries are tombstones, those whose dot the context it was built with covers, and it checks every dot
it receives. These are the rules of the transfers:

| violation | what the peer did |
|---|---|
| `TransferOutOfOrder` | Sent an entry whose dot is not strictly above the previous entry's, within a part or across parts. |
| `PushCoveredByContext` | Pushed an entry whose dot the context this side sent already covers. |
| `FetchNamesUnheldItem` | Fetched an item this side does not hold, or more items than the session was built with. |
| `FetchNamesItemTwice` | Named one item in two parts of a fetch. |
| `ElementDotOutsideContext` | Sent an entry whose dot counter is below one or above what the peer's own context has for that replica. |
| `FetchAnswerMismatch` | Answered with an item that is not outstanding, or set `last` on the wrong part. |
| `DropNamesUnservedEntry` | Named a dot of no entry served to it; see [Drops](#7-drops). |
| `OutOfTurn` | Sent a frame the role, mode, or phase does not allow, such as a `continue` that no part waits for. |

An add-only session holds a fetch to the item width and to the number of items it was built with. It reads no dots,
so an item it does not hold is found when the part of the answer it belongs to is read: the `null` place its
`readEntries` returns is the peer's `FetchNamesUnheldItem`. Earlier parts of that answer may already have gone out.

## 3. The symbol limit

`maxAbsorbedSymbols` is a required argument of both session constructors, and `MaxAbsorbedSymbols` reads it back.
Without a limit, a peer whose symbols never decode would grow the initiator's memory for as long as it streams. A
responder absorbs nothing, so on that side the value has no effect.

### What a difference costs

The number of symbols follows the difference, not the sets: count the items held by one side only, on either side.
These are the means of ten seeded trials for each difference *d*, over 32-byte items, from
`dotnet run --project test/Lumoin.Verisync.Benchmarks -c Release -- --reconciliation-overhead`.

| difference *d* | mean symbols | symbols per item |
|---:|---:|---:|
| 1 | 1.0 | 1.0 |
| 2 | 2.7 | 1.4 |
| 4 | 8.1 | 2.0 |
| 8 | 14.6 | 1.8 |
| 16 | 27.8 | 1.7 |
| 64 | 95.9 | 1.5 |
| 256 | 358.2 | 1.4 |
| 1024 | 1403.3 | 1.4 |

A large difference takes roughly 1.35 to 2 symbols per item. A small one varies more from one set of items to the
next, so a single exchange can need several times its mean.

### Choosing the value

1. Decide the largest difference *d* the host is willing to reconcile in one session.
2. Allow twice that, and add a floor of some tens of symbols for the small differences: `2 * d + 64`, for example.
3. Check the memory it admits. Each absorbed symbol costs a local cell and a decoder cell, each the contract's item
   width plus its checksum width, and the decoder keeps every item it recovers.

A host that accepts differences of up to 1024 items sets `2 * 1024 + 64 = 2112`. Under
`ReconciliationContract.ContentHashDefault`, with 32-byte items and 8-byte checksums, the cells then hold
`2112 * 2 * 40` bytes of symbols, about 169 kB. The memory behind them is larger: each of the two cell stores doubles
its capacity as it grows, so it rents for the power of two at or above the count, here 4096 cells and
`4096 * 2 * 40` bytes, about 328 kB in all. While a store grows it also holds the half it is moving out of. The items
recovered come on top.

The formula is a margin over the measured means, not a bound. Over 78,200 random differences of the sizes in the
table, 9 needed more than `2 * d + 64` symbols, all of them between 2 and 64 items; the longest took 179 symbols for
8 items. A larger floor makes those rarer at little cost in memory. The symbols are a function of the two sets and the
contract, so repeating a session over the same sets under the same limit fails the same way.

### What happens at the limit

A difference that decodes within the limit completes, even when the frame that finishes it reaches past the limit.
Otherwise the first symbol past it ends `RunAsync` with a `PeerProtocolException` whose `Violation` is
`SymbolLimitExceeded`, and the session has already returned everything it rented. The host then closes the
connection. For a peer that is honest and only far behind, raise the limit or transfer the state whole.

## 4. The counter advance limit

`maxCounterAdvance` is a required argument of both session constructors, beside `maxAbsorbedSymbols`, and
`MaxCounterAdvance` reads it back. It applies to a remove-aware session on both roles. An add-only session exchanges
no context and no drops, so there the value has no effect.

A causal context holds one 64-bit counter per replica, and a merge keeps the larger of two counters. A counter
therefore never goes down, and the merge passes it on to every replica that merges later. Without a limit, a peer that
sends one context with a counter at `long.MaxValue` would leave every replica of a sequence unable to insert, because
an insert mints one past the largest counter, and would leave the replica it named unable to write at all.

### What is measured

The advance is the peer's largest counter minus the largest counter of the local context, or zero when the peer's is
not larger. It is `VectorClock.CounterAdvance`, and the session measures it for the peer's context, when it arrives.
Every context a session hands its host is that context or a part of it. A received entry's dot must lie within it, and
a received drop may name only dots this side holds and served; see [Drops](#7-drops).

The local context is the one the session was constructed with. Holding the maximum holds every entry, whether it names
a known replica or an invented one: after an accepted context no counter is above the local maximum plus the limit.

A single entry may rightly jump by more than the number of operations its replica performed. A replica that inserts
into a sequence for the first time takes a counter one past the largest it has seen, so its entry goes from zero to
that value. `VectorClock.EntryAdvance` measures the largest jump of one entry, for a host that wants to log it; the
session does not refuse on it.

### Choosing the value

No operation of the library's own types raises the largest counter by more than one. A host that builds its own
context may take a run of counters for one change, one for each entry, and such a change raises the largest counter by
the number of its entries. The limit must therefore exceed the number of counters the other members can take while
this member is out of contact. Choose it from the group's highest write rate and the longest absence the host is
willing to reconcile rather than replace.

The session measures the advance once, for the peer's whole context. A peer further ahead than the limit is refused;
its context is not taken in steps. A bulk load that takes a counter for each entry is one advance of that many.

1. Multiply the highest rate of writes, over the whole group, by the longest absence. Where a write takes a run of
   counters, count entries and not writes.
2. Allow a generous multiple of that. A limit set too low refuses honest peers.
3. Check what is left to an attacker. A peer needs at least `(long.MaxValue - c) / limit` accepted contexts to take a
   counter from `c` to the end of the range, because each raises the maximum by at most the limit.

A group that writes 100 times a second and reconciles absences of up to 30 days performs about 2.6 * 10^8 operations
in that time. A limit of 2^32, about 4.3 * 10^9, leaves a margin of 16.

| limit | accepted contexts to the end of the range | time at 1000 accepted contexts a second |
|---:|---:|---:|
| 10^6 | 9.2 * 10^12 | 292 years |
| 2^32 | 2.1 * 10^9 | 25 days |
| 2^40 | 8.4 * 10^6 | 2.3 hours |

The limit slows the attack to that rate and does not end it. A host that sees one peer advance the counters near the
limit in session after session has evidence of a hostile peer, and removes it.

A member that joins with an empty context sees the group's whole history as one advance. Give it a full state from a
donor it trusts instead of raising the limit. The same holds for a member that was away longer than the limit allows.

### What happens at the limit

A context at the limit is accepted. One past it ends `RunAsync` with a `PeerProtocolException` whose `Violation` is
`CounterAdvanceExceeded`, before any host delegate sees it, and the session has already returned everything it rented.
Nothing of a refused context is merged, and local writes continue as before.

### What the host checks itself

The session guards only what it can read. These paths are the host's:

- **What an element holds besides its dot.** The session reads an element's dot through `readElementDot` and holds it
  to the peer's context. Anything else the element carries is opaque to the session, and the apply delegate checks it.
- **State merged outside a session.** `VectorClock.Merge` and the `Merge` of `OrSet<T>`, `MvRegister<TValue>`,
  `Rga<TValue>`, `OffsetAnchoredSequence<TValue>`, and `CheckpointedSequence<TSequence, TValue, TAnchor>` are joins and
  accept every state. Before merging a state from a peer, call `VectorClock.EnsureAdvanceWithin` on the local context
  with the peer's. One unbounded merge can end local inserts for the whole group, and there is no operation that undoes
  it.
- **Timestamps.** An `LwwRegister<TValue>` carries a wall-clock timestamp instead of a counter, and its `Merge` accepts
  every one. Before merging a register from a peer, call `LwwRegister<TValue>.EnsureAdvanceWithin` with the peer's
  register, a current reading of the local clock, and a bound above the largest clock difference in the group.
- **State adopted whole.** `CheckpointedSequence<TSequence, TValue, TAnchor>.Adopt` starts from the donor's counters, so
  it is only as safe as the donor.
- **Tallies.** The counts of a `GCounter` or a `PNCounter` are amounts rather than events, so the library knows no
  honest bound for them. A host that merges them from a peer applies a limit from its own domain.
- **The replica's own entry.** Only this replica advances its own counter, so a peer that shows a larger one for it is
  forging, or this replica was restored from an older state. The session knows neither the local replica identifier nor
  the live counter: its context is the one it was constructed with, and an honest peer can hold a newer operation that
  reached it through another session. In `applyElements` and `mergeContext` the host compares the context's entry for
  its own replica with its live, durable counter before it applies anything. If the peer's is larger the host refuses,
  and if it cannot rule out a restore, it takes a new `ReplicaId`, because continuing with the old one could mint a dot
  that is already in use.

## 5. Part size and the frame limit

Every message of a session is one frame, and a frame has to fit the maximum frame length of the channel it is written
to. That limit is a parameter of the channel: `maxFrameLength` on `MessageChannelWriter<TMessage>` and on the peer's
reader, which must agree. It is `MessageChannel.DefaultMaxFrameLength`, 16 MiB, unless the host sets it.

### The part size

`maxTransferPartEntries` is a required argument of both session constructors, at least one, and
`MaxTransferPartEntries` reads it back. It is the most entries one frame of a transfer this side sends may hold: items
in a part of its fetch, entries in a part of its answer or push, dots in a drop. It does not limit what the peer sends
in one frame; the reader's maximum frame length does that.

A part the channel reports as too large, with `MessageTooLargeException` and nothing written, is halved and sent
again, and the smaller size holds for the rest of the exchange. A single item, entry, or dot that does not fit ends
the exchange as [below](#a-frame-that-does-not-fit).

### Choosing the value

Every part after the first costs one round trip, so choose the largest value whose entries are expected to fit the
frame limit. A value that turns out too large costs only the failed sends. The session reads the values of one part at
a time, so the value also limits how much of its own values a side holds for a transfer. Where values vary in size,
estimate from the large ones. The difference itself stays in memory as items and dots whatever the part size.

In the JSON codec a 32-byte item in a fetch takes 67 bytes, so the default frame limit admits a fetch part of about
250,000 items. An elements frame carries each item together with its element, so the elements' own size is usually
what decides.

### The width of a symbols frame

A run of symbols the channel reports as too large is halved in the same way. The same symbols go out again in
consecutive frames of half the size, halved again as needed, and the smaller size holds for every later run of the
exchange, so a wider run then takes several frames. The size found for symbols and the one found for parts are
separate. The frames of a run follow each other without a `continue`, so a split run costs the failed sends and no
round trip.

### A frame that does not fit

The frame limit bounds the number of replicas a context can name, the width of one symbol, and the largest single
entry, not the size of a difference. A causal context is one frame and is not split. When it does not fit, or when a
frame of one symbol, item, entry, or dot does not, the session

1. sends the peer a refusal in place of the frame,
2. ends at `AntiEntropySessionState.Refused`, and
3. throws `ReconciliationTransferTooLargeException`, which names the item count, the frame length that was reached,
   and the maximum that was configured. Serializing stops at the limit, so the whole frame can be longer than the
   length named.

A peer that receives the refusal also ends at `Refused`, with the same words in `Refusal`. The refusal can be lost,
because the connection may fail before it is sent or read. The peer then ends at the state its own wind-down gives,
and `IsConverged` stays false. The host may raise `maxFrameLength` on its writer and on the peer's reader, or use a
smaller value where one entry is too large. A responder's answer to a completed exchange is the one frame this does not
hold for. An answer that says the exchange landed is not turned into a refusal, so the responder throws and stays
`Completed`, and the initiator ends `Unanswered`.

The exception comes from a send delegate that throws `MessageTooLargeException`, as `MessageChannelWriter<TMessage>`
does; a host with a transport of its own throws the same type.

## 6. Refusals and how a session ends

A refusal is a `ReconciliationCompletionAnswer` that carries words. It is sent by

- a responder whose host threw `ReconciliationRefusedException` from `applyElements`, `applyDrops`, or `mergeContext`,
- a responder that receives a well-formed offer of another contract, which then throws `PeerProtocolException` with
  `ContractMismatch`, and
- either side that has a frame which does not fit.

A side that receives one in any phase before its end finishes at `Refused` and does not converge. The codecs
decode an offer of another contract like any other, so the answer is the session's over every codec; they refuse
only malformed bytes.

A delegate that refuses does so before it applies or folds anything of what it was handed. A responder then answers at
once, hands its host nothing further, and ignores the initiator's later frames; its `RunAsync` goes on until the host
calls `Complete`. Parts it applied earlier stay. On an initiator the exception propagates out of `RunAsync` like any
other delegate failure and ends the run. No refusal is sent, so the responder learns of the end from the connection.

### Terminal states

| state | side | what happened | what it means for the next exchange |
|---|---|---|---|
| `Completed` | both | The completion frame arrived and everything it counts landed. `IsConverged` is true here and nowhere else. | It finds only what changed since the sets were pinned. |
| `Refused` | both | One side refused, and `Refusal` holds the words. | What was applied stays. The rest is reconciled again, and fails again while the cause remains. |
| `Unanswered` | initiator | The completion frame was sent and the answer never came. The initiator has applied and folded its whole incoming transfer. | It reconciles whatever the responder did not receive. |
| `Incomplete` | both | The session was wound down after the done signal and before the completion frame. | The parts that arrived are applied and folded; the rest is reconciled. |
| `Interrupted` | both | The session was wound down before the done signal. | Nothing was applied and nothing folded, so it starts from the same difference and any later writes. |

A responder's host calls `Complete` when the connection delivers nothing more, not on the done signal, where it would
end the session `Incomplete`. An initiator ends by itself at `Completed` or `Refused`; its host calls `Complete` when
the connection fails, and an initiator still resolving then ends `Incomplete`. A run that throws is not wound down, so
`State` stays where the failure left it.

An initiator sends its offer without waiting for the responder's, and the two cross. On a mismatch it may therefore
read the responder's own offer first and report `ContractMismatch` from that, without reading the refusal.

## 7. Drops

In a remove-aware session an entry one side holds and the other has observed and removed is dropped. The initiator
finds its own such entries through `resolveDifference` and drops them right after the decode, with no frame.

The responder's such entries arrive in the answer to the fetch. The session separates them as tombstones, applies the
rest of the part, and sends their dots in a `drop` frame, which asks the responder to remove them too. An honest drop
therefore names only dots of entries the responder served in the same exchange.

The responder holds every drop to that. It records the dot of every entry it has sent, and a drop that names any other
dot ends `RunAsync` with a `PeerProtocolException` whose `Violation` is `DropNamesUnservedEntry`, and none of it
reaches the `applyDrops` delegate. A drop that arrives when no entry was served is refused the same way. A refused
drop does not undo a part applied earlier in the session.

## 8. Cancelling a write

A token passed to `MessageChannelWriter<TMessage>.WriteAsync` belongs to the connection, not to one message. A write
that is cancelled or fails once part of its frame is committed leaves a torn frame, and nothing after it could be
read. The writer is then faulted: every later write throws `MessageChannelFaultedException` with the first failure
as its inner exception, and nothing more is sent. A token that is already cancelled before the first byte leaves the
writer usable, as does a message that is too large or does not serialize.

A session passes the token of `RunAsync` to its send delegate, so cancelling a run ends the channel it wrote to. Open
a new connection for the next session.

A flush cancelled through `PipeWriter.CancelPendingFlush` ends the channel the same way, and the write throws
`OperationCanceledException`.

One write runs at a time. A write that starts before the last one has finished throws `InvalidOperationException` and
leaves both the other write and the writer as they were. A session awaits each of its sends, so it needs nothing more;
a host with several senders on one connection puts its own queue or lock in front of the writer.

The writer's constructor takes the `MemoryPool<byte>` its serialization buffer is rented from. Each write returns the
rental before it flushes, so a write that waits on a slow peer holds none of the pool's memory.

## 9. The inbound queue

`SubmitAsync`, `SubmitAndWaitAsync` and `TriggerBatchAsync` put work on a queue without a bound, and `RunAsync` consumes
it. The task of `SubmitAsync` completes when the envelope is queued, so awaiting it does not slow down the loop that
reads the connection. The task of `SubmitAndWaitAsync` completes when `RunAsync` has finished handling the envelope, and
a host that has to bound the memory a fast peer can take uses it:

- **One frame.** The loop that reads the connection awaits each call before it reads the next frame.
- **A window of N frames.** The loop keeps the tasks of its calls, and while N of them are unfinished it awaits one
  before it reads on.

The token of `SubmitAndWaitAsync` cancels the enqueue and the wait, and not the handling. A frame whose wait was
cancelled after it was queued is still handled, and until then it still counts against the memory.

A host that wires two sessions directly together in one process, with the `send` delegate of one calling the submit of
the other, uses `SubmitAsync` inside that delegate. A loop does not handle its next envelope until its `send` returns,
so with `SubmitAndWaitAsync` there each loop would wait for the other. For the same reason no delegate of a session
awaits `SubmitAndWaitAsync` on that session.

A session is spent once `RunAsync` has ended, whether it returned, faulted, or was cancelled. What was queued is
discarded, and every later submission faults with `ChannelClosedException`, as it does after `Complete`. A wait on an
envelope that was discarded faults with the same exception, and so does the wait on the envelope whose handling ended the
session, with the cause as its inner exception. Disposing a session that never ran has the same effect on its queue. A
loop that feeds a session from a connection takes that exception as the end of its work.

Disposing a session while `RunAsync` is still going closes its queue as `Complete` does and releases nothing. The run
returns the session's memory to the pool when it ends, so a shared pool has to outlive the run. A session disposed
before any run refuses a later `RunAsync` with `ObjectDisposedException`.

## 10. The coded symbols

A coded symbol, `ReconciliationSymbol`, has two fields. `Sum` combines the bytes of the items that map to the symbol,
and `Checksum` combines the checksums of the same items, both by exclusive-or. A symbol carries no count of its items.
A host that keeps a prefix of its set's symbols as cells of its own can hold them up to date by the rules below.

### The law

- The symbol-wise combination of the streams of two sets is the stream of their symmetric difference.
  `ReconciliationSymbol.Combine` combines two symbols of one index.
- For two sets that share no item, that is the stream of their union.
- Folding one item's contribution into the cells of a set adds the item when the set lacks it and removes it when the
  set holds it. Both are the same operation.

The fold does not see a broken precondition. An item folded in to be added while the set already holds it leaves the
set without it, and an item folded in to be removed while the set lacks it adds it. Neither raises anything, so the
host makes sure that each item it adds is absent and each item it removes is present.

### The cells of one item

Which cells an item maps to is a function of the item's bytes alone, and not of the contract or its key. The checksum
is SipHash-2-4 of the item's bytes under the contract's key, truncated to the contract's checksum width. A host
computes the contribution of one item to the cells below a prefix length with these public members:

1. `ReconciliationChecksum.Compute` with the contract's `ChecksumKeyLow` and `ChecksumKeyHigh`, and
   `ReconciliationChecksum.Write` into a buffer of `ChecksumWidth` bytes.
2. `ReconciliationIndexWalk.Start` with the item, whose position is at index zero, and `ReconciliationIndexWalk.Next`
   for each further index, for as long as `Index` is below the prefix length.
3. `ReconciliationXor.Fold` at each of those indices, once for the item's bytes into the cell's sum and once for the
   truncated checksum into the cell's checksum.

The walk, the checksum and the encoder's stream are pinned byte for byte by vectors in the test suite.

### The format number

`ReconciliationContract.SymbolFormat` numbers the form of the coded symbols: which cells an item maps to, how its
checksum is computed, and how a symbol is laid out in lent memory. It is 1. A later version of the library may change
any of the three, and it changes the number when it does.

- A host that keeps cells at rest stores the number beside them. When the number it stored differs from the library's,
  it builds the cells anew from its set. The number is read when the host runs: it is a property, not a constant.
- The key check of an offer is computed over an input that names the number. Two peers of different numbers refuse
  each other at the offer, as two peers of different keys do, with `ContractMismatch`.

### Symbols in lent memory

A host can move symbols through memory of its own instead of through `ReconciliationSymbol` objects. A symbol there is
the bytes of its sum, `ItemWidth` of them, followed by the bytes of its checksum, `ChecksumWidth` of them.
`ReconciliationContract.SymbolWidth` is the two together. A run is consecutive symbols with nothing between them.

- `CopySymbolsTo` of `ReconciliationEncoder` and `ReconciliationSnapshotEncoder` writes a run of produced symbols.
  `Produce` of either produces a run without handing it out.
- `ReconciliationXor.Fold` combines two runs of the same indices, over their whole length at once.
- `ReconciliationDecoder.Absorb` takes the sum and the checksum of one combined symbol. `CopyDecodedItemTo` writes one
  decoded item, and `DecodedCount` is their number.
- `ReconciliationPeel.Decode` decodes a run of combined symbols in one call and makes no managed object.
  It takes the run, which it consumes, room for the decoded items, and scratch memory of
  `ReconciliationPeel.ScratchLength` bytes for the number of symbols. It takes the symbols in by index, ends at the
  first prefix that is complete, and does not examine the symbols past it. It writes the items one after the other and
  returns their number, the outcome (`Complete`, `Incomplete` or `ItemLimitReached`), the number of symbols it took in
  (`AbsorbedCount`), the number of purity checks, and the bound on a false decode that follows from them
  (`FalseDecodeProbabilityBound`). An optional token is read before each cell is examined. When it is signalled the
  call throws `OperationCanceledException`, and what the lent memory then holds is not specified. For the combined
  symbols of two sets, the symbols determine the set of items and the outcome, barring a checksum collision and given
  room for the items, and with `Complete`, `AbsorbedCount` is the least number of symbols that decode completely; for
  any other run all three depend on the order of the peel, which is not specified.
- `ReconciliationPeel.DecodeWhole` decodes a run in one call too, with the same arguments, scratch length and result. It
  takes every symbol in before it examines any, and examines all of them, also those past a prefix that is complete.
  `AbsorbedCount` is then the number of symbols given, whatever the outcome. For the combined symbols of two sets the set
  of items and the outcome are those of `Decode`, barring a checksum collision and given room for the items. A host uses
  `Decode` when it wants the least number of symbols that sufficed, or when the run may be much longer than the
  difference needs, and `DecodeWhole` when it has no use for that number.

### Which side holds an item

A symbol does not say which of the two sides holds an item decoded from it. The host answers that for the decoded
items of a session, in its `ResolveReconciliationDifferenceDelegate`.
