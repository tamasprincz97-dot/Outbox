using CommunityToolkit.Diagnostics;
using System.Runtime.CompilerServices;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Princz.Outbox.Inbox.Repository.Npgsql;

/// <summary>
/// Direct Npgsql processing sessions. Each operation or session opens a connection from the data source and returns it to
/// Npgsql's pool on disposal.
/// </summary>
internal sealed class NpgsqlInboxRepository : IInboxRepository
{
    private readonly NpgsqlDataSource _dataSource;

    public NpgsqlInboxRepository(NpgsqlDataSource dataSource) => _dataSource = dataSource;

    public async Task<IInboxProcessingSession?> BeginProcessingAsync(Guid messageId, int consumerId, CancellationToken ct = default)
    {
        var connection = await _dataSource.OpenConnectionAsync(ct);
        NpgsqlTransaction? transaction = null;
        try
        {
            transaction = await connection.BeginTransactionAsync(ct);
            if (await NpgsqlInboxInsert.TryInsertAsync(connection, transaction, messageId, consumerId, ct))
                return new ProcessingSession(connection, transaction);

            await transaction.DisposeAsync();
            await connection.DisposeAsync();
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

    private sealed class ProcessingSession(NpgsqlConnection connection, NpgsqlTransaction transaction) : IInboxProcessingSession
    {
        private bool _disposed;
        private bool _committed;
        public DbContext? DbContext => null;
        public DbTransaction Transaction => transaction;

        public async Task CommitAsync(CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_committed)
                ThrowHelper.ThrowInvalidOperationException("The inbox session has already committed.");
            await transaction.CommitAsync(ct);
            _committed = true;
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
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
