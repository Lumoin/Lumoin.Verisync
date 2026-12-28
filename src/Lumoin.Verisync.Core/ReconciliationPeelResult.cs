namespace Lumoin.Verisync.Core;

/// <summary>
/// What a decode by <see cref="ReconciliationPeel.Decode"/> or <see cref="ReconciliationPeel.DecodeWhole"/> came to.
/// </summary>
/// <param name="DecodedCount">The number of items written to the items room, consecutively from its start.</param>
/// <param name="Outcome">How the decode ended.</param>
/// <param name="AbsorbedCount">
/// The number of leading symbols the decode took in before it ended. A <see cref="ReconciliationPeel.DecodeWhole"/> takes
/// every symbol in first, so there it is the number of symbols in the run, whatever the outcome, and not a number the
/// difference needed. The rest holds for <see cref="ReconciliationPeel.Decode"/>. With
/// <see cref="ReconciliationPeelOutcome.Complete"/> it is the length of the first prefix at which the decode was complete,
/// and the symbols past it are not examined. For the combined symbols of two sets, barring a checksum collision, it is then
/// the least number of leading symbols that decode completely, and what <see cref="ReconciliationDecoder.AbsorbedCount"/>
/// reads when a decoder fed the same symbols in order first turns complete. With
/// <see cref="ReconciliationPeelOutcome.Incomplete"/> it is the number of symbols in the run. With
/// <see cref="ReconciliationPeelOutcome.ItemLimitReached"/> it is the number taken in when the limit stopped the decode.
/// </param>
/// <param name="PurityCheckCount">
/// The number of purity evaluations of non-neutral cells in this decode, each one masquerade opportunity as
/// <see cref="ReconciliationDecoder.PurityCheckCount"/> defines it. It depends on the order of the peel, so it need not
/// equal the number a <see cref="ReconciliationDecoder"/> reports for the same symbols.
/// </param>
/// <param name="FalseDecodeProbabilityBound">
/// The bound on the probability that this decode accepted a mixed cell as an item: the union over the purity checks it
/// made, <c>PurityCheckCount * 2^(-8 * ChecksumWidth)</c>, clamped to one. At one it says nothing about the decode. The
/// bound is against random corruption, not against an adversary who holds the checksum key.
/// </param>
public readonly record struct ReconciliationPeelResult(int DecodedCount, ReconciliationPeelOutcome Outcome, int AbsorbedCount, long PurityCheckCount, double FalseDecodeProbabilityBound);
