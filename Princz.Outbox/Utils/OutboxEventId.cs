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

    private static readonly long MinUnixMs = OutboxMessageIds.MinTimestamp.ToUnixTimeMilliseconds();

    /// <summary>
    /// <see cref="ForEnqueue{T}(T, DateTimeOffset, TimeSpan, TimeSpan?)"/> with one clock reading per unit of work: the writer
    /// keeps the upper bound of its last reading in <paramref name="upperMs"/> (0 at first), and an id under it skips the clock.
    /// Without a maximum age the floor is fixed, so only an id above the bound reads the clock again. A clock stepped backwards
    /// during the unit still accepts ids up to the earlier bound.
    /// </summary>
    internal static Guid ForEnqueue<T>(T message, TimeProvider clock, TimeSpan maxClockSkew, TimeSpan? maxAge, ref long upperMs)
        where T : IOutboxEvent
    {
        var id = Of(message);
        if (maxAge is null)
        {
            var ms = OutboxMessageIds.GetUnixMilliseconds(id);
            if (ms <= upperMs && ms >= MinUnixMs)
                return id;
        }
        var now = clock.GetUtcNow();
        OutboxMessageIds.EnsureTimeOrdered(id, now, maxClockSkew, maxAge);
        // Saturated like EnsureTimeOrdered: an absurd skew widens the bound instead of throwing past DateTimeOffset.MaxValue.
        upperMs = maxClockSkew >= DateTimeOffset.MaxValue - now
            ? DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()
            : (now + maxClockSkew).ToUnixTimeMilliseconds();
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

    /// <summary>
    /// The row's metadata for the outside id <paramref name="messageId"/> of a publishing call: null without one, so nothing is
    /// allocated. An <see cref="IOutboxEvent"/> refuses it, because its own id is the message id.
    /// </summary>
    internal static string? MetadataOf<T>(T message, Guid? messageId) where T : notnull
    {
        if (messageId is not { } id)
            return null;
        if (id == Guid.Empty)
            ThrowHelper.ThrowArgumentException(nameof(OutboxPublishOptions.MessageId), "The message id is empty.");
        if (message is IOutboxEvent)
            ThrowHelper.ThrowArgumentException(nameof(OutboxPublishOptions.MessageId), $"{message.GetType().Name} carries its own id, which "
                + $"is its message id. Leave {nameof(OutboxPublishOptions)}.{nameof(OutboxPublishOptions.MessageId)} unset.");
        return OutboxMetadata.Format(id);
    }
}
