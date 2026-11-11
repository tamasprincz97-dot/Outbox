using Princz.Outbox.Serialization;
using Princz.Outbox.Outbox.Storage;
using Princz.Outbox.Utils;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

public sealed class OutboxMessageBatchTests
{
    [Fact]
    public void Reset_DropsAnOversizedDescriptorArray_AndKeepsANormalOne()
    {
        using var batch = new OutboxMessageBatch(capacity: 1, reusable: true);
        batch.Lease(100);
        var normal = batch.DescriptorCapacity;
        ((IPooledResettable)batch).TryReset();
        Assert.Equal(normal, batch.DescriptorCapacity);

        batch.Lease(5000);
        Assert.True(batch.DescriptorCapacity >= 5000);
        ((IPooledResettable)batch).TryReset();
        Assert.Equal(0, batch.DescriptorCapacity);

        // The next batch rents again, and its messages read back.
        batch.Lease(2);
        batch.ReservePayload(1).Span[0] = 7;
        batch.Add(Guid.NewGuid(), 1, 1, 0, OutboxContentFormat.Raw, OutboxContentEncoding.None);
        Assert.Equal(7, batch[0].Content.Span[0]);
        // Ended as the store's pool would, so the disposal below gives the arrays back.
        ((IPooledResettable)batch).TryReset();
    }
}
