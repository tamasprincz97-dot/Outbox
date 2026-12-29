using System.Collections.Concurrent;
using System.Diagnostics;
using Npgsql;
using NpgsqlTypes;
using Princz.Outbox;

namespace Outbox.EndToEnd;

internal static partial class Program
{
    // The retention times of the soak (Q22).
    private static readonly TimeSpan ProcessedRetention = TimeSpan.FromDays(1);
    private static readonly TimeSpan FailedRetention = TimeSpan.FromDays(14);
    private static readonly TimeSpan InboxRetention = TimeSpan.FromDays(16);
    // Another consumer's markers, so the check of the run's own markers does not count them.
    private const int SeedConsumerId = ConsumerId + 1;

    /// <summary>One call of the cleanup: when it started, how long it took and what it removed, dropped partitions apart.</summary>
    private sealed record CleanupRun(double StartedAtMs, double DurationMs, int Processed, int Failed, int Inbox,
        int PartitionsCreated, int PartitionsDropped, string? Error);

    /// <summary>Times each cleanup. The host's cleanup service calls it instead of the store.</summary>
    private sealed class TimedRetention(IOutboxRetention store) : IOutboxRetention
    {
        private readonly ConcurrentQueue<(long Started, long Ended, OutboxPurged Purged, string? Error)> _runs = new();

        public async ValueTask<OutboxPurged> PurgeAsync(DateTime processedBefore, DateTime failedBefore, DateTime inboxBefore,
            int batchSize, CancellationToken ct = default)
        {
            var started = Stopwatch.GetTimestamp();
            try
            {
                var purged = await store.PurgeAsync(processedBefore, failedBefore, inboxBefore, batchSize, ct);
                _runs.Enqueue((started, Stopwatch.GetTimestamp(), purged, null));
                return purged;
            }
            // The host stopped during a cleanup: that is the end of the run and no failed cleanup.
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                _runs.Enqueue((started, Stopwatch.GetTimestamp(), default, ex.Message));
                throw;
            }
        }

        /// <summary>The cleanups in order; one that started before the measured run has a negative start.</summary>
        public CleanupRun[] Capture(long startedAt) => [.. _runs.Select(run => new CleanupRun(
            (run.Started - startedAt) * 1000.0 / Stopwatch.Frequency, Elapsed(run.Started, run.Ended), run.Purged.Processed,
            run.Purged.Failed, run.Purged.Inbox, run.Purged.PartitionsCreated, run.Purged.PartitionsDropped, run.Error))];
    }

    /// <summary>The process's memory after a full collection. It holds the harness's own row per message as well.</summary>
    private sealed record ProcessMemory(long LiveBytes, long CommittedBytes, long ResidentBytes)
    {
        public static ProcessMemory AfterFullCollection()
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            return new(GC.GetTotalMemory(false), GC.GetGCMemoryInfo(GCKind.Any).TotalCommittedBytes, Environment.WorkingSet);
        }
    }

    /// <summary>
    /// Stores old published messages with the run's payload, and as many inbox markers of another consumer, whose age runs out
    /// evenly in the measured window. Seeding takes time that nobody knows before, so the window's start is set first, by
    /// --seed-lead-seconds, and the run waits for it after the warm-up (<see cref="WaitForWindowAsync"/>).
    /// </summary>
    private static async Task SeedAsync(NpgsqlDataSource source, Workload workload, Settings settings, CancellationToken ct)
    {
        const int batch = 20_000;
        var opens = DateTime.UtcNow.AddSeconds(settings.SeedLeadSeconds);
        var step = TimeSpan.FromSeconds((double)settings.Messages / settings.OfferedRate / settings.SeedRows);
        var payload = workload.Serializer.Serialize(workload.All[0].Message);
        for (var first = 0; first < settings.SeedRows; first += batch)
        {
            // An id holds the time it was made, and the cleanup searches by it, so an old row needs an old id.
            await using var insert = source.CreateCommand("""
                WITH old AS MATERIALIZED (
                    SELECT i, $3::timestamptz + i * $4::interval AS runs_out FROM generate_series($1::int, $2::int) i),
                markers AS (
                    INSERT INTO outbox.inbox_messages (message_id, consumer_id, processed_on_utc)
                    SELECT gen_random_uuid(), $9, runs_out - $6::interval FROM old)
                INSERT INTO outbox.outbox_messages (id, processed_on_utc, type_id, content_format, content_encoding, content)
                SELECT overlay(outbox.id_upper_bound(runs_out - $5::interval)::text PLACING right(gen_random_uuid()::text, 22) FROM 15)::uuid,
                       runs_out - $5::interval, 1, $7, 0, $8 FROM old ORDER BY i
                """);
            insert.CommandTimeout = 0;
            insert.Parameters.AddWithValue(first);
            insert.Parameters.AddWithValue(Math.Min(first + batch, settings.SeedRows) - 1);
            insert.Parameters.AddWithValue(NpgsqlDbType.TimestampTz, opens);
            insert.Parameters.AddWithValue(NpgsqlDbType.Interval, step);
            insert.Parameters.AddWithValue(NpgsqlDbType.Interval, ProcessedRetention);
            insert.Parameters.AddWithValue(NpgsqlDbType.Interval, InboxRetention);
            insert.Parameters.AddWithValue((short)workload.Serializer.Format);
            insert.Parameters.AddWithValue(NpgsqlDbType.Bytea, payload.Content);
            insert.Parameters.AddWithValue(SeedConsumerId);
            await insert.ExecuteNonQueryAsync(ct);
        }

        // VACUUM cannot run with another statement in one command.
        foreach (var sql in new[] { "VACUUM (ANALYZE) outbox.outbox_messages", "VACUUM (ANALYZE) outbox.inbox_messages", "CHECKPOINT" })
        {
            await using var settle = source.CreateCommand(sql);
            settle.CommandTimeout = 0;
            await settle.ExecuteNonQueryAsync(ct);
        }

        workload.WindowOpensAt = opens;
    }

    private static async Task WaitForWindowAsync(DateTime opens, CancellationToken ct)
    {
        var left = opens - DateTime.UtcNow;
        if (left < TimeSpan.Zero)
            throw new InvalidOperationException($"Storing the old rows and the warm-up took {-left.TotalSeconds:0} s too long; raise --seed-lead-seconds.");
        await Task.Delay(left, ct);
    }
}
