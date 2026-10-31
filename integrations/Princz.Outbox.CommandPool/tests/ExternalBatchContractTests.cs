using Princz.Outbox.Outbox.Storage;
using Xunit;

namespace Princz.Outbox.CommandPool.Tests;

public sealed class ExternalBatchContractTests
{
    [Fact]
    public void ExternalStore_CanConstructAnOwnedBatchWithoutBorrowingCallerMemory()
    {
        var payload = new byte[] { 1, 2, 3 };
        var id = Guid.NewGuid();
        using var batch = OutboxMessageBatch.CopyFrom(new OutboxLeasedMessage[] { new(id, 7, payload, 2) });
        payload[0] = 99;
        Assert.Equal(new byte[] { 1, 2, 3 }, batch[0].Content.ToArray());
        Assert.Equal(id, batch[0].Id);
        Assert.Equal(2, batch[0].RetryCount);
        batch.Dispose();
        batch.Dispose();
        using var empty = OutboxMessageBatch.CopyFrom([]);
        Assert.Empty(empty);
    }
}
