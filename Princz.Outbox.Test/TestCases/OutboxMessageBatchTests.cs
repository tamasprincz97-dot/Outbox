using System.Buffers;
using System.Runtime.InteropServices;
using Xunit;
using static Princz.Outbox.Test.TestUtils.TestBatches;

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

        // The next batch starts at the retained size, not from 128 bytes.
        batch.Lease(1);
        batch.ReservePayload(1);
        Assert.True(batch.PayloadCapacity >= 1 << 20);
        ((IPooledResettable)batch).TryReset();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(1_000_000)] // The sum passes int.MaxValue too.
    public void Payload_ThatPassesTheLargestArray_SaysThatTheBatchIsFull(int length)
    {
        using var batch = new OutboxMessageBatch(capacity: 1, reusable: true);
        batch.Lease(2);
        batch.Add(Guid.NewGuid(), 1, Array.MaxLength, 0, OutboxContentFormat.Raw, OutboxContentEncoding.None);

        Assert.Throws<OutboxBatchFullException>(() => batch.ReservePayload(length));

        ((IPooledResettable)batch).TryReset();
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
    public void CopyIdsTo_CopiesEveryIdInOrder_AndThrowsOnceDisposed()
    {
        var rows = Enumerable.Range(0, 5).Select(i => new OutboxStoredMessage(Guid.NewGuid(), 1, new byte[] { (byte)i }, 0,
            OutboxContentFormat.Raw, OutboxContentEncoding.None)).ToArray();
        var batch = OutboxMessageBatch.CopyFrom(rows);
        // Longer than the batch, as a rented array is: the slots past the batch stay untouched.
        var ids = new Guid[8];

        batch.CopyIdsTo(ids);

        Assert.Equal(rows.Select(r => r.Id), ids.Take(5));
        Assert.All(ids.Skip(5), id => Assert.Equal(Guid.Empty, id));
        batch.Dispose();
        Assert.Throws<ObjectDisposedException>(() => batch.CopyIdsTo(ids));
    }

    [Fact]
    public void ReadBatch_CopiesTheIdsOfItsMessages()
    {
        var rows = Enumerable.Range(0, 3).Select(i => new OutboxStoredMessage(Guid.NewGuid(), 1, new byte[] { (byte)i }, 0,
            OutboxContentFormat.Raw, OutboxContentEncoding.None)).ToArray();
        using var messages = OutboxMessageBatch.CopyFrom(rows);
        // ! Only CopyIdsTo runs here, and it touches the batch alone. The wrapper is never saved or disposed.
        IOutboxBatchIds batch = new Persistence.Npgsql.NpgsqlOutboxReadBatch(null!, null!, messages, null, null!, null!, OutboxReadLane.Fresh);
        var ids = new Guid[3];

        batch.CopyIdsTo(ids);

        Assert.Equal(rows.Select(r => r.Id), ids);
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

    [Fact]
    public void Message_FromABatch_CarriesTheBatchsContentLease()
    {
        using var batch = new OutboxMessageBatch(capacity: 2, reusable: true);
        batch.Lease(2);
        Fill(batch, length: 16, value: 1);
        Fill(batch, length: 16, value: 2);

        Assert.NotNull(batch[0].ContentLease);
        Assert.Same(batch[0].ContentLease, batch[1].ContentLease);
        // Every hold of one batch is the same object, so taking one allocates nothing.
        using var first = batch[0].ContentLease!.Retain();
        using var second = batch[1].ContentLease!.Retain();
        Assert.Same(first, second);
        ((IPooledResettable)batch).TryReset();
    }

    [Fact]
    public void ReusedBatch_EndedWithAHoldOutstanding_KeepsTheHeldBytesWhileTheNextBatchIsWritten()
    {
        using var batch = new OutboxMessageBatch(capacity: 1, reusable: true);
        batch.Lease(1);
        Fill(batch, length: 4096, value: (byte)'A');
        var held = batch[0];
        var owner = held.ContentLease!.Retain();

        Assert.True(((IPooledResettable)batch).TryReset());
        batch.Lease(1);
        Fill(batch, length: 4096, value: (byte)'B');

        Assert.Equal(-1, held.Content.Span.IndexOfAnyExcept((byte)'A'));
        Assert.Equal(-1, batch[0].Content.Span.IndexOfAnyExcept((byte)'B'));
        var next = batch[0].ContentLease!.Retain();
        Assert.NotSame(owner, next);
        next.Dispose();
        Assert.False(((OutboxPayloadHold)owner).IsReleased);
        owner.Dispose();
        Assert.True(((OutboxPayloadHold)owner).IsReleased);
        ((IPooledResettable)batch).TryReset();
    }

    /// <summary>Without it the next batch starts from an empty slab and copies its payloads once more while it doubles back up.</summary>
    [Fact]
    public void ReusedBatch_EndedWithAHoldOutstanding_StartsTheNextSlabAtTheSizeItHandedOver()
    {
        using var batch = new OutboxMessageBatch(capacity: 8, reusable: true);
        batch.Lease(8);
        for (var i = 0; i < 8; i++) Fill(batch, length: 4096, value: (byte)'A');
        var handedOver = batch.PayloadCapacity;
        using var owner = batch[0].ContentLease!.Retain();

        Assert.True(((IPooledResettable)batch).TryReset());
        Assert.Equal(0, batch.PayloadCapacity);
        batch.Lease(8);
        Fill(batch, length: 16, value: (byte)'B');

        Assert.True(batch.PayloadCapacity >= handedOver, $"The next slab holds {batch.PayloadCapacity} bytes; the one handed over held {handedOver}.");
        ((IPooledResettable)batch).TryReset();
    }

    [Fact]
    public void ReusedBatch_EndedWithNoHold_ReusesItsSlabAndItsHold()
    {
        using var batch = new OutboxMessageBatch(capacity: 1, reusable: true);
        batch.Lease(1);
        Fill(batch, length: 4096, value: 1);
        Assert.True(MemoryMarshal.TryGetArray(batch[0].Content, out var firstArray));
        var firstOwner = batch[0].ContentLease!.Retain();
        firstOwner.Dispose();

        Assert.True(((IPooledResettable)batch).TryReset());
        batch.Lease(1);
        Fill(batch, length: 4096, value: 2);

        Assert.True(MemoryMarshal.TryGetArray(batch[0].Content, out var secondArray));
        Assert.Same(firstArray.Array, secondArray.Array);
        var secondOwner = batch[0].ContentLease!.Retain();
        Assert.Same(firstOwner, secondOwner);
        secondOwner.Dispose();
        ((IPooledResettable)batch).TryReset();
    }

    [Fact]
    public void SingleUseBatch_DisposedWithAHoldOutstanding_KeepsTheHeldBytes()
    {
        var content = new byte[4096];
        content.AsSpan().Fill((byte)'A');
        var batch = OutboxMessageBatch.CopyFrom([new OutboxStoredMessage(Guid.NewGuid(), 1, content, 0, OutboxContentFormat.Raw, OutboxContentEncoding.None)]);
        var held = batch[0];
        var owner = held.ContentLease!.Retain();

        batch.Dispose();
        // Rent what the pool would hand out next and scribble on it: the held bytes must not be among them.
        var other = ArrayPool<byte>.Shared.Rent(4096);
        other.AsSpan().Fill((byte)'B');

        Assert.Equal(-1, held.Content.Span.IndexOfAnyExcept((byte)'A'));
        Assert.False(((OutboxPayloadHold)owner).IsReleased);
        owner.Dispose();
        Assert.True(((OutboxPayloadHold)owner).IsReleased);
        ArrayPool<byte>.Shared.Return(other);
    }

    [Fact]
    public void Lease_OfABatchThatHasEnded_Throws()
    {
        var batch = OutboxMessageBatch.CopyFrom([new OutboxStoredMessage(Guid.NewGuid(), 1, new byte[8], 0, OutboxContentFormat.Raw, OutboxContentEncoding.None)]);
        var lease = batch[0].ContentLease!;
        batch.Dispose();

        // A hold taken now would be on memory the pool may already have handed to someone else.
        Assert.Throws<ObjectDisposedException>(() => lease.Retain());
    }

    [Fact]
    public void Retain_FirstFromManyThreadsAtOnce_GivesEveryCallerTheSameHold()
    {
        const int Threads = 8;
        using var start = new Barrier(Threads);
        for (var round = 0; round < 200; round++)
        {
            // A new batch each round: only its first holds race to create the hold.
            using var batch = new OutboxMessageBatch(capacity: 1, reusable: true);
            batch.Lease(1);
            Fill(batch, length: 64, value: 1);
            var lease = batch[0].ContentLease!;
            var owners = new IDisposable[Threads];
            var threads = Enumerable.Range(0, Threads).Select(i => new Thread(() =>
            {
                start.SignalAndWait();
                owners[i] = lease.Retain();
            })).ToArray();
            foreach (var thread in threads) thread.Start();
            foreach (var thread in threads) thread.Join();

            // A second hold object would count its own shares, and the batch would give the slab back under the first.
            Assert.All(owners, owner => Assert.Same(owners[0], owner));
            foreach (var owner in owners) owner.Dispose();
            Assert.True(((OutboxPayloadHold)owners[0]).IsIdle);
        }
    }

    [Fact]
    public async Task Hold_RetainedAndReleasedFromManyThreadsWhileTheBatchEnds_IsReleasedExactlyWhenTheLastOneLetsGo()
    {
        using var batch = new OutboxMessageBatch(capacity: 1, reusable: true);
        batch.Lease(1);
        Fill(batch, length: 64, value: 1);
        var lease = batch[0].ContentLease!;
        var owners = new IDisposable[1000];
        Parallel.For(0, owners.Length, i => owners[i] = lease.Retain());
        var hold = (OutboxPayloadHold)owners[0];

        var releasing = Task.Run(() => Parallel.ForEach(owners.Take(999), owner => owner.Dispose()));
        Assert.True(((IPooledResettable)batch).TryReset());
        await releasing;

        Assert.False(hold.IsReleased);
        owners[999].Dispose();
        Assert.True(hold.IsReleased);
    }

    [Fact]
    public void StrictLeasesOff_EveryHoldOfABatch_IsTheSameObject_AndTheLeaseIsTheBatch()
    {
        using var batch = new OutboxMessageBatch(capacity: 2, reusable: true);
        batch.Lease(2, strictContentLeases: false);
        Fill(batch, length: 16, value: 1);
        Fill(batch, length: 16, value: 2);

        // No lease object per batch and no owner per hold: the default path allocates nothing for a hold.
        Assert.Same(batch, batch[0].ContentLease);
        using var first = batch[0].ContentLease!.Retain();
        using var second = batch[1].ContentLease!.Retain();
        Assert.Same(first, second);
        ((IPooledResettable)batch).TryReset();
    }

    [Fact]
    public void StrictLeases_ASecondDisposeOfOneOwner_DoesNotReleaseTheSlabAnotherHoldStillReads()
    {
        using var batch = new OutboxMessageBatch(capacity: 1, reusable: true);
        batch.Lease(1, strictContentLeases: true);
        Fill(batch, length: 4096, value: (byte)'A');
        var held = batch[0];
        var first = held.ContentLease!.Retain();
        var second = held.ContentLease!.Retain();
        Assert.NotSame(first, second);
        // The slab now belongs to the two holds alone.
        Assert.True(((IPooledResettable)batch).TryReset());

        first.Dispose();
        first.Dispose();
        // Rent what the pool would hand out next and scribble on it: the bytes the second hold reads must not be among them.
        var other = ArrayPool<byte>.Shared.Rent(4096);
        other.AsSpan().Fill((byte)'B');

        Assert.Equal(-1, held.Content.Span.IndexOfAnyExcept((byte)'A'));
        ArrayPool<byte>.Shared.Return(other);
        second.Dispose();
    }

    [Fact]
    public void StrictLeases_ARetainAfterTheBatchObjectWasReused_Throws()
    {
        using var batch = new OutboxMessageBatch(capacity: 1, reusable: true);
        batch.Lease(1, strictContentLeases: true);
        Fill(batch, length: 64, value: 1);
        var lease = batch[0].ContentLease!;
        Assert.True(((IPooledResettable)batch).TryReset());
        batch.Lease(1, strictContentLeases: true);
        Fill(batch, length: 64, value: 2);

        // The batch object is live again, but for a later batch: a hold now would keep the wrong payload.
        Assert.Throws<ObjectDisposedException>(() => lease.Retain());
        // The later batch's own messages still take holds.
        Assert.NotSame(lease, batch[0].ContentLease);
        batch[0].ContentLease!.Retain().Dispose();
        ((IPooledResettable)batch).TryReset();
    }

    [Fact]
    public void StrictLeases_AHoldTakenInTime_KeepsThePayloadReadableAfterTheBatchEnded()
    {
        using var batch = new OutboxMessageBatch(capacity: 1, reusable: true);
        batch.Lease(1, strictContentLeases: true);
        Fill(batch, length: 4096, value: (byte)'A');
        var held = batch[0];
        var owner = held.ContentLease!.Retain();

        Assert.True(((IPooledResettable)batch).TryReset());
        batch.Lease(1, strictContentLeases: true);
        Fill(batch, length: 4096, value: (byte)'B');

        Assert.Equal(-1, held.Content.Span.IndexOfAnyExcept((byte)'A'));
        Assert.Equal(-1, batch[0].Content.Span.IndexOfAnyExcept((byte)'B'));
        owner.Dispose();
        ((IPooledResettable)batch).TryReset();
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
        // The batch object is 72 B on 64-bit (header, four references, five ints and a bool since the strict lease field);
        // the smallest second object is 24 B, so 88 B still catches one.
        Assert.True(perCopy <= 88, $"A warm CopyFrom of 10 messages allocated {perCopy:F1} bytes.");
    }
}
