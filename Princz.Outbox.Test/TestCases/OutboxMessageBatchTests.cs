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

    [Fact]
    public void Reset_GivesBackAnOversizedSlab_AndKeepsANormalOne()
    {
        using var batch = new OutboxMessageBatch(capacity: 1, reusable: true);
        batch.Lease(1);
        batch.ReservePayload(1000);
        batch.Add(Guid.NewGuid(), 1, 1000, 0, OutboxContentFormat.Raw, OutboxContentEncoding.None);
        var normal = batch.PayloadCapacity;
        ((IPooledResettable)batch).TryReset();
        Assert.Equal(normal, batch.PayloadCapacity);

        batch.Lease(1);
        batch.ReservePayload(2 << 20);
        batch.Add(Guid.NewGuid(), 1, 2 << 20, 0, OutboxContentFormat.Raw, OutboxContentEncoding.None);
        ((IPooledResettable)batch).TryReset();
        Assert.Equal(0, batch.PayloadCapacity);
    }

    [Fact]
    public void CopyFrom_GrowsItsSlab_AndKeepsEveryPayloadInOrder()
    {
        // Sizes that cross the first slab (128 B), a doubling, and a payload larger than double the slab.
        var rows = new[] { 1, 127, 300, 5000, 200_000 }.Select((size, i) => new OutboxStoredMessage(Guid.NewGuid(), i,
            Enumerable.Range(0, size).Select(b => (byte)(b + i)).ToArray(), i, OutboxContentFormat.Raw, OutboxContentEncoding.None,
            i == 2 ? "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01"u8.ToArray() : default, i == 3 ? Guid.NewGuid() : null)).ToArray();

        using var batch = OutboxMessageBatch.CopyFrom(rows);

        Assert.Equal(rows.Length, batch.Count);
        var index = 0;
        foreach (var message in batch)
        {
            var row = rows[index++];
            Assert.Equal(row.Id, message.Id);
            Assert.Equal(row.TypeId, message.TypeId);
            Assert.Equal(row.RetryCount, message.RetryCount);
            Assert.True(row.TraceParent.Span.SequenceEqual(message.TraceParent.Span));
            Assert.Equal(row.CorrelationId, message.CorrelationId);
            Assert.True(row.Content.Span.SequenceEqual(message.Content.Span));
        }
        Assert.Equal(rows.Length, index);
        // Through the interface, as publishers see it.
        Assert.Equal(rows.Select(r => r.Id), ((IEnumerable<OutboxStoredMessage>)batch).Select(m => m.Id));
    }

    [Fact]
    public void Enumerator_OfADisposedBatch_Throws()
    {
        var batch = OutboxMessageBatch.CopyFrom([new OutboxStoredMessage(Guid.NewGuid(), 1, new byte[] { 1 }, 0,
            OutboxContentFormat.Raw, OutboxContentEncoding.None)]);
        batch.Dispose();

        Assert.Throws<ObjectDisposedException>(() =>
        {
            foreach (var _ in batch) { }
        });
    }

    /// <summary>
    /// An application-defined store's copy costs the batch object alone: the descriptors and the slab come from the shared
    /// pools, and enumerating the batch as itself allocates nothing. The DotNext writer it replaced cost about 184 B more.
    /// </summary>
#if DEBUG
    [Fact(Skip = "Allocation bound is measured on Release builds only.")]
#else
    [Fact]
#endif
    public void CopyFrom_Warm_AllocatesOnlyTheBatchObject()
    {
        var rows = Enumerable.Range(0, 10).Select(i => new OutboxStoredMessage(Guid.NewGuid(), 1, new byte[512], 0,
            OutboxContentFormat.Raw, OutboxContentEncoding.None)).ToArray();
        for (var i = 0; i < 50; i++) OutboxMessageBatch.CopyFrom(rows).Dispose();

        var seen = 0;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 200; i++)
        {
            var batch = OutboxMessageBatch.CopyFrom(rows);
            foreach (var message in batch) seen += message.Content.Length;
            batch.Dispose();
        }
        var perCopy = (GC.GetAllocatedBytesForCurrentThread() - before) / 200.0;

        Assert.Equal(200 * 10 * 512, seen);
        // The batch object is 56 B; a second object of any size would exceed the bound.
        Assert.True(perCopy <= 64, $"A warm CopyFrom of 10 messages allocated {perCopy:F1} bytes.");
    }
}
