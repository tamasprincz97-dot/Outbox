namespace Princz.Outbox.Outbox.BackgroundService;

/// <summary>
/// The publisher held the message back until the deadline and never sent it. The dispatcher releases it without spending a
/// retry and without reporting an outage: other sends were holding the publisher, so the broker may well be reachable.
/// </summary>
public sealed class OutboxPublishNotSentException(string message, Exception? innerException = null)
    : Exception(message, innerException);
