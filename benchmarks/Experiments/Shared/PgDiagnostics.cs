using System.Globalization;
using System.Text;
using Npgsql;

namespace Experiments.Shared;

/// <summary>
/// Per-run PostgreSQL diagnostics shared by the experiment harnesses (linked into each project with Compile Include).
/// Every method degrades to a no-op when the extension it needs is missing, so a harness still runs on a plain server.
/// </summary>
public static class PgDiagnostics
{
    /// <summary>
    /// Creates pg_stat_statements if needed and resets its counters. Returns false when the server was not started with
    /// shared_preload_libraries = 'pg_stat_statements'; pass that result to <see cref="DumpStatementsAsync"/>.
    /// </summary>
    public static async Task<bool> ResetStatementsAsync(NpgsqlDataSource admin)
    {
        await ResetMonitorAsync(admin);
        try
        {
            await using (var create = admin.CreateCommand("CREATE EXTENSION IF NOT EXISTS pg_stat_statements")) await create.ExecuteNonQueryAsync();
            await using var reset = admin.CreateCommand("SELECT pg_stat_statements_reset()");
            await reset.ExecuteNonQueryAsync();
            return true;
        }
        catch (PostgresException e)
        {
            Console.WriteLine($"pg_stat_statements unavailable ({e.SqlState}); statements.csv is not written.");
            return false;
        }
    }

    /// <summary>Appends this database's statement counters since the last reset to <paramref name="csvPath"/>, one row per statement, tagged with <paramref name="run"/>.</summary>
    public static async Task DumpStatementsAsync(NpgsqlDataSource admin, bool enabled, string csvPath, string run)
    {
        await DumpMonitorAsync(admin, Path.Combine(Path.GetDirectoryName(Path.GetFullPath(csvPath))!, "monitor.csv"), run);
        if (!enabled) return;
        const string sql = """
            SELECT calls, total_exec_time, mean_exec_time, rows,
                   shared_blks_hit, shared_blks_read, shared_blks_dirtied, shared_blks_written,
                   wal_records, wal_fpi, wal_bytes::float8, query
            FROM pg_stat_statements
            WHERE dbid = (SELECT oid FROM pg_database WHERE datname = current_database())
              AND query NOT ILIKE '%pg_stat_statements%'
            ORDER BY total_exec_time DESC
            """;
        var csv = new StringBuilder();
        if (!File.Exists(csvPath))
            csv.AppendLine("run,calls,total_ms,mean_ms,rows,blks_hit,blks_read,blks_dirtied,blks_written,wal_records,wal_fpi,wal_bytes,query");
        await using (var command = admin.CreateCommand(sql))
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                csv.Append(Quote(run));
                for (var i = 0; i < 11; i++) csv.Append(',').Append(Convert.ToDouble(reader.GetValue(i), CultureInfo.InvariantCulture).ToString("0.###", CultureInfo.InvariantCulture));
                csv.Append(',').AppendLine(Quote(reader.GetString(11)));
            }
        }
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(csvPath))!);
        await File.AppendAllTextAsync(csvPath, csv.ToString());
    }

    /// <summary>
    /// Appends pgstatindex for every btree index in <paramref name="schema"/> and pgstattuple for the TOAST table of
    /// each of its tables to <paramref name="csvPath"/>. Reads every page, so call it once at the end of a run, not while sampling.
    /// Index names come from the catalog, so the probe follows schema changes.
    /// </summary>
    public static async Task DumpRelationsAsync(NpgsqlDataSource admin, string csvPath, string run, string schema = "outbox")
    {
        try
        {
            await using var create = admin.CreateCommand("CREATE EXTENSION IF NOT EXISTS pgstattuple");
            await create.ExecuteNonQueryAsync();
        }
        catch (PostgresException e)
        {
            Console.WriteLine($"pgstattuple unavailable ({e.SqlState}); relations.csv is not written.");
            return;
        }
        const string sql = """
            SELECT 'index', i.indexrelid::regclass::text, pg_relation_size(i.indexrelid)::float8,
                   s.leaf_pages::float8, s.avg_leaf_density, s.leaf_fragmentation, NULL::float8, NULL::float8
            FROM pg_index i
            JOIN pg_class c ON c.oid = i.indexrelid
            JOIN pg_am am ON am.oid = c.relam AND am.amname = 'btree'
            JOIN pg_namespace n ON n.oid = c.relnamespace AND n.nspname = $1,
            LATERAL pgstatindex(i.indexrelid::regclass) s
            UNION ALL
            SELECT 'toast', t.relname || ' toast', pg_relation_size(t.reltoastrelid)::float8,
                   NULL, NULL, NULL, s.tuple_count::float8, s.dead_tuple_percent
            FROM pg_class t
            JOIN pg_namespace n ON n.oid = t.relnamespace AND n.nspname = $1,
            LATERAL pgstattuple(t.reltoastrelid::regclass) s
            WHERE t.relkind = 'r' AND t.reltoastrelid <> 0
            ORDER BY 1, 2
            """;
        var csv = new StringBuilder();
        if (!File.Exists(csvPath))
            csv.AppendLine("run,kind,relation,bytes,leaf_pages,avg_leaf_density,leaf_fragmentation,toast_tuples,toast_dead_pct");
        await using (var command = admin.CreateCommand(sql))
        {
            command.Parameters.AddWithValue(schema);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                csv.Append(Quote(run)).Append(',').Append(reader.GetString(0)).Append(',').Append(Quote(reader.GetString(1)));
                for (var i = 2; i < 8; i++)
                    csv.Append(',').Append(reader.IsDBNull(i) ? "" : reader.GetDouble(i).ToString("0.###", CultureInfo.InvariantCulture));
                csv.AppendLine();
            }
        }
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(csvPath))!);
        await File.AppendAllTextAsync(csvPath, csv.ToString());
    }

    // pg_stat_monitor (Percona) runs only on the diagnostics image (Shared/pg-diagnostics); on the timed containers its
    // library is missing, CREATE EXTENSION fails and both methods below do nothing.
    private static async Task ResetMonitorAsync(NpgsqlDataSource admin)
    {
        try
        {
            await using (var create = admin.CreateCommand("CREATE EXTENSION IF NOT EXISTS pg_stat_monitor")) await create.ExecuteNonQueryAsync();
            await using var reset = admin.CreateCommand("SELECT pg_stat_monitor_reset()");
            await reset.ExecuteNonQueryAsync();
        }
        catch (PostgresException) { /* not on this server: monitor.csv is not written */ }
    }

    /// <summary>
    /// Appends pg_stat_monitor's rows for this database to <paramref name="csvPath"/>: one row per statement per time bucket
    /// (pgsm_bucket_time), with CPU time, the latency histogram (resp_calls) and, for plain SELECTs, the plan. No-op on a
    /// server without pg_stat_monitor.
    /// </summary>
    public static async Task DumpMonitorAsync(NpgsqlDataSource admin, string csvPath, string run)
    {
        const string sql = """
            SELECT bucket_start_time::text, coalesce(application_name, ''), coalesce(cmd_type_text, ''),
                   calls, total_exec_time, min_exec_time, max_exec_time, mean_exec_time, stddev_exec_time, rows,
                   shared_blks_hit, shared_blks_read, shared_blks_dirtied, shared_blks_written,
                   cpu_user_time, cpu_sys_time, wal_records, wal_fpi, wal_bytes::float8,
                   array_to_string(resp_calls, ' '), coalesce(query, ''), coalesce(query_plan, '')
            FROM pg_stat_monitor
            WHERE datname = current_database() AND query NOT ILIKE '%pg_stat_monitor%' AND query NOT ILIKE '%pg_stat_statements%'
            ORDER BY bucket_start_time, total_exec_time DESC
            """;
        var csv = new StringBuilder();
        try
        {
            await using var command = admin.CreateCommand(sql);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                csv.Append(Quote(run)).Append(',').Append(Quote(reader.GetString(0))).Append(',').Append(Quote(reader.GetString(1)))
                   .Append(',').Append(reader.GetString(2));
                for (var i = 3; i < 19; i++)
                    csv.Append(',').Append(Convert.ToDouble(reader.GetValue(i), CultureInfo.InvariantCulture).ToString("0.###", CultureInfo.InvariantCulture));
                csv.Append(',').Append(reader.GetString(19)).Append(',').Append(Quote(reader.GetString(20))).Append(',').AppendLine(Quote(reader.GetString(21)));
            }
        }
        catch (PostgresException) { return; } // 42P01: pg_stat_monitor is not installed here
        if (csv.Length == 0) return;
        if (!File.Exists(csvPath))
            csv.Insert(0, "run,bucket_start,application_name,cmd,calls,total_ms,min_ms,max_ms,mean_ms,stddev_ms,rows,blks_hit,blks_read,blks_dirtied,blks_written,cpu_user_ms,cpu_sys_ms,wal_records,wal_fpi,wal_bytes,resp_calls,query,plan" + Environment.NewLine);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(csvPath))!);
        await File.AppendAllTextAsync(csvPath, csv.ToString());
    }

    private static string Quote(string value) =>
        "\"" + value.Replace("\r", " ").Replace("\n", " ").Replace("\"", "\"\"") + "\"";

    private static string D(double value) => double.IsNaN(value) ? "" : value.ToString("0.###", CultureInfo.InvariantCulture);

    private static async Task<bool> TryCreateAsync(NpgsqlDataSource admin, string extension)
    {
        try
        {
            await using var create = admin.CreateCommand($"CREATE EXTENSION IF NOT EXISTS {extension}");
            await create.ExecuteNonQueryAsync();
            return true;
        }
        catch (PostgresException) { return false; }
    }

    private static async Task AppendAsync(string csvPath, string header, StringBuilder rows)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(csvPath))!);
        if (!File.Exists(csvPath)) rows.Insert(0, header + Environment.NewLine);
        await File.AppendAllTextAsync(csvPath, rows.ToString());
    }

    // ---------------------------------------------------------------- additions for E12 (design 2026-11-09, plan step 12)

    /// <summary>
    /// Like <see cref="ResetStatementsAsync(NpgsqlDataSource)"/>, but with <paramref name="currentDatabaseOnly"/> it resets only
    /// this database's pg_stat_statements entries (pg_stat_statements_reset(0, dbid, 0)), so a run on a shared server leaves the
    /// other databases' counters alone. pg_stat_monitor is still reset as a whole.
    /// </summary>
    public static async Task<bool> ResetStatementsAsync(NpgsqlDataSource admin, bool currentDatabaseOnly)
    {
        if (!currentDatabaseOnly) return await ResetStatementsAsync(admin);
        await ResetMonitorAsync(admin);
        try
        {
            await using (var create = admin.CreateCommand("CREATE EXTENSION IF NOT EXISTS pg_stat_statements")) await create.ExecuteNonQueryAsync();
            await using var reset = admin.CreateCommand(
                "SELECT pg_stat_statements_reset(0, (SELECT oid FROM pg_database WHERE datname = current_database()), 0)");
            await reset.ExecuteNonQueryAsync();
            return true;
        }
        catch (PostgresException e)
        {
            Console.WriteLine($"pg_stat_statements unavailable ({e.SqlState}); statements.csv is not written.");
            return false;
        }
    }

    /// <summary>pg_current_wal_lsn() as text, for <see cref="DumpWalStatsAsync"/>.</summary>
    public static async Task<string> WalLsnAsync(NpgsqlDataSource admin)
    {
        await using var command = admin.CreateCommand("SELECT pg_current_wal_lsn()::text");
        return (string)(await command.ExecuteScalarAsync())!;
    }

    /// <summary>One WAL record type over an LSN range (pg_walinspect).</summary>
    public readonly record struct WalRecord(string Record, long Count, long RecordBytes, long FpiBytes, long CombinedBytes);

    /// <summary>
    /// pg_get_wal_stats(start, end, per_record => true): one row per resource manager and record type (Heap/INSERT,
    /// Heap/HOT_UPDATE, Heap2/PRUNE_ON_ACCESS, Btree/INSERT_LEAF, Transaction/COMMIT, ...) with record and full-page-image bytes.
    /// Appends the rows to <paramref name="csvPath"/> and returns them; empty when pg_walinspect is missing or a checkpoint already removed the range's segments (keep them with wal_keep_size). WAL is server-wide,
    /// so other databases' activity in the range is included.
    /// </summary>
    public static async Task<IReadOnlyList<WalRecord>> DumpWalStatsAsync(NpgsqlDataSource admin, string startLsn, string endLsn,
        string csvPath, string run)
    {
        var records = new List<WalRecord>();
        try
        {
            await using (var create = admin.CreateCommand("CREATE EXTENSION IF NOT EXISTS pg_walinspect")) await create.ExecuteNonQueryAsync();
            await using var command = admin.CreateCommand("""
                SELECT "resource_manager/record_type", count, record_size, fpi_size, combined_size
                FROM pg_get_wal_stats($1::pg_lsn, $2::pg_lsn, per_record => true) WHERE count > 0 ORDER BY combined_size DESC
                """);
            command.Parameters.AddWithValue(startLsn);
            command.Parameters.AddWithValue(endLsn);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                records.Add(new WalRecord(reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4)));
        }
        catch (PostgresException e)
        {
            Console.WriteLine($"pg_walinspect failed ({e.SqlState}: {e.MessageText}); wal_records.csv is not written. If the segment was removed, raise wal_keep_size.");
            return records;
        }
        var csv = new StringBuilder();
        foreach (var r in records)
            csv.Append(Quote(run)).Append(',').Append(Quote(r.Record)).Append(',').Append(r.Count).Append(',').Append(r.RecordBytes)
               .Append(',').Append(r.FpiBytes).Append(',').Append(r.CombinedBytes).AppendLine();
        await AppendAsync(csvPath, "run,record,count,record_bytes,fpi_bytes,combined_bytes", csv);
        return records;
    }

    /// <summary>
    /// The state of every table and btree index in <paramref name="schema"/>, partitions included: pgstattuple of each heap and
    /// of its TOAST table (reltoastrelid: tuples, dead tuple bytes, dead and free percent), pgstatindex per index (leaf pages,
    /// density, fragmentation, deleted pages), sizes, and the pg_stat_user_tables counters (inserts, updates, HOT updates,
    /// deletes, dead tuples, vacuum and autovacuum counts). Reads every page, so call it once at the end of a run.
    /// Appends to <paramref name="csvPath"/>; <see cref="DumpRelationsAsync"/> is unchanged.
    /// </summary>
    public static async Task DumpRelationDetailsAsync(NpgsqlDataSource admin, string csvPath, string run, string schema = "outbox")
    {
        const string sql = """
            WITH t AS (SELECT c.oid, c.relname, c.reltoastrelid FROM pg_class c WHERE c.relnamespace = $1::regnamespace AND c.relkind = 'r')
            SELECT 'heap', t.relname, t.relname, pg_relation_size(t.oid)::float8, s.tuple_count::float8, s.dead_tuple_len::float8,
                   s.dead_tuple_percent, s.free_percent,
                   u.n_tup_ins::float8, u.n_tup_upd::float8, u.n_tup_hot_upd::float8, u.n_tup_del::float8, u.n_dead_tup::float8,
                   u.vacuum_count::float8, u.autovacuum_count::float8, (u.analyze_count + u.autoanalyze_count)::float8
            FROM t LEFT JOIN pg_stat_user_tables u ON u.relid = t.oid, LATERAL pgstattuple(t.oid::regclass) s
            UNION ALL
            SELECT 'toast', t.relname || ' toast', t.relname, pg_relation_size(t.reltoastrelid)::float8, s.tuple_count::float8,
                   s.dead_tuple_len::float8, s.dead_tuple_percent, s.free_percent, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL
            FROM t, LATERAL pgstattuple(t.reltoastrelid::regclass) s WHERE t.reltoastrelid <> 0
            UNION ALL
            SELECT 'index', ic.relname, t.relname, pg_relation_size(i.indexrelid)::float8, s.leaf_pages::float8, s.avg_leaf_density,
                   s.leaf_fragmentation, s.deleted_pages::float8, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL
            FROM t JOIN pg_index i ON i.indrelid = t.oid JOIN pg_class ic ON ic.oid = i.indexrelid
                   JOIN pg_am am ON am.oid = ic.relam AND am.amname = 'btree', LATERAL pgstatindex(i.indexrelid::regclass) s
            ORDER BY 3, 1, 2
            """;
        var csv = new StringBuilder();
        try
        {
            await using (var create = admin.CreateCommand("CREATE EXTENSION IF NOT EXISTS pgstattuple")) await create.ExecuteNonQueryAsync();
            await using var command = admin.CreateCommand(sql);
            command.Parameters.AddWithValue(schema);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                csv.Append(Quote(run)).Append(',').Append(reader.GetString(0)).Append(',').Append(Quote(reader.GetString(1)))
                   .Append(',').Append(Quote(reader.GetString(2)));
                for (var i = 3; i < 16; i++) csv.Append(',').Append(reader.IsDBNull(i) ? "" : D(reader.GetDouble(i)));
                csv.AppendLine();
            }
        }
        catch (PostgresException e)
        {
            Console.WriteLine($"pgstattuple unavailable ({e.SqlState}); relation details are not written.");
            return;
        }
        await AppendAsync(csvPath,
            "run,kind,relation,table,bytes,tuples_or_leaf_pages,dead_tuple_bytes_or_leaf_density,dead_pct_or_fragmentation,free_pct_or_deleted_pages," +
            "n_tup_ins,n_tup_upd,n_tup_hot_upd,n_tup_del,n_dead_tup,vacuum_count,autovacuum_count,analyze_count", csv);
    }

    /// <summary>
    /// Server-wide counters as one flat map (key = view:row:column): pg_stat_io (reads, writes, extends, hits, evictions and fsyncs
    /// per backend type, object and context), pg_stat_slru (MultiXact and the other SLRUs), pg_stat_wal, pg_stat_checkpointer and
    /// pg_stat_bgwriter. Take one before and one after a window and pass both to <see cref="DumpIoDeltaAsync"/>.
    /// The WAL write and sync times are in milliseconds and stay zero unless the server runs with track_wal_io_timing = on.
    /// The columns are those of PostgreSQL 14 to 17; PostgreSQL 18 moved the WAL write and sync counters to pg_stat_io.
    /// </summary>
    public static async Task<Dictionary<string, double>> SnapshotIoAsync(NpgsqlDataSource admin)
    {
        const string sql = """
            SELECT 'io:' || backend_type || '/' || object || '/' || context, v.k, v.v::float8
            FROM pg_stat_io, LATERAL (VALUES ('reads', reads), ('writes', writes), ('extends', extends), ('hits', hits),
                                             ('evictions', evictions), ('fsyncs', fsyncs)) v(k, v)
            WHERE v.v IS NOT NULL AND v.v <> 0
            UNION ALL
            SELECT 'slru:' || name, v.k, v.v::float8 FROM pg_stat_slru,
                LATERAL (VALUES ('blks_zeroed', blks_zeroed), ('blks_hit', blks_hit), ('blks_read', blks_read), ('blks_written', blks_written)) v(k, v)
            UNION ALL
            SELECT 'wal', v.k, v.v FROM pg_stat_wal,
                LATERAL (VALUES ('wal_records', wal_records::float8), ('wal_fpi', wal_fpi::float8), ('wal_bytes', wal_bytes::float8),
                                ('wal_buffers_full', wal_buffers_full::float8), ('wal_write', wal_write::float8),
                                ('wal_write_time', wal_write_time), ('wal_sync', wal_sync::float8), ('wal_sync_time', wal_sync_time)) v(k, v)
            UNION ALL
            SELECT 'checkpointer', v.k, v.v::float8 FROM pg_stat_checkpointer,
                LATERAL (VALUES ('num_timed', num_timed), ('num_requested', num_requested), ('buffers_written', buffers_written)) v(k, v)
            UNION ALL
            SELECT 'bgwriter', 'buffers_clean', buffers_clean::float8 FROM pg_stat_bgwriter
            """;
        var map = new Dictionary<string, double>();
        try
        {
            await using var command = admin.CreateCommand(sql);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) map[reader.GetString(0) + ":" + reader.GetString(1)] = reader.GetDouble(2);
        }
        catch (PostgresException e) { Console.WriteLine($"I/O statistics views unavailable ({e.SqlState})."); }
        return map;
    }

    /// <summary>Appends after - before for every counter that changed between two <see cref="SnapshotIoAsync"/> maps.</summary>
    public static async Task DumpIoDeltaAsync(Dictionary<string, double> before, Dictionary<string, double> after, string csvPath, string run)
    {
        var csv = new StringBuilder();
        foreach (var (key, value) in after.OrderBy(x => x.Key, StringComparer.Ordinal))
            if (value - before.GetValueOrDefault(key) is var delta && delta != 0)
                csv.Append(Quote(run)).Append(',').Append(Quote(key)).Append(',').AppendLine(D(delta));
        if (csv.Length > 0) await AppendAsync(csvPath, "run,counter,delta", csv);
    }

    /// <summary>
    /// pg_buffercache for this database: shared buffers and dirty buffers per relation of <paramref name="schema"/> (tables,
    /// partitions, their TOAST tables and all their indexes; a TOAST relation is named after its table). Empty when
    /// pg_buffercache is missing.
    /// </summary>
    public static async Task<IReadOnlyList<(string Relation, long Buffers, long Dirty)>> BufferCacheAsync(NpgsqlDataSource admin, string schema = "outbox")
    {
        var rows = new List<(string, long, long)>();
        try
        {
            await using (var create = admin.CreateCommand("CREATE EXTENSION IF NOT EXISTS pg_buffercache")) await create.ExecuteNonQueryAsync();
            await using var command = admin.CreateCommand("""
                WITH rel AS (
                    SELECT c.oid, c.relname AS name FROM pg_class c WHERE c.relnamespace = $1::regnamespace AND c.relkind IN ('r', 'i')
                    UNION ALL
                    SELECT c.reltoastrelid, c.relname || ' toast' FROM pg_class c WHERE c.relnamespace = $1::regnamespace AND c.reltoastrelid <> 0
                    UNION ALL
                    SELECT i.indexrelid, c.relname || ' toast index' FROM pg_class c JOIN pg_index i ON i.indrelid = c.reltoastrelid
                    WHERE c.relnamespace = $1::regnamespace AND c.reltoastrelid <> 0)
                SELECT rel.name, count(*), count(*) FILTER (WHERE b.isdirty)
                FROM pg_buffercache b JOIN rel ON pg_relation_filenode(rel.oid) = b.relfilenode
                WHERE b.reldatabase = (SELECT oid FROM pg_database WHERE datname = current_database())
                GROUP BY 1 ORDER BY 2 DESC
                """);
            command.Parameters.AddWithValue(schema);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) rows.Add((reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2)));
        }
        catch (PostgresException) { /* pg_buffercache is not available here */ }
        return rows;
    }

    /// <summary>What an <see cref="ActivitySampler"/> saw over its lifetime. Counts are backend-samples.</summary>
    public sealed record ActivitySummary(long Samples, long BackendSamples, long Active, long IdleInTransaction, long LockManager,
        long LockRelation, long OtherWaits, double MaxXminAge)
    {
        /// <summary>Share of active backend samples waiting on LWLock:LockManager.</summary>
        public double LockManagerShare => Active == 0 ? 0 : (double)LockManager / Active;
        /// <summary>Share of backend samples idle in a transaction (a batch publishing while it holds its row locks).</summary>
        public double IdleInTransactionShare => BackendSamples == 0 ? 0 : (double)IdleInTransaction / BackendSamples;
    }

    /// <summary>
    /// Samples pg_stat_activity for the backends whose application_name starts with a prefix, every <c>interval</c> (default
    /// 5 ms, on its own unpooled connection) until stopped: active, idle in transaction, waiting on LWLock:LockManager, on a
    /// relation lock, or on anything else, and the largest age(backend_xmin). The sample count shows the rate achieved.
    /// </summary>
    public sealed class ActivitySampler : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly Task<ActivitySummary> _loop;

        public ActivitySampler(string connectionString, string applicationPrefix, TimeSpan? interval = null) =>
            _loop = Task.Run(() => Loop(connectionString, applicationPrefix, interval ?? TimeSpan.FromMilliseconds(5), _stop.Token));

        private static async Task<ActivitySummary> Loop(string connectionString, string prefix, TimeSpan interval, CancellationToken ct)
        {
            long samples = 0, backends = 0, active = 0, idleTx = 0, lockManager = 0, lockRelation = 0, other = 0;
            double xmin = 0;
            try
            {
                await using var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(connectionString)
                    { Pooling = false, ApplicationName = "pgdiag-activity-sampler" }.ConnectionString);
                await connection.OpenAsync(ct);
                await using var command = new NpgsqlCommand("""
                    SELECT count(*)::int,
                           (count(*) FILTER (WHERE state = 'active'))::int,
                           (count(*) FILTER (WHERE state LIKE 'idle in transaction%'))::int,
                           (count(*) FILTER (WHERE state = 'active' AND wait_event_type = 'LWLock' AND wait_event = 'LockManager'))::int,
                           (count(*) FILTER (WHERE state = 'active' AND wait_event_type = 'Lock' AND wait_event = 'relation'))::int,
                           (count(*) FILTER (WHERE state = 'active' AND wait_event_type IS NOT NULL AND wait_event_type <> 'Client'
                                             AND NOT (wait_event_type = 'LWLock' AND wait_event = 'LockManager')
                                             AND NOT (wait_event_type = 'Lock' AND wait_event = 'relation')))::int,
                           coalesce(max(age(backend_xmin)), 0)::float8
                    FROM pg_stat_activity WHERE starts_with(application_name, $1) AND pid <> pg_backend_pid()
                    """, connection);
                command.Parameters.AddWithValue(prefix);
                await command.PrepareAsync(ct);
                var step = (long)(interval.TotalSeconds * System.Diagnostics.Stopwatch.Frequency);
                var next = System.Diagnostics.Stopwatch.GetTimestamp();
                while (!ct.IsCancellationRequested)
                {
                    await using (var reader = await command.ExecuteReaderAsync(ct))
                    {
                        await reader.ReadAsync(ct);
                        samples++;
                        backends += reader.GetInt32(0); active += reader.GetInt32(1); idleTx += reader.GetInt32(2);
                        lockManager += reader.GetInt32(3); lockRelation += reader.GetInt32(4); other += reader.GetInt32(5);
                        xmin = Math.Max(xmin, reader.GetDouble(6));
                    }
                    next += step;
                    // ponytail: Task.Delay cannot wait 5 ms on Windows (~15.6 ms ticks), so this yields in a loop; it costs one core.
                    while (System.Diagnostics.Stopwatch.GetTimestamp() < next && !ct.IsCancellationRequested) Thread.Yield();
                    if (System.Diagnostics.Stopwatch.GetTimestamp() - next > step * 10) next = System.Diagnostics.Stopwatch.GetTimestamp(); // fell behind: no burst
                }
            }
            catch (Exception e)
            {
                // A stop cancels the running query; anything else ends sampling early and the summary says how far it got.
                if (!ct.IsCancellationRequested) Console.WriteLine($"activity sampler stopped: {e.GetType().Name}: {e.Message}");
            }
            return new ActivitySummary(samples, backends, active, idleTx, lockManager, lockRelation, other, xmin);
        }

        public async Task<ActivitySummary> StopAsync()
        {
            if (!_stop.IsCancellationRequested) await _stop.CancelAsync();
            return await _loop;
        }

        public async ValueTask DisposeAsync()
        {
            await StopAsync();
            _stop.Dispose();
        }
    }
}
