using CommunityToolkit.Diagnostics;
using System.Runtime.CompilerServices;
using MassTransit;
using Princz.Outbox.Outbox.Storage;
using Princz.Outbox.Serialization;
using Princz.Outbox.Utils;

namespace Princz.Outbox.Outbox.BackgroundService;

/// <summary>Preserves MassTransit's normal message serialization and transport contract.</summary>
public sealed class MassTransitOutboxPublisher(IPublishEndpoint endpoint, IOutboxSerializer serializer) : IOutboxPublisher
{
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default)
    {
        if (!MessageTypeHelper.TryGetTypeFromId(message.TypeId, out var type)) return OutboxPublishResult.UnknownType;
        var payload = serializer.DeserializeMemory(message.Content, type, message.Format, message.Encoding)
            ?? ThrowHelper.ThrowInvalidOperationException<object>($"Outbox message {message.Id} deserialized to null.");
        await endpoint.Publish(payload, type, new MessageIdPipe(message.Id, message.CorrelationId), ct);
        return OutboxPublishResult.Published;
    }

    /// <summary>Sends the row id as MassTransit's message id, so the transport carries the same id as the outbox and the inbox,
    /// and a stored correlation id as MassTransit's correlation id.</summary>
    private sealed class MessageIdPipe(Guid id, Guid? correlationId) : IPipe<PublishContext>
    {
        public Task Send(PublishContext context)
        {
            context.MessageId = id;
            if (correlationId is not null) context.CorrelationId = correlationId;
            return Task.CompletedTask;
        }

        public void Probe(ProbeContext context) { }
    }
}

