namespace Princz.Outbox;

/// <summary>
/// Keeps the payload memory of a batch valid after the batch has ended, for a transport that reads a message's
/// <see cref="OutboxStoredMessage.Content"/> after its publish call has returned.
/// </summary>
public interface IOutboxContentLease
{
    /// <summary>
    /// Adds one hold on the batch's payload memory and returns its owner. Dispose the owner exactly once, when nothing reads
    /// the content any more; a second dispose can free memory that another hold still reads. Acquire the hold before the
    /// publish call returns, while the message's original batch is live. A pooled lease may be reused for a later batch,
    /// so a late call can succeed without keeping the original payload valid.
    /// </summary>
    IDisposable Retain();
}
