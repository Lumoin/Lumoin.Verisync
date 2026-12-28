using System.Threading;
using System.Threading.Tasks;

namespace Lumoin.Verisync.Core;

/// <summary>
/// Sends a <see cref="RecordReply{TValue}"/> back to the proposer that issued the request. It is the reply
/// sink of a <see cref="QuePaxaNode{TValue}"/>, a push writer over the chosen transport, such as an in-memory
/// channel, a socket, or any duplex pipe.
/// </summary>
/// <typeparam name="TValue">The register value type.</typeparam>
/// <param name="reply">The reply to send back to the proposer.</param>
/// <param name="cancellationToken">The cancellation token.</param>
/// <returns>A task that completes once the reply has been handed to the transport.</returns>
/// <remarks>
/// The node awaits the sink after handling each request and, where the recorder state the reply rests on is
/// not yet durable, only after the durability hook has made it so, so a step and a first proposal a proposer
/// has read are never unpersisted. Under <see cref="EphemeralPersistence.Recorder{TValue}"/> nothing is made
/// durable. Throwing fails closed: the exception propagates out of
/// <see cref="QuePaxaNode{TValue}.RunAsync"/> and ends the node loop.
/// </remarks>
public delegate ValueTask SendRecordReplyDelegate<TValue>(RecordReply<TValue> reply, CancellationToken cancellationToken);
