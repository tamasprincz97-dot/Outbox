using System.Runtime.CompilerServices;
using Microsoft.Extensions.ObjectPool;
using Npgsql;
using NpgsqlTypes;

namespace Princz.Outbox.Persistence.Npgsql;

/// <summary>
/// The dedup-marker insert both repositories run: one pooled, prepared command with typed parameters, bound to the
/// caller's connection and transaction like the dispatch path's commands. processed_on_utc is the column default.
/// </summary>
internal sealed class NpgsqlInboxInsert : IPooledResettable
{
    private const string Sql = """
        INSERT INTO outbox.inbox_messages (message_id, consumer_id)
        VALUES ($1, $2)
        ON CONFLICT (message_id, consumer_id) DO NOTHING
        """;

    // Commands hold no connection while pooled, so one process-wide pool serves every data source.
    private static readonly ObjectPool<NpgsqlInboxInsert> Pool = NpgsqlCommandPool.Create(static () => new NpgsqlInboxInsert());

    private readonly NpgsqlCommand _command = new(Sql);
    private readonly NpgsqlParameter<Guid> _messageId = new() { NpgsqlDbType = NpgsqlDbType.Uuid };
    private readonly NpgsqlParameter<int> _consumerId = new() { NpgsqlDbType = NpgsqlDbType.Integer };

    private NpgsqlInboxInsert()
    {
        _command.Parameters.Add(_messageId);
        _command.Parameters.Add(_consumerId);
    }

    /// <summary>True when the marker was inserted; false when a committed marker already exists. Await it once.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    internal static async ValueTask<bool> TryInsertAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid messageId, int consumerId, CancellationToken ct)
    {
        var insert = Pool.Get();
        try
        {
            insert._messageId.TypedValue = messageId;
            insert._consumerId.TypedValue = consumerId;
            var command = insert._command.Bind(connection, transaction);
            await command.EnsurePreparedAsync(ct);
            // ExecuteNonQuery wraps this reader in one more Task. The count is complete once the reader is disposed.
            var reader = await command.ExecuteReaderAsync(ct);
            await reader.DisposeAsync();
            return reader.RecordsAffected > 0;
        }
        // Runs only after the round trip finished, so no value is cleared while Npgsql still writes it.
        finally { Pool.Return(insert); }
    }

    public bool TryReset()
    {
        _command.Unbind();
        return true;
    }

    public void Dispose() => _command.Dispose();
}
