using Lumoin.Verisync.Core;

namespace Lumoin.Verisync.Tests;

/// <summary>The delegate for the end of a runner's loop that a test passes when the end is not what it is about.</summary>
internal static class LoopEnds
{
    /// <summary>A delegate that does nothing.</summary>
    public static ObserveLoopEndDelegate Ignored { get; } = static _ => { };
}
