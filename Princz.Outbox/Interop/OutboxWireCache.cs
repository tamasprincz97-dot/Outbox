using CommunityToolkit.Diagnostics;
using System.Collections.Concurrent;

namespace Princz.Outbox;

/// <summary>
/// One publisher's view of a registry: each type id's wire format in the publisher's own shape, built once, with the checks
/// every publisher owes a row before it sends it. Creating it validates the registry for the transport, which freezes it
/// and throws for a type the transport cannot send.
/// </summary>
internal sealed class OutboxWireCache<TWire> where TWire : class
{
    private readonly record struct Entry(TWire? Wire, bool Envelope, bool TakesEncodedRows);

    private readonly Func<int, (OutboxWireResolution, Entry)> _resolve;
    // Per type id: its format, or a null wire for a type without one. UnknownType is never stored: the id may be registered later.
    private readonly ConcurrentDictionary<int, Entry> _byTypeId = new();

    /// <summary>The registry this cache reads, for <see cref="IOutboxWireFormatsPublisher"/>.</summary>
    public OutboxWireFormats Formats { get; }

    /// <summary>For a RabbitMQ publisher, AMQP 0.9.1 or 1.0.</summary>
    public OutboxWireCache(OutboxWireFormats formats, Func<OutboxAmqpWireFormat, TWire> create)
    {
        formats.Validate(OutboxWireTransport.RabbitMq);
        Formats = formats;
        _resolve = typeId =>
        {
            var resolution = formats.ResolveAmqp(typeId, out var format);
            return (resolution, format is null ? default : new Entry(create(format), format.Envelope is not null, format.TakesEncodedRows));
        };
    }

    /// <summary>For a Kafka or NATS publisher. No format changes the body there.</summary>
    public OutboxWireCache(OutboxWireFormats formats, OutboxWireTransport transport, Func<OutboxHeaderWireFormat, TWire> create)
    {
        if (transport == OutboxWireTransport.RabbitMq) ThrowHelper.ThrowArgumentOutOfRangeException(nameof(transport));
        formats.Validate(transport);
        Formats = formats;
        _resolve = typeId =>
        {
            var resolution = formats.ResolveHeaders(typeId, transport, out var format);
            return (resolution, format is null ? default : new Entry(create(format), false, false));
        };
    }

    /// <summary>The wire format of a type without a message; null without one, and for a type id this process has not registered.</summary>
    public TWire? Of(int typeId) => _byTypeId.TryGetValue(typeId, out var entry) ? entry.Wire : _resolve(typeId).Item2.Wire;

    /// <summary>
    /// The message's wire format (null: the publisher's own), or false with the outcome when the row must not be sent:
    /// <see cref="OutboxPublishResult.UnknownType"/> for a type id this process has not registered, or a rejection for a row
    /// the format cannot take (<see cref="OutboxWireFormats.RejectReason"/>).
    /// </summary>
    public bool TryGet(in OutboxStoredMessage message, out TWire? wire, out OutboxPublishResult outcome)
    {
        outcome = default;
        if (!_byTypeId.TryGetValue(message.TypeId, out var entry))
        {
            (var resolution, entry) = _resolve(message.TypeId);
            if (resolution == OutboxWireResolution.UnknownType)
            {
                wire = null;
                outcome = OutboxPublishResult.UnknownType;
                return false;
            }
            entry = _byTypeId.GetOrAdd(message.TypeId, entry);
        }
        wire = entry.Wire;
        if (wire is null) return true;
        if (OutboxWireFormats.RejectReason(message, entry.Envelope, entry.TakesEncodedRows) is not { } reason) return true;
        outcome = OutboxPublishResult.Rejected(reason);
        return false;
    }
}
