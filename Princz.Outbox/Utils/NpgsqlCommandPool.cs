using Microsoft.Extensions.ObjectPool;

namespace Princz.Outbox.Utils;

/// <summary>A pooled object, such as a command or a message batch. The pool disposes one it drops or still retains when disposed.</summary>
internal interface IPooledResettable : IDisposable
{
    /// <summary>Readies it for the next renter, for example by unbinding a connection and clearing values. False when it grew too large to keep.</summary>
    bool TryReset();
}

/// <summary>
/// Pools command objects apart from connections: a rented command is bound to whatever connection the caller opened, and
/// <see cref="NpgsqlPreparation"/> prepares it there. Connections stay in the Npgsql pool, so nothing is pinned.
/// </summary>
internal static class NpgsqlCommandPool
{
    /// <summary>Rejected and still-retained objects are disposed by the pool (the provider picks the disposable pool).</summary>
    internal static ObjectPool<T> Create<T>(Func<T> create) where T : class, IPooledResettable =>
        new DefaultObjectPoolProvider { MaximumRetained = Environment.ProcessorCount * 2 }.Create(new Policy<T>(create));

    private sealed class Policy<T>(Func<T> create) : PooledObjectPolicy<T> where T : class, IPooledResettable
    {
        public override T Create() => create();
        public override bool Return(T item) => item.TryReset();
    }
}
