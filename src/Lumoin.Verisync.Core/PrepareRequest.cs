namespace Lumoin.Verisync.Core;

/// <summary>
/// A request that an acceptor promise a ballot, returning whatever value it has already accepted so the
/// proposer can recover an in-progress value.
/// </summary>
/// <typeparam name="TValue">The register value type.</typeparam>
/// <param name="Ballot">
/// The proposing ballot, used by one recovery only as <see cref="FastBallot.Classic"/> describes. An acceptor
/// promises it at most once.
/// </param>
public sealed record PrepareRequest<TValue>(FastBallot Ballot): ConsensusRequest<TValue>;
