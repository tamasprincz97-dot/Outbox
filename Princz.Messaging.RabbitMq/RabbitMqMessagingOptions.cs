using RabbitMQ.Client;

namespace Princz.Messaging.RabbitMq;

/// <summary>The settings of <see cref="RabbitMqMessagingBuilderExtensions.UseRabbitMq(MessagingBuilder, Uri, Action{RabbitMqMessagingOptions})"/>.</summary>
/// <remarks><see cref="DeliveryLimit"/>, <see cref="RetryMinimum"/> and <see cref="RetryMaximum"/> are fixed when a queue is created. A host with
/// other values than an existing queue does not start; the queue must be new.</remarks>
public sealed class RabbitMqMessagingOptions
{
    /// <summary>Called for each connection factory, for TLS, a cluster's credentials provider or a heartbeat. The recovery of the client is set afterwards.</summary>
    public Action<ConnectionFactory>? ConfigureConnection { get; set; }

    /// <summary>How often a message may fail; the next failure makes it a dead letter. 5 by default.</summary>
    public int DeliveryLimit { get; set; } = 5;

    /// <summary>How long the broker holds a message back before it comes again, and by how much that grows with each failure. 1 s by default.</summary>
    public TimeSpan RetryMinimum { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>The longest that the broker holds a message back. 30 s by default.</summary>
    public TimeSpan RetryMaximum { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How old a message with a name that this host does not know may be and still go back without a count, for a newer instance on the
    /// same queue. Make it longer than a deployment takes. 1 day by default, and zero counts at once.
    /// </summary>
    /// <remarks>The age is that of the event: the AMQP timestamp, which the outbox sets to the time of its row. An event that was replayed, or
    /// that waited in the outbox or the queue for longer than this, is counted. Raise this for a long deployment or before a large replay. A
    /// message without a timestamp has the age in its id if that is a version 7 UUID or a ULID, and a random id is counted.</remarks>
    public TimeSpan UnknownNameWait { get; set; } = TimeSpan.FromDays(1);

    /// <summary>The wait before a lost connection is opened again. It doubles up to 30 s, and half of it is random. 1 s by default.</summary>
    public TimeSpan ReconnectMinimum { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>How long a handler may take for one message; then it is canceled and the attempt counts. 30 s by default, and
    /// <see cref="Timeout.InfiniteTimeSpan"/> for no limit. <see cref="HandlerAttribute.TimeoutSeconds"/> sets it for one handler.</summary>
    /// <remarks>A consumer timeout of the broker must be longer than a whole group may take: up to <see cref="HandlerAttribute.GroupSize"/> times this.</remarks>
    public TimeSpan HandlerTimeout { get; set; } = TimeSpan.FromSeconds(30);

    internal void Validate()
    {
        if (HandlerTimeout != Timeout.InfiniteTimeSpan)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(HandlerTimeout, TimeSpan.FromMilliseconds(1));
            ArgumentOutOfRangeException.ThrowIfGreaterThan(HandlerTimeout, TimeSpan.FromMilliseconds(int.MaxValue));
        }
        ArgumentOutOfRangeException.ThrowIfLessThan(DeliveryLimit, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(RetryMinimum, TimeSpan.FromMilliseconds(1));
        ArgumentOutOfRangeException.ThrowIfLessThan(RetryMaximum, RetryMinimum);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(RetryMaximum, TimeSpan.FromMilliseconds(int.MaxValue));
        ArgumentOutOfRangeException.ThrowIfLessThan(UnknownNameWait, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(ReconnectMinimum, TimeSpan.FromMilliseconds(1));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(ReconnectMinimum, TimeSpan.FromSeconds(30));
    }
}
