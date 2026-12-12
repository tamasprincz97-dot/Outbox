using Princz.Outbox.Threading;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// <see cref="LinkedPool{T}"/>: the bounded, intrusive pool adapted from ProtoPromise's <c>ValueLinkedStackSafe</c>. Rent and
/// return are LIFO, a full pool drops, a second return of a pooled item throws, and under contention no item is handed to
/// two renters at once.
/// </summary>
public sealed class LinkedPoolTests
{
    private sealed class Item : LinkedPoolNode<Item>
    {
        // 1 while a renter holds the item: a second concurrent holder would see 1 already.
        public int Held;
    }

    [Fact]
    public void TryRent_FromAnEmptyPool_ReturnsNull()
    {
        var pool = new LinkedPool<Item>(capacity: 4);
        Assert.Null(pool.TryRent());
        Assert.Equal(0, pool.Count);
    }

    [Fact]
    public void Return_ThenRent_HandsBackTheSameItems_LastInFirstOut()
    {
        var pool = new LinkedPool<Item>(capacity: 4);
        Item first = new(), second = new();
        Assert.True(pool.Return(first));
        Assert.True(pool.Return(second));
        Assert.Equal(2, pool.Count);

        Assert.Same(second, pool.TryRent());
        Assert.Same(first, pool.TryRent());
        Assert.Null(pool.TryRent());
        Assert.Equal(0, pool.Count);
    }

    [Fact]
    public void Return_ToAFullPool_DropsTheItem()
    {
        var pool = new LinkedPool<Item>(capacity: 2);
        Assert.True(pool.Return(new Item()));
        Assert.True(pool.Return(new Item()));
        var dropped = new Item();
        Assert.False(pool.Return(dropped));
        Assert.Equal(2, pool.Count);
        Assert.NotSame(dropped, pool.TryRent());
        Assert.NotSame(dropped, pool.TryRent());
    }

    [Fact]
    public void Return_OfAnItemAlreadyInThePool_Throws_AndLeavesThePoolIntact()
    {
        var pool = new LinkedPool<Item>(capacity: 4);
        var item = new Item();
        Assert.True(pool.Return(item));
        Assert.Throws<InvalidOperationException>(() => pool.Return(item));
        Assert.Equal(1, pool.Count);
        Assert.Same(item, pool.TryRent());
        Assert.Null(pool.TryRent());
    }

    [Fact]
    public void AnItemRentedAgain_CanBeReturnedAgain()
    {
        var pool = new LinkedPool<Item>(capacity: 4);
        var item = new Item();
        for (var i = 0; i < 3; i++)
        {
            Assert.True(pool.Return(item));
            Assert.Same(item, pool.TryRent());
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Capacity_MustBePositive(int capacity) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new LinkedPool<Item>(capacity));

    /// <summary>Threads rent (allocating on a miss) and return in a loop; an item held twice at once fails the test.</summary>
    [Fact]
    public async Task ConcurrentRentAndReturn_NeverHandsAnItemToTwoHolders()
    {
        const int capacity = 8;
        var pool = new LinkedPool<Item>(capacity);
        var threads = Math.Max(4, Environment.ProcessorCount);
        var failures = 0;
        using var start = new Barrier(threads);

        var workers = Enumerable.Range(0, threads).Select(_ => Task.Factory.StartNew(() =>
        {
            start.SignalAndWait();
            for (var i = 0; i < 50_000; i++)
            {
                var item = pool.TryRent() ?? new Item();
                if (Interlocked.Exchange(ref item.Held, 1) != 0) Interlocked.Increment(ref failures);
                Thread.SpinWait(i & 7);
                Volatile.Write(ref item.Held, 0);
                pool.Return(item);
            }
        }, TaskCreationOptions.LongRunning)).ToArray();

        await Task.WhenAll(workers).WaitAsync(TimeSpan.FromMinutes(2));
        Assert.Equal(0, failures);
        Assert.InRange(pool.Count, 1, capacity);

        // Every pooled item is distinct and idle.
        var drained = new HashSet<Item>(ReferenceEqualityComparer.Instance);
        while (pool.TryRent() is { } left)
        {
            Assert.True(drained.Add(left));
            Assert.Equal(0, left.Held);
        }
        Assert.InRange(drained.Count, 1, capacity);
    }
}
