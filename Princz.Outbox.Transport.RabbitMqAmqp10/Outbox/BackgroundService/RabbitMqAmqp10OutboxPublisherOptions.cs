namespace Princz.Outbox.Transport.RabbitMqAmqp10;

/// <summary>How <see cref="RabbitMqAmqp10OutboxPublisherOptions.IdFormat"/> sends the row id and the correlation id.</summary>
public enum RabbitMqAmqp10IdFormat
{
    /// <summary>The "D" text of the id, which is what the AMQP 0.9.1 publisher sends.</summary>
    Text = 0,
    /// <summary>An AMQP 1.0 UUID. An AMQP 0.9.1 reader sees "urn:uuid:" followed by the id.</summary>
    Uuid = 1,
}

/// <summary>Settings of the AMQP 1.0 publisher, read once when it is created.</summary>
public sealed class RabbitMqAmqp10OutboxPublisherOptions
{
    /// <summary>Optional MassTransit and Wolverine wire formats. Formatted rows use text ids and any destination named by the format.</summary>
    public OutboxWireFormats? WireFormats { get; set; }


    /// <summary>The target exchange. Empty means <see cref="RoutingKey"/> is a queue name and the message goes straight to that queue.</summary>
    public string Exchange { get; set; } = string.Empty;
    /// <summary>
    /// The routing key of every message, unless <see cref="RoutingKeyForType"/> names another; with an empty
    /// <see cref="Exchange"/>, the queue name. <see cref="Exchange"/> and this cannot both be empty.
    /// </summary>
    public string RoutingKey { get; set; } = string.Empty;
    /// <summary>
    /// Optional routing key per message type id; the result is cached for the publisher's lifetime. It is asked when a type
    /// id is first published, more than once when two publishes see it first together, so it must give the same answer for
    /// the same type id. Null (or no map) means <see cref="RoutingKey"/>. Each distinct key gets its own sender link.
    /// </summary>
    public Func<int, string?>? RoutingKeyForType { get; set; }
    /// <summary>Overrides the content type of every message, which otherwise comes from the row's stored format.</summary>
    public string? ContentType { get; set; }
    /// <summary>Maps custom formats (1000 and above) to a content type. Known formats map through <see cref="OutboxContentTypes"/>
    /// without it; an unmapped format is sent as application/octet-stream.</summary>
    public IOutboxSerializer? Serializer { get; set; }
    /// <summary>How the row id and the correlation id are sent. <see cref="RabbitMqAmqp10IdFormat.Text"/> (the default) is the
    /// "D" text the AMQP 0.9.1 publisher sends, so every reader sees the same id. <see cref="RabbitMqAmqp10IdFormat.Uuid"/> sends
    /// AMQP 1.0 UUIDs: an AMQP 1.0 reader gets a Guid, and an AMQP 0.9.1 reader gets "urn:uuid:" followed by the id.</summary>
    public RabbitMqAmqp10IdFormat IdFormat { get; set; }
    /// <summary>A delivery delay per message type id; null means none. It is asked when a type id is first published, more than
    /// once when two publishes see it first together, so it must give the same answer for the same type id. The queue holds the message back
    /// until the delay has passed, counted from the publish, not from the enqueue. Needs a quorum queue on RabbitMQ 4.4 or later;
    /// a classic queue ignores the delay and delivers the message at once. A negative delay is not kept: the delegate is
    /// asked again on every publish of its type id, and each of them throws <see cref="ArgumentOutOfRangeException"/>.</summary>
    public Func<int, TimeSpan?>? DeliveryDelayForType { get; set; }
    /// <summary>The retry delay of a message that a full queue refused (overflow reject-publish). Null (the default) uses
    /// OutboxOptions.RetryIntervals. It never adds an attempt. Not negative.</summary>
    public TimeSpan? QueueFullRetryDelay { get; set; }
    /// <summary>64 KiB below RabbitMQ's default max_message_size of 16 MiB: the broker counts the whole message, its
    /// properties included.</summary>
    public const int DefaultMaxMessageBytes = 16 * 1024 * 1024 - 64 * 1024;

    /// <summary>Messages with more content bytes than this are dead-lettered without being sent. The default is
    /// <see cref="DefaultMaxMessageBytes"/>, which fits a broker with the default max_message_size; set it a little below
    /// your broker's limit when that differs. Null sends everything, which is safe only when no row can exceed the
    /// broker's limit: a message over it interrupts the messages in flight with it, and RabbitMQ 4.4 ends the session over
    /// it, after which RabbitMQ.AMQP.Client 1.4.1 can open no link on that connection. Every publish is then an outage
    /// until the host replaces the connection and the publisher, and the same row ends the next session too.</summary>
    public int? MaxMessageBytes { get; set; } = DefaultMaxMessageBytes;

    /// <summary>For tests: how long a sender may stay not open under an open connection before the publisher replaces it.
    /// The client reattaches each sender after a recovery, about a second per sender, and gives up after two attempts.</summary>
    internal TimeSpan SenderRecoveryGrace { get; set; } = TimeSpan.FromSeconds(30);
}
