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
    /// so a late call can succeed without keeping the original payload valid. <c>OutboxOptions.StrictContentLeases</c> makes a
    /// second dispose do nothing and a late call throw <see cref="ObjectDisposedException"/>.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The lease's batch is not live; a strict lease also throws once its own batch has ended.</exception>
    IDisposable Retain();
}
