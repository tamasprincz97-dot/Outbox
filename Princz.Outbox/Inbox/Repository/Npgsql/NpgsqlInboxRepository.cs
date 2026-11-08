using CommunityToolkit.Diagnostics;
using System.Runtime.CompilerServices;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace Princz.Outbox.Inbox.Repository.Npgsql;

/// <summary>
/// Direct Npgsql processing sessions. Each operation or session opens a connection from the data source and returns it to
/// Npgsql's pool on disposal.
/// </summary>
internal sealed class NpgsqlInboxRepository : IInboxRepository, IDisposable
{
    private readonly NpgsqlDataSource _dataSource;
    private bool _disposed;

    private const string InsertSql = """
        INSERT INTO outbox.inbox_messages (message_id, consumer_type, processed_on_utc)
        VALUES ($1, $2, $3)
        ON CONFLICT (message_id, consumer_type) DO NOTHING
        """;

    public NpgsqlInboxRepository(NpgsqlDataSource dataSource) => _dataSource = dataSource;

    public async Task<IInboxProcessingSession?> BeginProcessingAsync(string messageId, string consumerType, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var connection = await _dataSource.OpenConnectionAsync(ct);
        NpgsqlTransaction? transaction = null;
        try
        {
            transaction = await connection.BeginTransactionAsync(ct);
            await using var command = CreateInsert(connection, transaction, messageId, consumerType);
            if (await command.ExecuteNonQueryAsync(ct) > 0)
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

    public async Task<bool> TryAddAsync(string messageId, string consumerType, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await using var connection = await _dataSource.OpenConnectionAsync(ct);
        await using var command = CreateInsert(connection, null, messageId, consumerType);
        return await command.ExecuteNonQueryAsync(ct) > 0;
    }

    public async Task RemoveAsync(string messageId, string consumerType, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await using var connection = await _dataSource.OpenConnectionAsync(ct);
        await using var command = new NpgsqlCommand("DELETE FROM outbox.inbox_messages WHERE message_id = $1 AND consumer_type = $2", connection);
        command.Parameters.Add(new NpgsqlParameter<string> { NpgsqlDbType = NpgsqlDbType.Text, TypedValue = messageId });
        command.Parameters.Add(new NpgsqlParameter<string> { NpgsqlDbType = NpgsqlDbType.Text, TypedValue = consumerType });
        await command.ExecuteNonQueryAsync(ct);
    }

    private static NpgsqlCommand CreateInsert(NpgsqlConnection connection, NpgsqlTransaction? transaction, string messageId, string consumerType)
    {
        var command = new NpgsqlCommand(InsertSql, connection, transaction);
        command.Parameters.Add(new NpgsqlParameter<string> { NpgsqlDbType = NpgsqlDbType.Text, TypedValue = messageId });
        command.Parameters.Add(new NpgsqlParameter<string> { NpgsqlDbType = NpgsqlDbType.Text, TypedValue = consumerType });
        command.Parameters.Add(new NpgsqlParameter<DateTime> { NpgsqlDbType = NpgsqlDbType.TimestampTz, TypedValue = DateTime.UtcNow });
        return command;
    }

    public void Dispose() => _disposed = true;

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
