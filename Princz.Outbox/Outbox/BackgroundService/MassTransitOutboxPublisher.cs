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
        var type = MessageTypeHelper.GetTypeFromId(message.TypeId);
        var payload = serializer.DeserializeMemory(message.Content, type)
            ?? ThrowHelper.ThrowInvalidOperationException<object>($"Outbox message {message.Id} deserialized to null.");
        return new ValueTask(endpoint.Publish(payload, type, ct));
    }
}

