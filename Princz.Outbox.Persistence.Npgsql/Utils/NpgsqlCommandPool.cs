using Microsoft.Extensions.ObjectPool;

namespace Princz.Outbox.Persistence.Npgsql;

/// <summary>
/// Pools command objects apart from connections: a rented command is bound to whatever connection the caller opened, and
/// <see cref="NpgsqlPreparation"/> prepares it there. Connections stay in the Npgsql pool, so nothing is pinned.
/// </summary>
internal static class NpgsqlCommandPool
{
    /// <summary>
    /// Every object out at once comes back to be kept, up to <see cref="MaximumRetained"/>: an object in use holds a connection,
    /// so the data source's pool bounds how many are out, and keeping that many means no unit of work, delivery or batch
    /// builds a fresh object (1-3 KB, and a new command prepares again) when concurrency rises above the core count. An
    /// object is kept only after it was needed, and each one bounds its own buffers.
    /// </summary>
    /// <remarks>ponytail: Npgsql's default Maximum Pool Size; a data source with a larger pool can still overflow under that
    /// much concurrency. Let <see cref="Create{T}"/> take the data source's size if that shows up.</remarks>
    internal static readonly int MaximumRetained = Math.Max(Environment.ProcessorCount * 2, 100);

    /// <summary>Rejected and still-retained objects are disposed by the pool (the provider picks the disposable pool).</summary>
    internal static ObjectPool<T> Create<T>(Func<T> create, int? maximumRetained = null) where T : class, IPooledResettable =>
        new DefaultObjectPoolProvider { MaximumRetained = maximumRetained ?? MaximumRetained }.Create(new Policy<T>(create));

    private sealed class Policy<T>(Func<T> create) : PooledObjectPolicy<T> where T : class, IPooledResettable
    {
        public override T Create() => create();
        public override bool Return(T item) => item.TryReset();
    }
}
