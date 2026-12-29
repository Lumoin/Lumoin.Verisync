namespace Lumoin.Verisync.Core;

/// <summary>
/// Whether a translated sequence address names the element the original address named, or only the position
/// nearest to where that element stood.
/// </summary>
/// <remarks>
/// The zero value claims neither, so an absent field of a serialized translation entry cannot be read as a
/// claim. No translation carries it.
/// </remarks>
public enum AnchorTranslationKind
{
    /// <summary>No relation is named. A translation refuses to be constructed with this value.</summary>
    None = 0,

    /// <summary>The translated address names the same element, or the same virtual head, as the original.</summary>
    Exact = 1,

    /// <summary>
    /// The element the original address named is gone, and the translated address names the nearest retained
    /// position. It serves an insertion after the position and nothing that acts on the element itself.
    /// </summary>
    Nearest = 2
}
