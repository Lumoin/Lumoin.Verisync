using System;

namespace Lumoin.Verisync.Core;

/// <summary>
/// The answer that ends an exchange: the serving end's word that every transfer landed, in answer to the
/// initiator's <see cref="ReconciliationCompletion"/>, or either side's refusal of the exchange, saying why.
/// </summary>
/// <remarks>
/// The initiator converges only on the landed answer, which is legal once its completion frame is sent. A
/// refusal is legal in every phase before the exchange has ended. The constructor is private and the members are get-only,
/// so every instance is <see cref="Landed"/> or was validated by <see cref="Refused"/>.
/// </remarks>
public sealed record ReconciliationCompletionAnswer
{
    /// <summary>The longest refusal an answer carries, in UTF-16 characters.</summary>
    public const int MaxRefusalLength = 512;


    private ReconciliationCompletionAnswer(string? refusal)
    {
        Refusal = refusal;
    }


    /// <summary>The answer that every transfer was applied and the serving end's exchange is complete.</summary>
    public static ReconciliationCompletionAnswer Landed { get; } = new(refusal: null);

    /// <summary>The words the sender refused with, or <see langword="null"/> exactly when the exchange landed.</summary>
    public string? Refusal { get; }

    /// <summary>Whether the exchange landed.</summary>
    public bool IsLanded => Refusal is null;


    /// <summary>Builds the answer that the sender refused the exchange.</summary>
    /// <param name="refusal">The words the sender refuses with; one to <see cref="MaxRefusalLength"/> characters.</param>
    /// <returns>The refused answer.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="refusal"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="refusal"/> is longer than <see cref="MaxRefusalLength"/>.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="refusal"/> is empty.</exception>
    public static ReconciliationCompletionAnswer Refused(string refusal)
    {
        ArgumentException.ThrowIfNullOrEmpty(refusal);

        if(refusal.Length > MaxRefusalLength)
        {
            throw new ArgumentOutOfRangeException(nameof(refusal), refusal.Length, $"A refusal cannot be longer than {MaxRefusalLength} characters.");
        }

        return new ReconciliationCompletionAnswer(refusal);
    }
}
