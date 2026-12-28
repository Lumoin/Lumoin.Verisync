using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Lumoin.Verisync.Core;

/// <summary>
/// Drives the Fast CASPaxos protocol from the proposer side over a set of acceptor endpoints. It depends only
/// on <see cref="ConsensusEndpointDelegate{TValue}"/>, so the same proposer runs over in-process calls, in-memory
/// channels, or sockets.
/// </summary>
/// <typeparam name="TValue">The register value type.</typeparam>
/// <remarks>
/// <para>
/// <see cref="TryFastWriteAsync"/> sends an accept directly to every acceptor (the leaderless fast path) and
/// reports whether a fast quorum accepted. <see cref="RecoverAsync"/> runs a classic ballot — prepare, recover
/// the value (tallying the fast-round winner), apply the change, accept — when the fast round was contended.
/// </para>
/// <para>
/// A phase settles as soon as its quorum has granted it, or as soon as too few acceptors are left for that, so an
/// acceptor that answers late or never delays no phase a quorum answered. A phase that neither condition has
/// settled waits for the acceptors still outstanding, and the caller's token bounds that wait.
/// </para>
/// <para>
/// The calls outstanding when a phase settles are abandoned rather than cancelled, and the next phase calls every
/// acceptor again, so two calls to one acceptor can overlap. <see cref="ConsensusEndpointDelegate{TValue}"/>
/// states what that asks of a transport.
/// </para>
/// <para>
/// An endpoint that throws counts as no answer, an <see cref="OperationCanceledException"/> included while the
/// caller's token is not signalled. Once the caller's token is signalled, a phase whose quorum has not granted it
/// throws <see cref="OperationCanceledException"/>.
/// </para>
/// </remarks>
public sealed class FastProposer<TValue>
{
    private IReadOnlyList<ConsensusEndpointDelegate<TValue>> Acceptors { get; }


    /// <summary>
    /// Initializes a proposer over <paramref name="acceptors"/>.
    /// </summary>
    /// <param name="acceptors">The acceptor endpoints.</param>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="acceptors"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Thrown if <paramref name="acceptors"/> is empty.</exception>
    public FastProposer(IReadOnlyList<ConsensusEndpointDelegate<TValue>> acceptors)
    {
        ArgumentNullException.ThrowIfNull(acceptors);
        if(acceptors.Count == 0)
        {
            throw new ArgumentException("At least one acceptor is required.", nameof(acceptors));
        }

        Acceptors = acceptors;
    }


    /// <summary>The fast-quorum size: a supermajority of <c>(3N + 3) / 4</c>.</summary>
    public int FastQuorum => ((3 * Acceptors.Count) + 3) / 4;

    /// <summary>The classic-quorum size: a strict majority.</summary>
    public int ClassicQuorum => (Acceptors.Count / 2) + 1;


    /// <summary>
    /// Proposes <paramref name="value"/> on the fast path to every acceptor and reports whether a fast quorum accepted.
    /// </summary>
    /// <param name="fastBallot">The fast-round ballot. Must be a fast ballot.</param>
    /// <param name="value">The value to propose.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="next">
    /// An optional fast ballot to piggyback on the accept. Each acceptor that accepts also raises its promise
    /// to <paramref name="next"/>, establishing the next fast round on that acceptor so a subsequent
    /// <see cref="TryFastWriteAsync"/> at <paramref name="next"/> can blind-write without a prepare.
    /// </param>
    /// <returns>The number of acceptors known to have accepted when the round settled, and whether that is a fast quorum.</returns>
    /// <exception cref="ArgumentException">Thrown if <paramref name="fastBallot"/> is not a fast ballot or is <see cref="FastBallot.Zero"/>.</exception>
    /// <exception cref="OperationCanceledException">Thrown if <paramref name="cancellationToken"/> is signalled before a fast quorum has accepted.</exception>
    /// <remarks>
    /// A failed fast write is retried with the <em>same</em> fast ballot and value — acceptors treat the
    /// exact (ballot, value) retry idempotently — or completed through <see cref="RecoverAsync"/>. Acceptors
    /// reject fast ballots above their promise, so a higher fast round cannot be used to retry: a fast round
    /// is blind-writable only once it has been established, either as the pre-promised initial round or by a
    /// preceding accept that piggybacked it as its <paramref name="next"/> ballot. Piggybacking a next fast
    /// ballot is a liveness optimization: a subsequent <see cref="TryFastWriteAsync"/> at that ballot succeeds
    /// on the acceptors that saw the raise, but safety never depends on how many did — an acceptor that missed
    /// the piggyback simply rejects the next fast write, which then falls back to recovery. Supply
    /// <paramref name="next"/> only when this accept can reach at least <see cref="FastQuorum"/> acceptors: a
    /// round armed on fewer is one no fast quorum can complete, so the write that follows it always falls
    /// back. The returned accepted count is the breadth to apply that rule against.
    /// </remarks>
    public async Task<(int AcceptedCount, bool IsCommitted)> TryFastWriteAsync(FastBallot fastBallot, TValue value, CancellationToken cancellationToken, FastBallot? next = null)
    {
        if(!fastBallot.IsFast)
        {
            throw new ArgumentException("A fast write requires a fast ballot.", nameof(fastBallot));
        }

        if(fastBallot.IsZero)
        {
            throw new ArgumentException("A fast write requires a ballot of a real round, and the zero ballot records that nothing was accepted.", nameof(fastBallot));
        }

        AcceptRequest<TValue> request = new(fastBallot, value, next);
        ConsensusReply<TValue>?[] replies = await GatherAsync(request, FastQuorum, cancellationToken).ConfigureAwait(false);

        int accepted = CountGrants(request, replies);

        return (accepted, accepted >= FastQuorum);
    }


    /// <summary>
    /// Runs a classic recovery round under <paramref name="classicBallot"/>: prepares a majority, recovers the
    /// value (tallying the fast-round winner when the highest accepted ballot is a fast ballot), applies
    /// <paramref name="update"/>, and accepts the result.
    /// </summary>
    /// <param name="classicBallot">
    /// The classic recovery ballot. Must be a proposer-owned (non-fast) ballot that no other recovery has used,
    /// one made before the proposing process restarted included.
    /// </param>
    /// <param name="update">The change function applied to the recovered value.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="next">
    /// An optional fast ballot to piggyback on the final accept. Each acceptor that accepts the recovered value
    /// also raises its promise to <paramref name="next"/>, establishing that fast round so a following
    /// <see cref="TryFastWriteAsync"/> at <paramref name="next"/> can blind-write — letting a recovery hand off
    /// straight back to the coordinator-free fast path.
    /// </param>
    /// <returns>The change outcome.</returns>
    /// <exception cref="ArgumentException">Thrown if <paramref name="classicBallot"/> is a fast ballot or <see cref="FastBallot.Zero"/>.</exception>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="update"/> is <see langword="null"/>.</exception>
    /// <exception cref="OperationCanceledException">Thrown if <paramref name="cancellationToken"/> is signalled before a majority has granted the phase that is running.</exception>
    /// <remarks>
    /// <para>
    /// The caller allocates the ballot and owes its uniqueness, as <see cref="FastBallot.Classic"/> describes.
    /// An acceptor promises each classic ballot at most once, so a call that repeats a ballot is refused by
    /// every acceptor that promised it earlier. When those leave no majority the call reports that nothing was
    /// chosen, with no accept sent, and the caller recovers at a higher ballot. The same holds for a call
    /// whose own prepare a transport delivers twice when only the second answer arrives.
    /// </para>
    /// <para>
    /// Piggybacking a next fast ballot is a liveness optimization: a subsequent <see cref="TryFastWriteAsync"/>
    /// at that ballot succeeds on the acceptors that saw the raise, but safety never depends on how many did.
    /// </para>
    /// <para>
    /// The arming rule for that piggyback is to supply <paramref name="next"/> only when the accept carrying
    /// it can reach at least <see cref="FastQuorum"/> acceptors. An accept that lands on fewer arms a fast
    /// round no quorum can complete, so the following fast write is a wasted round trip that always falls
    /// back to recovery. <see cref="ChangeOutcome{TValue}.AcceptedCount"/> is the breadth known when the majority
    /// settled the phase, and the accepts still outstanding can land after it. A count of
    /// <see cref="FastQuorum"/> or more therefore proves the round armed, and a lower one does not prove that it
    /// is not. Omitting <paramref name="next"/> keeps the register in classic mode and is the conservative
    /// default.
    /// </para>
    /// </remarks>
    public async Task<ChangeOutcome<TValue>> RecoverAsync(FastBallot classicBallot, ChangeRegisterValueDelegate<TValue> update, CancellationToken cancellationToken, FastBallot? next = null)
    {
        if(classicBallot.IsFast)
        {
            throw new ArgumentException("Recovery requires a classic (proposer-owned) ballot.", nameof(classicBallot));
        }

        ArgumentNullException.ThrowIfNull(update);

        ConsensusReply<TValue>?[] prepareReplies = await GatherAsync(new PrepareRequest<TValue>(classicBallot), ClassicQuorum, cancellationToken).ConfigureAwait(false);

        int promises = 0;
        FastBallot highestAccepted = FastBallot.Zero;
        TValue? recovered = default;
        var promised = new List<PrepareReply<TValue>>(prepareReplies.Length);
        foreach(ConsensusReply<TValue>? reply in prepareReplies)
        {
            if(reply is PrepareReply<TValue> { Promised: true } prepareReply)
            {
                promises++;
                promised.Add(prepareReply);
                if(prepareReply.AcceptedBallot > highestAccepted)
                {
                    highestAccepted = prepareReply.AcceptedBallot;
                    recovered = prepareReply.AcceptedValue;
                }
            }
        }

        if(promises < ClassicQuorum)
        {
            return new ChangeOutcome<TValue>(false, default, 0);
        }

        if(!highestAccepted.IsZero && highestAccepted.IsFast)
        {
            recovered = TallyFastWinner(promised, highestAccepted, recovered);
        }

        TValue newValue = update(recovered);
        AcceptRequest<TValue> acceptRequest = new(classicBallot, newValue, next);
        ConsensusReply<TValue>?[] acceptReplies = await GatherAsync(acceptRequest, ClassicQuorum, cancellationToken).ConfigureAwait(false);

        int accepts = CountGrants(acceptRequest, acceptReplies);

        return accepts >= ClassicQuorum
            ? new ChangeOutcome<TValue>(true, newValue, accepts)
            : new ChangeOutcome<TValue>(false, default, accepts);
    }


    /// <summary>
    /// Sends <paramref name="request"/> to every acceptor and gathers replies until <paramref name="quorum"/>
    /// acceptors granted it or too few are left outstanding for that.
    /// </summary>
    /// <param name="request">The request of the phase.</param>
    /// <param name="quorum">How many grants settle the phase.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The replies in acceptor order, holding <see langword="null"/> for an acceptor that faulted or had not answered.</returns>
    /// <exception cref="OperationCanceledException">Thrown if <paramref name="cancellationToken"/> is signalled before the quorum granted the request.</exception>
    /// <remarks>
    /// Every reply that has arrived when the phase settles is returned, the ones beyond the quorum included. The
    /// calls still outstanding are left to run, so their request still reaches its acceptor.
    /// </remarks>
    private async Task<ConsensusReply<TValue>?[]> GatherAsync(ConsensusRequest<TValue> request, int quorum, CancellationToken cancellationToken)
    {
        var outstanding = new List<Task<ConsensusReply<TValue>?>>(Acceptors.Count);
        var calls = new Task<ConsensusReply<TValue>?>[Acceptors.Count];
        for(int i = 0; i < calls.Length; i++)
        {
            calls[i] = SafeRequestAsync(Acceptors[i], request, cancellationToken);
            outstanding.Add(calls[i]);
        }

        while(true)
        {
            //A reply counts only once its call has left the outstanding set, so no acceptor is counted both as
            //granted and as still able to grant.
            outstanding.RemoveAll(static call => call.IsCompleted);
            var replies = new ConsensusReply<TValue>?[calls.Length];
            for(int i = 0; i < calls.Length; i++)
            {
                if(!outstanding.Contains(calls[i]))
                {
                    replies[i] = await calls[i].ConfigureAwait(false);
                }
            }

            int granted = CountGrants(request, replies);
            if(granted >= quorum)
            {
                return replies;
            }

            //An endpoint may answer a signalled token with any fault, so the token decides whether an unsettled
            //phase is a cancellation.
            cancellationToken.ThrowIfCancellationRequested();

            if(granted + outstanding.Count < quorum)
            {
                return replies;
            }

            await ((Task)Task.WhenAny(outstanding).WaitAsync(cancellationToken)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }


    /// <summary>Calls one acceptor and reduces every fault to the absence of a reply.</summary>
    /// <param name="endpoint">The acceptor's endpoint.</param>
    /// <param name="request">The request to send.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The reply, or <see langword="null"/> when the endpoint threw.</returns>
    private static async Task<ConsensusReply<TValue>?> SafeRequestAsync(ConsensusEndpointDelegate<TValue> endpoint, ConsensusRequest<TValue> request, CancellationToken cancellationToken)
    {
        try
        {
            return await endpoint(request, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            //An unreachable or faulty acceptor counts as no response — neither a promise nor an accept.
            return null;
        }
    }


    /// <summary>Determines whether <paramref name="reply"/> grants what <paramref name="request"/> asked for.</summary>
    /// <param name="request">The request of the phase.</param>
    /// <param name="reply">The acceptor's reply, or <see langword="null"/> when there is none.</param>
    /// <returns>
    /// <see langword="true"/> for a promise to a prepare and for an acceptance at the ballot of an accept.
    /// </returns>
    private static bool IsGrant(ConsensusRequest<TValue> request, ConsensusReply<TValue>? reply)
    {
        return request switch
        {
            PrepareRequest<TValue> => reply is PrepareReply<TValue> { Promised: true },
            AcceptRequest<TValue> accept => reply is AcceptReply<TValue> { Accepted: true } accepted && accepted.Ballot == accept.Ballot,
            _ => false
        };
    }


    /// <summary>Counts the acceptors that granted <paramref name="request"/>.</summary>
    /// <param name="request">The request of the phase.</param>
    /// <param name="replies">The replies the phase gathered.</param>
    /// <returns>The number of grants.</returns>
    private static int CountGrants(ConsensusRequest<TValue> request, ConsensusReply<TValue>?[] replies)
    {
        int granted = 0;
        foreach(ConsensusReply<TValue>? reply in replies)
        {
            if(IsGrant(request, reply))
            {
                granted++;
            }
        }

        return granted;
    }


    private static TValue? TallyFastWinner(List<PrepareReply<TValue>> replies, FastBallot highestAccepted, TValue? fallback)
    {
        var counts = new List<(TValue? Value, int Count)>();
        foreach(PrepareReply<TValue> reply in replies)
        {
            if(reply.AcceptedBallot != highestAccepted)
            {
                continue;
            }

            bool found = false;
            for(int i = 0; i < counts.Count; i++)
            {
                if(EqualityComparer<TValue>.Default.Equals(counts[i].Value, reply.AcceptedValue))
                {
                    counts[i] = (counts[i].Value, counts[i].Count + 1);
                    found = true;
                    break;
                }
            }

            if(!found)
            {
                counts.Add((reply.AcceptedValue, 1));
            }
        }

        if(counts.Count == 0)
        {
            return fallback;
        }

        (TValue? Value, int Count) winner = counts[0];
        for(int i = 1; i < counts.Count; i++)
        {
            if(counts[i].Count > winner.Count)
            {
                winner = counts[i];
            }
        }

        return winner.Value;
    }
}
