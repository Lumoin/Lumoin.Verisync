using System.Threading;
using System.Threading.Tasks;

namespace Lumoin.Verisync.Core;

/// <summary>
/// Persists a Raft node's durable state so its Figure 2 triple — current term, vote, and log — survives a
/// process crash. It receives an immutable snapshot and is invoked <em>before</em> any committed entry that
/// rests on it is applied and before any output that depends on it leaves the process, and must not return until the snapshot
/// is durable: an <c>fsync</c>, a committed database transaction, or whatever durability means for the host.
/// </summary>
/// <typeparam name="TCommand">The application command type replicated by the log.</typeparam>
/// <param name="state">The immutable state snapshot to make durable before the dependent output is sent.</param>
/// <param name="cancellationToken">The cancellation token.</param>
/// <returns>A task that completes once <paramref name="state"/> is durable.</returns>
/// <remarks>
/// <para>
/// Raft safety across a crash requires the durable triple to be on stable storage before the reply that
/// depends on it leaves the process: a restarted node that lost a granted vote can vote twice in a term, and
/// one that lost an appended entry can drop a committed entry, breaking election safety and log matching.
/// Holding the outbound send until this delegate returns closes that window.
/// </para>
/// <para>
/// The term, the vote and the log are one durable write and not three. A store that lands some of them and not
/// others can leave a mix of two faithful snapshots that is itself a state a node can hold, so it passes every
/// rule <see cref="RaftNode{TCommand}.FromState"/> owns and still contradicts a reply already sent. A new term
/// beside an old vote is such a mix: the restored node holds a vote it never cast in that term and can grant a
/// second one there. The rules do refuse a log whose last entry is of a term above the stored one, but no rule
/// over the stored fields can close the mixes that do not show, so the write must land whole or not at all, or
/// the stored document must be self-checking so that a torn one is refused rather than restored.
/// </para>
/// <para>
/// Throwing prevents the dependent output from being sent, which is the correct fail-closed behavior: an
/// unpersisted vote must never be observable, so a host whose durable store is unavailable should throw
/// rather than let the reply escape. The exception then propagates out of
/// <see cref="RaftRunner{TCommand}.RunAsync"/>. The write stays owed on the node, and a further runner over
/// the same node invokes this again before it applies or sends anything, a heartbeat included.
/// </para>
/// <para>
/// A store that hands back an older state it once acknowledged, such as a restored backup or a write the
/// store reported durable and lost, is indistinguishable to the library from a healthy store, and the
/// protocol's safety rests on the host's store not doing that.
/// </para>
/// <para>
/// A host runs without durability by passing <see cref="EphemeralPersistence.RaftState{TCommand}"/>. Nothing
/// survives a restart then, which suits tests and clusters that need not survive one.
/// </para>
/// </remarks>
public delegate ValueTask PersistRaftStateDelegate<TCommand>(RaftNodeState<TCommand> state, CancellationToken cancellationToken);
