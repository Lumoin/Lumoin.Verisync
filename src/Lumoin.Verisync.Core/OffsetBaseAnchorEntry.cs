namespace Lumoin.Verisync.Core;

/// <summary>
/// One base-offset-translation entry of a serialized <see cref="OffsetAnchoredSequence{TValue}"/>: a
/// previous-generation base offset, the current-generation anchor that serves it, and whether that anchor is
/// the element itself. See <see cref="OffsetAnchoredSequence{TValue}.TranslateAnchor"/>.
/// </summary>
/// <param name="PreviousOffset">The previous-generation base offset.</param>
/// <param name="Target">The serialized current-generation anchor serving the previous offset.</param>
/// <param name="Kind">
/// <see cref="AnchorTranslationKind.Exact"/> when the entry survived at the shifted position
/// <paramref name="Target"/> names, <see cref="AnchorTranslationKind.Nearest"/> when reclamation dropped it
/// and <paramref name="Target"/> is the gap anchor, possibly the head, of its old position.
/// </param>
/// <remarks>
/// Each base-changing compaction replaces this map with the generation's own translation, so a key serves
/// exactly one generation, the immediately preceding one, and a target is always a current-generation bare
/// anchor. An incoming base address carries the generation it was read at, so the translation seam serves it
/// through this map only at the one generation these keys number, and fails closed otherwise.
/// </remarks>
public sealed record OffsetBaseAnchorEntry(int PreviousOffset, OffsetAnchorState Target, AnchorTranslationKind Kind);
