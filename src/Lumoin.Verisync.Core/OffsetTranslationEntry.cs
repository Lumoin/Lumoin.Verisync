namespace Lumoin.Verisync.Core;

/// <summary>
/// One dot-translation entry of a serialized <see cref="OffsetAnchoredSequence{TValue}"/>: a dot compaction
/// consumed, the current-generation anchor that serves addresses expressed against it, and whether that
/// anchor is the element itself. See <see cref="OffsetAnchoredSequence{TValue}.TranslateAnchor"/>.
/// </summary>
/// <param name="Consumed">The serialized identity of the consumed dot.</param>
/// <param name="Target">The serialized current-generation anchor serving the consumed dot.</param>
/// <param name="Kind">
/// <see cref="AnchorTranslationKind.Exact"/> when compaction converted the dot into the base element
/// <paramref name="Target"/> names, <see cref="AnchorTranslationKind.Nearest"/> when compaction dropped it
/// with its certified remove and <paramref name="Target"/> is the gap anchor of its old position.
/// </param>
/// <remarks>
/// A dropped dot need not be absent from the vertices: a laggard merge can resurrect a dropped tombstone
/// while the entry remains, which is harmless because anchor lookups consult the vertices first. A converted
/// dot is never a vertex or a tombstone target.
/// </remarks>
public sealed record OffsetTranslationEntry(DotState Consumed, OffsetAnchorState Target, AnchorTranslationKind Kind);
