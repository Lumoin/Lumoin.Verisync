using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Lumoin.Verisync.Core;

/// <summary>
/// A single Raft replica: the in-memory model of the protocol's safety core, totally ordering an
/// application command stream within one trust domain. It implements the complete state machine of the
/// Raft paper's Figure 2 (Ongaro and Ousterhout, "In Search of an Understandable Consensus Algorithm") —
/// term and vote handling, the RequestVote and AppendEntries RPCs on both sides, and the leader commit
/// rule of Figure 8 — and nothing above it.
/// </summary>
/// <typeparam name="TCommand">The application command type replicated and ordered by the log.</typeparam>
/// <remarks>
/// <para>
/// This is the log-replication sibling of <see cref="CasPaxosRegister{TValue}"/>: where the register makes
/// a single metadata-grade anchor decision and the CRDT plane imposes no order at all, this node imposes a
/// total order on an operation stream inside a trust domain. It is a mutable, single-threaded node in the
/// style of <see cref="ConsensusNode{TValue}"/> — it processes one message at a time and is not safe for
/// concurrent calls. Each handler returns the reply the host transmits; the host owns all transport,
/// retries, and batching.
/// </para>
/// <para>
/// A <see cref="RaftRunner{TCommand}"/> owns this node while its loop runs, and at most one running loop owns
/// it. Every member that changes the node, and <see cref="ToState"/> and
/// <see cref="CreateAppendEntries(ReplicaId)"/>, which each read several values the loop moves separately,
/// throw <see cref="InvalidOperationException"/> to any other caller for as long. The single-value properties
/// stay open, and a reader beside the loop may see a stale answer from them. <see cref="Log"/> is a live view
/// that the loop changes in place, so it is read only between loops.
/// </para>
/// <para>
/// <strong>Liveness is external by construction.</strong> The node holds no timers and draws no entropy —
/// the repository bans wall clocks and randomness in the safety core — so it never decides on its own to
/// start an election. The host triggers a campaign by calling <see cref="StartElection"/> when it judges
/// the leader lost; in a real deployment that judgement is the randomized election timeout, which lives in
/// the networked layer above this core, exactly as the proposer, retries, and mode-switching policy live
/// above <see cref="CasPaxosRegister{TValue}"/>. Heartbeats are likewise host-driven: the host periodically
/// calls <see cref="CreateAppendEntries(ReplicaId)"/> per follower.
/// </para>
/// <para>
/// <strong>Durability follows the same persist-before-reply obligation as
/// <see cref="ConsensusNode{TValue}"/>.</strong> This model keeps <see cref="CurrentTerm"/>,
/// <see cref="VotedFor"/>, and <see cref="Log"/> in memory only. Raft safety across a crash requires those
/// three to be durable <em>before</em> the reply that depends on them leaves the process: a node that
/// restarts having forgotten a granted vote or an appended entry can vote twice in a term or lose a
/// committed entry, breaking election safety and log matching. A persisting host drives the node, makes the
/// observable state durable, and only then sends the reply — the same fail-closed sequencing
/// <see cref="ConsensusNode{TValue}"/> documents. This model omits persistence, membership changes, and log
/// compaction; those layers, and the snapshot transfer they imply, sit above the safety core.
/// </para>
/// </remarks>
[DebuggerDisplay("{DebuggerDisplay,nq}")]
public sealed class RaftNode<TCommand>
{
    //One while a runner's loop owns this node and zero otherwise. An Interlocked target cannot be a property.
    private int owner;

    private readonly List<RaftLogEntry<TCommand>> log = [];
    private readonly ImmutableArray<ReplicaId> members;

    //Leader-only volatile bookkeeping, reinitialized each time the node becomes leader. Indexed by position
    //in the membership rather than keyed by identity, so a replica outside the membership has no slot to
    //write to and cannot be recorded at all.
    private readonly FollowerProgress[] progress;

    //Votes collected in the current candidacy, including the implicit self-vote, indexed by position in the
    //membership so a replica outside it has no slot to grant one. Cleared on every term change.
    private readonly bool[] votesGranted;

    //This node's own position in the membership, which the constructor establishes is present.
    private readonly int selfIndex;


    /// <summary>
    /// Initializes a follower in term zero with an empty log and no recorded vote.
    /// </summary>
    /// <param name="id">This replica's identity. Must appear in <paramref name="members"/>.</param>
    /// <param name="members">
    /// The fixed cluster membership, including <paramref name="id"/>. A quorum is a strict majority of its
    /// length.
    /// </param>
    /// <exception cref="ArgumentException">
    /// Thrown if <paramref name="members"/> is empty, names a replica more than once or does not contain
    /// <paramref name="id"/>. A repeated member would count toward the quorum size and never vote.
    /// </exception>
    public RaftNode(ReplicaId id, ImmutableArray<ReplicaId> members)
    {
        if(members.IsDefaultOrEmpty)
        {
            throw new ArgumentException("Raft membership must be non-empty.", nameof(members));
        }

        if(new HashSet<ReplicaId>(members).Count != members.Length)
        {
            throw new ArgumentException("Raft membership names a replica more than once.", nameof(members));
        }

        if(!members.Contains(id))
        {
            throw new ArgumentException("Raft membership must contain this node's own id.", nameof(members));
        }

        Id = id;
        this.members = members;
        progress = new FollowerProgress[members.Length];
        votesGranted = new bool[members.Length];
        selfIndex = IndexOf(id);
    }


    /// <summary>This replica's identity.</summary>
    public ReplicaId Id { get; }

    /// <summary>
    /// The fixed cluster membership, including <see cref="Id"/>. A quorum is a strict majority of its length.
    /// Exposes the immutable membership the node was constructed with so a host can derive the set of peers
    /// (every member except <see cref="Id"/>) it must send per-follower requests to.
    /// </summary>
    public ImmutableArray<ReplicaId> Members => members;

    /// <summary>The role this node currently occupies in <see cref="CurrentTerm"/>.</summary>
    public RaftRole Role { get; private set; } = RaftRole.Follower;

    /// <summary>The latest term this node has seen. Monotonically non-decreasing.</summary>
    public Term CurrentTerm
    {
        get;
        private set
        {
            field = value;
            Generation++;
        }
    }

    /// <summary>The candidate this node voted for in <see cref="CurrentTerm"/>, or <see langword="null"/> if it has not voted.</summary>
    public ReplicaId? VotedFor
    {
        get;
        private set
        {
            field = value;
            Generation++;
        }
    }

    /// <summary>
    /// The replicated log. Protocol indices are 1-based: protocol index <c>i</c> is <c>Log[i - 1]</c>, which
    /// is what <see cref="LogIndex.Position"/> converts.
    /// </summary>
    public IReadOnlyList<RaftLogEntry<TCommand>> Log => log;

    /// <summary>The highest log index known to be committed. Committed entries are safe to apply, in order.</summary>
    public LogIndex CommitIndex { get; private set; }

    /// <summary>
    /// The last leader this node observed (the source of an accepted current-term
    /// <see cref="AppendEntriesRequest{TCommand}"/>), or <see langword="null"/> if none has been seen.
    /// </summary>
    public ReplicaId? LeaderId { get; private set; }

    /// <summary>
    /// Whether this node holds a term, a vote or a log entry that no persist delegate has acknowledged, so
    /// that nothing resting on it may be applied or sent.
    /// </summary>
    /// <remarks>
    /// A node that is constructed or restored owes nothing. The fact is kept on the node rather than in a
    /// runner, because a runner whose persist delegate failed leaves this node ahead of the store, and a
    /// later runner over the same node would otherwise treat that state as durable.
    /// </remarks>
    internal bool OwesDurableWrite => Generation != PersistedGeneration;

    /// <summary>
    /// The count of writes to the durable triple, advanced by <see cref="CurrentTerm"/>,
    /// <see cref="VotedFor"/> and every change to <see cref="Log"/>.
    /// </summary>
    /// <remarks>This count is meaningful only within this node's lifetime and is never part of its durable state.</remarks>
    private ulong Generation { get; set; }

    /// <summary>The generation a persist delegate last acknowledged.</summary>
    private ulong PersistedGeneration { get; set; }


    /// <summary>
    /// Snapshots the node's durable state — the Figure 2 persistent triple of
    /// <see cref="CurrentTerm"/>, <see cref="VotedFor"/>, and <see cref="Log"/> — for persistence. The log is
    /// copied into an <see cref="ImmutableArray{T}"/> so the returned snapshot is independent of subsequent
    /// mutations of this node.
    /// </summary>
    /// <returns>The durable state to make stable before any dependent reply is sent.</returns>
    /// <exception cref="InvalidOperationException">
    /// Thrown if a running <see cref="RaftRunner{TCommand}"/> owns this node. The snapshot reads three values
    /// that loop writes one after another, so a reader beside it could pair a term with another term's vote or
    /// log. The runner's persist hook receives the sequenced snapshot.
    /// </exception>
    /// <remarks>
    /// The role, commit index, observed leader, and the leader's replication bookkeeping are volatile by
    /// Figure 2 and are intentionally not part of the snapshot; a restored node rediscovers them from the
    /// current leader. The empty-means-no-vote convention of <see cref="LwwRegisterState{TValue}.Writer"/>
    /// applies: an absent vote is an empty byte array, not a sentinel.
    /// </remarks>
    public RaftNodeState<TCommand> ToState()
    {
        ThrowIfOwned();

        return ToStateForOwner();
    }


    /// <summary>
    /// Claims this node for the runner whose loop is starting, refusing a second claim.
    /// </summary>
    /// <exception cref="InvalidOperationException">Thrown if another runner already holds the claim.</exception>
    internal void ClaimForRunner()
    {
        if(Interlocked.Exchange(ref owner, 1) != 0)
        {
            throw new InvalidOperationException("A Raft node is driven by one runner at a time and this one is already owned by a running loop. Two loops over one node interleave, and the node handles one message at a time.");
        }
    }


    /// <summary>Releases the claim, which the runner does when its loop ends on any path.</summary>
    internal void ReleaseFromRunner() => Interlocked.Exchange(ref owner, 0);


    /// <summary>Refuses a call from outside the loop of the runner that owns this node.</summary>
    /// <exception cref="InvalidOperationException">Thrown if a running loop owns this node.</exception>
    private void ThrowIfOwned()
    {
        if(Volatile.Read(ref owner) != 0)
        {
            throw new InvalidOperationException("A running runner owns this node and is the only code that may drive it; a call from outside its loop interleaves with the loop's own. Queue the work through the runner instead, whose SubmitAsync, ProposeAsync, TriggerElectionAsync and TriggerHeartbeatAsync are the sequenced paths.");
        }
    }


    /// <summary>The body of <see cref="ToState"/>, called by the runner that owns this node.</summary>
    /// <returns>The durable state.</returns>
    private RaftNodeState<TCommand> ToStateForOwner()
    {
        ImmutableArray<byte> votedFor = VotedFor is { } vote ? ImmutableArray.Create(vote.AsSpan()) : ImmutableArray<byte>.Empty;

        return new RaftNodeState<TCommand>(CurrentTerm, votedFor, [.. log]);
    }


    /// <summary>
    /// Makes the durable triple durable through <paramref name="persistState"/> and records the
    /// acknowledgement once the delegate returns.
    /// </summary>
    /// <param name="persistState">The durable store to write through.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes once the snapshotted state is durable.</returns>
    /// <remarks>
    /// The write is unconditional. A throwing delegate leaves <see cref="OwesDurableWrite"/> as it was, so the
    /// write stays owed.
    /// </remarks>
    internal async ValueTask PersistAsync(PersistRaftStateDelegate<TCommand> persistState, CancellationToken cancellationToken)
    {
        ulong generation = Generation;
        await persistState(ToStateForOwner(), cancellationToken).ConfigureAwait(false);

        PersistedGeneration = generation;
    }


    /// <summary>
    /// Reconstructs a node from durable <paramref name="state"/>, validating fail-closed against everything no
    /// honest history can produce. The restored node is a <see cref="RaftRole.Follower"/> with
    /// <see cref="CommitIndex"/> zero and no known leader: the commit index is volatile by Figure 2 and is
    /// rediscovered from the leader once a current-term append arrives.
    /// </summary>
    /// <param name="id">This replica's identity. Must appear in <paramref name="members"/>.</param>
    /// <param name="members">The fixed cluster membership, including <paramref name="id"/>.</param>
    /// <param name="state">The durable state to restore.</param>
    /// <returns>A follower restored to the persisted durable triple.</returns>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="state"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// Thrown by the constructor when <paramref name="members"/> is empty, names a replica more than once or
    /// omits <paramref name="id"/>.
    /// </exception>
    /// <exception cref="StateRestoreException">
    /// Thrown when the durable state is internally impossible in a way only the whole state shows: a
    /// <see cref="RaftNodeState{TCommand}.VotedFor"/> that is neither empty nor exactly
    /// <see cref="ReplicaId.Size"/> bytes, carrying <see cref="StateRestoreRefusal.RaftVoteMalformed"/>; a
    /// non-empty vote that is not a member, carrying
    /// <see cref="StateRestoreRefusal.RaftVoteOutsideMembership"/>; log terms that decrease, carrying
    /// <see cref="StateRestoreRefusal.RaftLogTermsDecrease"/>; or a last log term above the current term,
    /// carrying <see cref="StateRestoreRefusal.RaftLastLogTermAboveCurrentTerm"/>. Everything a single value
    /// can be wrong about is refused before a state can be built at all: an out-of-range term or index by
    /// <see cref="Term"/> and <see cref="LogIndex"/>, and a log entry tagged below
    /// <see cref="Term.First"/> by <see cref="RaftLogEntry{TCommand}"/>.
    /// </exception>
    public static RaftNode<TCommand> FromState(ReplicaId id, ImmutableArray<ReplicaId> members, RaftNodeState<TCommand> state)
    {
        ArgumentNullException.ThrowIfNull(state);

        //The constructor performs the membership checks and throws ArgumentException.
        var node = new RaftNode<TCommand>(id, members);

        ReplicaId? votedFor = null;
        if(!state.VotedFor.IsDefaultOrEmpty)
        {
            if(state.VotedFor.Length != ReplicaId.Size)
            {
                throw new StateRestoreException(StateRestoreRefusal.RaftVoteMalformed, $"A restored vote must be empty or exactly {ReplicaId.Size} bytes, got {state.VotedFor.Length}.", nameof(state));
            }

            ReplicaId vote = ReplicaId.FromSpan(state.VotedFor.AsSpan());
            if(!members.Contains(vote))
            {
                throw new StateRestoreException(StateRestoreRefusal.RaftVoteOutsideMembership, "A restored vote must name a member of the cluster.", nameof(state));
            }

            votedFor = vote;
        }

        ImmutableArray<RaftLogEntry<TCommand>> log = state.Log.IsDefault ? [] : state.Log;
        Term previousTerm = Term.Zero;
        for(int i = 0; i < log.Length; i++)
        {
            Term entryTerm = log[i].Term;
            if(entryTerm < previousTerm)
            {
                throw new StateRestoreException(StateRestoreRefusal.RaftLogTermsDecrease, $"Restored log terms cannot decrease, got {entryTerm.Value} after {previousTerm.Value} at index {i + 1}.", nameof(state));
            }

            previousTerm = entryTerm;
        }

        if(previousTerm > state.CurrentTerm)
        {
            throw new StateRestoreException(StateRestoreRefusal.RaftLastLogTermAboveCurrentTerm, $"A restored last log term ({previousTerm.Value}) cannot exceed the current term ({state.CurrentTerm.Value}).", nameof(state));
        }

        node.CurrentTerm = state.CurrentTerm;
        node.VotedFor = votedFor;
        node.log.AddRange(log);

        //The restored triple came out of the store, so it is durable by construction.
        node.PersistedGeneration = node.Generation;

        return node;
    }


    /// <summary>
    /// Starts a new election: increments <see cref="CurrentTerm"/>, becomes <see cref="RaftRole.Candidate"/>,
    /// votes for itself, and returns the <see cref="RequestVoteRequest"/> the host broadcasts to the other
    /// members.
    /// </summary>
    /// <returns>The vote request to broadcast.</returns>
    /// <exception cref="InvalidOperationException">
    /// Thrown when <see cref="CurrentTerm"/> is <see cref="Term.MaxValue"/> and the term range is therefore
    /// spent. A cluster that has held two to the fifty-third elections is reconfigured rather than wrapped.
    /// Also thrown when a running <see cref="RaftRunner{TCommand}"/> owns this node.
    /// </exception>
    /// <remarks>
    /// <para>
    /// This is the sole entry point for liveness. The node never calls it itself; the host invokes it when
    /// its (external, randomized) election timeout fires. Calling it again supersedes any in-progress
    /// candidacy with a fresh, higher term, which is exactly how a split vote is broken in a live system.
    /// </para>
    /// <para>
    /// In a single-node cluster the self-vote is already a majority, so the node becomes
    /// <see cref="RaftRole.Leader"/> within this call (there is no peer reply to wait for). The returned
    /// request is still well-formed; a host with no peers simply has no one to send it to.
    /// </para>
    /// </remarks>
    public RequestVoteRequest StartElection()
    {
        ThrowIfOwned();

        return StartElectionForOwner();
    }


    /// <summary>The body of <see cref="StartElection"/>, called by the runner that owns this node.</summary>
    /// <returns>The vote request to broadcast.</returns>
    internal RequestVoteRequest StartElectionForOwner()
    {
        CurrentTerm = CurrentTerm.Next();
        Role = RaftRole.Candidate;
        VotedFor = Id;
        ClearVotes();
        votesGranted[selfIndex] = true;

        var request = new RequestVoteRequest(CurrentTerm, Id, LastLogIndex, LastLogTerm);

        //A lone node is its own majority; with no peers to reply there is no later ReceiveVote to win on.
        if(VoteCount >= Quorum)
        {
            BecomeLeader();
        }

        return request;
    }


    /// <summary>
    /// Handles an inbound <see cref="RequestVoteRequest"/>, applying the term rule and the election
    /// restriction, and returns the reply.
    /// </summary>
    /// <param name="request">The vote request to evaluate.</param>
    /// <returns>The reply, carrying this node's (possibly updated) term and whether the vote was granted.</returns>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="request"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">Thrown if a running <see cref="RaftRunner{TCommand}"/> owns this node.</exception>
    /// <remarks>
    /// A candidate outside <see cref="Members"/> is discarded before anything else, including the term rule.
    /// Only a member can win an election over this membership, and <see cref="FromState"/> refuses to restore
    /// a vote naming a non-member, so granting one would put the node in a state its own restore path
    /// rejects. Filtering first also denies a non-member the term: a stranger that cannot win an election
    /// could otherwise still raise this node's term and unseat a leader the cluster had agreed on.
    /// </remarks>
    public RequestVoteReply HandleRequestVote(RequestVoteRequest request)
    {
        ThrowIfOwned();

        return HandleRequestVoteForOwner(request);
    }


    /// <summary>The body of <see cref="HandleRequestVote"/>, called by the runner that owns this node.</summary>
    /// <param name="request">The vote request to evaluate.</param>
    /// <returns>The reply to send.</returns>
    internal RequestVoteReply HandleRequestVoteForOwner(RequestVoteRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if(!members.Contains(request.CandidateId))
        {
            return new RequestVoteReply(CurrentTerm, false);
        }

        if(request.Term < CurrentTerm)
        {
            return new RequestVoteReply(CurrentTerm, false);
        }

        if(request.Term > CurrentTerm)
        {
            StepDownTo(request.Term);
        }

        bool canVote = VotedFor is null || VotedFor.Value.Equals(request.CandidateId);
        bool logIsUpToDate = IsCandidateLogAtLeastAsUpToDate(request.LastLogTerm, request.LastLogIndex);
        bool grant = canVote && logIsUpToDate;
        if(grant)
        {
            VotedFor = request.CandidateId;
        }

        return new RequestVoteReply(CurrentTerm, grant);
    }


    /// <summary>
    /// Records a vote reply received from <paramref name="from"/> during this node's candidacy.
    /// </summary>
    /// <param name="from">The replica that replied.</param>
    /// <param name="reply">The vote reply.</param>
    /// <returns>
    /// <see langword="true"/> exactly when this vote is the one that completes a majority and the node
    /// transitions to <see cref="RaftRole.Leader"/>; <see langword="false"/> in every other case, including
    /// a vote that is counted but does not yet reach a majority, a duplicate, a stale-term reply, or a reply
    /// arriving when the node is no longer a candidate.
    /// </returns>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="reply"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">Thrown if a running <see cref="RaftRunner{TCommand}"/> owns this node.</exception>
    /// <remarks>
    /// <para>
    /// A reply whose term exceeds this node's term still forces a step-down, even though no vote is counted —
    /// the universal "greater term seen" rule applies to replies as well as requests.
    /// </para>
    /// <para>
    /// A reply from a replica outside <see cref="Members"/> is discarded before anything else, including the
    /// term rule. The quorum is a majority of the configured membership, so a vote from anywhere else could
    /// complete one without a majority of the cluster having granted it, and <paramref name="from"/> arrives
    /// as wire data that no codec checks. Filtering before the term rule denies a stranger the one lever it
    /// would otherwise keep, which is raising this node's term and unseating an agreed leader.
    /// </para>
    /// </remarks>
    public bool ReceiveVote(ReplicaId from, RequestVoteReply reply)
    {
        ThrowIfOwned();

        return ReceiveVoteForOwner(from, reply);
    }


    /// <summary>The body of <see cref="ReceiveVote"/>, called by the runner that owns this node.</summary>
    /// <param name="from">The replica that replied.</param>
    /// <param name="reply">The vote reply.</param>
    /// <returns><see langword="true"/> exactly when this vote completes a majority.</returns>
    internal bool ReceiveVoteForOwner(ReplicaId from, RequestVoteReply reply)
    {
        ArgumentNullException.ThrowIfNull(reply);

        //A non-member holds no position in the tally, so it cannot contribute to a majority of the membership
        //the quorum is computed from. It is looked up before the term rule so it cannot move the term either.
        int fromIndex = IndexOf(from);
        if(fromIndex < 0)
        {
            return false;
        }

        if(reply.Term > CurrentTerm)
        {
            StepDownTo(reply.Term);

            return false;
        }

        //Only tally while still a candidate in the term the reply answers; older or newer terms are stale.
        if(Role != RaftRole.Candidate || reply.Term != CurrentTerm || !reply.VoteGranted)
        {
            return false;
        }

        bool alreadyHadMajority = VoteCount >= Quorum;
        votesGranted[fromIndex] = true;
        bool nowHasMajority = VoteCount >= Quorum;

        if(nowHasMajority && !alreadyHadMajority)
        {
            BecomeLeader();

            return true;
        }

        return false;
    }


    /// <summary>
    /// Appends <paramref name="command"/> to the leader's log in the current term and returns its index.
    /// </summary>
    /// <param name="command">The command to replicate.</param>
    /// <returns>The log index of the newly appended entry.</returns>
    /// <exception cref="InvalidOperationException">Thrown if this node is not currently the leader, or if a running <see cref="RaftRunner{TCommand}"/> owns this node.</exception>
    /// <remarks>
    /// On a multi-node cluster the entry is durable on this node only; it commits and becomes safe to apply
    /// only once <see cref="ReceiveAppendEntriesReply(ReplicaId, AppendEntriesReply)"/> has advanced
    /// <see cref="CommitIndex"/> past it. On a single-node cluster the leader is already its own majority, so
    /// the commit advance attempted here moves <see cref="CommitIndex"/> immediately.
    /// </remarks>
    public LogIndex Propose(TCommand command)
    {
        ThrowIfOwned();

        return ProposeForOwner(command);
    }


    /// <summary>The body of <see cref="Propose"/>, called by the runner that owns this node.</summary>
    /// <param name="command">The command to replicate.</param>
    /// <returns>The log index of the newly appended entry.</returns>
    internal LogIndex ProposeForOwner(TCommand command)
    {
        if(Role != RaftRole.Leader)
        {
            throw new InvalidOperationException("Only the leader can propose commands.");
        }

        log.Add(new RaftLogEntry<TCommand>(CurrentTerm, command));
        Generation++;
        LogIndex index = LastLogIndex;

        //The leader trivially matches its own log; keep matchIndex consistent for commit counting, including
        //the single-node case where the leader is the whole majority and there is no peer reply to wait for.
        progress[selfIndex] = progress[selfIndex].Confirmed(index);
        TryAdvanceCommitIndex();

        return index;
    }


    /// <summary>
    /// Builds the <see cref="AppendEntriesRequest{TCommand}"/> for <paramref name="follower"/> from the
    /// leader's <c>nextIndex</c> bookkeeping: the entries from <c>nextIndex[follower]</c> to the end of the
    /// log, with the preceding entry as the consistency check.
    /// </summary>
    /// <param name="follower">The follower to build the request for.</param>
    /// <returns>The request to send to <paramref name="follower"/>.</returns>
    /// <exception cref="ArgumentException">Thrown if <paramref name="follower"/> is not a member of the cluster.</exception>
    /// <exception cref="InvalidOperationException">Thrown if this node is not currently the leader, or if a running <see cref="RaftRunner{TCommand}"/> owns this node.</exception>
    /// <remarks>
    /// With no new entries to send the request is a heartbeat (empty <c>Entries</c>), which still carries
    /// the leader's term and commit index so a follower learns of new commits and a candidate steps down.
    /// The call changes nothing, yet it is refused under a running loop because it copies the log and pairs
    /// it with the term and the commit index, which that loop moves one after another. A request is built for a
    /// follower <see cref="HasDiverged(ReplicaId)"/> reports as well, and a host sends that follower none.
    /// </remarks>
    public AppendEntriesRequest<TCommand> CreateAppendEntries(ReplicaId follower)
    {
        ThrowIfOwned();

        return CreateAppendEntriesForOwner(follower);
    }


    /// <summary>The body of <see cref="CreateAppendEntries"/>, called by the runner that owns this node.</summary>
    /// <param name="follower">The follower to build the request for.</param>
    /// <returns>The request to send to <paramref name="follower"/>.</returns>
    internal AppendEntriesRequest<TCommand> CreateAppendEntriesForOwner(ReplicaId follower)
    {
        if(Role != RaftRole.Leader)
        {
            throw new InvalidOperationException("Only the leader can create AppendEntries requests.");
        }

        int followerIndex = IndexOf(follower);
        if(followerIndex < 0)
        {
            throw new ArgumentException("A request can only be built for a member of the cluster.", nameof(follower));
        }

        LogIndex next = progress[followerIndex].NextIndex;
        LogIndex prevLogIndex = next.Previous();
        Term prevLogTerm = !prevLogIndex.IsBeforeFirst && prevLogIndex <= LastLogIndex ? log[prevLogIndex.Position].Term : Term.Zero;

        ImmutableArray<RaftLogEntry<TCommand>> entries;
        if(next <= LastLogIndex)
        {
            int from = next.Position;
            ImmutableArray<RaftLogEntry<TCommand>>.Builder builder = ImmutableArray.CreateBuilder<RaftLogEntry<TCommand>>(log.Count - from);
            for(int i = from; i < log.Count; i++)
            {
                builder.Add(log[i]);
            }

            entries = builder.MoveToImmutable();
        }
        else
        {
            entries = [];
        }

        return new AppendEntriesRequest<TCommand>(CurrentTerm, Id, prevLogIndex, prevLogTerm, entries, CommitIndex);
    }


    /// <summary>
    /// Handles an inbound <see cref="AppendEntriesRequest{TCommand}"/> on the follower side: the term rule,
    /// the log consistency check, conflict truncation, idempotent append, and commit-index advance.
    /// </summary>
    /// <param name="request">The append request to apply.</param>
    /// <returns>The reply, carrying this node's term, whether the append succeeded, and the resulting match index.</returns>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="request"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">Thrown if a running <see cref="RaftRunner{TCommand}"/> owns this node.</exception>
    /// <remarks>
    /// <para>
    /// A request naming a leader outside <see cref="Members"/> is refused before anything else, including the
    /// term rule. Only a member can win an election over this membership, so no such request comes from a
    /// leader this cluster elected, and appending its entries would replicate a log no quorum ever agreed on.
    /// Filtering first also denies a non-member the term, which is the lever it would otherwise keep.
    /// </para>
    /// <para>
    /// The entry terms, read after <see cref="AppendEntriesRequest{TCommand}.PrevLogTerm"/>, must never
    /// decrease and must never exceed the request's own term. A leader appends only in its own term and its
    /// term only grows, so its log has both properties, and <see cref="FromState"/> refuses to restore a log
    /// without them. A request that breaks either is refused as a whole with
    /// <see cref="AppendEntriesRefusal.InadmissibleEntryTerms"/>: no entry is appended or truncated and
    /// <see cref="CommitIndex"/> stays where it was. The term rule and the observed leader precede this check,
    /// so the request still moves <see cref="CurrentTerm"/> as any other append from a member does.
    /// </para>
    /// <para>
    /// A request that disagrees with this log at or below <see cref="CommitIndex"/>, in its preceding entry or
    /// in one it carries, is refused the same way with <see cref="AppendEntriesRefusal.CommittedEntryConflict"/>.
    /// A committed entry is in the log of every later leader, so no elected leader sends such a request while
    /// every member kept its durable state. A preceding entry this log does not hold above
    /// <see cref="CommitIndex"/> is <see cref="AppendEntriesRefusal.PrefixMismatch"/>, which is how an honest
    /// leader learns how far back to go.
    /// </para>
    /// </remarks>
    public AppendEntriesReply HandleAppendEntries(AppendEntriesRequest<TCommand> request)
    {
        ThrowIfOwned();

        return HandleAppendEntriesForOwner(request);
    }


    /// <summary>The body of <see cref="HandleAppendEntries"/>, called by the runner that owns this node.</summary>
    /// <param name="request">The append request to apply.</param>
    /// <returns>The reply to send.</returns>
    internal AppendEntriesReply HandleAppendEntriesForOwner(AppendEntriesRequest<TCommand> request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if(!members.Contains(request.LeaderId) || request.Term < CurrentTerm)
        {
            return Refuse(AppendEntriesRefusal.LeaderNotRecognized);
        }

        //Term is current or newer: there is a legitimate leader for this term. Adopt the term if newer, and
        //in any case (even at an equal term, where a candidate must yield to the established leader) become a
        //follower and record who the leader is.
        if(request.Term > CurrentTerm)
        {
            StepDownTo(request.Term);
        }

        Role = RaftRole.Follower;
        LeaderId = request.LeaderId;

        //Consistency check: the log must contain an entry at PrevLogIndex whose term matches PrevLogTerm. The
        //empty prefix names no entry and always matches.
        if(!request.PrevLogIndex.IsBeforeFirst)
        {
            if(request.PrevLogIndex > LastLogIndex || log[request.PrevLogIndex.Position].Term != request.PrevLogTerm)
            {
                return Refuse(request.PrevLogIndex <= CommitIndex ? AppendEntriesRefusal.CommittedEntryConflict : AppendEntriesRefusal.PrefixMismatch);
            }
        }

        //The whole run of entries is judged before the first of them reaches the log, so a refused request
        //leaves no partial append behind.
        if(!AreEntryTermsAdmissible(request))
        {
            return Refuse(AppendEntriesRefusal.InadmissibleEntryTerms);
        }

        if(ConflictsWithACommittedEntry(request))
        {
            return Refuse(AppendEntriesRefusal.CommittedEntryConflict);
        }

        //Splice the incoming entries in. Walk them against the existing log: an entry already present with a
        //matching term is left untouched (so a stale or duplicate request never truncates committed suffix),
        //the first conflicting term truncates everything from that point, and the remainder is appended.
        for(int i = 0; i < request.Entries.Length; i++)
        {
            int logPosition = request.PrevLogIndex.Advance(i + 1).Position;

            if(logPosition < log.Count)
            {
                if(log[logPosition].Term == request.Entries[i].Term)
                {
                    continue;
                }

                //Conflict: truncate this entry and all that follow, then append the rest of the incoming run.
                log.RemoveRange(logPosition, log.Count - logPosition);
            }

            log.Add(request.Entries[i]);

            //A truncation is always followed by this append, so one advance covers both.
            Generation++;
        }

        LogIndex indexOfLastNewEntry = request.PrevLogIndex.Advance(request.Entries.Length);

        //LeaderCommit can only ever raise our commit index, never lower it, and never past the last entry
        //this request actually delivered (or our log end, whichever is smaller).
        LogIndex committable = LogIndex.Min(request.LeaderCommit, indexOfLastNewEntry);
        if(committable > CommitIndex)
        {
            CommitIndex = committable;
        }

        return new AppendEntriesReply(CurrentTerm, AppendEntriesRefusal.None, indexOfLastNewEntry);
    }


    /// <summary>Builds the reply that refuses an append at this node's current term.</summary>
    /// <param name="refusal">Why the append is refused.</param>
    /// <returns>The reply.</returns>
    private AppendEntriesReply Refuse(AppendEntriesRefusal refusal) => new(CurrentTerm, refusal, LogIndex.BeforeFirst);


    /// <summary>
    /// Tests whether the entry terms of <paramref name="request"/>, read after its preceding entry's term,
    /// never decrease and never exceed the request's own term.
    /// </summary>
    /// <param name="request">The append request to judge.</param>
    /// <returns><see langword="true"/> when a leader of the request's term can hold such a run of entries.</returns>
    private static bool AreEntryTermsAdmissible(AppendEntriesRequest<TCommand> request)
    {
        Term previousTerm = request.PrevLogTerm;
        foreach(RaftLogEntry<TCommand> entry in request.Entries)
        {
            if(entry.Term < previousTerm || entry.Term > request.Term)
            {
                return false;
            }

            previousTerm = entry.Term;
        }

        return true;
    }


    /// <summary>
    /// Tests whether the first entry of <paramref name="request"/> that conflicts with this log stands at or
    /// below <see cref="CommitIndex"/>, where a truncation would remove a committed entry.
    /// </summary>
    /// <param name="request">The append request to judge, whose preceding entry this log holds.</param>
    /// <returns><see langword="true"/> when applying the request would truncate a committed entry.</returns>
    private bool ConflictsWithACommittedEntry(AppendEntriesRequest<TCommand> request)
    {
        for(int i = 0; i < request.Entries.Length; i++)
        {
            LogIndex index = request.PrevLogIndex.Advance(i + 1);
            if(index > CommitIndex)
            {
                return false;
            }

            if(log[index.Position].Term != request.Entries[i].Term)
            {
                return true;
            }
        }

        return false;
    }


    /// <summary>
    /// Applies an <see cref="AppendEntriesReply"/> from <paramref name="from"/> to the leader's replication
    /// bookkeeping: on success it advances that follower's match and next indices and tries to commit; on a
    /// same-term <see cref="AppendEntriesRefusal.PrefixMismatch"/> it backs <c>nextIndex</c> off by one; on a
    /// same-term divergence it marks the follower as <see cref="HasDiverged(ReplicaId)"/> reports.
    /// </summary>
    /// <param name="from">The follower that replied.</param>
    /// <param name="reply">The reply.</param>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="reply"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">Thrown if a running <see cref="RaftRunner{TCommand}"/> owns this node.</exception>
    /// <remarks>
    /// A reply whose term exceeds this node's term forces a step-down; a stale reply (from an old term, or
    /// arriving when this node is no longer the leader) is ignored. The commit advance applies the Figure 8
    /// rule and is the only place <see cref="CommitIndex"/> moves on the leader. A reply from a replica
    /// outside <see cref="Members"/> is discarded before anything else, including the term rule: the
    /// per-follower indices are addressed by membership position, so a non-member has no slot at all. A
    /// successful reply whose match index is above the leader's last log index is ignored: it is neither
    /// recorded nor counted. A refusal with <see cref="AppendEntriesRefusal.LeaderNotRecognized"/> says nothing
    /// about the follower's log and moves nothing.
    /// </remarks>
    public void ReceiveAppendEntriesReply(ReplicaId from, AppendEntriesReply reply)
    {
        ThrowIfOwned();
        _ = ReceiveAppendEntriesReplyForOwner(from, reply);
    }


    /// <summary>The body of <see cref="ReceiveAppendEntriesReply"/>, called by the runner that owns this node.</summary>
    /// <param name="from">The follower that replied.</param>
    /// <param name="reply">The reply.</param>
    /// <returns>What the reply did, which is what decides whether another request is due.</returns>
    internal AppendReplyEffect ReceiveAppendEntriesReplyForOwner(ReplicaId from, AppendEntriesReply reply)
    {
        ArgumentNullException.ThrowIfNull(reply);

        int fromIndex = IndexOf(from);
        if(fromIndex < 0)
        {
            return AppendReplyEffect.None;
        }

        if(reply.Term > CurrentTerm)
        {
            StepDownTo(reply.Term);

            return AppendReplyEffect.None;
        }

        if(Role != RaftRole.Leader || reply.Term != CurrentTerm)
        {
            return AppendReplyEffect.None;
        }

        FollowerProgress current = progress[fromIndex];
        if(reply.Success)
        {
            //The leader never sent an entry beyond its own log, so no follower can have matched one.
            if(reply.MatchIndex > LastLogIndex)
            {
                return AppendReplyEffect.None;
            }

            progress[fromIndex] = current.Confirmed(reply.MatchIndex);
            TryAdvanceCommitIndex();

            return AppendReplyEffect.Confirmed;
        }

        if(reply.IsDivergence)
        {
            progress[fromIndex] = current.Diverged();

            return AppendReplyEffect.Diverged;
        }

        if(reply.Refusal != AppendEntriesRefusal.PrefixMismatch)
        {
            return AppendReplyEffect.None;
        }

        //The consistency check missed, so the next CreateAppendEntries probes one entry further back. At the
        //first index there is nothing further back, and a repeat of the same request would be refused again.
        FollowerProgress retreated = current.Retreated();
        progress[fromIndex] = retreated;

        return !current.HasDiverged && retreated.NextIndex < current.NextIndex
            ? AppendReplyEffect.Retreated
            : AppendReplyEffect.None;
    }


    /// <summary>
    /// Whether this node, as the leader of <see cref="CurrentTerm"/>, holds <paramref name="follower"/>'s log to
    /// disagree with its own where the two cannot, so that it sends that follower nothing.
    /// </summary>
    /// <param name="follower">The follower to look up.</param>
    /// <returns>
    /// <see langword="true"/> from a current-term divergence reply of the follower until a later reply of it
    /// succeeds or this leadership ends, and <see langword="false"/> on a node that is not the leader.
    /// </returns>
    /// <exception cref="ArgumentException">Thrown if <paramref name="follower"/> is not a member of the cluster.</exception>
    /// <remarks>
    /// <see cref="RaftRunner{TCommand}"/> sends no append to such a follower. A host that drives the node itself
    /// asks here before each <see cref="CreateAppendEntries(ReplicaId)"/>. A reader beside a running loop may see
    /// a stale answer.
    /// </remarks>
    public bool HasDiverged(ReplicaId follower)
    {
        int followerIndex = IndexOf(follower);
        if(followerIndex < 0)
        {
            throw new ArgumentException("Only a member of the cluster has replication progress.", nameof(follower));
        }

        return Role == RaftRole.Leader && progress[followerIndex].HasDiverged;
    }


    /// <summary>The index of the last log entry, or <see cref="LogIndex.BeforeFirst"/> when the log is empty.</summary>
    private LogIndex LastLogIndex => new(log.Count);


    /// <summary>The term of the last log entry, or <see cref="Term.Zero"/> when the log is empty.</summary>
    private Term LastLogTerm => log.Count == 0 ? Term.Zero : log[^1].Term;


    /// <summary>A strict majority of the cluster.</summary>
    private int Quorum => (members.Length / 2) + 1;


    /// <summary>
    /// The position <paramref name="replica"/> holds in the membership, or a negative value when it holds
    /// none.
    /// </summary>
    /// <param name="replica">The identity to locate.</param>
    /// <returns>The membership index, or a negative value for a non-member.</returns>
    /// <remarks>
    /// The per-follower indices are addressed through this, so a non-member has no slot to be written to and
    /// cannot be recorded at all. A linear scan is what a Raft membership wants: it is a handful of entries,
    /// held contiguously, and comparing them costs less than hashing an identity.
    /// </remarks>
    private int IndexOf(ReplicaId replica)
    {
        for(int i = 0; i < members.Length; i++)
        {
            if(members[i].Equals(replica))
            {
                return i;
            }
        }

        return -1;
    }


    /// <summary>
    /// Reverts to a follower in <paramref name="newTerm"/>, clearing the vote and any candidacy state. The
    /// observed leader is preserved; the caller updates it when the new term has a known leader.
    /// </summary>
    /// <param name="newTerm">The newer term to adopt.</param>
    private void StepDownTo(Term newTerm)
    {
        CurrentTerm = newTerm;
        Role = RaftRole.Follower;
        VotedFor = null;
        ClearVotes();
    }


    /// <summary>The number of members that have granted this node a vote in the current candidacy.</summary>
    private int VoteCount
    {
        get
        {
            int granted = 0;
            for(int i = 0; i < votesGranted.Length; i++)
            {
                if(votesGranted[i])
                {
                    granted++;
                }
            }

            return granted;
        }
    }


    private void ClearVotes() => Array.Clear(votesGranted);


    /// <summary>
    /// Transitions a winning candidate to leader and initializes per-peer replication state: every peer's
    /// <see cref="FollowerProgress"/> to the entry just past the leader's log with nothing known replicated.
    /// </summary>
    private void BecomeLeader()
    {
        Role = RaftRole.Leader;
        LeaderId = Id;

        FollowerProgress initial = FollowerProgress.StartingFrom(LastLogIndex);
        for(int i = 0; i < members.Length; i++)
        {
            progress[i] = initial;
        }

        //The leader always matches its own complete log; this seeds the majority count for commit decisions.
        progress[selfIndex] = initial.Confirmed(LastLogIndex);
    }


    /// <summary>
    /// Tests whether a candidate's last-entry (<paramref name="candidateLastTerm"/>,
    /// <paramref name="candidateLastIndex"/>) is at least as up-to-date as this node's log, per the election
    /// restriction: a higher last term wins outright, and on an equal last term the longer (or equal) log wins.
    /// </summary>
    /// <param name="candidateLastTerm">The term of the candidate's last log entry.</param>
    /// <param name="candidateLastIndex">The index of the candidate's last log entry.</param>
    /// <returns><see langword="true"/> if the candidate's log is at least as up-to-date as this node's.</returns>
    private bool IsCandidateLogAtLeastAsUpToDate(Term candidateLastTerm, LogIndex candidateLastIndex)
    {
        Term ourLastTerm = LastLogTerm;
        LogIndex ourLastIndex = LastLogIndex;

        if(candidateLastTerm != ourLastTerm)
        {
            return candidateLastTerm > ourLastTerm;
        }

        return candidateLastIndex >= ourLastIndex;
    }


    /// <summary>
    /// Advances <see cref="CommitIndex"/> to the highest index <c>N</c> for which a majority of
    /// <c>matchIndex</c> (counting the leader itself) is at least <c>N</c> <em>and</em> <c>Log[N]</c> was
    /// created in the current term. The current-term clause is the Figure 8 rule: a leader never commits an
    /// entry from a prior term on replica count alone — such an entry commits only as a side effect of a
    /// current-term entry above it reaching a majority.
    /// </summary>
    private void TryAdvanceCommitIndex()
    {
        for(LogIndex candidate = LastLogIndex; candidate > CommitIndex; candidate = candidate.Previous())
        {
            //Figure 8: only entries from the leader's current term are committed by counting replicas.
            if(log[candidate.Position].Term != CurrentTerm)
            {
                continue;
            }

            int replicatedCount = 0;
            for(int i = 0; i < members.Length; i++)
            {
                if(progress[i].MatchIndex >= candidate)
                {
                    replicatedCount++;
                }
            }

            if(replicatedCount >= Quorum)
            {
                CommitIndex = candidate;

                return;
            }
        }
    }


    private string DebuggerDisplay => $"RaftNode: {Role}, term {CurrentTerm.Value}, log {log.Count}, commit {CommitIndex.Value}";
}
