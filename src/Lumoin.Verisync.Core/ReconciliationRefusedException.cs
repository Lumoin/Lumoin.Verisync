using System;

namespace Lumoin.Verisync.Core;

/// <summary>
/// Thrown by a host's apply or merge hook to refuse what the peer transferred. Its
/// <see cref="Exception.Message"/> is the words the peer is told.
/// </summary>
/// <remarks>
/// On the responder of an <see cref="AntiEntropySession{TElement}"/> the session catches it from
/// <see cref="ApplyReconciliationElementsDelegate{TElement}"/>,
/// <see cref="ApplyReconciliationDropsDelegate"/>, or <see cref="MergeReconciliationContextDelegate"/>, answers the
/// peer as refused at once, and keeps running with what the peer sends after it ignored; words longer than
/// <see cref="ReconciliationCompletionAnswer.MaxRefusalLength"/> are cut to it. On an initiator it propagates out
/// of <see cref="AntiEntropySession{TElement}.RunAsync"/> like any other hook exception. The words cross the
/// wire, so they must carry nothing the peer may not see.
/// </remarks>
public sealed class ReconciliationRefusedException: Exception
{
    /// <summary>Initializes a refusal with general words.</summary>
    public ReconciliationRefusedException(): base("The host refused what the peer transferred.")
    {
    }


    /// <summary>Initializes a refusal with the words the peer is told.</summary>
    /// <param name="message">The words the peer is told.</param>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="message"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Thrown if <paramref name="message"/> is empty.</exception>
    public ReconciliationRefusedException(string message): base(RequireWords(message))
    {
    }


    /// <summary>Initializes a refusal with the words the peer is told and the local cause, which the peer is not told.</summary>
    /// <param name="message">The words the peer is told.</param>
    /// <param name="innerException">The exception that caused the refusal.</param>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="message"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Thrown if <paramref name="message"/> is empty.</exception>
    public ReconciliationRefusedException(string message, Exception? innerException): base(RequireWords(message), innerException)
    {
    }


    /// <summary>Returns the words unchanged, rejecting a refusal that says nothing.</summary>
    private static string RequireWords(string message)
    {
        ArgumentException.ThrowIfNullOrEmpty(message);

        return message;
    }
}
