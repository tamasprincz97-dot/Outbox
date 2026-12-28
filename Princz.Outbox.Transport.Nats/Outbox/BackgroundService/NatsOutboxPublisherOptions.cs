namespace Princz.Outbox.Transport.Nats;

/// <summary>Settings of a <see cref="NatsOutboxPublisher"/>, read once by its constructor.</summary>
public sealed class NatsOutboxPublisherOptions
{
    /// <summary>
    /// The subject every message is published to, unless <see cref="SubjectForType"/> names another. Required. A JetStream
    /// stream must capture it; a publish to a subject that no stream captures is <see cref="OutboxPublishStatus.Unavailable"/>.
    /// </summary>
    public string Subject { get; set; } = string.Empty;
    /// <summary>Optional Wolverine wire formats. A format subject overrides this publisher's subject selection.</summary>
    public OutboxWireFormats? WireFormats { get; set; }
    /// <summary>
    /// Optional subject per message type id, called when a message of a type id is first published. Concurrent first
    /// publishes of one type id may each call it; the first result is cached for the publisher's lifetime, so it should be
    /// deterministic and free of side effects. Null (or no map) means <see cref="Subject"/>. When it throws, or returns an empty
    /// subject or one with whitespace, the message is <see cref="OutboxPublishStatus.Failed"/>, also before the first connect,
    /// and the next message of the type asks again. It is not called while the connection is reconnecting or has failed.
    /// </summary>
    public Func<int, string?>? SubjectForType { get; set; }
    /// <summary>Overrides the content type of every message, which otherwise comes from the row's stored format. The constructor
    /// throws when the connection's <c>NatsOpts.HeaderEncoding</c> (ASCII by default) cannot hold it; so it does for a type
    /// name of <see cref="WireFormats"/>.</summary>
    public string? ContentType { get; set; }
    /// <summary>Maps custom formats (1000 and above) to a content type. Known formats map through <see cref="OutboxContentTypes"/>
    /// without it; an unmapped format is sent as application/octet-stream. A content type that the connection's header encoding
    /// cannot hold makes that message <see cref="OutboxPublishStatus.Failed"/>, and it is not sent.</summary>
    public IOutboxSerializer? Serializer { get; set; }
    /// <summary>
    /// How long a publish waits for the stream's PubAck. Null means the connection's <c>NatsOpts.RequestTimeout</c> (5 seconds
    /// by default). A publish that times out is <see cref="OutboxPublishStatus.Unavailable"/>: the stream may have stored it.
    /// In the client's default (Direct) reply mode the wait starts once the request is written. Positive and at most about 49 days.
    /// </summary>
    public TimeSpan? AckTimeout { get; set; }
}
