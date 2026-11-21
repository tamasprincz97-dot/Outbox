using CommunityToolkit.Diagnostics;
using System.Runtime.CompilerServices;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using Princz.Outbox.Outbox.Storage;

namespace Princz.Outbox.Inbox.Repository.Npgsql;

/// <summary>
/// Direct Npgsql processing sessions. A data-source-backed registration opens a connection
/// per operation/session and returns it to Npgsql's pool on disposal. Compatibility callers
/// supplying a connection/transaction retain ownership of those resources.
/// </summary>
internal sealed class NpgsqlInboxRepository : IInboxRepository, IDisposable
{
    private readonly NpgsqlDataSource? _dataSource;
    private readonly NpgsqlConnection? _connection;
    private readonly NpgsqlTransaction? _transaction;
    private bool _disposed;

    private const string InsertSql = """
        INSERT INTO outbox.inbox_messages (message_id, consumer_type, processed_on_utc)
        VALUES ($1, $2, $3)
        ON CONFLICT (message_id, consumer_type) DO NOTHING
        """;
    // The DI registration is scoped. Share detached, unprepared commands across those scopes.
    private static readonly NpgsqlCommandPool Inserts = new(static () => NpgsqlOutboxStore.Command(InsertSql,
        new NpgsqlParameter<string> { NpgsqlDbType = NpgsqlDbType.Text },
        new NpgsqlParameter<string> { NpgsqlDbType = NpgsqlDbType.Text },
        new NpgsqlParameter<DateTime> { NpgsqlDbType = NpgsqlDbType.TimestampTz }));
    private static readonly NpgsqlCommandPool Deletes = new(static () => NpgsqlOutboxStore.Command(
        "DELETE FROM outbox.inbox_messages WHERE message_id = $1 AND consumer_type = $2",
        new NpgsqlParameter<string> { NpgsqlDbType = NpgsqlDbType.Text },
        new NpgsqlParameter<string> { NpgsqlDbType = NpgsqlDbType.Text }));

    public NpgsqlInboxRepository(NpgsqlDataSource dataSource) => _dataSource = dataSource;

    public NpgsqlInboxRepository(NpgsqlConnection connection, NpgsqlTransaction? transaction)
    {
        _connection = connection;
        _transaction = transaction;
    }

    public async Task<IInboxProcessingSession?> BeginProcessingAsync(string messageId, string consumerType, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_transaction is not null)
            ThrowHelper.ThrowInvalidOperationException("An inbox processing session must own its transaction. Use a data source or a connection without an existing transaction.");

        var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        NpgsqlTransaction? transaction = null;
        try
        {
            transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            if (await InsertAsync(connection, transaction, messageId, consumerType, ct).ConfigureAwait(false))
                return new ProcessingSession(connection, transaction, _dataSource is not null);

            await transaction.DisposeAsync().ConfigureAwait(false);
            if (_dataSource is not null)
                await connection.DisposeAsync().ConfigureAwait(false);
            return null;
        }
        catch
        {
            try
            {
                if (transaction is not null)
                    await transaction.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                if (_dataSource is not null)
                    await connection.DisposeAsync().ConfigureAwait(false);
            }
            throw;
        }
    }

    public async Task<bool> TryAddAsync(string messageId, string consumerType, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        try
        {
            return await InsertAsync(connection, _transaction, messageId, consumerType, ct).ConfigureAwait(false);
        }
        finally
        {
            if (_dataSource is not null)
                await connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async Task RemoveAsync(string messageId, string consumerType, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        try
        {
            var command = Deletes.Rent(connection);
            try
            {
                Bind(command, _transaction, messageId, consumerType);
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            finally { Deletes.Return(command); }
        }
        finally
        {
            if (_dataSource is not null)
                await connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    private ValueTask<NpgsqlConnection> OpenConnectionAsync(CancellationToken ct)
        => _dataSource is not null ? _dataSource.OpenConnectionAsync(ct) : ValueTask.FromResult(_connection!);

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<bool> InsertAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        string messageId, string consumerType, CancellationToken ct)
    {
        var command = Inserts.Rent(connection);
        try
        {
            Bind(command, transaction, messageId, consumerType);
            ((NpgsqlParameter<DateTime>)command.Parameters[2]).TypedValue = DateTime.UtcNow;
            return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
        }
        finally { Inserts.Return(command); }
    }

    private static void Bind(NpgsqlCommand command, NpgsqlTransaction? transaction, string messageId, string consumerType)
    {
        command.Transaction = transaction;
        ((NpgsqlParameter<string>)command.Parameters[0]).TypedValue = messageId;
        ((NpgsqlParameter<string>)command.Parameters[1]).TypedValue = consumerType;
    }

    public void Dispose() => _disposed = true;

    private sealed class ProcessingSession(NpgsqlConnection connection, NpgsqlTransaction transaction, bool ownsConnection) : IInboxProcessingSession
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
            await transaction.CommitAsync(ct).ConfigureAwait(false);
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
                await transaction.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                if (ownsConnection)
                    await connection.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
