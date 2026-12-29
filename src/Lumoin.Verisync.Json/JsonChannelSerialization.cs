using Lumoin.Verisync.Core;
using System;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Lumoin.Verisync.Json;

/// <summary>
/// Builds <see cref="SerializeMessageDelegate{TMessage}"/> and <see cref="DeserializeMessageDelegate{TMessage}"/>
/// implementations backed by <see cref="System.Text.Json"/>, for plugging JSON into a Verisync message channel.
/// </summary>
/// <remarks>
/// Both factories take a source-generated <see cref="JsonTypeInfo{T}"/> so serialization is AOT- and
/// trim-safe: callers pass <c>MyJsonContext.Default.MyMessage</c> rather than relying on reflection.
/// </remarks>
public static class JsonChannelSerialization
{
    /// <summary>
    /// Creates a JSON serializer that writes a message directly into the channel's buffer.
    /// </summary>
    /// <typeparam name="TMessage">The message type.</typeparam>
    /// <param name="typeInfo">The source-generated type metadata for <typeparamref name="TMessage"/>.</param>
    /// <returns>A serialize delegate.</returns>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="typeInfo"/> is <see langword="null"/>.</exception>
    public static SerializeMessageDelegate<TMessage> CreateSerializer<TMessage>(JsonTypeInfo<TMessage> typeInfo)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);

        return (message, output) =>
        {
            using var jsonWriter = new Utf8JsonWriter(output);
            JsonSerializer.Serialize(jsonWriter, message, typeInfo);
        };
    }


    /// <summary>
    /// Creates a JSON deserializer that reads a message from a framed payload.
    /// </summary>
    /// <typeparam name="TMessage">The message type.</typeparam>
    /// <param name="typeInfo">The source-generated type metadata for <typeparamref name="TMessage"/>.</param>
    /// <returns>A deserialize delegate.</returns>
    /// <remarks>
    /// The delegate throws <see cref="MessageDeserializationException"/> for a payload that is not exactly one JSON
    /// value, is the literal <c>null</c>, does not bind to <typeparamref name="TMessage"/>, or repeats a property
    /// name at any depth.
    /// </remarks>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="typeInfo"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// Thrown if the options of <paramref name="typeInfo"/> match property names without regard to case and allow
    /// duplicates, because two names that differ only in case would then bind to one member. Set
    /// <see cref="JsonSerializerOptions.AllowDuplicateProperties"/> to <see langword="false"/> on such options.
    /// </exception>
    public static DeserializeMessageDelegate<TMessage> CreateDeserializer<TMessage>(JsonTypeInfo<TMessage> typeInfo)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        if(typeInfo.Options is { PropertyNameCaseInsensitive: true, AllowDuplicateProperties: true })
        {
            throw new ArgumentException("Options that match property names without regard to case must not allow duplicate properties.", nameof(typeInfo));
        }

        return JsonMessageGuard.FailClosed<TMessage>(payload =>
        {
            //Parsing the whole payload first refuses trailing data after the JSON value and a property name
            //repeated at any depth. Either would let distinct byte sequences decode to the same message, which
            //breaks canonical-bytes assumptions where these codecs carry digest-relevant content.
            using JsonDocument document = JsonDocument.Parse(payload, JsonMessageGuard.DocumentOptions);
            TMessage? message = document.Deserialize(typeInfo);

            //A channel message is never null. A payload that is the JSON literal "null" deserializes to a
            //null reference, which the null-forgiving operator would otherwise smuggle through; reject it
            //explicitly so the channel never yields a null message.
            if(message is null)
            {
                throw new JsonException("the payload is the JSON literal null, which is not a message");
            }

            return message;
        });
    }
}
