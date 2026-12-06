
namespace Princz.Outbox;

/// <summary>
/// What one draining lane carries from a dispatch to its next one: the batch the last save claimed in its own round trip.
/// The lane owns it and disposes a batch still here when it stops, which releases the rows.
/// </summary>
internal sealed class OutboxChainedRead
{
    internal IOutboxReadBatch? Next;
    internal long ClaimStarted;
    internal long ClaimCompleted;
}
