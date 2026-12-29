namespace Lumoin.Verisync.Tests;

/// <summary>The ways the run of a runner ends, one for each path that ends it.</summary>
internal enum LoopEnd
{
    /// <summary>The completed queue drained.</summary>
    Completed,

    /// <summary>The runner's token was signalled in a write.</summary>
    Cancelled,

    /// <summary>A write failed.</summary>
    Faulted,

    /// <summary>The start failed over a null delegate other than the one told of the end.</summary>
    NullDelegate,

    /// <summary>The start failed over a node another runner owns.</summary>
    RefusedClaim
}
