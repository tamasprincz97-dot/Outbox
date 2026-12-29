using CommunityToolkit.Diagnostics;
using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Princz.Outbox;
using Princz.Outbox.Persistence.Npgsql;

namespace Outbox.Tuning;

/// <summary>
/// Plan 2026-11-11 item D1: where the time of a read goes. It times the store's read as the dispatcher calls it, then prices
/// its parts against the same server: an empty round trip, the claim as the server times it, renting a connection, the
/// rollback that ends an unsaved batch, and a read that finds nothing. What is left of the read is client work on the rows.
/// Run it on a quiet host: <c>--read-split --iterations 2000 --output dir</c>, with <c>--read-payload</c> and
/// <c>--read-batch</c> for the rows each read claims (512 B and 1 by default).
/// </summary>
internal static class ReadSplit
{
    private const int Warmups = 200;
    private const int LargeReadBuffer = 64 * 1024;

    private sealed record Row(string DataSource, int PayloadBytes, int Batch, int Iterations, double ReadMs, double RoundTripMs,
        double ServerExecutionMs, double PoolRentMs, double ClientRemainderMs, double RollbackMs, double EmptyReadMs, double PlanningMs,
        double ReadP95Ms);

    // The comparison harness reads through a plain data source; the library's dispatch settings skip the session reset. The
    // third arm (plan 2026-11-14 item 3) reads whole rows through a 64 KiB read buffer instead of streaming each payload.
    private static readonly (string Name, bool DispatchSettings, bool Buffered)[] Arms =
    [
        ("plain", false, false),
        ("UseOutboxDispatchSettings", true, false),
        ("UseOutboxDispatchSettings, 64 KiB read buffer, Default behavior", true, true),
    ];

    internal static async Task Run(NpgsqlDataSource admin, int typeId, int iterations, string output, int payloadBytes = 512, int batchSize = 1)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(iterations);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(payloadBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
        await Program.Sql(admin, "TRUNCATE outbox.outbox_messages");
        await using (var insert = admin.CreateCommand(OutboxLayoutSql.Single.Insert))
        {
            var id = new NpgsqlParameter<Guid>();
            insert.Parameters.Add(id);
            insert.Parameters.Add(new NpgsqlParameter<int> { TypedValue = typeId });
            insert.Parameters.Add(new NpgsqlParameter<short> { TypedValue = (short)OutboxContentFormat.Json });
            insert.Parameters.Add(new NpgsqlParameter<short> { TypedValue = (short)OutboxContentEncoding.None });
            insert.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = DBNull.Value });
            insert.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = DBNull.Value });
            // Random, so a payload above 2 KB is stored out of line, as an incompressible one would be.
            insert.Parameters.Add(new NpgsqlParameter<byte[]> { TypedValue = RandomNumberGenerator.GetBytes(payloadBytes) });
            insert.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = DBNull.Value });
            for (var i = 0; i < batchSize; i++)
            {
                id.TypedValue = OutboxMessageIds.New();
                await insert.ExecuteNonQueryAsync();
            }
        }
        await Program.Sql(admin, "ANALYZE outbox.outbox_messages");

        var rows = new List<Row>();
        foreach (var (name, dispatchSettings, buffered) in Arms)
        {
            var builder = new NpgsqlDataSourceBuilder(Program.ConnectionString);
            builder.ConnectionStringBuilder.ApplicationName = "outbox-tuning-read-split";
            if (dispatchSettings) builder.UseOutboxDispatchSettings(concurrentBatches: 1, OutboxDispatchConnections.Pooled);
            if (buffered) builder.ConnectionStringBuilder.ReadBufferSize = LargeReadBuffer;
            await using var source = builder.Build();
            using var store = new NpgsqlPooledOutboxStore(source)
            {
                ReadBehavior = buffered ? CommandBehavior.Default : CommandBehavior.SequentialAccess,
            };
            double[] read = new double[iterations], rollback = new double[iterations], roundTrip = new double[iterations],
                execution = new double[iterations], planning = new double[iterations], rent = new double[iterations],
                empty = new double[iterations];

            // The read as the dispatcher sees it, and the rollback that returns an unsaved batch's rows.
            for (var i = -Warmups; i < iterations; i++)
            {
                var start = Stopwatch.GetTimestamp();
                var batch = await store.ReadBatchAsync(batchSize);
                var readMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                if (batch.Messages.Count != batchSize) ThrowHelper.ThrowInvalidOperationException($"The read claimed {batch.Messages.Count} of {batchSize} rows.");
                start = Stopwatch.GetTimestamp();
                await batch.DisposeAsync();
                if (i >= 0) (read[i], rollback[i]) = (readMs, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            }

            // A read that finds nothing: another transaction holds every row, so the claim skips them all. The pooled store
            // returns before its rollback has finished.
            await using (var locker = await admin.OpenConnectionAsync())
            await using (var holding = await locker.BeginTransactionAsync())
            {
                await using (var lockAll = new NpgsqlCommand("SELECT id FROM outbox.outbox_messages FOR UPDATE", locker, holding))
                    await lockAll.ExecuteNonQueryAsync();
                for (var i = -Warmups; i < iterations; i++)
                {
                    var start = Stopwatch.GetTimestamp();
                    var batch = await store.ReadBatchAsync(batchSize);
                    var emptyMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    if (batch.Messages.Count != 0) ThrowHelper.ThrowInvalidOperationException("A read claimed a row that another transaction holds.");
                    await batch.DisposeAsync();
                    if (i >= 0) empty[i] = emptyMs;
                }
            }

            for (var i = -Warmups; i < iterations; i++)
            {
                var start = Stopwatch.GetTimestamp();
                await using (await source.OpenConnectionAsync()) { }
                if (i >= 0) rent[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            }

            await using var connection = await source.OpenConnectionAsync();
            await using (var nothing = new NpgsqlCommand("SELECT 1", connection))
            {
                await nothing.PrepareAsync();
                for (var i = -Warmups; i < iterations; i++)
                {
                    var start = Stopwatch.GetTimestamp();
                    await nothing.ExecuteScalarAsync();
                    if (i >= 0) roundTrip[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                }
            }

            // The server's own clock for the claim. EXPLAIN's instrumentation makes it an upper bound, and it plans every time,
            // which the store's prepared statement does not, so planning is reported apart.
            await using (var explain = new NpgsqlCommand("EXPLAIN (ANALYZE, TIMING OFF, FORMAT JSON) " + OutboxLayoutSql.Single.FreshRead, connection))
            {
                explain.Parameters.Add(new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer, TypedValue = batchSize });
                for (var i = -Warmups; i < iterations; i++)
                {
                    await using var transaction = await connection.BeginTransactionAsync();
                    explain.Transaction = transaction;
                    using var plan = JsonDocument.Parse((string)(await explain.ExecuteScalarAsync())!);
                    await transaction.RollbackAsync();
                    if (i < 0) continue;
                    execution[i] = plan.RootElement[0].GetProperty("Execution Time").GetDouble();
                    planning[i] = plan.RootElement[0].GetProperty("Planning Time").GetDouble();
                }
            }

            double readMedian = Median(read), tripMedian = Median(roundTrip), executionMedian = Median(execution), rentMedian = Median(rent);
            rows.Add(new Row(name, payloadBytes, batchSize, iterations, readMedian, tripMedian, executionMedian, rentMedian,
                readMedian - tripMedian - executionMedian - rentMedian, Median(rollback), Median(empty), Median(planning), Percentile(read, 0.95)));
        }

        Directory.CreateDirectory(output);
        await File.WriteAllTextAsync(Path.Combine(output, "read-split.json"), JsonSerializer.Serialize(rows, new JsonSerializerOptions { WriteIndented = true }));
        var report = Report(rows);
        await File.WriteAllTextAsync(Path.Combine(output, "read-split.md"), report);
        Console.WriteLine(report);
    }

    private static string Report(List<Row> rows)
    {
        static string Ms(double value) => value.ToString("0.000", CultureInfo.InvariantCulture);
        var md = new StringBuilder();
        md.AppendLine($"# A read of {rows[0].Batch} x {rows[0].PayloadBytes} B, split (medians, ms)").AppendLine();
        md.AppendLine("| Data source | Read | Empty round trip | Claim on the server | Pool rent and return | Client remainder | Rollback on dispose | Empty read | Read p95 |");
        md.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|");
        foreach (var row in rows)
            md.AppendLine($"| {row.DataSource} | {Ms(row.ReadMs)} | {Ms(row.RoundTripMs)} | {Ms(row.ServerExecutionMs)} | {Ms(row.PoolRentMs)} | {Ms(row.ClientRemainderMs)} | {Ms(row.RollbackMs)} | {Ms(row.EmptyReadMs)} | {Ms(row.ReadP95Ms)} |");
        md.AppendLine();
        md.AppendLine("- Read: `ReadBatchAsync` on the pooled store, its rows waiting. It is one round trip: BEGIN and the claim travel together.");
        md.AppendLine("- Empty round trip: a prepared `SELECT 1` on an open connection, so network, protocol and the server's fixed cost per statement.");
        md.AppendLine("- Claim on the server: `Execution Time` of `EXPLAIN (ANALYZE, TIMING OFF)` on the claim statement, an upper bound. Its planning time is in the JSON; the store's prepared statement does not pay it.");
        md.AppendLine("- Pool rent and return: opening and disposing a pooled connection, no statement.");
        md.AppendLine("- Client remainder: read minus the three parts above, so binding, reading the rows and the batch object. Medians do not add up exactly.");
        md.AppendLine("- Rollback on dispose: the second round trip a batch pays when it is disposed without a save.");
        md.AppendLine("- Empty read: `ReadBatchAsync` while another transaction holds every row. The pooled store returns before its rollback, which finishes in the background.");
        md.AppendLine("- The third data source reads with `CommandBehavior.Default` through a 64 KiB read buffer, so a row up to that size arrives whole instead of streamed. The store's read behavior is internal, not an option.");
        return md.ToString();
    }

    private static double Median(double[] values) => Percentile(values, 0.5);

    private static double Percentile(double[] values, double fraction)
    {
        var sorted = (double[])values.Clone();
        Array.Sort(sorted);
        return sorted[Math.Min(sorted.Length - 1, (int)(sorted.Length * fraction))];
    }
}
