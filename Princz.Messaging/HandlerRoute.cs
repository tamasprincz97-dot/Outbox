using System.Buffers;
using System.Data;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Princz.Outbox;

namespace Princz.Messaging;

/// <summary>Decodes a message and calls its handler. Built at the start, so that a delivery needs one virtual call and no reflection.</summary>
internal abstract class HandlerRoute
{
    /// <summary>For the logs.</summary>
    internal abstract Type HandlerType { get; }

    /// <summary>Undoes the encoding of a body. Null when the messages of this route are always plain.</summary>
    internal IOutboxContentDecoder? Decoder { get; set; }

    /// <summary>Where a <see cref="Faulted{T}"/> goes when a message becomes a dead letter. Null when none is sent.</summary>
    internal FaultTarget? Fault { get; set; }

    /// <summary>What runs around the handler. Null when there is nothing.</summary>
    internal HandlerFilters? Filters { get; set; }

    /// <summary>The hash of the key of a message, or null for one that waits for no other. Null when the class has no key.</summary>
    internal Func<object, int?>? KeyOf { get; set; }

    /// <summary>Decodes the message for its key. The first run of the handler gets this object, and a later one decodes again.</summary>
    internal void ReadKey(Delivery delivery)
    {
        (delivery.Key, delivery.Message, delivery.KeyFailure) = (null, null, null);
        // Nothing of a spare one runs: it may be what ended the process.
        if (KeyOf is null || delivery.IsSpare) return;
        try
        {
            var message = Decode(delivery);
            delivery.Key = KeyOf(message);
            delivery.Message = message;
        }
        // The message fails with it when its handler is to run.
        catch (Exception e) { delivery.KeyFailure = e; }
    }

    /// <summary>Decodes the body of <paramref name="delivery"/>.</summary>
    /// <exception cref="UnreadableMessageException">The body is not the JSON of the message.</exception>
    protected abstract object Decode(Delivery delivery);

    /// <summary>Decodes the body of <paramref name="delivery"/> before it returns; the handler never sees the buffer.</summary>
    /// <exception cref="UnreadableMessageException">The body is not the JSON of the message.</exception>
    internal abstract ValueTask HandleAsync(Delivery delivery, MessageContext context, CancellationToken ct);

    /// <summary>Runs one filter, or after all of them the handler.</summary>
    internal abstract ValueTask StepAsync(object message, FilterContext context, int index, int run, CancellationToken ct);

    /// <summary>Calls the filter at <paramref name="index"/>, which comes from <paramref name="services"/> unless it is one instance.</summary>
    protected ValueTask FilterAsync<T>(object message, FilterContext context, int index, int run, IServiceProvider? services, CancellationToken ct)
    {
        var (type, instance) = Filters!.All[index];
        return (instance ?? (IHandlerFilter)services!.GetRequiredService(type)).InvokeAsync((T)message, context, new HandlerNext(context, index + 1, run), ct);
    }

    /// <summary>Writes the plain body of <paramref name="delivery"/> as the property <paramref name="name"/>, or nothing when it is not JSON.</summary>
    internal void WriteBody(Delivery delivery, Utf8JsonWriter json, ReadOnlySpan<byte> name)
    {
        if (delivery.DecodedBytes == 0)
        {
            Write(delivery.Body.Span, name);
            return;
        }
        if (Decoder is null) return;
        var buffer = ArrayPool<byte>.Shared.Rent(delivery.DecodedBytes);
        try
        {
            var plain = buffer.AsSpan(0, delivery.DecodedBytes);
            try { Decoder.Decode(delivery.Body.Span, plain); }
            catch (InvalidDataException) { return; }
            Write(plain, name);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }

        void Write(ReadOnlySpan<byte> body, ReadOnlySpan<byte> property)
        {
            // Before the name is written. As deep as the options of the message allowed.
            var reader = new Utf8JsonReader(body, new JsonReaderOptions { MaxDepth = int.MaxValue });
            try
            {
                if (!reader.Read()) return;
                while (reader.Read()) { }
            }
            catch (JsonException) { return; }
            json.WritePropertyName(property);
            json.WriteRawValue(body, skipInputValidation: true);
        }
    }

    /// <summary>The message for one run of the handler.</summary>
    protected T Take<T>(Delivery delivery, JsonTypeInfo<T> json)
    {
        if (delivery.KeyFailure is { } failure) ExceptionDispatchInfo.Throw(failure);
        if (delivery.Message is not { } message) return Decode(delivery, json);
        // The handler can change it, so a later run gets another one.
        delivery.Message = null;
        return (T)message;
    }

    protected T Decode<T>(Delivery delivery, JsonTypeInfo<T> json)
    {
        if (delivery.DecodedBytes == 0) return Parse(delivery.Body.Span, json);
        var buffer = ArrayPool<byte>.Shared.Rent(delivery.DecodedBytes);
        try
        {
            var plain = buffer.AsSpan(0, delivery.DecodedBytes);
            try { Decoder!.Decode(delivery.Body.Span, plain); }
            catch (InvalidDataException e) { throw new UnreadableMessageException($"The compressed body of a {typeof(T)} is corrupt.", e); }
            return Parse(plain, json);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static T Parse<T>(ReadOnlySpan<byte> body, JsonTypeInfo<T> json)
    {
        T? message;
        // Only this: a converter or a constructor that fails can work after a correction, so its message is tried again.
        try { message = JsonSerializer.Deserialize(body, json); }
        catch (JsonException e) { throw new UnreadableMessageException($"The body is not a {typeof(T)}.", e); }
        return message is null ? throw new UnreadableMessageException($"The body is null and not a {typeof(T)}.", null) : message;
    }
}

/// <summary>For <see cref="IHandle{T}"/>.</summary>
internal abstract class RecordingRoute<T>(JsonTypeInfo<T> json) : HandlerRoute
{
    protected abstract ValueTask CallAsync(T message, MessageContext context, CancellationToken ct);

    protected sealed override object Decode(Delivery delivery) => Decode(delivery, json)!;

    internal sealed override ValueTask HandleAsync(Delivery delivery, MessageContext context, CancellationToken ct)
    {
        var message = Take(delivery, json);
        return Filters is null ? CallAsync(message, context, ct) : context.Filtering.RunAsync(this, message!, ct);
    }

    internal sealed override ValueTask StepAsync(object message, FilterContext context, int index, int run, CancellationToken ct) =>
        index < Filters!.All.Length ? FilterAsync<T>(message, context, index, run, context.Recording!.Services, ct) : CallAsync((T)message, context.Recording!, ct);
}

/// <summary>For a handler that is one instance for the process.</summary>
internal sealed class HandlerRoute<T>(IHandle<T> handler, JsonTypeInfo<T> json) : RecordingRoute<T>(json)
{
    internal override Type HandlerType => handler.GetType();

    protected override ValueTask CallAsync(T message, MessageContext context, CancellationToken ct) => handler.HandleAsync(message, context, ct);
}

/// <summary>For a handler that comes from the scope of its group.</summary>
internal sealed class ScopedHandlerRoute<T>(Type handlerType, JsonTypeInfo<T> json) : RecordingRoute<T>(json)
{
    internal override Type HandlerType => handlerType;

    protected override ValueTask CallAsync(T message, MessageContext context, CancellationToken ct) =>
        ((IHandle<T>)context.Services!.GetRequiredService(handlerType)).HandleAsync(message, context, ct);
}

/// <summary>For <see cref="IHandleInTransaction{T}"/>.</summary>
internal abstract class TransactionRoute(IsolationLevel isolationLevel) : HandlerRoute
{
    internal IsolationLevel IsolationLevel => isolationLevel;

    internal abstract ValueTask HandleAsync(Delivery delivery, TransactionContext context, CancellationToken ct);

    internal sealed override ValueTask HandleAsync(Delivery delivery, MessageContext context, CancellationToken ct) => throw new UnreachableException();
}

/// <summary>For the messages of an <see cref="IHandleInTransaction{T}"/>.</summary>
internal abstract class ClaimedRoute<T>(JsonTypeInfo<T> json, IsolationLevel isolationLevel) : TransactionRoute(isolationLevel)
{
    protected abstract ValueTask CallAsync(T message, TransactionContext context, CancellationToken ct);

    protected sealed override object Decode(Delivery delivery) => Decode(delivery, json)!;

    internal sealed override ValueTask HandleAsync(Delivery delivery, TransactionContext context, CancellationToken ct)
    {
        var message = Take(delivery, json);
        return Filters is null ? CallAsync(message, context, ct) : context.Filtering.RunAsync(this, message!, ct);
    }

    internal sealed override ValueTask StepAsync(object message, FilterContext context, int index, int run, CancellationToken ct) =>
        index < Filters!.All.Length ? FilterAsync<T>(message, context, index, run, context.Transaction!.Services, ct) : CallAsync((T)message, context.Transaction!, ct);
}

/// <summary>For a handler that is one instance for the process.</summary>
internal sealed class TransactionRoute<T>(IHandleInTransaction<T> handler, JsonTypeInfo<T> json, IsolationLevel isolationLevel) : ClaimedRoute<T>(json, isolationLevel)
{
    internal override Type HandlerType => handler.GetType();

    protected override ValueTask CallAsync(T message, TransactionContext context, CancellationToken ct) => handler.HandleAsync(message, context, ct);
}

/// <summary>For a handler that comes from the scope of its message.</summary>
internal sealed class ScopedTransactionRoute<T>(Type handlerType, JsonTypeInfo<T> json, IsolationLevel isolationLevel) : ClaimedRoute<T>(json, isolationLevel)
{
    internal override Type HandlerType => handlerType;

    protected override ValueTask CallAsync(T message, TransactionContext context, CancellationToken ct) =>
        ((IHandleInTransaction<T>)context.Services!.GetRequiredService(handlerType)).HandleAsync(message, context, ct);
}

/// <summary>No attempt can read the message. Its own type, because a handler can throw a <see cref="JsonException"/> as well.</summary>
internal sealed class UnreadableMessageException(string message, Exception? inner) : Exception(message, inner);
