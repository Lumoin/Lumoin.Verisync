using Lumoin.Verisync.Core;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// What is observed of one end after its run. Each value stands for the field of the model's role record that
/// <see cref="SessionTraceModule"/> writes it under.
/// </summary>
/// <param name="State">The session's state.</param>
/// <param name="IsConverged">Whether the session reports converged.</param>
/// <param name="HasRefused">Whether this end refused, by its host or because its channel could not carry a frame.</param>
/// <param name="HasRejected">Whether the run ended on a frame of the peer that breaks the protocol.</param>
/// <param name="Applied">The calls of the elements hook that returned.</param>
/// <param name="PartialFolds">The calls among them that carried a context to fold.</param>
/// <param name="Drops">The calls of the drop hook that returned.</param>
/// <param name="Merges">The calls of the merge hook that returned.</param>
internal sealed record SessionTraceEndState(
    AntiEntropySessionState State,
    bool IsConverged,
    bool HasRefused,
    bool HasRejected,
    int Applied,
    int PartialFolds,
    int Drops,
    int Merges);
