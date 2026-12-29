namespace Princz.Outbox.Transport.Nats;

/// <summary>The header names <see cref="NatsOutboxPublisher"/> sends with each message, for its consumers.</summary>
public static class NatsOutboxHeaders
{
    /// <summary>
    /// The row id in the Guid "D" format. JetStream stores one message per id within the stream's duplicate_window (two
    /// minutes by default) and acknowledges a republish as a duplicate; after the window a republish is stored again.
    /// </summary>
    public const string MessageId = "Nats-Msg-Id";
    /// <summary>
    /// The outside id of the message (<see cref="OutboxPublishOptions.MessageId"/>) in the Guid "D" format; only for a message
    /// with one that differs from its row id. A consumer uses it as the message's id and inbox key when it is there, else
    /// <see cref="MessageId"/>, which stays the row id because JetStream drops a second message with the same one.
    /// </summary>
    public const string OutsideMessageId = "message-id";
    /// <summary>The type name of the message's wire format when that has one, else the row's type id as invariant text.</summary>
    public const string Type = "type";
    /// <summary>The content type of the row's stored format (see <see cref="OutboxContentTypes"/>), or the configured override.</summary>
    public const string ContentType = "content-type";
    /// <summary>The row's stored encoding (see <see cref="OutboxContentTypes.ContentEncoding"/>); absent for none.</summary>
    public const string ContentEncoding = "content-encoding";
    /// <summary>The row's correlation id in the Guid "D" format; only for a row that stored one.</summary>
    public const string CorrelationId = "correlation-id";
    /// <summary>The W3C traceparent stored with the row; only for a row enqueued under a recorded Activity.</summary>
    public const string TraceParent = "traceparent";
}
