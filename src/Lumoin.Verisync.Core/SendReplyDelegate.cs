using System.Threading;
using System.Threading.Tasks;

namespace Lumoin.Verisync.Core;

/// <summary>
/// Sends a <see cref="ConsensusReply{TValue}"/> back to the proposer that issued the request: it is the
/// reply sink of a <see cref="ConsensusNode{TValue}"/>, a push writer over the chosen transport — an
/// in-memory channel, a socket, or any duplex pipe.
/// </summary>
/// <typeparam name="TValue">The register value type.</typeparam>
/// <param name="reply">The reply to send back to the proposer.</param>
/// <param name="cancellationToken">The cancellation token.</param>
/// <returns>A task that completes once the reply has been handed to the transport.</returns>
/// <remarks>
/// The node awaits the sink after handling each request and, where the acceptor state the reply rests on is
/// not yet durable, only after the durability hook has made it so, so an unpersisted promise is never
/// observable. Under <see cref="EphemeralPersistence.Acceptor{TValue}"/> nothing is made durable. Throwing
/// fails closed: the exception propagates out of <see cref="ConsensusNode{TValue}.RunAsync"/> and ends the
/// node loop, since a node whose transport has failed cannot keep serving requests.
/// </remarks>
public delegate ValueTask SendReplyDelegate<TValue>(ConsensusReply<TValue> reply, CancellationToken cancellationToken);
