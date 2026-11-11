using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Princz.Outbox.Outbox.Storage;
using Princz.Outbox.Serialization;
using Princz.Outbox.Utils;

namespace Outbox.Tuning;

/// <summary>
/// Plan 2026-11-11 item D1: where the time of a one-message read goes. It times the store's read as the dispatcher calls it,
/// then prices its parts against the same server: an empty round trip, the claim as the server times it, renting a
/// connection, and the rollback that ends an unsaved batch. What is left of the read is client work on the row.
/// Run it on a quiet host: <c>--read-split --iterations 2000 --output dir</c>.
/// </summary>
internal static class ReadSplit
{
    private const int Warmups = 200;

    private sealed record Row(string DataSource, int Iterations, double ReadMs, double RoundTripMs, double ServerExecutionMs,
        double PoolRentMs, double ClientRemainderMs, double RollbackMs, double PlanningMs, double ReadP95Ms);

    internal static async Task Run(NpgsqlDataSource admin, int typeId, int iterations, string output)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(iterations);
        await Program.Sql(admin, "TRUNCATE outbox.outbox_messages");
        await using (var insert = admin.CreateCommand(OutboxLayoutSql.Single.Insert))
        {
            insert.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = OutboxMessageIds.New() });
            insert.Parameters.Add(new NpgsqlParameter<int> { TypedValue = typeId });
            insert.Parameters.Add(new NpgsqlParameter<short> { TypedValue = (short)OutboxContentFormat.Json });
            insert.Parameters.Add(new NpgsqlParameter<short> { TypedValue = (short)OutboxContentEncoding.None });
            insert.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = DBNull.Value });
            insert.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = DBNull.Value });
            insert.Parameters.Add(new NpgsqlParameter<byte[]> { TypedValue = new byte[512] });
            await insert.ExecuteNonQueryAsync();
        }
        await Program.Sql(admin, "ANALYZE outbox.outbox_messages");

        var rows = new List<Row>();
        // The comparison harness reads through a plain data source; the library's dispatch settings skip the session reset.
        foreach (var dispatchSettings in new[] { false, true })
        {
            var builder = new NpgsqlDataSourceBuilder(Program.ConnectionString);
            builder.ConnectionStringBuilder.ApplicationName = "outbox-tuning-read-split";
            if (dispatchSettings) builder.UseOutboxDispatchSettings(concurrentBatches: 1, OutboxDispatchConnections.Pooled);
            await using var source = builder.Build();
            using var store = new NpgsqlPooledOutboxStore(source);
            double[] read = new double[iterations], rollback = new double[iterations], roundTrip = new double[iterations],
                execution = new double[iterations], planning = new double[iterations], rent = new double[iterations];

            // The read as the dispatcher sees it, and the rollback that returns an unsaved batch's row.
            for (var i = -Warmups; i < iterations; i++)
            {
                var start = Stopwatch.GetTimestamp();
                var batch = await store.ReadBatchAsync(1);
                var readMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                if (batch.Messages.Count != 1) throw new InvalidOperationException("The read did not claim the one row.");
                start = Stopwatch.GetTimestamp();
                await batch.DisposeAsync();
                if (i >= 0) (read[i], rollback[i]) = (readMs, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            }

            for (var i = -Warmups; i < iterations; i++)
            {
                var start = Stopwatch.GetTimestamp();
                await using (await source.OpenConnectionAsync()) { }
                if (i >= 0) rent[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            }

            await using var connection = await source.OpenConnectionAsync();
            await using (var empty = new NpgsqlCommand("SELECT 1", connection))
            {
                await empty.PrepareAsync();
                for (var i = -Warmups; i < iterations; i++)
                {
                    var start = Stopwatch.GetTimestamp();
                    await empty.ExecuteScalarAsync();
                    if (i >= 0) roundTrip[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                }
            }

            // The server's own clock for the claim. EXPLAIN's instrumentation makes it an upper bound, and it plans every time,
            // which the store's prepared statement does not, so planning is reported apart.
            await using (var explain = new NpgsqlCommand("EXPLAIN (ANALYZE, TIMING OFF, FORMAT JSON) " + OutboxLayoutSql.Single.FreshRead, connection))
            {
                explain.Parameters.Add(new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer, TypedValue = 1 });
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
            rows.Add(new Row(dispatchSettings ? "UseOutboxDispatchSettings" : "plain", iterations, readMedian, tripMedian, executionMedian, rentMedian,
                readMedian - tripMedian - executionMedian - rentMedian, Median(rollback), Median(planning), Percentile(read, 0.95)));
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
        md.AppendLine("# One-message read, split (medians, ms)").AppendLine();
        md.AppendLine("| Data source | Read | Empty round trip | Claim on the server | Pool rent and return | Client remainder | Rollback on dispose | Read p95 |");
        md.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|");
        foreach (var row in rows)
            md.AppendLine($"| {row.DataSource} | {Ms(row.ReadMs)} | {Ms(row.RoundTripMs)} | {Ms(row.ServerExecutionMs)} | {Ms(row.PoolRentMs)} | {Ms(row.ClientRemainderMs)} | {Ms(row.RollbackMs)} | {Ms(row.ReadP95Ms)} |");
        md.AppendLine();
        md.AppendLine("- Read: `ReadBatchAsync(1)` on the pooled store, one row waiting. It is one round trip: BEGIN and the claim travel together.");
        md.AppendLine("- Empty round trip: a prepared `SELECT 1` on an open connection, so network, protocol and the server's fixed cost per statement.");
        md.AppendLine("- Claim on the server: `Execution Time` of `EXPLAIN (ANALYZE, TIMING OFF)` on the claim statement, an upper bound. Its planning time is in the JSON; the store's prepared statement does not pay it.");
        md.AppendLine("- Pool rent and return: opening and disposing a pooled connection, no statement.");
        md.AppendLine("- Client remainder: read minus the three parts above, so binding, reading the row and the batch object. Medians do not add up exactly.");
        md.AppendLine("- Rollback on dispose: the second round trip a batch pays when it is disposed without a save.");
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
