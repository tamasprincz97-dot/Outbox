using CommunityToolkit.Diagnostics;
using Princz.Outbox.Outbox.Interface;

namespace Princz.Outbox.Utils;

/// <summary>
/// A message keeps one id end to end: its <see cref="IOutboxEvent.OutboxMessageId"/> is the outbox row id, the transport
/// message id and the inbox key. An unset id would make every later message look like a duplicate of the first.
/// </summary>
internal static class OutboxEventId
{
    internal static Guid Of<T>(T message) where T : IOutboxEvent
    {
        var id = message.OutboxMessageId;
        if (id == Guid.Empty)
            ThrowHelper.ThrowArgumentException(nameof(message),
                $"{message.GetType().Name}.{nameof(IOutboxEvent.OutboxMessageId)} is not set. Give every event its own id, for example Guid.CreateVersion7().");
        return id;
    }
}
