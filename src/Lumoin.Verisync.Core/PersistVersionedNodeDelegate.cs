using System.Threading;
using System.Threading.Tasks;

namespace Lumoin.Verisync.Core;

/// <summary>
/// Persists a versioned recorder host's state so the committed record and the register serving the
/// instance that record implies survive a process crash. It is invoked <em>before</em> any reply that
/// depends on them leaves the process, and must not return until the state is durable — an <c>fsync</c>,
/// a committed database transaction, or whatever durability means for the host.
/// </summary>
/// <typeparam name="TValue">The application value type.</typeparam>
/// <param name="state">The host state to make durable before the reply is sent.</param>
/// <param name="cancellationToken">The cancellation token.</param>
/// <returns>A task that completes once <paramref name="state"/> is durable.</returns>
/// <remarks>
/// <para>
/// The delegate receives the immutable <see cref="QuePaxaVersionedNodeState{TValue}"/> rather than the
/// host, because the host is mutable and a store that read it after an await could make durable a state
/// the gate then marks as written; the record handed over is the exact value
/// <see cref="QuePaxaVersionedNode{TValue}.FromState"/> restores. The committed record is load-bearing
/// beside the register because the leader every recorder enforces is derived from it, so a host that
/// persisted the register alone would come back serving an instance that has already decided, with an
/// empty register.
/// </para>
/// <para>
/// Its fields are one durable write and not several.
/// <see cref="QuePaxaVersionedNode{TValue}.FromState"/> refuses a stored leader, version or membership that
/// disagrees with the record beside it, and a register carrying a proposal of an instance other than the one
/// the record implies. It cannot refuse an old record and version beside the empty register of a newer
/// instance, because that is exactly the state of a host that has just learned the old record, although the
/// register the empty one replaced may already have been answered from; nor can it refuse every mix of two
/// registers of one instance. No rule over the stored fields can close those, so the write must land whole or
/// not at all, or the stored document must be self-checking so that a torn one is refused rather than
/// restored.
/// </para>
/// <para>
/// A store that hands back an older state it once acknowledged, such as a restored backup or a write the
/// store reported durable and lost, is indistinguishable to the library from a healthy store, and the
/// protocol's safety rests on the host's store not doing that.
/// </para>
/// <para>
/// The state is snapshotted only when the durability gate fires, so a host that owes no write allocates
/// nothing. A request that changes nothing costs no fresh write once the state it found is durable; a
/// retransmission that follows a failed write retries the write before the reply is sent.
/// </para>
/// <para>
/// Four paths besides a reply await this, and they are the reason "before any dependent reply leaves" is
/// not the whole rule: <see cref="QuePaxaVersionedRunner{TValue}.MakeDurableAsync"/>, the caller-driven
/// checkpoint; a <see cref="LearnDurability.Durable"/> learn through
/// <see cref="QuePaxaVersionedRunner{TValue}.LearnAsync"/>, which owes the write before it reports an
/// adoption; a learn that moves
/// <see cref="QuePaxaVersionedNode{TValue}.ActiveConfiguration"/> or skips a version, or that follows one whose
/// write is still owed, which owes it whatever durability was asked for because the record installing a membership
/// may be the only copy of it inside that membership and a skip can hide that a record installed one;
/// and <see cref="QuePaxaVersionedRunner{TValue}.ReadCommittedAsync"/>, which owes it before it
/// republishes a record to a peer that will move to the next version on it.
/// </para>
/// <para>
/// Throwing prevents the reply from being sent and so fails closed: the call the reply belonged to is
/// faulted instead, and the exception ends <see cref="QuePaxaVersionedRunner{TValue}.RunAsync"/>.
/// </para>
/// <para>
/// A host runs without durability by passing <see cref="EphemeralPersistence.VersionedNode{TValue}"/> to
/// <see cref="QuePaxaVersionedRunner{TValue}.RunAsync"/>. Nothing survives a restart then, which suits tests
/// and clusters that need not survive one.
/// </para>
/// </remarks>
public delegate ValueTask PersistVersionedNodeDelegate<TValue>(QuePaxaVersionedNodeState<TValue> state, CancellationToken cancellationToken);
