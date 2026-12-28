using System.Threading;
using System.Threading.Tasks;

namespace Lumoin.Verisync.Core;

/// <summary>
/// Sends a consensus request to a single acceptor and awaits its reply. This is the proposer's only view of
/// an acceptor — the transport behind it may be an in-process call, an in-memory channel, or a socket, which
/// is what makes the proposer transport-agnostic.
/// </summary>
/// <typeparam name="TValue">The register value type.</typeparam>
/// <param name="request">The request to send.</param>
/// <param name="cancellationToken">The cancellation token.</param>
/// <returns>The acceptor's reply.</returns>
/// <remarks>
/// <para>
/// Correlation is per call and never per acceptor. <see cref="FastProposer{TValue}"/> abandons rather than
/// cancels the calls still outstanding once a quorum settled a phase, and the next phase calls every acceptor
/// again, so two calls to one acceptor can be outstanding at once. A promise does not name the ballot it was
/// given for, so an implementation that hands one call the reply of another reports a promise that was never
/// given, and nothing above it can tell.
/// </para>
/// <para>
/// An implementation may delay, repeat or lose a request, and may impose its own deadline and throw. The
/// proposer counts every fault as no answer.
/// </para>
/// </remarks>
public delegate ValueTask<ConsensusReply<TValue>> ConsensusEndpointDelegate<TValue>(ConsensusRequest<TValue> request, CancellationToken cancellationToken);
