using Princz.Outbox.Outbox.Storage;

namespace Outbox.Tuning;

/// <summary>
/// The control arm of the chain stage: the real store behind batches that keep <see cref="IOutboxReadBatch"/>'s default
/// SaveAndReadNextAsync, which saves and claims nothing. It costs one small object per read that the chained arm does not pay.
/// </summary>
internal sealed class UnchainedStore(IOutboxStore inner) : IOutboxStore, IAsyncDisposable
{
    public async ValueTask<IOutboxReadBatch> ReadBatchAsync(int batchSize, OutboxReadLane lane = OutboxReadLane.Fresh, CancellationToken ct = default) =>
        new Batch(await inner.ReadBatchAsync(batchSize, lane, ct));
    public ValueTask<IReadOnlyList<OutboxDeadLetter>> GetDeadLettersAsync(int limit, CancellationToken ct = default) => inner.GetDeadLettersAsync(limit, ct);
    public ValueTask<int> ReplayAsync(Guid id, CancellationToken ct = default) => inner.ReplayAsync(id, ct);
    public ValueTask<OutboxBacklog> GetBacklogAsync(CancellationToken ct = default) => inner.GetBacklogAsync(ct);
    public ValueTask DisposeAsync() => inner is IAsyncDisposable disposable ? disposable.DisposeAsync() : default;

    private sealed class Batch(IOutboxReadBatch inner) : IOutboxReadBatch
    {
        public IReadOnlyList<OutboxStoredMessage> Messages => inner.Messages;
        public ValueTask<OutboxSavedOutcomes> SaveAsync(ReadOnlyMemory<Guid> confirmed, ReadOnlyMemory<OutboxRetry> failures,
            CancellationToken ct = default) => inner.SaveAsync(confirmed, failures, ct);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
