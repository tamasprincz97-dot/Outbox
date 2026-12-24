// E19: time and allocation of one inbox claim, with and without a lock-wait limit, for one message and for a group.
// One connection at a time and no competing claim, so this is the cost of having the limit, not of reaching it.
// Usage: e19-inbox-lock-wait round claims groupSize label [arms, comma separated]; outbox.sql must sit beside the program.
// Default arms: one, one-limited, group, group-limited, which stop the clock after the claim and write no business row.
// Idea 11 adds three arms of one message each, timed from opening the connection to the completed commit:
//   handler     marker, one business insert and commit through the library: three round trips.
//   statement   the single statement of idea 11 (marker and business insert) with its own transaction: one round trip.
//   round-trip  SELECT 1 on a pooled connection: the time of one round trip, to read the other two against.
// Both writing arms then send the first 100 messages again (the statement sends each id twice in one call). The handler then
// sends one new id twice, the statement 16 new ids and the same 16 again in one call, with other order ids the second time.
// The check: the first delivery's order id is stored for every id, and no row is lost or doubled. For a network round trip,
// point OUTBOX_COMPARISON_CONNECTION at benchmarks/Outbox.Gates/delay_proxy.py.
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Princz.Outbox;
using Princz.Outbox.Persistence.Npgsql;

string[] allArms = ["one", "one-limited", "group", "group-limited", "handler", "statement", "round-trip"];
if (args.Length is not (4 or 5) || !int.TryParse(args[0], out var round) || round < 1 || !int.TryParse(args[1], out var claims) || claims < 100 ||
    !int.TryParse(args[2], out var groupSize) || groupSize < 2 || args.Length == 5 && args[4].Split(',').Except(allArms).Any())
    throw new ArgumentException($"Expected: round claims(>=100) groupSize(>=2) label [arms, some of {string.Join(',', allArms)}]");

const int warmup = 500;
const int consumer = 19;
var target = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("OUTBOX_COMPARISON_CONNECTION")
    ?? throw new InvalidOperationException("Select a disposable PostgreSQL server")) { Database = "postgres" };
await using var admin = new NpgsqlConnection(target.ConnectionString);
await admin.OpenAsync();
var database = "inbox_lock_wait_" + Guid.NewGuid().ToString("N");
await using var create = new NpgsqlCommand($"CREATE DATABASE {database}", admin);
await create.ExecuteNonQueryAsync();
try
{
    target.Database = database;
    await using var source = NpgsqlDataSource.Create(target.ConnectionString);
    await using (var schema = source.CreateCommand(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "outbox.sql"))))
        await schema.ExecuteNonQueryAsync();
    // No unique key, so a doubled business row shows in the check instead of failing the insert.
    await using (var business = source.CreateCommand("CREATE TABLE shipments (message_id uuid NOT NULL, order_id bigint NOT NULL)"))
        await business.ExecuteNonQueryAsync();
    (string Name, bool Group, TimeSpan? Limit)[] claimArms =
    [
        ("one", false, null), ("one-limited", false, TimeSpan.FromSeconds(5)),
        ("group", true, null), ("group-limited", true, TimeSpan.FromSeconds(5)),
    ];
    var arms = args.Length == 5 ? args[4].Split(',') : allArms[..4];
    if (round % 2 == 0) Array.Reverse(arms);
    foreach (var arm in arms)
    {
        if (claimArms.FirstOrDefault(a => a.Name == arm) is { Name: not null } claim)
            await MeasureAsync(source, arm, claim.Group ? groupSize : 1, claim.Limit);
        else
            await MeasureWriteAsync(source, arm);
    }
}
finally
{
    await using var drop = new NpgsqlCommand($"DROP DATABASE {database} WITH (FORCE)", admin);
    await drop.ExecuteNonQueryAsync();
}

async Task MeasureAsync(NpgsqlDataSource source, string arm, int size, TimeSpan? limit)
{
    await using (var truncate = source.CreateCommand("TRUNCATE outbox.inbox_messages")) await truncate.ExecuteNonQueryAsync();
    await using var provider = new ServiceCollection().AddNpgsqlInboxServices(source, limit).BuildServiceProvider();
    await using var scope = provider.CreateAsyncScope();
    var repository = scope.ServiceProvider.GetRequiredService<IInboxRepository>();
    var ids = Enumerable.Range(0, warmup + claims)
        .Select(_ => Enumerable.Range(0, size).Select(_ => Guid.CreateVersion7()).ToArray()).ToArray();
    var elapsed = new long[claims];
    long before = 0;
    for (var i = 0; i < warmup + claims; i++)
    {
        if (i == warmup) before = GC.GetTotalAllocatedBytes(precise: true);
        // The clock covers the pooled connection, BEGIN and the claim; the commit is the same in every arm.
        var start = Stopwatch.GetTimestamp();
        await using var session = size == 1
            ? await repository.BeginProcessingAsync(ids[i][0], consumer)
            : await repository.BeginBatchProcessingAsync(ids[i], consumer);
        if (i >= warmup) elapsed[i - warmup] = Stopwatch.GetTimestamp() - start;
        if (session is null) throw new InvalidOperationException($"{arm}: a new message was reported as a duplicate");
        await session.CommitAsync();
    }
    var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
    Array.Sort(elapsed);
    double Us(double p) => Math.Round(elapsed[(int)Math.Ceiling(p * claims) - 1] * 1e6 / Stopwatch.Frequency, 1);

    await using var verify = source.CreateCommand("SELECT count(*) FROM outbox.inbox_messages WHERE message_id = ANY($1)");
    verify.Parameters.AddWithValue(ids.SelectMany(static group => group).ToArray());
    if ((long)(await verify.ExecuteScalarAsync())! != (long)(warmup + claims) * size)
        throw new InvalidOperationException($"{arm}: wrong number of committed markers");
    Console.WriteLine(JsonSerializer.Serialize(new { round, revision = args[3], arm, size, warmup, claims,
        bytesPerClaim = allocated / claims, claimP50Us = Us(.50), claimP95Us = Us(.95), claimP99Us = Us(.99) }));
}

// Idea 11. The clock runs from opening the pooled connection to the completed commit (round-trip: to the reply).
async Task MeasureWriteAsync(NpgsqlDataSource source, string arm)
{
    await using (var truncate = source.CreateCommand("TRUNCATE outbox.inbox_messages, shipments")) await truncate.ExecuteNonQueryAsync();
    await using var provider = new ServiceCollection().AddNpgsqlInboxServices(source).BuildServiceProvider();
    await using var scope = provider.CreateAsyncScope();
    var repository = scope.ServiceProvider.GetRequiredService<IInboxRepository>();
    var ids = Enumerable.Range(0, warmup + claims).Select(_ => Guid.CreateVersion7()).ToArray();
    var elapsed = new long[claims];
    long before = 0;
    for (var i = 0; i < warmup + claims; i++)
    {
        if (i == warmup) before = GC.GetTotalAllocatedBytes(precise: true);
        var start = Stopwatch.GetTimestamp();
        var written = arm switch
        {
            "handler" => await HandleAsync(repository, ids[i], i),
            "statement" => await StatementAsync(source, [ids[i]], [i]),
            _ => await RoundTripAsync(source),
        };
        if (i >= warmup) elapsed[i - warmup] = Stopwatch.GetTimestamp() - start;
        if (written != (arm == "round-trip" ? 0 : 1)) throw new InvalidOperationException($"{arm}: a new message wrote {written} business rows");
    }
    var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
    Array.Sort(elapsed);
    double Us(double p) => Math.Round(elapsed[(int)Math.Ceiling(p * claims) - 1] * 1e6 / Stopwatch.Frequency, 1);

    if (arm != "round-trip")
    {
        // Replay the first 100 measured messages. Then send new messages twice, with other order ids the second time.
        var again = ids[warmup..(warmup + 100)];
        foreach (var id in again)
        {
            var written = arm == "handler" ? await HandleAsync(repository, id, -1) : await StatementAsync(source, [id, id], [-1, -1]);
            if (written != 0) throw new InvalidOperationException($"{arm}: a duplicate wrote {written} business rows");
        }
        var twice = Enumerable.Range(0, arm == "handler" ? 1 : 16).Select(_ => Guid.CreateVersion7()).ToArray();
        long firstOrderId = warmup + claims;
        var laterOrderId = firstOrderId + twice.Length;
        var firstOrders = Enumerable.Range(0, twice.Length).Select(k => firstOrderId + k).ToArray();
        var once = arm == "handler"
            ? await HandleAsync(repository, twice[0], firstOrderId) + await HandleAsync(repository, twice[0], laterOrderId)
            : await StatementAsync(source, [.. twice, .. twice], [.. firstOrders, .. firstOrders.Select(o => o + twice.Length)]);
        if (once != twice.Length) throw new InvalidOperationException($"{arm}: {twice.Length} ids sent twice wrote {once} business rows");
        await using var verify = source.CreateCommand("""
            SELECT count(*), count(DISTINCT message_id), count(*) FILTER (WHERE order_id < 0),
                   count(*) FILTER (WHERE NOT EXISTS (SELECT 1 FROM outbox.inbox_messages m WHERE m.message_id = s.message_id AND m.consumer_id = $2)),
                   (SELECT count(*) FROM outbox.inbox_messages),
                   count(*) FILTER (WHERE message_id = ANY($3) AND order_id >= $4)
            FROM shipments s WHERE message_id = ANY($1)
            """);
        verify.Parameters.AddWithValue(ids.Concat(twice).ToArray());
        verify.Parameters.AddWithValue(consumer);
        verify.Parameters.AddWithValue(twice);
        verify.Parameters.AddWithValue(laterOrderId);
        await using var reader = await verify.ExecuteReaderAsync();
        await reader.ReadAsync();
        var expected = warmup + claims + (long)twice.Length;
        if (reader.GetInt64(0) != expected || reader.GetInt64(1) != expected || reader.GetInt64(2) != 0 || reader.GetInt64(3) != 0 || reader.GetInt64(4) != expected)
            throw new InvalidOperationException($"{arm}: lost or doubled rows: {reader.GetInt64(0)} business rows, {reader.GetInt64(1)} distinct, " +
                $"{reader.GetInt64(2)} from a duplicate, {reader.GetInt64(3)} without a marker, {reader.GetInt64(4)} markers; expected {expected}");
        if (reader.GetInt64(5) != 0)
            throw new InvalidOperationException($"{arm}: {reader.GetInt64(5)} of {twice.Length} ids sent twice kept a later delivery's order id");
    }
    Console.WriteLine(JsonSerializer.Serialize(new { round, revision = args[3], arm, size = 1, warmup, claims,
        timed = arm == "round-trip" ? "open to reply" : "open to commit", checkedDuplicates = arm == "round-trip" ? 0 : 100 + (arm == "handler" ? 1 : 16),
        bytesPerClaim = allocated / claims, claimP50Us = Us(.50), claimP95Us = Us(.95), claimP99Us = Us(.99) }));
}

// Marker, one business insert and commit through the library. 0 when the message was already processed.
async Task<int> HandleAsync(IInboxRepository repository, Guid id, long orderId)
{
    await using var session = await repository.BeginProcessingAsync(id, consumer);
    if (session is null) return 0;
    var transaction = (NpgsqlTransaction)session.Transaction;
    int written;
    await using (var insert = new NpgsqlCommand("INSERT INTO shipments (message_id, order_id) VALUES ($1, $2)", transaction.Connection, transaction))
    {
        insert.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id });
        insert.Parameters.Add(new NpgsqlParameter<long> { TypedValue = orderId });
        written = await insert.ExecuteNonQueryAsync();
    }
    await session.CommitAsync();
    return written;
}

// The statement of idea 11: marker and business insert in one statement, committed on its own. Returns the business rows.
async Task<int> StatementAsync(NpgsqlDataSource source, Guid[] messageIds, long[] orderIds)
{
    await using var command = source.CreateCommand("""
        WITH msg AS (
            SELECT DISTINCT ON (id) id, order_id
            FROM unnest($1::uuid[], $2::bigint[]) WITH ORDINALITY AS m (id, order_id, ord)
            ORDER BY id, ord
        ), claim AS (
            INSERT INTO outbox.inbox_messages (message_id, consumer_id)
            SELECT id, $3 FROM msg ORDER BY id
            ON CONFLICT (message_id, consumer_id) DO NOTHING
            RETURNING message_id
        )
        INSERT INTO shipments (message_id, order_id)
        SELECT msg.id, msg.order_id FROM msg JOIN claim ON claim.message_id = msg.id
        """);
    command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = messageIds });
    command.Parameters.Add(new NpgsqlParameter<long[]> { TypedValue = orderIds });
    command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = consumer });
    return await command.ExecuteNonQueryAsync();
}

async Task<int> RoundTripAsync(NpgsqlDataSource source)
{
    await using var command = source.CreateCommand("SELECT 1");
    await command.ExecuteScalarAsync();
    return 0;
}
