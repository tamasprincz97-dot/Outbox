using CommunityToolkit.Diagnostics;
using MassTransit;
using Princz.Outbox.Outbox.Storage;
using Princz.Outbox.Serialization;
using Princz.Outbox.Utils;

namespace Princz.Outbox.Outbox.BackgroundService;

/// <summary>Preserves MassTransit's normal message serialization and transport contract.</summary>
public sealed class MassTransitOutboxPublisher(IPublishEndpoint endpoint, IOutboxSerializer serializer) : IOutboxPublisher
{
    public ValueTask PublishAsync(OutboxStoredMessage message, CancellationToken ct = default)
    {
        if (!MessageTypeHelper.TryGetTypeFromId(message.TypeId, out var type))
            throw new OutboxUnknownMessageTypeException(message.TypeId);
        var payload = serializer.DeserializeMemory(message.Content, type)
            ?? ThrowHelper.ThrowInvalidOperationException<object>($"Outbox message {message.Id} deserialized to null.");
        return new ValueTask(endpoint.Publish(payload, type, new MessageIdPipe(message.Id), ct));
    }

    /// <summary>Sends the row id as MassTransit's message id, so the transport carries the same id as the outbox and the inbox.</summary>
    private sealed class MessageIdPipe(Guid id) : IPipe<PublishContext>
    {
        public Task Send(PublishContext context)
        {
            context.MessageId = id;
            return Task.CompletedTask;
        }

        public void Probe(ProbeContext context) { }
    }
}

