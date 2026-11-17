using Princz.Outbox.Persistence.Npgsql;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>The command pools keep what concurrency took out, so a burst above the core count builds nothing twice.</summary>
public sealed class NpgsqlCommandPoolTests
{
    private sealed class Pooled : IPooledResettable
    {
        public bool Disposed { get; private set; }
        public bool TryReset() => true;
        public void Dispose() => Disposed = true;
    }

    [Fact]
    public void Pool_KeepsEveryObjectAConcurrentBurstTookOut_AboveTheCoreCount()
    {
        var created = new List<Pooled>();
        var pool = NpgsqlCommandPool.Create(() =>
        {
            var item = new Pooled();
            created.Add(item);
            return item;
        });
        // More than the two per core the pools kept before, and within Npgsql's default pool of 100 connections.
        var burst = Math.Min(Environment.ProcessorCount * 2 + 16, NpgsqlCommandPool.MaximumRetained);
        var rented = Enumerable.Range(0, burst).Select(_ => pool.Get()).ToList();
        foreach (var item in rented) pool.Return(item);
        Assert.DoesNotContain(created, item => item.Disposed);

        var again = Enumerable.Range(0, burst).Select(_ => pool.Get()).ToList();

        Assert.Equal(burst, created.Count);
        Assert.Equal(rented.ToHashSet(), again.ToHashSet());
    }
}
