// E19: time and allocation of one inbox claim, with and without a lock-wait limit, for one message and for a group.
// One connection at a time and no competing claim, so this is the cost of having the limit, not of reaching it.
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Princz.Outbox;
using Princz.Outbox.Persistence.Npgsql;

if (args.Length != 4 || !int.TryParse(args[0], out var round) || round < 1 || !int.TryParse(args[1], out var claims) || claims < 100 ||
    !int.TryParse(args[2], out var groupSize) || groupSize < 2)
    throw new ArgumentException("Expected: round claims groupSize revision");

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
    (string Name, bool Group, TimeSpan? Limit)[] arms =
    [
        ("one", false, null), ("one-limited", false, TimeSpan.FromSeconds(5)),
        ("group", true, null), ("group-limited", true, TimeSpan.FromSeconds(5)),
    ];
    if (round % 2 == 0) Array.Reverse(arms);
    foreach (var arm in arms) await MeasureAsync(source, arm.Name, arm.Group ? groupSize : 1, arm.Limit);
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
