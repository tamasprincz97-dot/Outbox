using System.Diagnostics;
using System.Runtime.CompilerServices;
using CommunityToolkit.Diagnostics;

namespace Princz.Outbox;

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
        {
            ThrowHelper.ThrowArgumentException(nameof(message),
                $"{message.GetType().Name}.{nameof(IOutboxEvent.OutboxMessageId)} is not set. Give every event its own id, for example Guid.CreateVersion7().");
        }

        return id;
    }

    /// <summary><see cref="Of{T}"/> plus the writers' time-order check (<see cref="OutboxMessageIds.EnsureTimeOrdered"/>).</summary>
    internal static Guid ForEnqueue<T>(T message, DateTimeOffset now, TimeSpan maxClockSkew, TimeSpan? maxAge = null) where T : IOutboxEvent
    {
        var id = Of(message);
        OutboxMessageIds.EnsureTimeOrdered(id, now, maxClockSkew, maxAge);
        return id;
    }

    /// <summary>
    /// The W3C traceparent (<c>00-{trace-id}-{span-id}-{flags}</c>, 55 characters) of the current Activity when it is recorded;
    /// null otherwise, so an untraced enqueue stores NULL and allocates nothing.
    /// </summary>
    internal static string? CurrentTraceParent() =>
        Activity.Current is { Recorded: true, IdFormat: ActivityIdFormat.W3C } activity ? activity.Id : null;

    /// <summary>
    /// The event's <see cref="IOutboxCorrelated.CorrelationId"/>, or null for an event that does not carry one. Generic, so the
    /// JIT asks a value-type event without boxing it.
    /// </summary>
    // Optimized from the first call: unoptimized (tier-0) code boxes a value-type event here, about 56 B per enqueue.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static Guid? CorrelationOf<T>(T message) => message is IOutboxCorrelated ? ((IOutboxCorrelated)message).CorrelationId : null;
}
