namespace Princz.Outbox.Transport.KafkaDekaf;

/// <summary>Where and how <see cref="KafkaDekafOutboxPublisher"/> sends. The same semantics as the Confluent publisher's options.</summary>
public sealed class KafkaDekafOutboxPublisherOptions
{
    /// <summary>The topic every message goes to unless <see cref="TopicForType"/> names another. Required, not empty.</summary>
    public string Topic { get; set; } = string.Empty;
    /// <summary>Optional MassTransit and Wolverine wire formats. A format topic overrides this publisher's topic selection.</summary>
    public OutboxWireFormats? WireFormats { get; set; }
    /// <summary>
    /// Optional topic per message type id. The result is cached. Concurrent first sends can call the selector more than
    /// once for the same type, so it must be deterministic and free of side effects. Null (or no map) means <see cref="Topic"/>.
    /// An exception from it fails that message (<see cref="OutboxPublishStatus.Failed"/>) and is not cached.
    /// </summary>
    public Func<int, string?>? TopicForType { get; set; }
    /// <summary>Overrides the content type of every message, which otherwise comes from the row's stored format.</summary>
    public string? ContentType { get; set; }
    /// <summary>Maps custom formats (1000 and above) to a content type. Known formats map through <see cref="OutboxContentTypes"/>
    /// without it; an unmapped format is sent as application/octet-stream.</summary>
    public IOutboxSerializer? Serializer { get; set; }
    /// <summary>
    /// Sends a row that has a correlation id with that id as the Kafka key (the text of the
    /// <see cref="KafkaDekafOutboxHeaders.CorrelationId"/> header), so rows that share a correlation id go to one partition.
    /// A row without one keeps a null key. Off by default. Publishes run concurrently and a retry comes later, so a shared
    /// partition does not by itself order the rows.
    /// </summary>
    /// <remarks>
    /// When this is set the publisher asks Dekaf for librdkafka's default placement (<c>PartitionerType.ConsistentRandom</c>:
    /// CRC32 of the key, a random partition for a record without a key), so a key lands on the partition the Confluent
    /// publisher puts it on. Dekaf's own default hashes with Murmur2, as the Java client does; a host whose other producers
    /// are Java clients sets that back in its configuration with <c>WithPartitioner(PartitionerType.Default)</c>.
    /// </remarks>
    public bool KeyByCorrelationId { get; set; }
    /// <summary>16 KiB below the 1 MiB that Dekaf 1.29.0 allows for a whole produce request: the request also holds the
    /// record's headers and key and the batch's framing.</summary>
    public const int DefaultMaxMessageBytes = 1024 * 1024 - 16 * 1024;

    /// <summary>Messages with more content bytes than this are dead-lettered without being sent. The default is
    /// <see cref="DefaultMaxMessageBytes"/>, the most the client takes: its builder cannot raise the request size, and it
    /// answers a larger value with an <see cref="ArgumentOutOfRangeException"/>, which would be retried like any failure
    /// of the message. Lower it to the topic's limit to spare the round trip. Null sends everything.</summary>
    public int? MaxMessageBytes { get; set; } = DefaultMaxMessageBytes;
}

/// <summary>
/// The header names <see cref="KafkaDekafOutboxPublisher"/> writes. Every value is UTF-8 text. They are the names and
/// values the Confluent publisher of <c>Princz.Outbox.Transport.Kafka</c> writes, so a consumer reads either one's messages.
/// </summary>
public static class KafkaDekafOutboxHeaders
{
    /// <summary>The outside id of the row, else the row id, as a Guid in "D" format. Consumers deduplicate on it: delivery is at least once.</summary>
    public const string MessageId = "message-id";
    /// <summary>The type name of the message's wire format when that has one, else the message type id as invariant decimal text.</summary>
    public const string Type = "type";
    /// <summary>The content type of the stored format (see <see cref="OutboxContentTypes"/>), or the configured override.</summary>
    public const string ContentType = "content-type";
    /// <summary>The stored encoding (see <see cref="OutboxContentTypes.ContentEncoding"/>); absent for a row with no encoding.</summary>
    public const string ContentEncoding = "content-encoding";
    /// <summary>The row's correlation id, as a Guid in "D" format; absent when the row has none.</summary>
    public const string CorrelationId = "correlation-id";
    /// <summary>The W3C traceparent recorded when the row was enqueued, forwarded verbatim; absent when none was recorded.</summary>
    public const string TraceParent = "traceparent";
}
