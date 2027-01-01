using System.Buffers;
using System.Buffers.Text;
using System.Text.Json;
using CommunityToolkit.Diagnostics;

namespace Princz.Outbox;

/// <summary>The transport kinds a wire format is resolved for. RabbitMQ covers AMQP 0.9.1 and 1.0.</summary>
internal enum OutboxWireTransport { RabbitMq, Kafka, Nats }

/// <summary>What a publisher is told about one type id.</summary>
internal enum OutboxWireResolution
{
    /// <summary>No entry for the type: the publisher's own format, exactly as without wire formats.</summary>
    None,
    /// <summary>An entry: use the returned format.</summary>
    Format,
    /// <summary>The type id is not registered in this process. Never cache this answer.</summary>
    UnknownType,
}

/// <summary>A header value: a constant, or one of the row's stored values.</summary>
internal enum OutboxWireValue
{
    Constant,
    /// <summary>The message id as a <c>D</c> GUID: the outside id when the row has one, else the row id.</summary>
    MessageId,
    /// <summary>The stored correlation id as a <c>D</c> GUID; the header is written only when the row has one.</summary>
    CorrelationId,
    /// <summary>The stored traceparent; the header is written only when one was recorded.</summary>
    TraceParent,
    /// <summary>The conversation id of a row that has one, else its message id: MassTransit's rule.</summary>
    ConversationId,
    /// <summary>The conversation id; the header is written only when the row has one.</summary>
    StoredConversationId,
    /// <summary>The initiator id; the header is written only when the row has one.</summary>
    InitiatorId,
}

internal readonly record struct OutboxWireHeader(string Name, OutboxWireValue Value, string? Constant = null);

/// <summary>A RabbitMQ wire format, for AMQP 0.9.1 and 1.0.</summary>
internal sealed class OutboxAmqpWireFormat
{
    /// <summary>Null: the publisher's own exchange and routing key. "": the default exchange, with the queue as routing key.
    /// Non-null marks the destination as one a wire format chose, which decides how a missing destination is classified.</summary>
    public string? Exchange { get; init; }
    public string RoutingKey { get; init; } = "";
    /// <summary>Replaces the type id in <c>type</c>; null keeps it.</summary>
    public string? TypeName { get; init; }
    /// <summary>Null keeps the publisher's content type.</summary>
    public string? ContentType { get; init; }
    public OutboxWireHeader[] Headers { get; init; } = [];
    /// <summary>Null: the stored bytes as they are.</summary>
    public MassTransitEnvelope? Envelope { get; init; }
    /// <summary>The retry delay for a missing destination of this format; null keeps the dispatcher's intervals.</summary>
    public TimeSpan? RetryMissingDestinationAfter { get; init; }
    /// <summary>Its consumers read the <c>content-encoding</c>. Only Princz.Messaging does.</summary>
    public bool TakesEncodedRows { get; init; }
}

/// <summary>A Kafka or NATS wire format: headers and a destination. No built-in format changes the body there.</summary>
internal sealed class OutboxHeaderWireFormat
{
    /// <summary>A topic or a subject; null: the publisher's own for this type. Non-null marks a wire-format destination.</summary>
    public string? Destination { get; init; }
    /// <summary>Replaces the type id in the type header; null keeps it.</summary>
    public string? TypeName { get; init; }
    public OutboxWireHeader[] Headers { get; init; } = [];
    public TimeSpan? RetryMissingDestinationAfter { get; init; }
}

/// <summary>
/// The MassTransit envelope around a row's stored JSON: <c>messageId</c>, <c>correlationId</c>, <c>conversationId</c> and
/// <c>initiatorId</c> (each only when stored), <c>messageType</c>, <c>message</c> (the stored bytes, unchanged), <c>sentTime</c> (the
/// time in the row id, so every attempt writes the same bytes; the last date there is for an id whose time is past it) and
/// <c>headers</c> (the stored object, only when there is one). UTF-8, no BOM, compact, in that order.
/// <para>With addresses (<see cref="MassTransitWireFormat.NativeContent"/>) it also has <c>sourceAddress</c> and
/// <c>destinationAddress</c>, and a row without a conversation id gets its message id as <c>conversationId</c>.</para>
/// </summary>
internal sealed class MassTransitEnvelope
{
    private static ReadOnlySpan<byte> MessageIdStart => "{\"messageId\":\""u8;
    private static ReadOnlySpan<byte> CorrelationIdStart => "\",\"correlationId\":\""u8;
    private static ReadOnlySpan<byte> ConversationIdStart => "\",\"conversationId\":\""u8;
    private static ReadOnlySpan<byte> InitiatorIdStart => "\",\"initiatorId\":\""u8;
    private static ReadOnlySpan<byte> HeadersStart => ",\"headers\":"u8;
    private static ReadOnlySpan<byte> SentTimeStart => ",\"sentTime\":\""u8;
    private static ReadOnlySpan<byte> SentTimeEnd => "\""u8;
    private static ReadOnlySpan<byte> End => "}"u8;
    private const int GuidLength = 36;
    // DateTime (Kind Utc) in round-trip format: yyyy-MM-ddTHH:mm:ss.fffffffZ.
    private const int SentTimeLength = 28;
    private static readonly long MaxUnixMilliseconds = DateTimeOffset.MaxValue.ToUnixTimeMilliseconds();

    // "\",\"messageType\":[...],\"message\":" with the addresses before it, escaped once per type.
    private readonly byte[] _middle;
    private readonly int _fixedLength;
    private readonly bool _native;

    public MassTransitEnvelope(string[] urns, string? sourceAddress = null, string? destinationAddress = null)
    {
        Urns = urns;
        _native = sourceAddress is not null;
        byte[] addresses = _native
            ? [.. ",\"sourceAddress\":"u8, .. JsonSerializer.SerializeToUtf8Bytes(sourceAddress), .. ",\"destinationAddress\":"u8,
                .. JsonSerializer.SerializeToUtf8Bytes(destinationAddress)] : [];
        _middle = [.. "\""u8, .. addresses, .. ",\"messageType\":"u8, .. JsonSerializer.SerializeToUtf8Bytes(urns), .. ",\"message\":"u8];
        _fixedLength = MessageIdStart.Length + GuidLength + _middle.Length + SentTimeStart.Length + SentTimeLength
            + SentTimeEnd.Length + End.Length;
    }

    public string[] Urns { get; }

    /// <summary>Exact byte length of the envelope for <paramref name="message"/>.</summary>
    public int GetLength(in OutboxStoredMessage message)
    {
        var metadata = message.ReadMetadata();
        return _fixedLength + message.Content.Length
            + (message.CorrelationId is null ? 0 : CorrelationIdStart.Length + GuidLength)
            + (_native || metadata.ConversationId is not null ? ConversationIdStart.Length + GuidLength : 0)
            + (metadata.InitiatorId is null ? 0 : InitiatorIdStart.Length + GuidLength)
            + (metadata.Headers.IsEmpty ? 0 : HeadersStart.Length + metadata.Headers.Length);
    }

    /// <summary>Writes exactly <see cref="GetLength"/> bytes. The row must hold a JSON object (see
    /// <see cref="OutboxWireFormats.RejectReason"/>); this writer does not check it.</summary>
    public void Write(in OutboxStoredMessage message, Span<byte> destination)
    {
        var metadata = message.ReadMetadata();
        var messageId = metadata.MessageId ?? message.Id;
        var at = Copy(MessageIdStart, destination, 0);
        at += FormatGuid(messageId, destination[at..]);
        if (message.CorrelationId is { } correlationId)
        {
            at = Copy(CorrelationIdStart, destination, at);
            at += FormatGuid(correlationId, destination[at..]);
        }
        if ((metadata.ConversationId ?? (_native ? messageId : null)) is { } conversationId)
        {
            at = Copy(ConversationIdStart, destination, at);
            at += FormatGuid(conversationId, destination[at..]);
        }
        if (metadata.InitiatorId is { } initiatorId)
        {
            at = Copy(InitiatorIdStart, destination, at);
            at += FormatGuid(initiatorId, destination[at..]);
        }
        at = Copy(_middle, destination, at);
        at = Copy(message.Content.Span, destination, at);
        at = Copy(SentTimeStart, destination, at);
        // An id that is not time ordered has arbitrary bits where the time is, which can be past the last date there is.
        // Such a row gets the last date, so it is never charged for its id.
        var sentTime = DateTime.UnixEpoch.AddMilliseconds(Math.Min(OutboxMessageIds.GetUnixMilliseconds(message.Id), MaxUnixMilliseconds));
        if (!Utf8Formatter.TryFormat(sentTime, destination[at..], out var written, new StandardFormat('O')) || written != SentTimeLength)
            ThrowHelper.ThrowInvalidOperationException("The envelope's sentTime did not format to its fixed length.");
        at = Copy(SentTimeEnd, destination, at + written);
        if (!metadata.Headers.IsEmpty) at = Copy(metadata.Headers, destination, Copy(HeadersStart, destination, at));
        Copy(End, destination, at);
    }

    private static int Copy(ReadOnlySpan<byte> source, Span<byte> destination, int at)
    {
        source.CopyTo(destination[at..]);
        return at + source.Length;
    }

    private static int FormatGuid(Guid id, Span<byte> destination) =>
        Utf8Formatter.TryFormat(id, destination, out var written)
            ? written : ThrowHelper.ThrowArgumentException<int>(nameof(destination), "The destination is too short.");

    public override string ToString() => $"MassTransit envelope [{string.Join(";", Urns)}]";
}
