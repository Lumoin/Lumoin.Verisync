using Lumoin.Verisync.Core;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// The rule that whatever a merge returns can be stored and loaded again. A merge that accepted a state its
/// restore refuses would leave a replica running on a state it loses at its next start.
/// </summary>
internal static class RestorableMerge
{
    /// <summary>The longest span a run state may carry, which every generated history stays below.</summary>
    private const int MaxSpanDots = 1 << 20;


    /// <summary>Asserts that a merged clock restores to itself.</summary>
    /// <param name="merged">What the merge returned.</param>
    /// <returns><paramref name="merged"/>.</returns>
    public static VectorClock Check(VectorClock merged) => Equal(merged, VectorClock.FromState(merged.ToState()));


    /// <summary>Asserts that a merged counter restores to itself.</summary>
    /// <param name="merged">What the merge returned.</param>
    /// <returns><paramref name="merged"/>.</returns>
    public static GCounter Check(GCounter merged) => Equal(merged, GCounter.FromState(merged.ToState()));


    /// <summary>Asserts that a merged counter restores to itself.</summary>
    /// <param name="merged">What the merge returned.</param>
    /// <returns><paramref name="merged"/>.</returns>
    public static PNCounter Check(PNCounter merged) => Equal(merged, PNCounter.FromState(merged.ToState()));


    /// <summary>Asserts that a merged register restores to itself.</summary>
    /// <typeparam name="TValue">The value type.</typeparam>
    /// <param name="merged">What the merge returned.</param>
    /// <returns><paramref name="merged"/>.</returns>
    public static LwwRegister<TValue> Check<TValue>(LwwRegister<TValue> merged) => Equal(merged, LwwRegister<TValue>.FromState(merged.ToState()));


    /// <summary>Asserts that a merged register restores to itself.</summary>
    /// <typeparam name="TValue">The value type.</typeparam>
    /// <param name="merged">What the merge returned.</param>
    /// <returns><paramref name="merged"/>.</returns>
    public static MvRegister<TValue> Check<TValue>(MvRegister<TValue> merged) => Equal(merged, MvRegister<TValue>.FromState(merged.ToState()));


    /// <summary>Asserts that a merged set restores to itself.</summary>
    /// <typeparam name="TValue">The value type.</typeparam>
    /// <param name="merged">What the merge returned.</param>
    /// <returns><paramref name="merged"/>.</returns>
    public static OrSet<TValue> Check<TValue>(OrSet<TValue> merged) => Equal(merged, OrSet<TValue>.FromState(merged.ToState()));


    /// <summary>Asserts that a merged dotted set restores to itself.</summary>
    /// <typeparam name="TValue">The value type.</typeparam>
    /// <param name="merged">What the merge returned.</param>
    /// <returns><paramref name="merged"/>.</returns>
    public static DottedVersionVectorSet<TValue> Check<TValue>(DottedVersionVectorSet<TValue> merged) => Equal(merged, DottedVersionVectorSet<TValue>.FromState(merged.ToState()));


    /// <summary>
    /// Asserts that a merged array restores to itself through the run state, and through the flat state where that
    /// shape can carry it, which it cannot once a compaction has left translations.
    /// </summary>
    /// <typeparam name="TValue">The value type.</typeparam>
    /// <param name="merged">What the merge returned.</param>
    /// <returns><paramref name="merged"/>.</returns>
    public static Rga<TValue> Check<TValue>(Rga<TValue> merged)
    {
        RgaRunState<TValue> runs = merged.ToRunState();
        if(runs.Translations.IsEmpty && runs.TranslationSpans.IsEmpty)
        {
            _ = Equal(merged, Rga<TValue>.FromState(merged.ToState()));
        }

        return Equal(merged, Rga<TValue>.FromRunState(runs, MaxSpanDots));
    }


    /// <summary>Asserts that a merged sequence restores to itself.</summary>
    /// <typeparam name="TValue">The value type.</typeparam>
    /// <param name="merged">What the merge returned.</param>
    /// <returns><paramref name="merged"/>.</returns>
    public static OffsetAnchoredSequence<TValue> Check<TValue>(OffsetAnchoredSequence<TValue> merged) => Equal(merged, OffsetAnchoredSequence<TValue>.FromState(merged.ToState()));


    private static TState Equal<TState>(TState merged, TState restored)
    {
        Assert.AreEqual(merged, restored, "The merged state does not restore to itself.");

        return merged;
    }
}
