using Lumoin.Verisync.Core;

namespace Lumoin.Verisync.Tests;

/// <summary>Tells whether an end's channel reports a frame as too large to carry.</summary>
/// <param name="envelope">The frame the end is about to send.</param>
/// <returns><see langword="true"/> when the channel cannot carry the frame.</returns>
internal delegate bool SessionTraceChannelRefusesDelegate(ReconciliationEnvelope<string> envelope);
