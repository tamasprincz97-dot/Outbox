namespace Princz.Outbox.Outbox.BackgroundService;

/// <summary>
/// Signals that a shared channel failed during the publish. The dispatcher tries the message in isolation
/// to determine whether the failure belongs to that message. This can produce a duplicate delivery.
/// </summary>
public sealed class OutboxPublishInterruptedException(string message, Exception? innerException = null)
    : Exception(message, innerException);
