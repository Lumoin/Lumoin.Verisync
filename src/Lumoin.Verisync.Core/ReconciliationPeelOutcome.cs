namespace Lumoin.Verisync.Core;

/// <summary>
/// How a decode by <see cref="ReconciliationPeel.Decode"/> or <see cref="ReconciliationPeel.DecodeWhole"/> ended.
/// </summary>
public enum ReconciliationPeelOutcome
{
    /// <summary>
    /// The symbols did not suffice to recover the whole difference. The items decoded are part of it. A decode of zero
    /// symbols ends so too.
    /// </summary>
    Incomplete = 0,

    /// <summary>
    /// The difference is fully recovered: there was at least one symbol and cell zero ended neutral.
    /// </summary>
    Complete = 1,

    /// <summary>
    /// The decode stopped because one more item would have decoded and the item limit was full.
    /// </summary>
    ItemLimitReached = 2,
}
