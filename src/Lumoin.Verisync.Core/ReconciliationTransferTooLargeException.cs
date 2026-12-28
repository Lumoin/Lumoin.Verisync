using System;

namespace Lumoin.Verisync.Core;

/// <summary>
/// Thrown by <see cref="AntiEntropySession{TElement}.RunAsync"/> when a frame of the exchange does not fit this
/// host's channel and cannot be made smaller. A session sends a causal context as one frame. It halves a run of symbols
/// and a part of a fetch, of an elements transfer, or of a drop until it fits, so one of those ends here only when a
/// single symbol, item, entry, or dot is too large by itself.
/// </summary>
/// <remarks>
/// <para>
/// The limit is this host's to raise: configure a larger maximum frame length on the writer here and on the
/// reader at the peer, then run a new session. Retrying under the same limits fails the same way while the frame stays
/// as large.
/// </para>
/// <para>
/// No byte of the frame was written. The session sends the peer a refusal carrying the same words before it
/// throws, and the peer's session ends <see cref="AntiEntropySessionState.Refused"/> when it receives them. When
/// that send fails as well, the peer learns only that the connection ended. It then ends
/// <see cref="AntiEntropySessionState.Interrupted"/> before the done signal,
/// <see cref="AntiEntropySessionState.Incomplete"/> on either role between that signal and the completion frame, and
/// <see cref="AntiEntropySessionState.Unanswered"/> as an initiator that has sent the completion frame. It has
/// converged in none of them. A responder's landed answer is the exception: the exchange has landed, so no refusal
/// is sent and the peer ends <see cref="AntiEntropySessionState.Unanswered"/>.
/// </para>
/// </remarks>
public sealed class ReconciliationTransferTooLargeException: InvalidOperationException
{
    /// <summary>Initializes an exception naming no sizes.</summary>
    public ReconciliationTransferTooLargeException()
    {
    }


    /// <summary>Initializes an exception naming no sizes, with <paramref name="message"/>.</summary>
    /// <param name="message">The message that describes the failure.</param>
    public ReconciliationTransferTooLargeException(string? message): base(message)
    {
    }


    /// <summary>Initializes an exception naming no sizes, with <paramref name="message"/> and <paramref name="innerException"/>.</summary>
    /// <param name="message">The message that describes the failure.</param>
    /// <param name="innerException">The exception that caused this one.</param>
    public ReconciliationTransferTooLargeException(string? message, Exception? innerException): base(message, innerException)
    {
    }


    /// <summary>Initializes an exception for a frame of <paramref name="itemCount"/> items the channel refused as <paramref name="tooLarge"/>.</summary>
    /// <param name="itemCount">The number of items, entries, dots, or symbols the frame carries, or zero for a frame that carries none.</param>
    /// <param name="tooLarge">The channel's refusal, which names the length reached and the limit.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="tooLarge"/> is <see langword="null"/>.</exception>
    public ReconciliationTransferTooLargeException(int itemCount, MessageTooLargeException tooLarge): base(Describe(itemCount, tooLarge), tooLarge)
    {
        ItemCount = itemCount;
        Length = tooLarge.Length;
        MaxFrameLength = tooLarge.MaxFrameLength;
    }


    /// <summary>
    /// The number of items, entries, dots, or symbols the frame carries, or zero for a frame that carries none: an
    /// offer, a done signal, a completion frame, or the answer to one.
    /// </summary>
    public int ItemCount { get; }

    /// <summary>
    /// The least frame payload that was needed, in bytes, padding included; see
    /// <see cref="MessageTooLargeException.Length"/>.
    /// </summary>
    public int Length { get; }

    /// <summary>The largest frame payload this host's channel writes, in bytes.</summary>
    public int MaxFrameLength { get; }


    /// <summary>Describes the transfer in the words the peer is refused with.</summary>
    private static string Describe(int itemCount, MessageTooLargeException tooLarge)
    {
        ArgumentNullException.ThrowIfNull(tooLarge);

        string subject = itemCount == 0 ? "A protocol message" : $"A transfer of {itemCount} items";

        return $"{subject} needs one frame of at least {tooLarge.Length} bytes, above the sending host's maximum frame length of {tooLarge.MaxFrameLength}; that host can raise the limit.";
    }
}
