namespace Princz.Outbox;

/// <summary>
/// Keeps the payload memory of a batch valid after the batch has ended, for a transport that reads a message's
/// <see cref="OutboxStoredMessage.Content"/> after its publish call has returned.
/// </summary>
public interface IOutboxContentLease
{
    /// <summary>
    /// Adds one hold on the batch's payload memory and returns its owner. Dispose the owner exactly once, when nothing reads
    /// the content any more; a second dispose can free memory that another hold still reads. Call it only while the batch
    /// is live, which a publisher's call always is. The built-in batch returns one shared object, so a hold allocates only the first time, and the first time after a batch that ended with a hold outstanding.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The batch has already ended.</exception>
    IDisposable Retain();
}
