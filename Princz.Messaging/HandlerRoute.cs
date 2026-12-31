using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Princz.Messaging;

/// <summary>Decodes a message and calls its handler. Built at the start, so that a delivery needs one virtual call and no reflection.</summary>
internal abstract class HandlerRoute
{
    /// <summary>For the logs.</summary>
    internal abstract Type HandlerType { get; }

    /// <summary>Decodes <paramref name="body"/> before it returns; the handler never sees the buffer.</summary>
    /// <exception cref="UnreadableMessageException">The body is not the JSON of the message.</exception>
    internal abstract ValueTask HandleAsync(ReadOnlySpan<byte> body, MessageContext context, CancellationToken ct);
}

internal sealed class HandlerRoute<T>(IHandle<T> handler, JsonTypeInfo<T> json) : HandlerRoute
{
    internal override Type HandlerType => handler.GetType();

    internal override ValueTask HandleAsync(ReadOnlySpan<byte> body, MessageContext context, CancellationToken ct)
    {
        T? message;
        // Only this: a converter or a constructor that fails can work after a correction, so its message is tried again.
        try { message = JsonSerializer.Deserialize(body, json); }
        catch (JsonException e) { throw new UnreadableMessageException($"The body is not a {typeof(T)}.", e); }
        return message is null
            ? throw new UnreadableMessageException($"The body is null and not a {typeof(T)}.", null)
            : handler.HandleAsync(message, context, ct);
    }
}

/// <summary>No attempt can read the message. Its own type, because a handler can throw a <see cref="JsonException"/> as well.</summary>
internal sealed class UnreadableMessageException(string message, Exception? inner) : Exception(message, inner);
