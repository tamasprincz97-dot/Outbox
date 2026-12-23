// E24: real prepared DELETEs, one transaction per batch, no application tables.
using System.Diagnostics;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

var count = args.Length > 0 ? int.Parse(args[0]) : 100_000;
var rounds = args.Length > 1 ? int.Parse(args[1]) : 3;
if (count < 10_000 || count % 1000 != 0 || rounds < 1)
    throw new ArgumentException("Expected a multiple of 1000 >= 10000 and positive rounds.");
var settings = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("OUTBOX_COMPARISON_CONNECTION")
    ?? throw new ArgumentException("Set OUTBOX_COMPARISON_CONNECTION to a disposable server."))
    { Pooling = false, Database = "postgres" };
await using var admin = new NpgsqlConnection(settings.ConnectionString);
await admin.OpenAsync();
settings.Database = "purge_" + Guid.NewGuid().ToString("N");
await Execute(admin, $"CREATE DATABASE {settings.Database}");
try
{
    await using var db = new NpgsqlConnection(settings.ConnectionString);
    await db.OpenAsync();
    await Execute(db, """
        CREATE EXTENSION pg_stat_statements;
        CREATE SCHEMA outbox;
        CREATE TABLE outbox.inbox_messages (
            processed_on_utc timestamptz NOT NULL, message_id uuid NOT NULL, consumer_id integer NOT NULL,
            PRIMARY KEY (message_id, consumer_id)) WITH (autovacuum_enabled = false);
        CREATE INDEX ix_processed ON outbox.inbox_messages(processed_on_utc);
        """);
    foreach (var arm in Enum.GetValues<Arm>())
        await Check(db, settings.ConnectionString, arm);
    Console.Error.WriteLine("All three arms passed contention, cutoff, tie, cancellation and restart checks.");
    for (var round = 0; round < rounds; round++)
    foreach (var forceIndex in new[] { false, true })
    for (var offset = 0; offset < 3; offset++)
    {
        var arm = (Arm)((round + offset) % 3);
        await Execute(db, forceIndex ? "SET enable_seqscan = off" : "RESET enable_seqscan");
        await Execute(db, $"""
            TRUNCATE outbox.inbox_messages;
            INSERT INTO outbox.inbox_messages
            SELECT timestamptz '2026-01-01 UTC' - (({count} - n + 1) * interval '1 ms'), md5(n::text)::uuid, 1
            FROM generate_series(1, {count * 2}) n;
            ANALYZE outbox.inbox_messages;
            """);
        var before = await Stats(db);
        var elapsed = Stopwatch.StartNew();
        var deleted = await Purge(db, arm, 1000);
        elapsed.Stop();
        var after = await Stats(db);
        if (deleted != count || after.calls - before.calls != count / 1000 + 1)
            throw new InvalidOperationException("Batch counts disagree.");
        await AssertRemaining(db, count, 0);
        Console.WriteLine(JsonSerializer.Serialize(new { round = round + 1, forceIndex, arm = arm.ToString(),
            deleted, ms = elapsed.Elapsed.TotalMilliseconds, buffers = after.buffers - before.buffers,
            tempWrites = after.temp - before.temp, resultRows = arm switch
            {
                Arm.Current => 0, Arm.Rows => count, _ => count / 1000 + 1
            } }));
    }
}
finally
{
    await Execute(admin, $"DROP DATABASE {settings.Database}");
}

static async Task Execute(NpgsqlConnection db, string sql)
{
    await using var cmd = new NpgsqlCommand(sql, db);
    await cmd.ExecuteNonQueryAsync();
}

static async Task<(long calls, long buffers, long temp)> Stats(NpgsqlConnection db)
{
    await using var cmd = new NpgsqlCommand("""
        SELECT coalesce(sum(calls),0)::bigint, coalesce(sum(shared_blks_hit+shared_blks_read),0)::bigint,
               coalesce(sum(temp_blks_written),0)::bigint
        FROM pg_stat_statements WHERE dbid = (SELECT oid FROM pg_database WHERE datname=current_database())
            AND query LIKE 'WITH picked AS MATERIALIZED%'
        """, db);
    await using var rows = await cmd.ExecuteReaderAsync();
    await rows.ReadAsync();
    return (rows.GetInt64(0), rows.GetInt64(1), rows.GetInt64(2));
}

static async Task<int> Purge(NpgsqlConnection db, Arm arm, int size, Func<Task>? afterFirst = null,
    CancellationToken ct = default)
{
    const string pick = "WITH picked AS MATERIALIZED (SELECT ctid FROM outbox.inbox_messages " +
        "WHERE processed_on_utc < $1 ";
    const string delete = "DELETE FROM outbox.inbox_messages i USING picked WHERE i.ctid = picked.ctid";
    var sql = pick + (arm == Arm.Current ? "" : "AND processed_on_utc >= $3 ORDER BY processed_on_utc ") +
        "LIMIT $2 FOR UPDATE SKIP LOCKED) " + (arm switch
        {
            Arm.Current => delete,
            Arm.Rows => delete + " RETURNING i.processed_on_utc",
            _ => ", deleted AS (" + delete + " RETURNING i.processed_on_utc) " +
                 "SELECT count(*)::int, max(processed_on_utc) FROM deleted"
        });
    await using var cmd = new NpgsqlCommand(sql, db);
    cmd.Parameters.AddWithValue(NpgsqlDbType.TimestampTz, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
    cmd.Parameters.AddWithValue(size);
    // Pass-local bound. Equal timestamps can span many batches, even with no change of maximum.
    var lower = new NpgsqlParameter<DateTime> { NpgsqlDbType = NpgsqlDbType.TimestampTz, TypedValue = DateTime.MinValue };
    if (arm != Arm.Current) cmd.Parameters.Add(lower);
    await cmd.PrepareAsync(ct);
    var total = 0;
    while (true)
    {
        ct.ThrowIfCancellationRequested();
        var deleted = 0;
        if (arm == Arm.Current) deleted = await cmd.ExecuteNonQueryAsync(ct);
        else
        {
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (arm == Arm.Rows)
            {
                while (await reader.ReadAsync(ct))
                {
                    var stamp = reader.GetDateTime(0);
                    if (stamp > lower.TypedValue) lower.TypedValue = stamp;
                    deleted++;
                }
            }
            else
            {
                if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("Missing count");
                deleted = reader.GetInt32(0);
                if (deleted > 0) lower.TypedValue = reader.GetDateTime(1);
            }
        }
        total += deleted;
        if (deleted < size) return total;
        if (total == size && afterFirst != null) await afterFirst();
    }
}

static async Task AssertRemaining(NpgsqlConnection db, int retained, int expired)
{
    await using var cmd = new NpgsqlCommand("""
        SELECT count(*) FILTER (WHERE processed_on_utc >= '2026-01-01 UTC'),
               count(*) FILTER (WHERE processed_on_utc < '2026-01-01 UTC') FROM outbox.inbox_messages
        """, db);
    await using var reader = await cmd.ExecuteReaderAsync();
    await reader.ReadAsync();
    if (reader.GetInt64(0) != retained || reader.GetInt64(1) != expired)
        throw new InvalidOperationException("Incorrect remaining cohort");
}

static async Task Check(NpgsqlConnection db, string connectionString, Arm arm)
{
    await using var other = new NpgsqlConnection(connectionString);
    await other.OpenAsync();
    await Execute(db, """
        TRUNCATE outbox.inbox_messages;
        INSERT INTO outbox.inbox_messages SELECT '2025-12-01 UTC', gen_random_uuid(), n FROM generate_series(1, 31) n;
        INSERT INTO outbox.inbox_messages VALUES ('2025-10-01 UTC', gen_random_uuid(), 0),
            ('2026-01-01 UTC', gen_random_uuid(), 0);
        """);
    await using (var locked = await other.BeginTransactionAsync())
    {
        await Execute(other, "SELECT * FROM outbox.inbox_messages ORDER BY processed_on_utc LIMIT 1 FOR UPDATE");
        if (await Purge(db, arm, 10) != 31) throw new InvalidOperationException("Locked row or ties");
        await locked.RollbackAsync();
    }
    if (await Purge(db, arm, 10) != 1) throw new InvalidOperationException("Skipped oldest");
    await Execute(db, "INSERT INTO outbox.inbox_messages SELECT '2025-11-01 UTC', gen_random_uuid(), n FROM generate_series(1, 50) n");
    await using (var late = await other.BeginTransactionAsync())
    {
        await Execute(other, "INSERT INTO outbox.inbox_messages VALUES ('2025-09-01 UTC', gen_random_uuid(), 0)");
        var removed = await Purge(db, arm, 10, () => late.CommitAsync());
        if (removed + await Purge(db, arm, 10) != 51) throw new InvalidOperationException("Late commit");
    }
    await Execute(db, "INSERT INTO outbox.inbox_messages SELECT '2025-11-01 UTC', gen_random_uuid(), n FROM generate_series(1, 210) n");
    using var cancel = new CancellationTokenSource();
    try
    {
        await Purge(db, arm, 10, cancel.CancelAsync, cancel.Token);
        throw new InvalidOperationException("Expected cancellation");
    }
    catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
    await AssertRemaining(db, 1, 200);
    var counts = await Task.WhenAll(Purge(db, arm, 10), Purge(other, arm, 10));
    if (counts.Sum() != 200) throw new InvalidOperationException("Concurrent deletes");
    await AssertRemaining(db, 1, 0);
}

enum Arm { Current, Rows, Aggregate }
