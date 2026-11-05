using CommunityToolkit.Diagnostics;
using System.Runtime.CompilerServices;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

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
            await using var command = CreateInsert(connection, transaction, messageId, consumerType);
            if (await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0)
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
            await using var command = CreateInsert(connection, _transaction, messageId, consumerType);
            return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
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
            await using var command = new NpgsqlCommand("DELETE FROM outbox.inbox_messages WHERE message_id = $1 AND consumer_type = $2", connection, _transaction);
            command.Parameters.Add(new NpgsqlParameter<string> { NpgsqlDbType = NpgsqlDbType.Text, TypedValue = messageId });
            command.Parameters.Add(new NpgsqlParameter<string> { NpgsqlDbType = NpgsqlDbType.Text, TypedValue = consumerType });
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            if (_dataSource is not null)
                await connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    private ValueTask<NpgsqlConnection> OpenConnectionAsync(CancellationToken ct)
        => _dataSource is not null ? _dataSource.OpenConnectionAsync(ct) : ValueTask.FromResult(_connection!);

    private static NpgsqlCommand CreateInsert(NpgsqlConnection connection, NpgsqlTransaction? transaction, string messageId, string consumerType)
    {
        var command = new NpgsqlCommand(InsertSql, connection, transaction);
        command.Parameters.Add(new NpgsqlParameter<string> { NpgsqlDbType = NpgsqlDbType.Text, TypedValue = messageId });
        command.Parameters.Add(new NpgsqlParameter<string> { NpgsqlDbType = NpgsqlDbType.Text, TypedValue = consumerType });
        command.Parameters.Add(new NpgsqlParameter<DateTime> { NpgsqlDbType = NpgsqlDbType.TimestampTz, TypedValue = DateTime.UtcNow });
        return command;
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
