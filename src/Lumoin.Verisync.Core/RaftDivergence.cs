namespace Lumoin.Verisync.Core;

/// <summary>
/// Two members of one Raft cluster found their logs to disagree where they cannot while every member kept its
/// durable state.
/// </summary>
/// <param name="Role">
/// The role of the reporting node: <see cref="RaftRole.Follower"/> on the node that refused the append, and
/// <see cref="RaftRole.Leader"/> on the node whose append was refused.
/// </param>
/// <param name="Peer">The other node of the exchange.</param>
/// <param name="Term">The term of the refusal, which is the reporting node's current term.</param>
/// <param name="Refusal">
/// The refusal, which is <see cref="AppendEntriesRefusal.CommittedEntryConflict"/> or
/// <see cref="AppendEntriesRefusal.InadmissibleEntryTerms"/>.
/// </param>
/// <remarks>
/// The usual cause is a member that restarted without its durable state, or from an older copy of it, and then
/// voted. The protocol cannot repair the disagreement, because either log may hold entries a client was told are
/// committed, so an operator decides which member is rebuilt from the other.
/// </remarks>
public sealed record RaftDivergence(RaftRole Role, ReplicaId Peer, Term Term, AppendEntriesRefusal Refusal);
