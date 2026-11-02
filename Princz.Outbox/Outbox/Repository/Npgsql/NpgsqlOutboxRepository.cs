using Princz.Outbox.Outbox.Storage;
using Princz.Outbox.Outbox.OutboxMessage;
using Npgsql;
using NpgsqlTypes;
using System.Collections.Concurrent;
using System.Data;

namespace Princz.Outbox.Outbox.Repository.Npgsql
{
    /// <summary>
    /// Direct-Npgsql outbox lease repository. NOT registered in DI by the default
    /// <c>AddOutboxServices</c> extension — the EF Core repository is the wired path.
    /// <para>
    /// CONTRACT: the supplied <see cref="NpgsqlTransaction"/> (if any) MUST be committed after
    /// <see cref="AcquireLeaseAsync"/> and before publishing, so no row locks are held across
    /// broker I/O. Leaving the lease in an open ambient transaction during publish would
    /// re-introduce the "locks held across broker I/O" anti-pattern this design avoids. The
    /// caller owns the connection / transaction lifetime; this type does not dispose them.
    /// </para>
    /// </summary>
    internal sealed class NpgsqlOutboxRepository : IOutboxRepository, IDisposable
    {
        private readonly NpgsqlConnection _connection;
        private readonly NpgsqlTransaction? _transaction;

        private static readonly int MaxRetained = Math.Max(2, Environment.ProcessorCount);

        private readonly ConcurrentQueue<NpgsqlCommand> _acquireLeasePool = new();
        private readonly ConcurrentQueue<NpgsqlCommand> _getLeasedPool = new();
        private readonly ConcurrentQueue<NpgsqlCommand> _markProcessedPool = new();
        private readonly ConcurrentQueue<NpgsqlCommand> _scheduleRetryPool = new();

        private const string AcquireLeaseSql = """
            UPDATE outbox.outbox_messages
            SET leased_until = $1, locked_by = $2
            WHERE id IN (
                SELECT id FROM outbox.outbox_messages
                WHERE processed_on_utc IS NULL
                  AND failed_permanently_on_utc IS NULL
                  AND (leased_until IS NULL OR leased_until < NOW())
                  AND (next_retry_at IS NULL OR next_retry_at <= NOW())
                ORDER BY occurred_on_utc
                LIMIT $3
                FOR UPDATE SKIP LOCKED
            )
            RETURNING id
            """;

        private const string GetLeasedMessagesSql = """
            SELECT id, type_id, content, retry_count
            FROM outbox.outbox_messages
            WHERE locked_by = $1
              AND id = ANY($2)
              AND processed_on_utc IS NULL
            ORDER BY occurred_on_utc
            """;

        private const string MarkProcessedSql = """
            UPDATE outbox.outbox_messages
            SET processed_on_utc = $1,
                locked_by = NULL,
                leased_until = NULL
            WHERE id = ANY($2)
              AND locked_by = $3
            """;

        private const string ScheduleRetrySql = """
            UPDATE outbox.outbox_messages
            SET retry_count = $1,
                error = $2,
                next_retry_at = $3,
                failed_permanently_on_utc = $4,
                locked_by = NULL,
                leased_until = NULL
            WHERE id = $5
              AND locked_by = $6
            """;

        public NpgsqlOutboxRepository(NpgsqlConnection connection, NpgsqlTransaction? transaction)
        {
            _connection = connection;
            _transaction = transaction;
        }

        public async Task<IReadOnlyList<Guid>> AcquireLeaseAsync(int batchSize, string instanceId, TimeSpan leaseDuration, CancellationToken ct = default)
        {
            var leasedUntil = DateTimeOffset.UtcNow.Add(leaseDuration);
            var cmd = RentOrCreateAcquireLeaseCommand();
            try
            {
                ((NpgsqlParameter<DateTimeOffset>)cmd.Parameters[0]).TypedValue = leasedUntil;
                ((NpgsqlParameter<string>)cmd.Parameters[1]).TypedValue = instanceId;
                ((NpgsqlParameter<int>)cmd.Parameters[2]).TypedValue = batchSize;

                var results = new List<Guid>(batchSize);
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                    results.Add(reader.GetGuid(0));
                return results;
            }
            finally
            {
                ReturnCommand(_acquireLeasePool, cmd);
            }
        }

        public async Task<IReadOnlyList<OutboxLeaseDto>> GetLeasedMessagesAsync(IReadOnlyList<Guid> ids, string instanceId, CancellationToken ct = default)
        {
            if (ids.Count == 0)
                return [];

            var idsArray = ids as Guid[] ?? [.. ids];
            var cmd = RentOrCreateGetLeasedCommand();
            try
            {
                ((NpgsqlParameter<string>)cmd.Parameters[0]).TypedValue = instanceId;
#pragma warning disable S3265 // NpgsqlDbType uses bitwise combination by design for array types
                ((NpgsqlParameter<Guid[]>)cmd.Parameters[1]).TypedValue = idsArray;
#pragma warning restore S3265

                var results = new List<OutboxLeaseDto>();
                await using var reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct);
                while (await reader.ReadAsync(ct))
                {
                    var id = reader.GetGuid(0);
                    var typeId = reader.GetInt32(1);
                    var contentLength = (int)reader.GetBytes(2, 0, null, 0, 0);
                    var content = new byte[contentLength];
                    reader.GetBytes(2, 0, content, 0, contentLength);
                    var retryCount = reader.GetInt32(3);
                    results.Add(new OutboxLeaseDto(id, typeId, content, retryCount));
                }
                return results;
            }
            finally
            {
                ReturnCommand(_getLeasedPool, cmd);
            }
        }

        public async Task MarkProcessedAsync(IReadOnlyList<Guid> ids, string instanceId, CancellationToken ct = default)
        {
            if (ids.Count == 0) return;
            var processedOn = DateTime.UtcNow;
            var idsArray = ids as Guid[] ?? [.. ids];
            var cmd = RentOrCreateMarkProcessedCommand();
            try
            {
                ((NpgsqlParameter<DateTime>)cmd.Parameters[0]).TypedValue = processedOn;
#pragma warning disable S3265 // NpgsqlDbType uses bitwise combination by design for array types
                ((NpgsqlParameter<Guid[]>)cmd.Parameters[1]).TypedValue = idsArray;
#pragma warning restore S3265
                ((NpgsqlParameter<string>)cmd.Parameters[2]).TypedValue = instanceId;
                await cmd.ExecuteNonQueryAsync(ct);
            }
            finally
            {
                ReturnCommand(_markProcessedPool, cmd);
            }
        }

        public async Task ScheduleRetryAsync(Guid id, string instanceId, int currentRetryCount, string error,
            TimeSpan[] retryIntervals, int maxRetries, CancellationToken ct = default)
        {
            var newRetryCount = currentRetryCount + 1;
            var isPermanentlyFailed = newRetryCount >= maxRetries;
            var nextRetryAt = isPermanentlyFailed ? (DateTimeOffset?)null
                : DateTimeOffset.UtcNow.Add(retryIntervals[currentRetryCount]);
            var failedPermanentlyOnUtc = isPermanentlyFailed ? (DateTime?)DateTime.UtcNow : null;
            var truncatedError = OutboxErrorText.ForStorage(error);

            var cmd = RentOrCreateScheduleRetryCommand();
            try
            {
                ((NpgsqlParameter<int>)cmd.Parameters[0]).TypedValue = newRetryCount;
                ((NpgsqlParameter<string>)cmd.Parameters[1]).TypedValue = truncatedError;
                cmd.Parameters[2].Value = nextRetryAt.HasValue ? nextRetryAt.Value : DBNull.Value;
                cmd.Parameters[3].Value = failedPermanentlyOnUtc.HasValue ? failedPermanentlyOnUtc.Value : DBNull.Value;
                ((NpgsqlParameter<Guid>)cmd.Parameters[4]).TypedValue = id;
                ((NpgsqlParameter<string>)cmd.Parameters[5]).TypedValue = instanceId;
                await cmd.ExecuteNonQueryAsync(ct);
            }
            finally
            {
                ReturnCommand(_scheduleRetryPool, cmd);
            }
        }

        public void Dispose()
        {
            DrainPool(_acquireLeasePool);
            DrainPool(_getLeasedPool);
            DrainPool(_markProcessedPool);
            DrainPool(_scheduleRetryPool);
        }

        private NpgsqlCommand RentOrCreateAcquireLeaseCommand()
        {
            if (_acquireLeasePool.TryDequeue(out var cmd))
                return cmd;

            cmd = new NpgsqlCommand(AcquireLeaseSql, _connection, _transaction);
            cmd.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { NpgsqlDbType = NpgsqlDbType.TimestampTz });
            cmd.Parameters.Add(new NpgsqlParameter<string> { NpgsqlDbType = NpgsqlDbType.Text });
            cmd.Parameters.Add(new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer });
            cmd.Prepare();
            return cmd;
        }

        private NpgsqlCommand RentOrCreateGetLeasedCommand()
        {
            if (_getLeasedPool.TryDequeue(out var cmd))
                return cmd;

            cmd = new NpgsqlCommand(GetLeasedMessagesSql, _connection, _transaction);
            cmd.Parameters.Add(new NpgsqlParameter<string> { NpgsqlDbType = NpgsqlDbType.Text });
#pragma warning disable S3265
            cmd.Parameters.Add(new NpgsqlParameter<Guid[]> { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid });
#pragma warning restore S3265
            cmd.Prepare();
            return cmd;
        }

        private NpgsqlCommand RentOrCreateMarkProcessedCommand()
        {
            if (_markProcessedPool.TryDequeue(out var cmd))
                return cmd;

            cmd = new NpgsqlCommand(MarkProcessedSql, _connection, _transaction);
            cmd.Parameters.Add(new NpgsqlParameter<DateTime> { NpgsqlDbType = NpgsqlDbType.TimestampTz });
#pragma warning disable S3265
            cmd.Parameters.Add(new NpgsqlParameter<Guid[]> { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid });
#pragma warning restore S3265
            cmd.Parameters.Add(new NpgsqlParameter<string> { NpgsqlDbType = NpgsqlDbType.Text });
            cmd.Prepare();
            return cmd;
        }

        private NpgsqlCommand RentOrCreateScheduleRetryCommand()
        {
            if (_scheduleRetryPool.TryDequeue(out var cmd))
                return cmd;

            cmd = new NpgsqlCommand(ScheduleRetrySql, _connection, _transaction);
            cmd.Parameters.Add(new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer });
            cmd.Parameters.Add(new NpgsqlParameter<string> { NpgsqlDbType = NpgsqlDbType.Text });
            cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.TimestampTz });
            cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.TimestampTz });
            cmd.Parameters.Add(new NpgsqlParameter<Guid> { NpgsqlDbType = NpgsqlDbType.Uuid });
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
