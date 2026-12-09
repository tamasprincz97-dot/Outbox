using System.Collections.Frozen;
using CommunityToolkit.Diagnostics;
using System.Runtime.CompilerServices;
using System.Data.Common;
using Npgsql;

namespace Princz.Outbox.Persistence.Npgsql;

/// <summary>
/// Direct Npgsql processing sessions. Each operation or session opens a connection from the data source and returns it to
/// Npgsql's pool on disposal. A duplicate returns as soon as the insert reports the conflict; its rollback and the return
/// of its connection finish in the background, so the connection stays busy for as long as before.
/// </summary>
internal sealed class NpgsqlInboxRepository(NpgsqlDataSource dataSource, int? lockWaitMilliseconds = null) : IInboxRepository
{
    private readonly NpgsqlDataSource _dataSource = dataSource;

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(OutboxAsyncLowering.PooledRuntimeAsync)]
    public async ValueTask<IInboxProcessingSession?> BeginProcessingAsync(Guid messageId, int consumerId, CancellationToken ct = default)
    {
        var connection = await _dataSource.OpenConnectionAsync(ct);
        NpgsqlTransaction? transaction = null;
        try
        {
            transaction = await connection.BeginTransactionAsync(ct);
            if (await NpgsqlInboxInsert.TryInsertAsync(connection, transaction, messageId, consumerId, lockWaitMilliseconds, ct))
                return new ProcessingSession(connection, transaction);

            // A duplicate wrote nothing, so the caller does not wait for the rollback. The connection goes back to its pool
            // when the rollback has finished.
            _ = EndDuplicateAsync(connection, transaction);
            return null;
        }
        catch
        {
            try
            {
                if (transaction is not null)
                    await transaction.DisposeAsync();
            }
            finally
            {
                await connection.DisposeAsync();
            }
            throw;
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(OutboxAsyncLowering.PooledRuntimeAsync)]
    public async ValueTask<IInboxBatchProcessingSession?> BeginBatchProcessingAsync(Guid[] messageIds, int consumerId,
        CancellationToken ct = default)
    {
        var connection = await _dataSource.OpenConnectionAsync(ct);
        NpgsqlTransaction? transaction = null;
        try
        {
            transaction = await connection.BeginTransactionAsync(ct);
            var claimed = await NpgsqlInboxInsertMany.InsertAsync(connection, transaction, messageIds, consumerId, lockWaitMilliseconds, ct);
            if (claimed.Count > 0)
                return new ProcessingSession(connection, transaction, claimed);

            // Every delivery of the group is a duplicate: as for one duplicate, the rollback finishes in the background.
            _ = EndDuplicateAsync(connection, transaction);
            return null;
        }
        catch
        {
            try
            {
                if (transaction is not null)
                    await transaction.DisposeAsync();
            }
            finally
            {
                await connection.DisposeAsync();
            }
            throw;
        }
    }

    /// <summary>The data source does not retry, so the attempt runs once.</summary>
    public ValueTask ExecuteProcessingAsync<TState>(Func<TState, CancellationToken, ValueTask> attempt, TState state,
        CancellationToken ct = default) => attempt(state, ct);

    /// <summary>
    /// Ends a duplicate's empty transaction after the caller has its answer. Nothing awaits this, so it never throws. A
    /// rollback that fails leaves a broken connection, which Npgsql closes instead of pooling when it is disposed.
    /// </summary>
    internal static async Task EndDuplicateAsync(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        try
        {
            try { await transaction.DisposeAsync(); }
            finally { await connection.DisposeAsync(); }
        }
        catch (Exception)
        {
            // ponytail: not logged, since the repository has no logger; the next use of the database reports the same fault.
        }
    }

    private sealed class ProcessingSession(NpgsqlConnection connection, NpgsqlTransaction transaction,
        IReadOnlySet<Guid>? newMessageIds = null) : IInboxBatchProcessingSession
    {
        private bool _disposed;
        private bool _committed;
        public DbTransaction Transaction => transaction;
        public IReadOnlySet<Guid> NewMessageIds => newMessageIds ?? FrozenSet<Guid>.Empty;

        // Not async, so a commit costs no state machine of its own. A failed commit is not retried: a second call reports it.
        public ValueTask CommitAsync(CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_committed)
                ThrowHelper.ThrowInvalidOperationException("The inbox session's commit has already been started.");
            _committed = true;
            return new ValueTask(transaction.CommitAsync(ct));
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
        [RuntimeAsyncMethodGeneration(OutboxAsyncLowering.PooledRuntimeAsync)]
        public async ValueTask DisposeAsync()
        {
            if (_disposed)
                return;
            _disposed = true;
            try
            {
                await transaction.DisposeAsync();
            }
            finally
            {
                await connection.DisposeAsync();
            }
        }
    }
}
