namespace Princz.Outbox.Outbox.BackgroundService;

/// <summary>
/// Signals that a publish could not reach the broker. If the batch has no successful publish,
/// the dispatcher pauses without charging this attempt against the message's retry budget.
/// </summary>
public sealed class OutboxPublisherUnavailableException(string message, Exception? innerException = null)
    : Exception(message, innerException)
{
    /// <summary>Identifies a broker-wide failure that preserves the retry budget even after a successful publish.</summary>
    public bool IndependentOfMessage { get; init; }
}
