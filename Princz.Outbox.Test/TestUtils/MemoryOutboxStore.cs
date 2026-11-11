using Princz.Outbox.Outbox.Storage;
using Princz.Outbox.Serialization;

namespace Princz.Outbox.Test.TestUtils;

/// <summary>
/// Hands the same messages to every read as a new <see cref="FakeOutboxReadBatch"/> and keeps the batches for assertions.
/// Message i has the one-byte content i.
/// </summary>
internal sealed class MemoryOutboxStore(int count) : IOutboxStore
{
    internal OutboxStoredMessage[] Messages { get; } = Enumerable.Range(0, count)
        .Select(i => new OutboxStoredMessage(Guid.NewGuid(), 1, new byte[] { (byte)i }, 0, OutboxContentFormat.Raw, OutboxContentEncoding.None)).ToArray();
    internal List<FakeOutboxReadBatch> Batches { get; } = [];

    public ValueTask<IOutboxReadBatch> ReadBatchAsync(int batchSize, OutboxReadLane lane = OutboxReadLane.Fresh, CancellationToken ct = default)
    {
        var batch = new FakeOutboxReadBatch(Messages);
        Batches.Add(batch);
        return ValueTask.FromResult<IOutboxReadBatch>(batch);
    }

    public ValueTask<IReadOnlyList<OutboxDeadLetter>> GetDeadLettersAsync(int limit, CancellationToken ct = default) => throw new NotSupportedException();
    public ValueTask<int> ReplayAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
    public ValueTask<OutboxBacklog> GetBacklogAsync(CancellationToken ct = default) => throw new NotSupportedException();
}
