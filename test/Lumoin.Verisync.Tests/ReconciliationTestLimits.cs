using Lumoin.Verisync.Core;

namespace Lumoin.Verisync.Tests;

/// <summary>The limits the reconciliation tests give sessions and decoders when the limit is not what they test.</summary>
internal static class ReconciliationTestLimits
{
    /// <summary>
    /// A <see cref="AntiEntropySession{TElement}.MaxAbsorbedSymbols"/> no honest stream in the suite comes near.
    /// </summary>
    public const int MaxAbsorbedSymbols = 1 << 20;

    /// <summary>
    /// A <see cref="AntiEntropySession{TElement}.MaxCounterAdvance"/> above any the suite's honest histories make.
    /// </summary>
    public const long MaxCounterAdvance = 1L << 20;

    /// <summary>
    /// A <see cref="AntiEntropySession{TElement}.MaxTransferPartEntries"/> above any transfer in the suite, so each
    /// transfer is one frame.
    /// </summary>
    public const int MaxTransferPartEntries = 1 << 16;
}
