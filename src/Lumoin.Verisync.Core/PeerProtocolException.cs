using System;

namespace Lumoin.Verisync.Core;

/// <summary>
/// Thrown when a peer breaks the wire or session protocol, naming the rule it broke.
/// </summary>
/// <remarks>
/// <para>
/// It reports the peer's fault and nothing else. A defect of this host's own, such as a hook that returns
/// <see langword="null"/>, surfaces as an <see cref="InvalidOperationException"/>, from which this type
/// deliberately does not derive, so a caller can tell the two apart by type.
/// </para>
/// <para>
/// A frame that is delivered whole but whose payload does not decode is reported by
/// <see cref="MessageDeserializationException"/> instead.
/// </para>
/// </remarks>
public sealed class PeerProtocolException: Exception
{
    /// <summary>Initializes an exception naming no rule.</summary>
    public PeerProtocolException()
    {
    }


    /// <summary>Initializes an exception naming no rule, with <paramref name="message"/>.</summary>
    /// <param name="message">The message that describes the violation.</param>
    public PeerProtocolException(string? message): base(message)
    {
    }


    /// <summary>Initializes an exception naming no rule, with <paramref name="message"/> and <paramref name="innerException"/>.</summary>
    /// <param name="message">The message that describes the violation.</param>
    /// <param name="innerException">The exception that caused this one.</param>
    public PeerProtocolException(string? message, Exception? innerException): base(message, innerException)
    {
    }


    /// <summary>Initializes an exception for a peer that broke <paramref name="violation"/>.</summary>
    /// <param name="violation">The rule the peer broke.</param>
    /// <param name="message">The message that describes the violation.</param>
    public PeerProtocolException(PeerProtocolViolation violation, string? message): base(message)
    {
        Violation = violation;
    }


    /// <summary>Initializes an exception for a peer that broke <paramref name="violation"/>, with <paramref name="innerException"/>.</summary>
    /// <param name="violation">The rule the peer broke.</param>
    /// <param name="message">The message that describes the violation.</param>
    /// <param name="innerException">The exception that caused this one.</param>
    public PeerProtocolException(PeerProtocolViolation violation, string? message, Exception? innerException): base(message, innerException)
    {
        Violation = violation;
    }


    /// <summary>The rule the peer broke.</summary>
    public PeerProtocolViolation Violation { get; }
}
