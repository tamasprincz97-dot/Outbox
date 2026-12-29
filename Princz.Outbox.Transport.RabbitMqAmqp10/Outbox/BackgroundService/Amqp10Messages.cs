using CommunityToolkit.Diagnostics;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using Amqp;
using Amqp.Framing;
using Amqp.Types;
using RabbitMQ.AMQP.Client.Impl;

namespace Princz.Outbox.Transport.RabbitMqAmqp10;

/// <summary>Builds the native AMQP 1.0 message of a stored row.</summary>
/// <remarks>
/// The body is not copied here: a slice of the batch's memory is handed to the client as it is. That is safe because the
/// client encodes the whole message into a buffer of its own before its publish call returns, also when the link has no
/// credit and the delivery is queued: <c>AmqpPublisher.PublishAsync</c> (RabbitMQ.AMQP.Client 1.6.0,
/// <c>Impl/AmqpPublisher.cs</c> line 206) calls <c>SenderLink.Send</c> synchronously, and <c>SenderLink.SendInternal</c>
/// (AMQPNetLite 2.5.5, <c>src/SenderLink.cs</c> line 174) encodes as its first statement, before the credit check at
/// line 207 that queues the encoded delivery. Check both again when either package is updated.
/// <para>
/// The header, the annotations of a type and the content type symbols are shared between messages. That is safe because
/// the client only reads a message's sections when it encodes them (AMQPNetLite 2.5.5, <c>Described.Encode</c>,
/// <c>DescribedMap.EncodeValue</c>, <c>DescribedList.EncodeValue</c>), and <c>AmqpPublisher.PublishAsync</c> writes to none;
/// only the <c>AmqpMessage</c> setters do, which nothing here calls. Check that again with the packages too.
/// </para>
/// </remarks>
internal static class Amqp10Messages
{
    private const string TraceParent = "traceparent";
    // RabbitMQ turns this annotation into the 0.9.1 `type` property, so both protocols' readers find the type.
    private static readonly Symbol BasicType = new("x-basic-type");
    private static readonly Symbol DeliveryTime = new("x-opt-delivery-time");
    // The last whole millisecond a DateTime holds, counted from the Unix epoch. In whole numbers: TotalMilliseconds is a
    // double, which rounds up to the first millisecond that does not fit.
    private static readonly long MaxUnixMilliseconds = DateTimeOffset.MaxValue.ToUnixTimeMilliseconds();
    private static readonly Header DurableHeader = new() { Durable = true };
    // The annotations of a message with no delivery time, one per type name: the type is all they hold.
    private static readonly ConcurrentDictionary<string, MessageAnnotations> s_annotations = new(StringComparer.Ordinal);
    // Content types and encodings: a handful of distinct strings. A string assigned to a Symbol property makes a new Symbol.
    private static readonly ConcurrentDictionary<string, Symbol> s_symbols = new(StringComparer.Ordinal);
    // The stored formats' content types and the stored encodings, chosen by a switch so the common case does no text lookup.
    private static readonly Symbol Json = new(OutboxContentTypes.Json);
    private static readonly Symbol MessagePack = new(OutboxContentTypes.MessagePack);
    private static readonly Symbol MemoryPack = new(OutboxContentTypes.MemoryPack);
    private static readonly Symbol OctetStream = new(OutboxContentTypes.OctetStream);
    private static readonly Symbol MessagePackNative = new(OutboxContentTypes.MessagePackNative);
    private static readonly Symbol Lz4BlockArray = new(OutboxContentTypes.MessagePackLz4BlockArrayEncoding);
    private static readonly Symbol ZstdDictionary = new(OutboxContentTypes.ZstdDictionaryEncoding);

    /// <summary>
    /// The message of <paramref name="message"/>. Its content type is <paramref name="fixedContentType"/>, else the one
    /// <c>OutboxWireText.ContentType</c> gives for its stored format. <paramref name="deliverAtUnixMilliseconds"/> is when
    /// the queue may deliver it; null means at once.
    /// </summary>
    internal static AmqpMessage Create(in OutboxStoredMessage message, string? fixedContentType, IOutboxSerializer? serializer, string typeName,
        RabbitMqAmqp10IdFormat idFormat, long? deliverAtUnixMilliseconds, Amqp10WireFormat? wire = null,
        ReadOnlyMemory<byte>? body = null)
    {
        typeName = wire?.TypeName ?? typeName;
        var properties = new Properties
        {
            ContentType = wire?.ContentType ?? ContentType(fixedContentType, serializer, message.Format),
            Subject = typeName,
        };
        // An id that is not time ordered has arbitrary bits where the time is, which can be past the last date there is.
        // Such a message goes out without a creation time, so a row is never charged for its id.
        var enqueued = OutboxMessageIds.GetUnixMilliseconds(message.Id);
        if (enqueued <= MaxUnixMilliseconds) properties.CreationTime = DateTime.UnixEpoch.AddMilliseconds(enqueued);
        if (ContentEncoding(message.Encoding) is { } contentEncoding) properties.ContentEncoding = contentEncoding;
        if (wire is null && idFormat == RabbitMqAmqp10IdFormat.Uuid)
        {
            properties.SetMessageId(message.WireId);
            if (message.CorrelationId is { } correlation) properties.SetCorrelationId(correlation);
        }
        else
        {
            properties.MessageId = message.WireId.ToString("D");
            if (message.CorrelationId is { } correlation) properties.CorrelationId = correlation.ToString("D");
        }
        var native = new Message
        {
            Header = DurableHeader,
            Properties = properties,
            // A delivery time is this message's own, so it never goes into the shared annotations.
            // A long, in Unix milliseconds: the broker ignores an AMQP timestamp here.
            MessageAnnotations = deliverAtUnixMilliseconds is { } at
                ? new MessageAnnotations { [BasicType] = typeName, [DeliveryTime] = at }
                : s_annotations.GetOrAdd(typeName, static name => new MessageAnnotations { [BasicType] = name }),
            BodySection = Body(body ?? message.Content),
        };
        // No section at all for a row without a trace, so an AMQP 0.9.1 reader gets no headers table.
        string? trace = message.TraceParent.IsEmpty ? null : Encoding.ASCII.GetString(message.TraceParent.Span);
        // First, so the library's own properties win over anything a row holds.
        var headers = message.ReadHeaders();
        for (var i = 0; i < headers.Count; i++)
            (native.ApplicationProperties ??= new ApplicationProperties())[headers[i].Key] = OutboxWireText.HeaderValue(headers[i].Value);
        if (trace is not null) (native.ApplicationProperties ??= new ApplicationProperties())[TraceParent] = trace;
        if (wire is not null)
        {
            foreach (var header in wire.Headers)
            {
                var value = header.Value switch
                {
                    OutboxWireValue.Constant => header.Constant,
                    OutboxWireValue.MessageId => properties.MessageId,
                    OutboxWireValue.CorrelationId => properties.CorrelationId,
                    OutboxWireValue.TraceParent => trace,
                    _ => OutboxWireText.StoredId(header.Value, message),
                };
                if (value is not null)
                    (native.ApplicationProperties ??= new ApplicationProperties())[header.Name] = value;
            }
        }
        return new AmqpMessage(native);
    }

    private static Symbol SymbolOf(string text) => s_symbols.GetOrAdd(text, static text => new Symbol(text));

    /// <summary>The content type as a symbol; a stored format's must name what <see cref="OutboxContentTypes.ContentType"/> names.</summary>
    internal static Symbol ContentType(string? fixedContentType, IOutboxSerializer? serializer, OutboxContentFormat format) =>
        fixedContentType is null
            ? format switch
            {
                OutboxContentFormat.Json => Json,
                OutboxContentFormat.MessagePack => MessagePack,
                OutboxContentFormat.MemoryPack => MemoryPack,
                OutboxContentFormat.Raw => OctetStream,
                OutboxContentFormat.MessagePackNative => MessagePackNative,
                _ => SymbolOf(OutboxWireText.ContentType(null, serializer, format)),
            }
            : SymbolOf(fixedContentType);

    /// <summary><see cref="OutboxContentTypes.ContentEncoding"/> as a symbol; null for none.</summary>
    internal static Symbol? ContentEncoding(OutboxContentEncoding encoding) => encoding switch
    {
        OutboxContentEncoding.MessagePackLz4BlockArray => Lz4BlockArray,
        OutboxContentEncoding.ZstdDictionary => ZstdDictionary,
        _ => null,
    };

    /// <summary>The client encodes the section inside its publish call, so a slice of the batch's slab is handed over as it is.</summary>
    private static Data Body(ReadOnlyMemory<byte> content) =>
        MemoryMarshal.TryGetArray(content, out var segment) && segment.Array is not null
            ? new Data { Buffer = new ByteBuffer(segment.Array, segment.Offset, segment.Count, segment.Count) }
            // Memory that no array backs (a store with native buffers): the client takes arrays only.
            : new Data { Binary = content.ToArray() };
}
