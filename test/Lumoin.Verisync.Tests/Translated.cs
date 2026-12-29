using Lumoin.Verisync.Core;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// Builds the expected answer of an anchor translation, so an assertion states the address and whether it is
/// the same element in one value.
/// </summary>
internal static class Translated
{
    /// <summary>The answer naming the same element.</summary>
    /// <typeparam name="TAnchor">The addressing type.</typeparam>
    /// <param name="anchor">The expected address.</param>
    /// <returns>The exact translation to <paramref name="anchor"/>.</returns>
    public static AnchorTranslation<TAnchor> Exact<TAnchor>(TAnchor anchor) => new(anchor, AnchorTranslationKind.Exact);


    /// <summary>The answer naming the nearest retained position of an element that is gone.</summary>
    /// <typeparam name="TAnchor">The addressing type.</typeparam>
    /// <param name="anchor">The expected address.</param>
    /// <returns>The nearest translation to <paramref name="anchor"/>.</returns>
    public static AnchorTranslation<TAnchor> Nearest<TAnchor>(TAnchor anchor) => new(anchor, AnchorTranslationKind.Nearest);
}
