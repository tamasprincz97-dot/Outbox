namespace Princz.Outbox;

/// <summary>A configured lock-wait limit was reached while claiming an inbox marker. The delivery may be retried.</summary>
public sealed class InboxClaimTimeoutException : Exception
{
    public InboxClaimTimeoutException() : this("Timed out waiting to claim the inbox marker.") { }

    public InboxClaimTimeoutException(string message) : base(message) { }

    public InboxClaimTimeoutException(string message, Exception innerException) : base(message, innerException) { }
}
