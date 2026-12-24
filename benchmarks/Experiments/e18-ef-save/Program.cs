using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Npgsql;
using Princz.Outbox;
using Princz.Outbox.Persistence.EFCore;

if (args.Length is not (4 or 5) || !int.TryParse(args[0], out var round) || round < 1 ||
    !int.TryParse(args[1], out var saves) || saves < 1 || !int.TryParse(args[2], out var bytes) || bytes < 128)
    throw new ArgumentException("Expected: round saves encodedBytes revision [arm,arm,...]");

const int warmup = 500;
MessageTypeHelper.Add(1, typeof(Message));
var serializer = new SystemTextJsonOutboxSerializer(JsonSerializerOptions.Web);
var overhead = serializer.Serialize(new Message(OutboxMessageIds.New(), "")).Content.Length;
var entropy = new byte[bytes];
new Random(0xBEEF).NextBytes(entropy);
var text = Convert.ToBase64String(entropy).Replace('+', '-')[..(bytes - overhead)];
var target = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("OUTBOX_COMPARISON_CONNECTION")
    ?? throw new InvalidOperationException("Select a disposable PostgreSQL server")) { Database = "postgres" };
await using var admin = new NpgsqlConnection(target.ConnectionString);
await admin.OpenAsync();
await using var check = new NpgsqlCommand("SELECT current_setting('fsync') = 'on' AND current_setting('synchronous_commit') = 'on'", admin);
if (await check.ExecuteScalarAsync() is not true) throw new InvalidOperationException("Durable PostgreSQL commits required.");
var database = "ef_save_" + Guid.NewGuid().ToString("N");
await using var create = new NpgsqlCommand($"CREATE DATABASE {database}", admin);
await create.ExecuteNonQueryAsync();
try
{
    target.Database = database;
    await using var source = NpgsqlDataSource.Create(target.ConnectionString);
    // "unpooled" is "one" on a new context per save. "unit" is "one" through the explicit unit of work and its transaction.
    string[] all = ["plain", "idle", "one", "two", "nested", "unpooled", "unit"];
    var arms = args.Length == 5 ? args[4].Split(',') : all;
    if (arms.Except(all).Any()) throw new ArgumentException($"Unknown arm. Expected some of: {string.Join(", ", all)}");
    if (round % 2 == 0) Array.Reverse(arms);
    foreach (var arm in arms) await MeasureAsync(source, arm);
}
finally
{
    await using var drop = new NpgsqlCommand($"DROP DATABASE {database} WITH (FORCE)", admin);
    await drop.ExecuteNonQueryAsync();
}

async Task MeasureAsync(NpgsqlDataSource source, string arm)
{
    var events = arm switch { "plain" or "idle" => 0, "one" or "unpooled" or "unit" => 1, _ => 2 };
    var options = new DbContextOptionsBuilder<BusinessContext>().UseNpgsql(source);
    if (arm != "plain") options.AddInterceptors(new OutboxSaveChangesInterceptor(serializer, TimeProvider.System));
    var nested = new NestedSave();
    if (arm == "nested") options.AddInterceptors(nested);
    var factory = new PooledDbContextFactory<BusinessContext>(options.Options, poolSize: 1);
    await using (var setup = factory.CreateDbContext())
    {
        await setup.Database.EnsureCreatedAsync();
        await setup.Database.ExecuteSqlRawAsync("TRUNCATE business, outbox.outbox_messages");
    }

    var ids = Enumerable.Range(0, (warmup + saves) * events).Select(_ => OutboxMessageIds.New()).ToArray();
    var messages = ids.Select(id => new Message(id, text)).ToArray();
    var elapsed = new long[saves];
    long before = 0;
    for (var i = 0; i < warmup + saves; i++)
    {
        if (i == warmup) before = GC.GetTotalAllocatedBytes(precise: true);
        await using var context = arm == "unpooled" ? new BusinessContext(options.Options) : factory.CreateDbContext();
        context.Add(new BusinessRow(i + 1));
        if (arm == "unit")
        {
            await using var unit = new EFCoreOutboxUnitOfWork<BusinessContext>(context,
                await context.Database.BeginTransactionAsync(), serializer, TimeProvider.System);
            unit.AddOutboxMessage(messages[i]);
            var unitStart = Stopwatch.GetTimestamp();
            await unit.CommitAsync();
            if (i >= warmup) elapsed[i - warmup] = Stopwatch.GetTimestamp() - unitStart;
            continue;
        }
        if (events > 0) OutboxSaveChangesInterceptor.AddPendingMessage(context, messages[i * events]);
        if (arm == "nested") nested.Next = messages[i * events + 1];
        else if (events == 2) OutboxSaveChangesInterceptor.AddPendingMessage(context, messages[i * events + 1]);
        var start = Stopwatch.GetTimestamp();
        await context.SaveChangesAsync();
        if (i >= warmup) elapsed[i - warmup] = Stopwatch.GetTimestamp() - start;
    }
    var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
    Array.Sort(elapsed);
    double Us(double p) => elapsed[(int)Math.Ceiling(p * saves) - 1] * 1e6 / Stopwatch.Frequency;

    // Both saves can return different row counts. Check the actual committed cohort, including warmup.
    await using var verify = source.CreateCommand("""
        SELECT (SELECT count(*) FROM business), count(*),
               count(*) FILTER (WHERE id = ANY($1) AND octet_length(content) = $2
                                 AND (convert_from(content, 'UTF8')::jsonb->>'outboxMessageId')::uuid = id)
        FROM outbox.outbox_messages
        """);
    verify.Parameters.AddWithValue(ids);
    verify.Parameters.AddWithValue(bytes);
    await using var reader = await verify.ExecuteReaderAsync();
    if (!await reader.ReadAsync() || reader.GetInt64(0) != warmup + saves || reader.GetInt64(1) != ids.Length
        || reader.GetInt64(2) != ids.Length || nested.Calls != (arm == "nested" ? warmup + saves : 0))
        throw new InvalidOperationException($"{arm}: wrong committed rows or nested save count");
    await reader.DisposeAsync();
    // Statements prepared on the saves' connection: shows that the prepared arm did prepare (one physical connection when serial).
    await using var prepared = source.CreateCommand("SELECT count(*) FROM pg_prepared_statements");
    var preparedOnServer = (long)(await prepared.ExecuteScalarAsync())!;
    // interceptor is the label the caller gave: a revision in compare.sh, the connection arm in prepare.sh.
    Console.WriteLine(JsonSerializer.Serialize(new { round, interceptor = args[3], maxAutoPrepare = target.MaxAutoPrepare,
        autoPrepareMinUsages = target.AutoPrepareMinUsages, preparedOnServer, arm, bytes, events, warmup, saves,
        allocated, saveP50Us = Us(.50), saveP95Us = Us(.95), saveP99Us = Us(.99) }));
}

sealed record Message(Guid OutboxMessageId, string Text) : IOutboxEvent;
sealed record BusinessRow(int Id);
sealed class BusinessContext(DbContextOptions<BusinessContext> options) : OutboxDbContext(options)
{
    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.Entity<BusinessRow>().ToTable("business").Property(row => row.Id).ValueGeneratedNever();
    }
}

// A later interceptor re-enters once before the outer save writes. Only one context is leased at a time.
sealed class NestedSave : SaveChangesInterceptor
{
    public Message? Next { get; set; }
    public int Calls { get; private set; }

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData data,
        InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        if (Next is not { } message) return result;
        Next = null;
        Calls++;
        var context = data.Context!;
        OutboxSaveChangesInterceptor.AddPendingMessage(context, message);
        await context.SaveChangesAsync(cancellationToken);
        return result;
    }
}
