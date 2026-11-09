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
}
