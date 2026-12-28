using System;

namespace Lumoin.Verisync.Core;

/// <summary>
/// Thrown by <see cref="MessageChannelWriter{TMessage}.WriteAsync"/> when a message does not fit one frame. No
/// byte of the message was written, so the writer stays usable.
/// </summary>
/// <remarks>
/// The limit is this host's own setting, so the exception derives from <see cref="InvalidOperationException"/>
/// and never from <see cref="PeerProtocolException"/>.
/// </remarks>
public sealed class MessageTooLargeException: InvalidOperationException
{
    /// <summary>Initializes an exception naming no sizes.</summary>
    public MessageTooLargeException()
    {
    }


    /// <summary>Initializes an exception naming no sizes, with <paramref name="message"/>.</summary>
    /// <param name="message">The message that describes the failure.</param>
    public MessageTooLargeException(string? message): base(message)
    {
    }


    /// <summary>Initializes an exception naming no sizes, with <paramref name="message"/> and <paramref name="innerException"/>.</summary>
    /// <param name="message">The message that describes the failure.</param>
    /// <param name="innerException">The exception that caused this one.</param>
    public MessageTooLargeException(string? message, Exception? innerException): base(message, innerException)
    {
    }


    /// <summary>
    /// Initializes an exception for a frame payload of at least <paramref name="length"/> bytes against
    /// <paramref name="maxFrameLength"/>.
    /// </summary>
    /// <param name="length">The length the frame payload had reached, in bytes, padding included.</param>
    /// <param name="maxFrameLength">The largest frame payload the writer produces, in bytes.</param>
    public MessageTooLargeException(int length, int maxFrameLength): this(length, maxFrameLength, null)
    {
    }


    /// <summary>
    /// Initializes an exception for a frame payload of at least <paramref name="length"/> bytes against
    /// <paramref name="maxFrameLength"/>, with <paramref name="innerException"/>.
    /// </summary>
    /// <param name="length">The length the frame payload had reached, in bytes, padding included.</param>
    /// <param name="maxFrameLength">The largest frame payload the writer produces, in bytes.</param>
    /// <param name="innerException">The exception that caused this one.</param>
    public MessageTooLargeException(int length, int maxFrameLength, Exception? innerException)
        : base($"The message needs a frame payload of at least {length} bytes, above the maximum of {maxFrameLength}.", innerException)
    {
        Length = length;
        MaxFrameLength = maxFrameLength;
    }


    /// <summary>
    /// The length the frame payload had reached when it passed the maximum, in bytes, padding included. Serializing
    /// stops there, so the whole message can be longer. A length above <see cref="int.MaxValue"/> reads as that value.
    /// </summary>
    public int Length { get; }

    /// <summary>The largest frame payload the writer produces, in bytes.</summary>
    public int MaxFrameLength { get; }
}
