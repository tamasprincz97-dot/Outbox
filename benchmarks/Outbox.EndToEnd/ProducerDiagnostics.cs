using System.Diagnostics;
using System.Globalization;
using System.Text;
using Npgsql;

namespace Outbox.EndToEnd;

internal static partial class Program
{
    /// <summary>Stage times of one measured producer transaction. Committed is the existing ProducerCommitAt.</summary>
    private sealed class ProducerStages
    {
        public long Acquired;
        public long Prepared;
        public long Business;
        public long Released;
    }

    private sealed record ProducerDiagnosticsSummary(int Operations, int Samples, double? QueryP50Ms, double? QueryP99Ms,
        double? MaxGapMs, string? Error);

    private readonly record struct ProducerSample(long Before, long After, double ServerEpochMs, long InsertLsn, long FlushLsn,
        long? WalSyncs, double? WalSyncMs, double GcPauseMs, long PendingWorkItems, int ThreadPoolThreads);

    private readonly record struct ProducerWaitRow(int Sample, string Role, string Statement, string State, string Wait, bool Old,
        int Backends);

    /// <summary>Samples PostgreSQL's WAL position and the backends' wait events every 10 ms on its own thread and unpooled
    /// connection. A thread rather than a task, so that a starved thread pool does not stop it. The sampler's transactions
    /// raise xact_commit (the report's commits) but assign no transaction id, so writeTransactions is unchanged.</summary>
    private sealed class ProducerSampler
    {
        private static readonly long Interval = Stopwatch.Frequency / 100;
        private readonly List<ProducerSample> _samples = [];
        private readonly List<ProducerWaitRow> _waits = [];
        private readonly Lock _lock = new();
        private NpgsqlConnection? _connection;
        private NpgsqlBatch? _batch;
        private Thread? _thread;
        private volatile bool _stopping;
        private string? _error;

        /// <summary>Opens and prepares before the measured window. A failure is kept for the report, never thrown.</summary>
        public static ProducerSampler Open(string connectionString)
        {
            var sampler = new ProducerSampler();
            try
            {
                sampler._connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(connectionString)
                    { Pooling = false }.ConnectionString);
                sampler._connection.Open();
                // Both statements in one round trip per tick.
                // Locks are held until the commit record is flushed, so a backend waiting for its sync keeps its role.
                sampler._batch = new NpgsqlBatch(sampler._connection)
                {
                    BatchCommands =
                    {
                        new NpgsqlBatchCommand("""
                            SELECT (extract(epoch FROM clock_timestamp()) * 1000)::float8,
                                   pg_wal_lsn_diff(pg_current_wal_insert_lsn(), '0/0')::bigint,
                                   pg_wal_lsn_diff(pg_current_wal_flush_lsn(), '0/0')::bigint,
                                   (w ->> 'wal_sync')::bigint,
                                   (w ->> 'wal_sync_time')::float8
                            FROM (SELECT to_jsonb(s) AS w FROM pg_stat_wal s) wal
                            """),
                        // pg_locks is read before the pg_stat_activity snapshot: the lateral subquery cannot run before
                        // its one outer row exists. In the other order a commit that ends in between loses its role.
                        new NpgsqlBatchCommand("""
                            WITH locks AS (
                                SELECT l.pid,
                                       bool_or(l.relation = 'bench_producer'::regclass) AS producer,
                                       bool_or(l.relation = 'outbox.inbox_messages'::regclass) AS inbox,
                                       bool_or(c.relnamespace = 'outbox'::regnamespace) AS outbox
                                FROM pg_locks l JOIN pg_class c ON c.oid = l.relation
                                WHERE l.granted AND l.locktype = 'relation'
                                  AND l.database = (SELECT oid FROM pg_database WHERE datname = current_database())
                                GROUP BY l.pid)
                            SELECT CASE WHEN a.backend_type <> 'client backend' THEN a.backend_type
                                        WHEN a.pid = ANY (k.producer) THEN 'producer' WHEN a.pid = ANY (k.inbox) THEN 'inbox'
                                        WHEN a.pid = ANY (k.outbox) THEN 'dispatcher' ELSE 'other' END,
                                   CASE WHEN a.query ILIKE 'commit%' THEN 'commit' ELSE 'other' END,
                                   coalesce(a.state, ''),
                                   coalesce(a.wait_event_type || ':' || a.wait_event, 'running'),
                                   coalesce(clock_timestamp() - a.xact_start > interval '50 milliseconds', false),
                                   count(*)::int
                            FROM (SELECT count(*) AS n, array_agg(pid) FILTER (WHERE producer) AS producer,
                                         array_agg(pid) FILTER (WHERE inbox) AS inbox,
                                         array_agg(pid) FILTER (WHERE outbox) AS outbox
                                  FROM locks) k
                            CROSS JOIN LATERAL (SELECT * FROM pg_stat_activity WHERE k.n >= 0 OFFSET 0) a
                            WHERE a.pid <> pg_backend_pid()
                              AND CASE WHEN a.backend_type = 'client backend' THEN a.state IS DISTINCT FROM 'idle'
                                       ELSE a.wait_event_type IS DISTINCT FROM 'Activity' END
                            GROUP BY 1, 2, 3, 4, 5
                            """)
                    }
                };
                sampler._batch.Prepare();
            }
            catch (Exception ex)
            {
                sampler._error = $"{ex.GetType().Name}: {ex.Message}";
            }

            return sampler;
        }

        public void Start()
        {
            if (_batch is null) return;
            _thread = new Thread(Run) { IsBackground = true, Name = "producer-diagnostics" };
            _thread.Start();
        }

        private void Run()
        {
            try
            {
                while (!_stopping)
                {
                    var before = Stopwatch.GetTimestamp();
                    Tick(before);
                    // From tick start to tick start. A late tick starts the next one at once, without catching up.
                    var wait = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), before + Interval);
                    if (wait > TimeSpan.Zero) Thread.Sleep(wait);
                }
            }
            catch (Exception ex)
            {
                _error = $"{ex.GetType().Name}: {ex.Message}";
            }
        }

        private void Tick(long before)
        {
            using var reader = _batch!.ExecuteReader();
            reader.Read();
            var serverEpochMs = reader.GetDouble(0);
            var insertLsn = reader.GetInt64(1);
            var flushLsn = reader.GetInt64(2);
            long? walSyncs = reader.IsDBNull(3) ? null : reader.GetInt64(3);
            double? walSyncMs = reader.IsDBNull(4) ? null : reader.GetDouble(4);
            reader.NextResult();
            lock (_lock)
            {
                var index = _samples.Count;
                while (reader.Read())
                    _waits.Add(new ProducerWaitRow(index, reader.GetString(0), reader.GetString(1), reader.GetString(2),
                        reader.GetString(3), reader.GetBoolean(4), reader.GetInt32(5)));
                var after = Stopwatch.GetTimestamp();
                _samples.Add(new ProducerSample(before, after, serverEpochMs, insertLsn, flushLsn, walSyncs, walSyncMs,
                    GC.GetTotalPauseDuration().TotalMilliseconds, ThreadPool.PendingWorkItemCount, ThreadPool.ThreadCount));
            }
        }

        /// <summary>Bounded and never throws: it can run in a finally block over the run's own failure.</summary>
        public void Stop()
        {
            _stopping = true;
            try
            {
                if (_thread is { } thread && !thread.Join(TimeSpan.FromSeconds(5)))
                {
                    _batch?.Cancel();
                    if (!thread.Join(TimeSpan.FromSeconds(5)))
                        _error ??= "The sampler did not stop within 10 s.";
                }

                _connection?.Dispose();
            }
            catch (Exception ex)
            {
                _error ??= $"{ex.GetType().Name}: {ex.Message}";
            }
        }

        /// <summary>Writes the three CSV files beside the report. All times are milliseconds since the measured start.</summary>
        public async Task<ProducerDiagnosticsSummary> WriteAsync(Workload workload, long startedAt, string output, CancellationToken ct)
        {
            ProducerSample[] samples;
            ProducerWaitRow[] waits;
            lock (_lock)
            {
                samples = [.. _samples];
                waits = [.. _waits];
            }

            string Ms(long at) => Elapsed(startedAt, at).ToString(CultureInfo.InvariantCulture);

            // The first event's ID names the operation, as producerOperationId does in per-operation mode.
            var operations = workload.Measured.Where(static row => row.Stages is not null).OrderBy(static row => row.OfferedAt).ToArray();
            var ops = new StringBuilder("operationId,scheduledMs,offeredMs,startedMs,acquiredMs,preparedMs,businessMs,committedMs,releasedMs\n");
            foreach (var row in operations)
            {
                var stages = row.Stages!;
                ops.Append(CultureInfo.InvariantCulture, $"{row.Message.OutboxMessageId},{Ms(row.ScheduledAt)},{Ms(row.OfferedAt)},")
                    .Append(CultureInfo.InvariantCulture, $"{Ms(row.InsertStartedAt)},{Ms(stages.Acquired)},{Ms(stages.Prepared)},")
                    .Append(CultureInfo.InvariantCulture, $"{Ms(stages.Business)},{Ms(row.ProducerCommitAt)},{Ms(stages.Released)}\n");
            }

            var sampleCsv = new StringBuilder(
                "sample,beforeMs,afterMs,serverEpochMs,insertLsn,flushLsn,walSyncs,walSyncMs,gcPauseMs,pendingWorkItems,threadPoolThreads\n");
            for (var index = 0; index < samples.Length; index++)
            {
                var sample = samples[index];
                sampleCsv.Append(CultureInfo.InvariantCulture,
                    $"{index},{Ms(sample.Before)},{Ms(sample.After)},{sample.ServerEpochMs},{sample.InsertLsn},{sample.FlushLsn},")
                    .Append(CultureInfo.InvariantCulture,
                        $"{sample.WalSyncs},{sample.WalSyncMs},{sample.GcPauseMs},{sample.PendingWorkItems},{sample.ThreadPoolThreads}\n");
            }

            // Roles, backend types and wait event names contain no commas or quotes, so no field needs quoting.
            var waitCsv = new StringBuilder("sample,role,statement,state,wait,old,backends\n");
            foreach (var wait in waits)
                waitCsv.Append(CultureInfo.InvariantCulture,
                    $"{wait.Sample},{wait.Role},{wait.Statement},{wait.State},{wait.Wait},{(wait.Old ? 1 : 0)},{wait.Backends}\n");

            await File.WriteAllTextAsync(Path.ChangeExtension(output, ".producer-ops.csv"), ops.ToString(), ct);
            await File.WriteAllTextAsync(Path.ChangeExtension(output, ".producer-samples.csv"), sampleCsv.ToString(), ct);
            await File.WriteAllTextAsync(Path.ChangeExtension(output, ".producer-waits.csv"), waitCsv.ToString(), ct);

            var query = Summarize(samples.Select(static sample => Elapsed(sample.Before, sample.After)));
            double? maxGap = samples.Length < 2 ? null
                : samples.Zip(samples.Skip(1), static (first, next) => Elapsed(first.Before, next.Before)).Max();
            return new ProducerDiagnosticsSummary(operations.Length, samples.Length, query?.P50, query?.P99, maxGap, _error);
        }
    }
}
