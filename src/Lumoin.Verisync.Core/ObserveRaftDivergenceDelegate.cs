using System.Threading;
using System.Threading.Tasks;

namespace Lumoin.Verisync.Core;

/// <summary>
/// Tells the host that this node and a peer hold logs that disagree where they cannot, which is an operator's
/// matter rather than the protocol's.
/// </summary>
/// <param name="divergence">What was found, with whom, and on which side of the exchange this node stood.</param>
/// <param name="cancellationToken">The cancellation token.</param>
/// <returns>A task that completes once the host has taken note.</returns>
/// <remarks>
/// <see cref="RaftRunner{TCommand}"/> awaits this on its loop, after the persist and apply hooks and before the
/// send that follows. A follower calls it for every append it refuses that way, and a leader for every such
/// refusal it receives in its current term, so one condition can be reported more than once. A throw ends the
/// loop like a throw of any other hook, and a follower's refusal is then not sent.
/// </remarks>
public delegate ValueTask ObserveRaftDivergenceDelegate(RaftDivergence divergence, CancellationToken cancellationToken);
