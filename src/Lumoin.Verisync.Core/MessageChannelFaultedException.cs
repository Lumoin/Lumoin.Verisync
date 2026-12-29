using System;

namespace Lumoin.Verisync.Core;

/// <summary>
/// Thrown by <see cref="MessageChannelWriter{TMessage}.WriteAsync"/> when an earlier write ended after part of
/// its frame was handed to the transport. The peer may hold a torn frame, so nothing further is written.
/// </summary>
/// <remarks>
/// <see cref="Exception.InnerException"/> is the failure that ended the channel. The channel does not recover: a
/// host that wants to continue opens a new connection with a new writer.
/// </remarks>
public sealed class MessageChannelFaultedException: InvalidOperationException
{
    /// <summary>Initializes an exception naming no failure.</summary>
    public MessageChannelFaultedException()
    {
    }


    /// <summary>Initializes an exception naming no failure, with <paramref name="message"/>.</summary>
    /// <param name="message">The message that describes the failure.</param>
    public MessageChannelFaultedException(string? message): base(message)
    {
    }


    /// <summary>Initializes an exception with <paramref name="message"/> and the failure that ended the channel.</summary>
    /// <param name="message">The message that describes the failure.</param>
    /// <param name="innerException">The failure that ended the channel.</param>
    public MessageChannelFaultedException(string? message, Exception? innerException): base(message, innerException)
    {
    }
}
