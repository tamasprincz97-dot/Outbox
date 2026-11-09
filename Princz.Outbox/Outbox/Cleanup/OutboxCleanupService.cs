using System.Runtime.CompilerServices;
using Princz.Outbox.Logging;
using Princz.Outbox.Outbox.Database;
using Princz.Outbox.Outbox.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Princz.Outbox.Outbox.Cleanup
{
    /// <summary>
    /// Background service that periodically purges old outbox and inbox records.
    /// Run frequency: OutboxProcessorFrequencySeconds * 60 (check every ~1 min by default).
    /// </summary>
    public sealed class OutboxCleanupService<TDbContext>(
        IDbContextFactory<TDbContext> dbContextFactory,
        IOptions<OutboxOptions> options,
        TimeProvider timeProvider,
        ILogger<OutboxCleanupService<TDbContext>> logger)
        : Microsoft.Extensions.Hosting.BackgroundService
        where TDbContext : DbContext, IOutboxDbContext
    {
        private readonly OutboxOptions _options = options.Value;

        /// <summary>
        /// Maximum rows removed per DELETE statement. Bounding the batch keeps each statement's
        /// lock footprint and WAL growth small on large backlogs; the loop repeats until drained.
        /// </summary>
        private const int DeleteBatchSize = 1000;

        // Each statement locks the rows it picks and skips locked ones, so cleanup on several instances takes different rows
        // instead of queuing on the same oldest ones. MATERIALIZED runs the pick once: inlined, the LIMIT could be
        // evaluated again and delete rows it never locked.
        private const string DeleteProcessedSql =
            "WITH picked AS MATERIALIZED (SELECT id FROM outbox.outbox_messages " +
            "WHERE processed_on_utc IS NOT NULL AND processed_on_utc < {0} LIMIT {1} FOR UPDATE SKIP LOCKED) " +
            "DELETE FROM outbox.outbox_messages m USING picked WHERE m.id = picked.id";

        private const string DeleteFailedSql =
            "WITH picked AS MATERIALIZED (SELECT id FROM outbox.outbox_messages " +
            "WHERE failed_permanently_on_utc IS NOT NULL AND failed_permanently_on_utc < {0} LIMIT {1} FOR UPDATE SKIP LOCKED) " +
            "DELETE FROM outbox.outbox_messages m USING picked WHERE m.id = picked.id";

        private const string DeleteInboxSql =
            "WITH picked AS MATERIALIZED (SELECT ctid FROM outbox.inbox_messages " +
            "WHERE processed_on_utc < {0} LIMIT {1} FOR UPDATE SKIP LOCKED) " +
            "DELETE FROM outbox.inbox_messages i USING picked WHERE i.ctid = picked.ctid";

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(
                Math.Max(_options.OutboxProcessorFrequencySeconds * 60, 60)), timeProvider);

            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try { await CleanupAsync(stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception ex) { OutboxLogger.LogCleanupFailed(logger, ex); }
            }
        }
        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]

        internal async ValueTask CleanupAsync(CancellationToken ct = default)
        {
            await using var db = await dbContextFactory.CreateDbContextAsync(ct);

            var now = timeProvider.GetUtcNow().UtcDateTime;
            var processedCutoff = now - _options.ProcessedRetentionDuration;
            var failedCutoff    = now - _options.FailedRetentionDuration;
            var inboxCutoff     = now - _options.InboxRetentionDuration;

            var deletedProcessed = await BatchDeleteAsync(db, DeleteProcessedSql, processedCutoff, ct);
            var deletedFailed    = await BatchDeleteAsync(db, DeleteFailedSql, failedCutoff, ct);
            var deletedInbox     = await BatchDeleteAsync(db, DeleteInboxSql, inboxCutoff, ct);

            OutboxLogger.LogCleanupCompleted(logger, deletedProcessed, deletedFailed, deletedInbox);
        }

        /// <summary>
        /// Repeatedly runs a LIMIT-bounded DELETE until fewer than a full batch is removed,
        /// so a large backlog is purged in small, lock-friendly chunks.
        /// </summary>
        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        private static async ValueTask<int> BatchDeleteAsync(DbContext db, string sql, DateTime cutoff, CancellationToken ct)
        {
            int total = 0;
            int deleted;
            do
            {
                deleted = await db.Database.ExecuteSqlRawAsync(
                    sql,
                    parameters: new object[] { cutoff, DeleteBatchSize },
                    cancellationToken: ct);
                total += deleted;
            }
            while (deleted == DeleteBatchSize && !ct.IsCancellationRequested);

            return total;
        }
    }
}
