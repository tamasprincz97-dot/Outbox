using Princz.Outbox.Outbox.Storage;
using Princz.Outbox.Outbox.Database;
using Princz.Outbox.Outbox.OutboxMessage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using System.Data;
using System.Data.Common;

namespace Princz.Outbox.Outbox.Repository.EFCore
{
    internal sealed class EFCoreOutboxRepository<T>(T dbContext) : IOutboxRepository, IDisposable, IAsyncDisposable
        where T : DbContext, IOutboxDbContext
    {
        private const string AcquireLeaseSql = """
            UPDATE outbox.outbox_messages
            SET leased_until = @leased_until, locked_by = @instance_id
            WHERE id IN (
                SELECT id FROM outbox.outbox_messages
                WHERE processed_on_utc IS NULL
                  AND failed_permanently_on_utc IS NULL
                  AND (leased_until IS NULL OR leased_until < NOW())
                  AND (next_retry_at IS NULL OR next_retry_at <= NOW())
                ORDER BY occurred_on_utc
                LIMIT @batch_size
                FOR UPDATE SKIP LOCKED
            )
            RETURNING id
            """;

        public async Task<IReadOnlyList<Guid>> AcquireLeaseAsync(int batchSize, string instanceId, TimeSpan leaseDuration, CancellationToken ct = default)
        {
            var leasedUntil = DateTimeOffset.UtcNow.Add(leaseDuration);
            var connection = dbContext.Database.GetDbConnection();
            var shouldCloseConnection = connection.State != ConnectionState.Open;

            if (shouldCloseConnection)
                await connection.OpenAsync(ct).ConfigureAwait(false);

            try
            {
                await using var command = connection.CreateCommand();
                command.CommandText = AcquireLeaseSql;
                command.Transaction = dbContext.Database.CurrentTransaction?.GetDbTransaction();
                AddParameter(command, "leased_until", leasedUntil);
                AddParameter(command, "instance_id", instanceId);
                AddParameter(command, "batch_size", batchSize);

                var ids = new List<Guid>(batchSize);
                await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                    ids.Add(reader.GetGuid(0));

                return ids;
            }
            finally
            {
                if (shouldCloseConnection)
                    await connection.CloseAsync().ConfigureAwait(false);
            }
        }

        public async Task<IReadOnlyList<OutboxLeaseDto>> GetLeasedMessagesAsync(IReadOnlyList<Guid> ids, string instanceId, CancellationToken ct = default)
        {
            if (ids.Count == 0)
                return [];

            return await dbContext.OutboxMessages
                .Where(m => ids.Contains(m.Id) && m.LockedBy == instanceId && m.ProcessedOnUtc == null)
                .OrderBy(m => m.OccurredOnUtc)
                .Select(m => new OutboxLeaseDto(m.Id, m.TypeId, m.Content, m.RetryCount))
                .ToListAsync(ct);
        }

        public async Task MarkProcessedAsync(IReadOnlyList<Guid> ids, string instanceId, CancellationToken ct = default)
        {
            if (ids.Count == 0) return;
            await dbContext.OutboxMessages
                .Where(m => ids.Contains(m.Id) && m.LockedBy == instanceId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(m => m.ProcessedOnUtc, DateTime.UtcNow)
                    .SetProperty(m => m.LockedBy, (string?)null)
                    .SetProperty(m => m.LeasedUntil, (DateTimeOffset?)null),
                    ct);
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

            await dbContext.OutboxMessages
                .Where(m => m.Id == id && m.LockedBy == instanceId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(m => m.RetryCount, newRetryCount)
                    .SetProperty(m => m.Error, truncatedError)
                    .SetProperty(m => m.NextRetryAt, nextRetryAt)
                    .SetProperty(m => m.FailedPermanentlyOnUtc, failedPermanentlyOnUtc)
                    .SetProperty(m => m.LockedBy, (string?)null)
                    .SetProperty(m => m.LeasedUntil, (DateTimeOffset?)null),
                    ct);
        }

        // This repository owns the DbContext created for it by the factory registration, so it
        // must dispose it. Both sync and async are implemented so disposal works whether the DI
        // scope is torn down synchronously (using var scope) or asynchronously.
        public void Dispose() => dbContext.Dispose();

        public ValueTask DisposeAsync() => dbContext.DisposeAsync();

        private static void AddParameter(DbCommand command, string name, object value)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value;
            command.Parameters.Add(parameter);
        }
    }
}
