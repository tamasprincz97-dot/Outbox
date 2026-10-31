using Npgsql;
using NpgsqlTypes;
using System.Collections.Concurrent;

namespace Princz.Outbox.Inbox.Repository.Npgsql
{
    /// <summary>
    /// Direct-Npgsql inbox dedup repository. NOT registered in DI by the default
    /// <c>AddInboxServices</c> extensions — the EF Core repository is the wired path.
    /// <para>
    /// CONTRACT: the supplied <see cref="NpgsqlTransaction"/> (if any) MUST be committed
    /// before the consumer handler runs, so the dedup row is durable independently of the
    /// handler. Enlisting this in the ambient consumer transaction would defer the commit and
    /// break the "dedup committed before handler" guarantee. The caller owns the connection /
    /// transaction lifetime; this type does not dispose them.
    /// </para>
    /// </summary>
    internal sealed class NpgsqlInboxRepository : IInboxRepository, IDisposable
    {
        private readonly NpgsqlConnection _connection;
        private readonly NpgsqlTransaction? _transaction;

        private static readonly int MaxRetained = Math.Max(2, Environment.ProcessorCount);

        private readonly ConcurrentQueue<NpgsqlCommand> _insertPool = new();
        private readonly ConcurrentQueue<NpgsqlCommand> _deletePool = new();

        private const string InsertSql = """
            INSERT INTO outbox.inbox_messages (message_id, consumer_type, processed_on_utc)
            VALUES ($1, $2, $3)
            ON CONFLICT (message_id, consumer_type) DO NOTHING
            """;

        private const string DeleteSql = """
            DELETE FROM outbox.inbox_messages
            WHERE message_id = $1 AND consumer_type = $2
            """;

        public NpgsqlInboxRepository(NpgsqlConnection connection, NpgsqlTransaction? transaction)
        {
            _connection = connection;
            _transaction = transaction;
        }

        public async Task<bool> TryAddAsync(string messageId, string consumerType, CancellationToken ct = default)
        {
            var cmd = RentOrCreateInsertCommand();
            try
            {
                ((NpgsqlParameter<string>)cmd.Parameters[0]).TypedValue = messageId;
                ((NpgsqlParameter<string>)cmd.Parameters[1]).TypedValue = consumerType;
                ((NpgsqlParameter<DateTime>)cmd.Parameters[2]).TypedValue = DateTime.UtcNow;
                var rows = await cmd.ExecuteNonQueryAsync(ct);
                return rows > 0;
            }
            finally
            {
                ReturnCommand(_insertPool, cmd);
            }
        }

        public async Task RemoveAsync(string messageId, string consumerType, CancellationToken ct = default)
        {
            var cmd = RentOrCreateDeleteCommand();
            try
            {
                ((NpgsqlParameter<string>)cmd.Parameters[0]).TypedValue = messageId;
                ((NpgsqlParameter<string>)cmd.Parameters[1]).TypedValue = consumerType;
                await cmd.ExecuteNonQueryAsync(ct);
            }
            finally
            {
                ReturnCommand(_deletePool, cmd);
            }
        }

        public void Dispose()
        {
            DrainPool(_insertPool);
            DrainPool(_deletePool);
        }

        private NpgsqlCommand RentOrCreateInsertCommand()
        {
            if (_insertPool.TryDequeue(out var cmd))
                return cmd;

            cmd = new NpgsqlCommand(InsertSql, _connection, _transaction);
            cmd.Parameters.Add(new NpgsqlParameter<string> { NpgsqlDbType = NpgsqlDbType.Text });
            cmd.Parameters.Add(new NpgsqlParameter<string> { NpgsqlDbType = NpgsqlDbType.Text });
            cmd.Parameters.Add(new NpgsqlParameter<DateTime> { NpgsqlDbType = NpgsqlDbType.TimestampTz });
            cmd.Prepare();
            return cmd;
        }

        private NpgsqlCommand RentOrCreateDeleteCommand()
        {
            if (_deletePool.TryDequeue(out var cmd))
                return cmd;

            cmd = new NpgsqlCommand(DeleteSql, _connection, _transaction);
            cmd.Parameters.Add(new NpgsqlParameter<string> { NpgsqlDbType = NpgsqlDbType.Text });
            cmd.Parameters.Add(new NpgsqlParameter<string> { NpgsqlDbType = NpgsqlDbType.Text });
            cmd.Prepare();
            return cmd;
        }

        private void ReturnCommand(ConcurrentQueue<NpgsqlCommand> pool, NpgsqlCommand command)
        {
            if (pool.Count < MaxRetained)
                pool.Enqueue(command);
            else
                command.Dispose();
        }

        private static void DrainPool(ConcurrentQueue<NpgsqlCommand> pool)
        {
            while (pool.TryDequeue(out var cmd))
                cmd.Dispose();
        }
    }
}
