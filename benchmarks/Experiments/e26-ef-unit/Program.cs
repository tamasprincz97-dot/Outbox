using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Npgsql;
using Princz.Outbox;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;

// Bytes, time and round trips per commit of the EF writers, each with one business row: "business" commits it alone,
// "unit" is the EF unit of work (AddOutboxMessage), "save" the interceptor with a plain SaveChanges, "save-one" the same
// with UseCommitWithInsert. "array" is the Npgsql Array writer without a business row. "npgsql" and "npgsql-one" are the
// Array writer with one prepared UPDATE of a one-row counter table: "npgsql" runs it on the unit's connection before
// CommitAsync(ct), "npgsql-one" passes it to CommitAsync(command, 1, ct), which sends it with the insert. Neither is in the
// default arm list. encodedBytes is the size of one serialized event; rows is the number of events per commit.
// Usage: e26-ef-unit rounds commits encodedBytes [rows,rows,...] [arm,arm,...]   e.g. 6 3000 150 1,5
// Needs OUTBOX_COMPARISON_CONNECTION: a disposable server with durable commits; a database is created and dropped.
if (args.Length is < 3 or > 5 || !int.TryParse(args[0], out var rounds) || rounds < 1 || !int.TryParse(args[1], out var commits)
    || commits < 1 || !int.TryParse(args[2], out var bytes) || bytes < 128)
    throw new ArgumentException("Expected: rounds commits encodedBytes [rows,rows,...] [arm,arm,...]");

const int warmup = 300;
// The Npgsql arms' business statement: a constant text with a typed parameter, prepared once per connection.
const string Increment = "UPDATE counter SET value = value + 1 WHERE id = $1";
MessageTypeHelper.Add(1, typeof(Message));
var serializer = new SystemTextJsonOutboxSerializer(JsonSerializerOptions.Web);
var overhead = serializer.Serialize(new Message(OutboxMessageIds.New(), "")).Content.Length;
// Order lines with varied numbers, so the text is realistic JSON and compresses like it.
var random = new Random(1);
var lines = new System.Text.StringBuilder();
while (lines.Length < bytes) lines.Append($"sku-{random.Next(100000, 999999)} qty {random.Next(1, 20)} price {random.Next(100, 99999)} warehouse {random.Next(1, 40)}; ");
var text = lines.ToString(0, bytes - overhead);
var rowCounts = (args.Length > 3 ? args[3] : "1,5").Split(',').Select(int.Parse).ToArray();
string[] all = ["business", "unit", "save", "save-one", "array"];
string[] known = [.. all, "npgsql", "npgsql-one"];
var arms = args.Length > 4 ? args[4].Split(',') : all;
if (arms.Except(known).Any()) throw new ArgumentException($"Unknown arm. Expected some of: {string.Join(", ", known)}");

var target = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("OUTBOX_COMPARISON_CONNECTION")
    ?? throw new InvalidOperationException("Select a disposable PostgreSQL server")) { Database = "postgres" };
await using var admin = new NpgsqlConnection(target.ConnectionString);
await admin.OpenAsync();
await using var check = new NpgsqlCommand("SELECT current_setting('fsync') = 'on' AND current_setting('synchronous_commit') = 'on'", admin);
if (await check.ExecuteScalarAsync() is not true) throw new InvalidOperationException("Durable PostgreSQL commits required.");
var database = "ef_unit_" + Guid.NewGuid().ToString("N");
await using var create = new NpgsqlCommand($"CREATE DATABASE {database}", admin);
await create.ExecuteNonQueryAsync();
try
{
    target.Database = database;
    await using var source = NpgsqlDataSource.Create(target.ConnectionString);
    // The proxy counts round trips on its own connections, so its relaying allocates nothing in the measured passes.
    await using var proxy = new CountingProxy(target.Host!, target.Port);
    await using var counted = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(target.ConnectionString)
    {
        Host = IPAddress.Loopback.ToString(), Port = proxy.Port, SslMode = SslMode.Disable, GssEncryptionMode = GssEncryptionMode.Disable,
    }.ConnectionString);
    for (var round = 1; round <= rounds; round++)
    {
        // Alternating order, so neither variant always runs first.
        var order = round % 2 == 0 ? Enumerable.Reverse(arms).ToArray() : arms;
        foreach (var rows in rowCounts)
        foreach (var arm in order)
        {
            var (allocated, elapsed) = await MeasureAsync(source, arm, rows, commits, null);
            var trips = round == 1 ? (await MeasureAsync(counted, arm, rows, 50, proxy)).Allocated / 50.0 : double.NaN;
            Array.Sort(elapsed);
            double Us(double p) => elapsed[(int)Math.Ceiling(p * commits) - 1] * 1e6 / Stopwatch.Frequency;
            Console.WriteLine(JsonSerializer.Serialize(new { round, arm, rows, bytes, warmup, commits,
                bytesPerCommit = allocated / commits, roundTripsPerCommit = double.IsNaN(trips) ? (double?)null : trips,
                commitP50Us = Us(.50), commitP95Us = Us(.95), commitP99Us = Us(.99) }));
        }
    }
}
finally
{
    await using var drop = new NpgsqlCommand($"DROP DATABASE {database} WITH (FORCE)", admin);
    await drop.ExecuteNonQueryAsync();
}

// With a proxy, Allocated is the number of round trips of the measured commits instead of their bytes.
async Task<(long Allocated, long[] Elapsed)> MeasureAsync(NpgsqlDataSource source, string arm, int rows, int count, CountingProxy? proxy)
{
    var options = new DbContextOptionsBuilder<BusinessContext>().UseNpgsql(source);
    // "save" is the interceptor with a plain SaveChanges; "save-one" lets an insert-only batch run without BEGIN and COMMIT.
    if (arm.StartsWith("save", StringComparison.Ordinal)) options.AddInterceptors(new OutboxSaveChangesInterceptor(serializer, TimeProvider.System));
    if (arm == "save-one") options.UseCommitWithInsert();
    var factory = new PooledDbContextFactory<BusinessContext>(options.Options, poolSize: 1);
    await using (var setup = factory.CreateDbContext())
    {
        await setup.Database.EnsureCreatedAsync();
        await setup.Database.ExecuteSqlRawAsync("TRUNCATE business, outbox.outbox_messages");
        if (arm.StartsWith("npgsql", StringComparison.Ordinal))
            await setup.Database.ExecuteSqlRawAsync("""
                CREATE TABLE IF NOT EXISTS counter (id int PRIMARY KEY, value bigint NOT NULL);
                TRUNCATE counter;
                INSERT INTO counter VALUES (1, 0);
                """);
    }
    var writer = new NpgsqlOutboxUnitOfWorkProvider(source, serializer, TimeProvider.System);
    var events = arm == "business" ? 0 : rows;
    var messages = Enumerable.Range(0, (warmup + count) * events).Select(_ => new Message(OutboxMessageIds.New(), text)).ToArray();
    var elapsed = new long[count];
    long before = 0;
    for (var i = 0; i < warmup + count; i++)
    {
        if (i == warmup) before = proxy?.Trips ?? GC.GetTotalAllocatedBytes(precise: true);
        long start;
        if (arm == "array")
        {
            await using var unit = await writer.CreateUnitOfWorkAsync();
            for (var j = 0; j < events; j++) unit.AddOutboxMessage(messages[i * events + j]);
            start = Stopwatch.GetTimestamp();
            await unit.CommitAsync();
        }
        else if (arm == "npgsql")
        {
            await using var unit = (NpgsqlArrayOutboxUnitOfWork)await writer.CreateUnitOfWorkAsync();
            for (var j = 0; j < events; j++) unit.AddOutboxMessage(messages[i * events + j]);
            await using var increment = new NpgsqlCommand(Increment, unit.Connection, unit.Transaction) { Parameters = { CounterId() } };
            // BEGIN travels with the first command, so the clock starts before it in both Npgsql arms.
            start = Stopwatch.GetTimestamp();
            await increment.PrepareAsync();
            if (await increment.ExecuteNonQueryAsync() != 1) throw new InvalidOperationException("npgsql: no counter row");
            await unit.CommitAsync();
        }
        else if (arm == "npgsql-one")
        {
            await using var unit = (NpgsqlArrayOutboxUnitOfWork)await writer.CreateUnitOfWorkAsync();
            for (var j = 0; j < events; j++) unit.AddOutboxMessage(messages[i * events + j]);
            var increment = new NpgsqlBatchCommand(Increment) { Parameters = { CounterId() } };
            start = Stopwatch.GetTimestamp();
            await unit.CommitAsync(increment, 1);
        }
        else if (arm.StartsWith("save", StringComparison.Ordinal))
        {
            await using var context = factory.CreateDbContext();
            context.Add(new BusinessRow(i + 1));
            for (var j = 0; j < events; j++) OutboxSaveChangesInterceptor.AddPendingMessage(context, messages[i * events + j]);
            start = Stopwatch.GetTimestamp();
            await context.SaveChangesAsync();
        }
        else
        {
            // The unit owns the context and returns it to the pool.
            var context = factory.CreateDbContext();
            context.Add(new BusinessRow(i + 1));
            await using var unit = new EFCoreOutboxUnitOfWork<BusinessContext>(context,
                await context.Database.BeginTransactionAsync(), serializer, TimeProvider.System);
            for (var j = 0; j < events; j++) unit.AddOutboxMessage(messages[i * events + j]);
            start = Stopwatch.GetTimestamp();
            await unit.CommitAsync();
        }
        if (i >= warmup) elapsed[i - warmup] = Stopwatch.GetTimestamp() - start;
    }
    var allocated = (proxy?.Trips ?? GC.GetTotalAllocatedBytes(precise: true)) - before;

    await using var verify = source.CreateCommand("SELECT (SELECT count(*) FROM business), (SELECT count(*) FROM outbox.outbox_messages)");
    await using var reader = await verify.ExecuteReaderAsync();
    var businessRows = arm == "array" || arm.StartsWith("npgsql", StringComparison.Ordinal) ? 0 : warmup + count;
    if (!await reader.ReadAsync() || reader.GetInt64(0) != businessRows || reader.GetInt64(1) != messages.Length)
        throw new InvalidOperationException($"{arm}: wrong committed rows");
    if (arm.StartsWith("npgsql", StringComparison.Ordinal))
    {
        await using var counter = source.CreateCommand("SELECT value FROM counter WHERE id = 1");
        if (await counter.ExecuteScalarAsync() is not long value || value != warmup + count)
            throw new InvalidOperationException($"{arm}: wrong counter value");
    }
    return (allocated, elapsed);
}

static NpgsqlParameter<int> CounterId() => new() { TypedValue = 1 };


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

/// <summary>
/// Relays PostgreSQL connections and counts round trips: client writes that end with a Sync (extended protocol) or a simple
/// Query. A write split exactly after such a message would count twice; on loopback a write arrives whole.
/// </summary>
sealed class CountingProxy : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly string _host;
    private readonly int _port;
    private long _trips;

    public CountingProxy(string host, int port)
    {
        (_host, _port) = (host, port);
        _listener.Start();
        _ = AcceptAsync();
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public long Trips => Interlocked.Read(ref _trips);

    private async Task AcceptAsync()
    {
        while (true)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(); }
            catch (Exception) { return; }
            _ = RelayAsync(client);
        }
    }

    private async Task RelayAsync(TcpClient client)
    {
        using var server = new TcpClient();
        using (client)
        {
            try
            {
                await server.ConnectAsync(_host, _port);
                var back = server.GetStream().CopyToAsync(client.GetStream());
                await ForwardAsync(client.GetStream(), server.GetStream());
                await back;
            }
            catch (Exception) { /* a closed side ends the relay */ }
        }
    }

    private async Task ForwardAsync(Stream from, Stream to)
    {
        var buffer = new byte[64 * 1024];
        var parser = new Parser();
        int read;
        while ((read = await from.ReadAsync(buffer)) > 0)
        {
            await to.WriteAsync(buffer.AsMemory(0, read));
            // Npgsql pipelines (a pooled connection's reset, BEGIN and the first statement go in one write), so a round trip
            // is a write that ends with a Sync or a Query, after which the client waits.
            if (parser.EndsWaiting(buffer.AsSpan(0, read))) Interlocked.Increment(ref _trips);
        }
    }

    // Untyped messages (SSL or GSS request, then the startup) come first; every later one has a type byte and a length that
    // counts itself.
    private sealed class Parser
    {
        private readonly byte[] _header = new byte[8];
        private int _headerLength;
        private long _remaining;
        private bool _typed;
        private byte _last;

        public bool EndsWaiting(ReadOnlySpan<byte> data)
        {
            while (data.Length > 0)
            {
                if (_remaining > 0)
                {
                    var skip = (int)Math.Min(_remaining, data.Length);
                    data = data[skip..];
                    _remaining -= skip;
                    continue;
                }
                var need = _typed ? 5 : 8;
                var take = Math.Min(need - _headerLength, data.Length);
                data[..take].CopyTo(_header.AsSpan(_headerLength));
                _headerLength += take;
                data = data[take..];
                if (_headerLength < need) break;
                _headerLength = 0;
                if (_typed)
                {
                    _last = _header[0];
                    _remaining = BinaryPrimitives.ReadInt32BigEndian(_header.AsSpan(1)) - 4;
                }
                else
                {
                    _last = 0;
                    _remaining = BinaryPrimitives.ReadInt32BigEndian(_header) - 8;
                    _typed = BinaryPrimitives.ReadInt32BigEndian(_header.AsSpan(4)) is not (80877103 or 80877104);
                }
            }
            return _remaining == 0 && _headerLength == 0 && _last is (byte)'S' or (byte)'Q';
        }
    }

    public ValueTask DisposeAsync()
    {
        _listener.Stop();
        return ValueTask.CompletedTask;
    }
}
