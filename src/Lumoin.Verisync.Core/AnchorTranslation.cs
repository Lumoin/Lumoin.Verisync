using System;

namespace Lumoin.Verisync.Core;

/// <summary>
/// The answer of a sequence's anchor translation: the address that is current in the sequence, and whether it
/// names the same element as the address that was translated.
/// </summary>
/// <typeparam name="TAnchor">The stable addressing type.</typeparam>
/// <param name="Anchor">The address that is current in the translating sequence.</param>
/// <param name="Kind">Whether <paramref name="Anchor"/> names the same element or the nearest retained position.</param>
/// <exception cref="ArgumentNullException">Thrown if <paramref name="Anchor"/> is <see langword="null"/>.</exception>
/// <exception cref="ArgumentOutOfRangeException">Thrown if <paramref name="Kind"/> is neither <see cref="AnchorTranslationKind.Exact"/> nor <see cref="AnchorTranslationKind.Nearest"/>.</exception>
/// <remarks>
/// An insertion may go after either kind. A remove acts only on an exact translation: a nearest one means the
/// element is already gone, and its address names a neighbour that nobody asked to remove. The overloads of
/// <c>Remove</c> that take a translation apply this rule.
/// </remarks>
public sealed record AnchorTranslation<TAnchor>(TAnchor Anchor, AnchorTranslationKind Kind)
{
    /// <summary>The address that is current in the translating sequence.</summary>
    /// <exception cref="ArgumentNullException">Thrown if the assigned address is <see langword="null"/>.</exception>
    public TAnchor Anchor { get; init { field = ValidateAnchor(value); } } = ValidateAnchor(Anchor);

    /// <summary>Whether <see cref="Anchor"/> names the same element or the nearest retained position.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Thrown if the assigned kind is neither <see cref="AnchorTranslationKind.Exact"/> nor <see cref="AnchorTranslationKind.Nearest"/>.</exception>
    public AnchorTranslationKind Kind { get; init { field = ValidateKind(value); } } = ValidateKind(Kind);

    /// <summary>Whether <see cref="Anchor"/> names the same element as the address that was translated.</summary>
    public bool IsExact => Kind == AnchorTranslationKind.Exact;


    /// <summary>Refuses an absent address.</summary>
    /// <param name="anchor">The address to check.</param>
    /// <returns>The address.</returns>
    private static TAnchor ValidateAnchor(TAnchor anchor)
    {
        ArgumentNullException.ThrowIfNull(anchor);

        return anchor;
    }


    /// <summary>Refuses a kind that names no relation.</summary>
    /// <param name="kind">The kind to check.</param>
    /// <returns>The kind.</returns>
    private static AnchorTranslationKind ValidateKind(AnchorTranslationKind kind)
    {
        if(kind is not (AnchorTranslationKind.Exact or AnchorTranslationKind.Nearest))
        {
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "A translation is either exact or nearest.");
        }

        return kind;
    }
}
