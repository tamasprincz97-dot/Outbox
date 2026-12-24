// E25: does the resume position of the inbox purge help on an aged table without hurting small passes or live claims?
// Previous is the statement and loop before the change; Store is the library's own purge. Control runs the same code as Previous,
// so the difference between the two is the noise of the live scenario. Started by run.sh.
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;
using Princz.Outbox;
using Princz.Outbox.Persistence.Npgsql;

const string expected = "Expected: <small|half|large|ties|aged|live> <single|split>";
const int batchSize = 1000;
const int warmClaims = 400;
const int claimConnections = 4;
const string previousSql = "WITH picked AS MATERIALIZED (SELECT ctid FROM outbox.inbox_messages " +
    "WHERE processed_on_utc < $1 LIMIT $2 FOR UPDATE SKIP LOCKED) " +
    "DELETE FROM outbox.inbox_messages i USING picked WHERE i.ctid = picked.ctid";
// Row n (from 0) is processed n ms after the start, rounded down to a multiple of 'tie'. Pass p expires the next 'expired' rows.
const string insertRows = """
    INSERT INTO outbox.inbox_messages (processed_on_utc, message_id, consumer_id)
    SELECT timestamptz '2026-01-01 00:00Z' + n / $3 * $3 * interval '1 ms', gen_random_uuid(), 25
    FROM generate_series($1, $2 - 1) n ORDER BY CASE WHEN $3 > 1 THEN random() ELSE n END
    """;

if (args.Length != 2) throw new ArgumentException(expected);
var scenario = args[0];
var (rows, expired, tie, passes) = scenario switch
{
    "small" => (1_000_000, 10_000, 1, 1),
    "half" => (1_000_000, 500_000, 1, 1),
    "large" => (1_000_000, 900_000, 1, 1),
    "ties" => (1_000_000, 500_000, 5_000, 1),
    "aged" => (1_500_000, 300_000, 1, 4),
    "live" => (1_000_000, 500_000, 1, 1),
    _ => throw new ArgumentException(expected),
};
var (layout, schemaFile) = args[1] switch
{
    "single" => (OutboxStorageLayout.SingleTable, "outbox.sql"),
    "split" => (OutboxStorageLayout.Split, "outbox-split.sql"),
    _ => throw new ArgumentException(expected),
};
rows = Setting("ROWS", rows);
expired = Setting("EXPIRED", expired);
var rounds = Setting("ROUNDS", 5);
var rate = Setting("RATE", 500);
if ((long)expired * passes > rows || expired % tie != 0)
    throw new ArgumentException($"{scenario}: EXPIRED must be a multiple of {tie}, and {passes} x EXPIRED at most ROWS");
var live = scenario == "live";
var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
var nothing = start.AddYears(-1);

var server = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("OUTBOX_COMPARISON_CONNECTION")
    ?? throw new InvalidOperationException("Select a disposable PostgreSQL server")) { Database = "postgres", CommandTimeout = 300 };
await using var admin = NpgsqlDataSource.Create(server.ConnectionString);
var template = "purge_" + Guid.NewGuid().ToString("N");
await ExecuteAsync(admin, $"CREATE DATABASE {template}");
await using (var db = Connect(template, 1))
{
    // ReadAllText drops the BOM.
    await ExecuteAsync(db, await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, schemaFile)));
    await ExecuteAsync(db, "CREATE EXTENSION pg_stat_statements");
    // Vacuum timing would differ from run to run and hit random arms.
    await ExecuteAsync(db, "ALTER TABLE outbox.inbox_messages SET (autovacuum_enabled = false)");
    await ExecuteAsync(db, insertRows, 0, rows, tie);
    await ExecuteAsync(db, "VACUUM (FREEZE, ANALYZE) outbox.inbox_messages");
}

Arm[] arms = live ? [Arm.None, Arm.Previous, Arm.Store, Arm.Control] : [Arm.Previous, Arm.Store];
var storeSql = "";
// Round 0 warms up the runtime and is not reported.
for (var round = 0; round <= rounds; round++)
    for (var order = 0; order < arms.Length; order++)
        await RunAsync(round, order + 1, arms[(round + order) % arms.Length]);
await ExplainAsync(previousSql);
await ExplainAsync(storeSql);
await ExecuteAsync(admin, $"DROP DATABASE {template} WITH (FORCE)");

async Task RunAsync(int round, int order, Arm arm)
{
    var database = await CloneAsync();
    await using (var purge = Connect(database, 1))
    await using (var probe = Connect(database, 1))
    await using (var store = new NpgsqlPooledOutboxStore(purge) { Layout = layout })
    await using (var claimSource = Connect(database, claimConnections))
    await using (var inbox = new ServiceCollection().AddNpgsqlInboxServices(claimSource).BuildServiceProvider())
    {
        // Opens the connection, detects the layout and prepares the store's statements before the clock starts.
        await store.PurgeAsync(nothing, nothing, nothing, batchSize);
        var ids = new List<Guid>();
        if (live) ids.AddRange((await ClaimAsync(inbox, warmClaims, 4 * rate)).Ids);
        var inserted = 0;
        for (var pass = 1; pass <= passes; pass++)
        {
            if (pass > 1)
            {
                var added = expired / 10;
                await ExecuteAsync(probe, insertRows, rows + inserted, rows + inserted + added, tie);
                inserted += added;
                // Production analyzes the table. With the statistics of the template the planner overestimates the expired share in
                // later passes and Previous switches to a sequential scan. ANALYZE leaves the dead entries in place.
                await ExecuteAsync(probe, "ANALYZE outbox.inbox_messages");
            }
            var cutoff = start.AddMilliseconds((long)expired * pass);
            var before = await StatsAsync(probe);
            var claims = live ? ClaimAsync(inbox, rate * (round == 0 ? 1 : 6), rate) : null;
            var clock = Stopwatch.GetTimestamp();
            double emptyMs = 0;
            var deleted = 0;
            if (arm is Arm.Previous or Arm.Control)
            {
                // The store's purge also runs the two outbox purges, here on empty tables. Previous makes the same call with
                // cutoffs that match nothing, so both arms pay for it; emptyMs reports it (it includes one empty inbox batch).
                await store.PurgeAsync(nothing, nothing, nothing, batchSize);
                emptyMs = Stopwatch.GetElapsedTime(clock).TotalMilliseconds;
                deleted = await PurgePreviousAsync(purge, cutoff);
            }
            else if (arm == Arm.Store)
            {
                deleted = (await store.PurgeAsync(nothing, nothing, cutoff, batchSize)).Inbox;
            }
            var ms = arm == Arm.None ? 0 : Stopwatch.GetElapsedTime(clock).TotalMilliseconds;
            // Otherwise the server may report the scans and the deleted rows only seconds later.
            await ExecuteAsync(purge, "SELECT pg_stat_force_next_flush()");
            var after = await StatsAsync(probe);
            if (deleted != (arm == Arm.None ? 0 : expired)) throw new InvalidOperationException($"{arm}, pass {pass}: deleted {deleted}");
            if (arm == Arm.Store && !(storeSql = after.Sql).Contains("$3", StringComparison.Ordinal))
                throw new InvalidOperationException("The store's inbox purge has no resume position; there is nothing to compare");
            double[] latency = [];
            if (claims is not null)
            {
                var made = await claims;
                ids.AddRange(made.Ids);
                // Only the claims that were due while the pass ran; the others measure an idle table. None has no pass and keeps all.
                latency = arm == Arm.None ? made.Ms : made.Ms[..Math.Min(made.Ms.Length, (int)Math.Ceiling(ms * rate / 1000))];
                Array.Sort(latency);
            }
            if (round == 0) continue;
            double? Percentile(double p) => live ? Math.Round(latency[(int)Math.Ceiling(p * latency.Length) - 1], 3) : null;
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                scenario, layout = args[1], round, order, arm = arm.ToString(), pass, rows, expired, deleted,
                ms = Math.Round(ms, 1), emptyMs = Math.Round(emptyMs, 2),
                buffersPerRow = deleted == 0 ? 0 : Math.Round((after.Buffers - before.Buffers) / (double)deleted, 2),
                walBytes = after.Wal - before.Wal, tempBlocks = after.Temp - before.Temp, deadBefore = before.Dead,
                seqScans = after.SeqScans - before.SeqScans,
                claims = latency.Length, claimP50Ms = Percentile(.50), claimP95Ms = Percentile(.95), claimP99Ms = Percentile(.99), claimMaxMs = Percentile(1),
            }));
        }

        // Only after the last pass: a scan of the table between passes would prune it and change what the next pass measures.
        await using var verify = probe.CreateCommand("""
            SELECT count(*), count(*) FILTER (WHERE processed_on_utc < $1), count(*) FILTER (WHERE message_id = ANY($2))
            FROM outbox.inbox_messages
            """);
        verify.Parameters.AddWithValue(arm == Arm.None ? start : start.AddMilliseconds((long)expired * passes));
        verify.Parameters.AddWithValue(ids.ToArray());
        await using var reader = await verify.ExecuteReaderAsync();
        await reader.ReadAsync();
        var (left, late, markers) = (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2));
        if (left != rows + inserted + ids.Count - (arm == Arm.None ? 0L : (long)expired * passes) || late != 0 || markers != ids.Count)
            throw new InvalidOperationException($"{arm}: {left} rows left, {late} of them expired, {markers} of {ids.Count} markers");
    }
    await ExecuteAsync(admin, $"DROP DATABASE {database} WITH (FORCE)");
}

static async Task<int> PurgePreviousAsync(NpgsqlDataSource source, DateTime cutoff)
{
    await using var connection = await source.OpenConnectionAsync();
    await using var command = new NpgsqlCommand(previousSql, connection);
    command.Parameters.Add(new NpgsqlParameter<DateTime> { NpgsqlDbType = NpgsqlDbType.TimestampTz, TypedValue = cutoff });
    command.Parameters.Add(new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer, TypedValue = batchSize });
    await command.PrepareAsync();
    int total = 0, deleted;
    do total += deleted = await command.ExecuteNonQueryAsync();
    while (deleted == batchSize);
    return total;
}

// Open loop: claim i is due at i / perSecond whether or not the earlier ones are done, and its time counts from then.
static async Task<(Guid[] Ids, double[] Ms)> ClaimAsync(IServiceProvider inbox, int count, int perSecond)
{
    var ids = new Guid[count];
    var ms = new double[count];
    var next = -1;
    var begin = Stopwatch.GetTimestamp();
    await Task.WhenAll(Enumerable.Range(0, claimConnections).Select(_ => Task.Run(async () =>
    {
        await using var scope = inbox.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<IInboxRepository>();
        for (int i; (i = Interlocked.Increment(ref next)) < count;)
        {
            var due = i * 1000.0 / perSecond;
            // A timer can be more than a millisecond late, so the last two are spent yielding.
            var wait = due - Stopwatch.GetElapsedTime(begin).TotalMilliseconds - 2;
            if (wait >= 1) await Task.Delay((int)wait);
            while (Stopwatch.GetElapsedTime(begin).TotalMilliseconds < due) await Task.Yield();
            ids[i] = Guid.CreateVersion7();
            await using (var session = await repository.BeginProcessingAsync(ids[i], 25)
                ?? throw new InvalidOperationException("A new message was reported as a duplicate"))
                await session.CommitAsync();
            ms[i] = Stopwatch.GetElapsedTime(begin).TotalMilliseconds - due;
        }
    })));
    return (ids, ms);
}

// Plans of one arm's statement in the first pass, on a clone of its own. PREPARE and EXECUTE on one connection go through the server's plan
// cache like the store's prepared statement, so a switch to the generic plan after five executions shows here too.
async Task ExplainAsync(string sql)
{
    var resumes = sql.Contains("$3", StringComparison.Ordinal);
    var database = await CloneAsync();
    await using (var db = Connect(database, 1))
    await using (var connection = await db.OpenConnectionAsync())
    {
        async Task PurgeAsync(string prefix, DateTime cutoff, string from)
        {
            await using var command = new NpgsqlCommand($"{prefix}EXECUTE purge('{cutoff:O}', {batchSize}{(resumes ? $", '{from}'" : "")})", connection);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                if (prefix.Length > 0) Console.Error.WriteLine(reader.GetString(0));
        }

        await using (var prepare = new NpgsqlCommand($"PREPARE purge(timestamptz, int{(resumes ? ", timestamptz" : "")}) AS {sql}", connection))
            await prepare.ExecuteNonQueryAsync();
        await PurgeAsync("", nothing, "-infinity");
        var last = expired / batchSize + 1;
        for (var batch = 1; batch <= last; batch++)
        {
            var explain = batch == 1 || batch == (last + 1) / 2 || batch == last;
            if (explain) Console.Error.WriteLine($"-- {scenario} {args[1]} {(resumes ? Arm.Store : Arm.Previous)}: batch {batch} of {last}");
            // EXPLAIN returns no deleted times, but the fixture tells where the batch before this one ended.
            var from = batch == 1 ? "-infinity" : $"{start.AddMilliseconds(((batch - 1) * batchSize - 1) / tie * tie):O}";
            await PurgeAsync(explain ? "EXPLAIN (ANALYZE, BUFFERS) " : "", start.AddMilliseconds(expired), from);
        }
    }
    await ExecuteAsync(admin, $"DROP DATABASE {database} WITH (FORCE)");
}

async Task<string> CloneAsync()
{
    var database = "purge_" + Guid.NewGuid().ToString("N");
    await ExecuteAsync(admin, $"CREATE DATABASE {database} TEMPLATE {template} STRATEGY file_copy");
    return database;
}

NpgsqlDataSource Connect(string database, int connections) => NpgsqlDataSource.Create(
    new NpgsqlConnectionStringBuilder(server.ConnectionString) { Database = database, MaxPoolSize = connections });

static async Task ExecuteAsync(NpgsqlDataSource source, string sql, params int[] values)
{
    await using var command = source.CreateCommand(sql);
    foreach (var value in values) command.Parameters.AddWithValue(value);
    await command.ExecuteNonQueryAsync();
}

static async Task<(long Wal, long Buffers, long Temp, long Dead, long SeqScans, string Sql)> StatsAsync(NpgsqlDataSource source)
{
    await using var command = source.CreateCommand("""
        SELECT coalesce(sum(wal_bytes), 0)::bigint, coalesce(sum(shared_blks_hit + shared_blks_read), 0)::bigint,
            coalesce(sum(temp_blks_written), 0)::bigint,
            (SELECT n_dead_tup FROM pg_stat_user_tables WHERE relid = 'outbox.inbox_messages'::regclass),
            (SELECT seq_scan FROM pg_stat_user_tables WHERE relid = 'outbox.inbox_messages'::regclass),
            coalesce(max(query) FILTER (WHERE query <> $1), $1)
        FROM pg_stat_statements WHERE dbid = (SELECT oid FROM pg_database WHERE datname = current_database())
            AND query LIKE 'WITH picked%DELETE FROM outbox.inbox_messages%'
        """);
    command.Parameters.AddWithValue(previousSql);
    await using var reader = await command.ExecuteReaderAsync();
    await reader.ReadAsync();
    return (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4), reader.GetString(5));
}

static int Setting(string name, int fallback) =>
    Environment.GetEnvironmentVariable(name) is not { Length: > 0 } text ? fallback
    : int.TryParse(text, out var value) && value > 0 ? value : throw new ArgumentException($"{name} must be a positive number");

enum Arm { None, Previous, Store, Control }
