using CommunityToolkit.Diagnostics;
using System.Data;
using BenchmarkDotNet.Attributes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.ObjectPool;
using Npgsql;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Outbox.Benchmark.Outbox.OutboxDatabase;

/// <summary>Where a command object comes from.</summary>
public enum CommandSource { Fresh, Pooled, Owned }

/// <summary>
/// Where the connection comes from. PerUnit takes one from the pool for each unit of work (a writer's transaction, a
/// processing batch) and gives it back, which queues Npgsql's session reset. PerUnitNoReset does the same on a data source with
/// No Reset On Close. Lane keeps one open connection per concurrent lane, as a processing lane holding its connection for a whole drain would.
/// </summary>
public enum ConnectionSource { PerUnit, PerUnitNoReset, Lane }

/// <summary>
/// Shared setup for the outbox database benchmarks: 40 000 pending rows of 150 B, 100 messages per unit, and one lane per
/// concurrent unit with its own rows, so lanes never wait on each other's row locks. Writes end with COMMIT in the same
/// round trip, as production does, so the WAL flush is measured. A committed write changes the rows, so a writing benchmark
/// runs a fixed <see cref="Invocations"/> per iteration, gives each invocation its own slice of every lane's rows, and calls
/// <see cref="ResetRows"/> before each iteration. One invocation runs <see cref="Concurrency"/> units at once; with 4,
/// pooled commands move between physical connections as they do under ConcurrentBatches = 4.
/// </summary>
[MemoryDiagnoser]
[GcServer(true)]
[MeasuredRun(WarmupCount = 3, IterationCount = 15)]
public abstract class OutboxDatabaseBenchmarkBase
{
    protected const int BatchSize = 100;
    // Invocations x the largest Concurrency x BatchSize, so every invocation of an iteration has rows of its own.
    internal const int Invocations = 100;
    private const int SeedRows = 40_000;
    // Inserted rows get their own type, so a reset can delete them and keep the table at the seeded size.
    private protected const int InsertedTypeId = 2;
    // Removes inserted rows (type 2, InsertedTypeId) and puts every row a write touched back to pending, where the read can
    // see it again.
    private const string ResetSql = """
        DELETE FROM outbox.outbox_messages WHERE type_id = 2;
        UPDATE outbox.outbox_messages
        SET processed_on_utc = NULL, retry_count = 0, error = NULL, next_retry_at = NULL, failed_permanently_on_utc = NULL
        WHERE processed_on_utc IS NOT NULL OR retry_count <> 0 OR failed_permanently_on_utc IS NOT NULL
        """;
    protected const int PayloadBytes = 150;
    protected static readonly TimeSpan[] RetryIntervals = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5)];

    [Params(1, 4)]
    public int Concurrency { get; set; }

    private NpgsqlDataSource _dataSource = null!;
    private NpgsqlDataSource _noResetDataSource = null!;
    private Task[] _tasks = null!;
    private int _invocation;
    private protected Lane[] Lanes { get; private set; } = null!;
    private protected ObjectPool<NpgsqlOutboxReadCommand> Reads { get; } = NpgsqlCommandPool.Create(static () => new NpgsqlOutboxReadCommand());
    private protected ObjectPool<NpgsqlOutboxSaveCommand> Saves { get; } = NpgsqlCommandPool.Create(static () => new NpgsqlOutboxSaveCommand(OutboxLayoutSql.Single, OutboxCompletion.MarkProcessed));
    private protected ObjectPool<NpgsqlArrayWriteBuffer> Inserts { get; } = NpgsqlCommandPool.Create(static () => new NpgsqlArrayWriteBuffer(OutboxLayoutSql.Single));

    /// <summary>Where this invocation's slice of each lane's <see cref="Lane.Ids"/> and <see cref="Lane.Failures"/> starts.</summary>
    private protected int Offset { get; private set; }

    /// <summary>One concurrent stream of units, with its own rows and its own (owned) command objects.</summary>
    internal sealed class Lane
    {
        /// <summary>The lane's rows, <see cref="BatchSize"/> for each of the <see cref="Invocations"/>.</summary>
        public required Guid[] Ids { get; init; }
        public required OutboxRetry[] Failures { get; init; }
        internal byte[] Payload { get; } = new byte[BatchSize * PayloadBytes];
        internal OutboxMessageBatch Messages { get; } = new(BatchSize, reusable: true);
        internal Guid[] ReadIds { get; } = new Guid[BatchSize];
        internal NpgsqlConnection Connection { get; set; } = null!;
        internal NpgsqlOutboxReadCommand Read { get; } = new();
        internal NpgsqlOutboxSaveCommand Save { get; } = new(OutboxLayoutSql.Single, OutboxCompletion.MarkProcessed);
        internal NpgsqlArrayWriteBuffer Insert { get; } = new(OutboxLayoutSql.Single);
    }

    /// <summary>The benchmark database that every database benchmark connects to.</summary>
    internal static NpgsqlConnectionStringBuilder Database() => new()
    {
        Host = "localhost", Port = 5432, Username = "postgres", Password = "postgres",
        Database = "outbox-mainflow-benchmark",
        MaxAutoPrepare = 0, // explicit preparation only, as with production's default connection string
        MaxPoolSize = 100, Enlist = false, Timeout = 60,
    };

    [GlobalSetup]
    public void Setup()
    {
        var builder = Database();
        using (var db = new OutboxDbContext(new DbContextOptionsBuilder<OutboxDbContext>().UseNpgsql(builder.ConnectionString).Options))
        {
            db.Database.Migrate();
            db.Database.ExecuteSqlRaw($"INSERT INTO outbox.outbox_message_types (id, assembly_qualified_type_name) VALUES (1, 'benchmark'), ({InsertedTypeId}, 'benchmark insert') ON CONFLICT DO NOTHING");
            db.Database.ExecuteSqlRaw(ResetSql);
            if (db.OutboxMessages.Count() != SeedRows)
            {
                db.Database.ExecuteSqlRaw("TRUNCATE outbox.outbox_messages");
                db.Database.ExecuteSqlRaw($"""
                    INSERT INTO outbox.outbox_messages (id, type_id, content, content_format, content_encoding)
                    SELECT (lpad(to_hex(floor(extract(epoch FROM now() - make_interval(secs => i)) * 1000)::bigint), 12, '0')
                            || substr(replace(gen_random_uuid()::text, '-', ''), 13))::uuid,
                        1, decode(repeat('ab', {PayloadBytes}), 'hex'), 4, 0
                    FROM generate_series(1, {SeedRows}) AS i
                    """);
            }
            db.Database.ExecuteSqlRaw("VACUUM ANALYZE outbox.outbox_messages");
        }

        _dataSource = NpgsqlDataSource.Create(builder.ConnectionString);
        _noResetDataSource = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(builder.ConnectionString) { NoResetOnClose = true }.ConnectionString);

        // The writes claim to measure the WAL flush, which a server without fsync or synchronous_commit does not do.
        foreach (var setting in (string[])["fsync", "synchronous_commit"])
        {
            using var show = _dataSource.CreateCommand($"SHOW {setting}");
            var value = show.ExecuteScalar() as string;
            if (value != "on")
                ThrowHelper.ThrowInvalidOperationException($"The benchmark server has {setting} = {value}; fsync and synchronous_commit must both be on.");
        }

        var ids = new List<Guid>();
        using (var connection = _dataSource.OpenConnection())
        using (var command = new NpgsqlCommand($"SELECT id FROM outbox.outbox_messages ORDER BY id LIMIT {Concurrency * BatchSize * Invocations}", connection))
        using (var reader = command.ExecuteReader())
            while (reader.Read()) ids.Add(reader.GetGuid(0));

        Lanes = new Lane[Concurrency];
        _tasks = new Task[Concurrency];
        for (var i = 0; i < Concurrency; i++)
        {
            var own = ids.GetRange(i * BatchSize * Invocations, BatchSize * Invocations).ToArray();
            var lane = Lanes[i] = new Lane
            {
                Ids = own,
                Failures = own.Select((id, n) => new OutboxRetry(id, n % 3, "broker unavailable", OutboxDispatcher.RetryAfter(n % 3, RetryIntervals))).ToArray(),
            };
            Random.Shared.NextBytes(lane.Payload);
            lane.Connection = _dataSource.OpenConnection();
        }
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        foreach (var lane in Lanes)
        {
            lane.Connection.Dispose();
            lane.Read.Dispose();
            lane.Save.Dispose();
            lane.Insert.Dispose();
        }
        (Reads as IDisposable)?.Dispose();
        (Saves as IDisposable)?.Dispose();
        (Inserts as IDisposable)?.Dispose();
        _dataSource.Dispose();
        _noResetDataSource.Dispose();
    }

    /// <summary>
    /// Puts the table back as seeded before an iteration of a writing benchmark, then vacuums so the dead tuples the writes
    /// and the reset leave do not pile up in the pending index from one iteration to the next.
    /// </summary>
    private protected void ResetRows()
    {
        _invocation = 0;
        using var connection = _dataSource.OpenConnection();
        using (var reset = new NpgsqlCommand(ResetSql, connection)) reset.ExecuteNonQuery();
        // VACUUM cannot run inside the implicit transaction of a multi-statement command, so it goes on its own.
        using (var vacuum = new NpgsqlCommand("VACUUM outbox.outbox_messages", connection)) vacuum.ExecuteNonQuery();
    }

    /// <summary>The unit of work under test, on a connection and ReadCommitted transaction it is given.</summary>
    private protected abstract Task UnitAsync(Lane lane, NpgsqlConnection connection, NpgsqlTransaction transaction, CommandSource commands, bool prepare);

    private protected Task RunAsync(CommandSource commands, bool prepare, ConnectionSource connections)
    {
        Offset = _invocation++ * BatchSize;
        if (Concurrency == 1) return RunLaneAsync(Lanes[0], commands, prepare, connections);
        for (var i = 0; i < Lanes.Length; i++) _tasks[i] = RunLaneAsync(Lanes[i], commands, prepare, connections);
        return Task.WhenAll(_tasks);
    }

    private async Task RunLaneAsync(Lane lane, CommandSource commands, bool prepare, ConnectionSource connections)
    {
        var connection = connections switch
        {
            ConnectionSource.PerUnit => await _dataSource.OpenConnectionAsync(),
            ConnectionSource.PerUnitNoReset => await _noResetDataSource.OpenConnectionAsync(),
            _ => lane.Connection,
        };
        try
        {
            // Disposing rolls back a unit that did not end its transaction itself (the read alone).
            await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted);
            await UnitAsync(lane, connection, transaction, commands, prepare);
        }
        finally
        {
            if (connections != ConnectionSource.Lane) await connection.DisposeAsync();
        }
    }

    private protected static T Rent<T>(CommandSource commands, ObjectPool<T> pool, Func<T> create, T owned) where T : class =>
        commands switch
        {
            CommandSource.Fresh => create(),
            CommandSource.Pooled => pool.Get(),
            _ => owned,
        };

    private protected static void Release<T>(CommandSource commands, ObjectPool<T> pool, T command) where T : class, IPooledResettable
    {
        switch (commands)
        {
            case CommandSource.Fresh: command.Dispose(); break;
            case CommandSource.Pooled: pool.Return(command); break;
            default: command.TryReset(); break; // owned: rebound to the lane's own connection next time
        }
    }

    /// <summary>Queries and locks pending messages into the lane's message buffer; returns how many rows it locked.</summary>
    private protected async Task<int> ReadAsync(Lane lane, NpgsqlConnection connection, NpgsqlTransaction transaction, CommandSource commands, bool prepare)
    {
        var read = Rent(commands, Reads, static () => new NpgsqlOutboxReadCommand(), lane.Read);
        try
        {
            var command = read.Bind(connection, transaction, OutboxLayoutSql.Single, OutboxReadLane.Fresh, BatchSize);
            if (prepare) await command.EnsurePreparedAsync(CancellationToken.None);
            lane.Messages.Lease(BatchSize);
            await using (var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess))
                await NpgsqlOutboxStore.ReadMessagesAsync(reader, lane.Messages, CancellationToken.None);
            var count = lane.Messages.Count;
            for (var i = 0; i < count; i++) lane.ReadIds[i] = lane.Messages[i].Id;
            ((IPooledResettable)lane.Messages).TryReset();
            return count;
        }
        finally { Release(commands, Reads, read); }
    }

    /// <summary>The outcome save, ending the transaction in the same round trip.</summary>
    private protected async Task SaveAsync(Lane lane, NpgsqlConnection connection, NpgsqlTransaction transaction, CommandSource commands, bool prepare,
        ReadOnlyMemory<Guid> confirmed, ReadOnlyMemory<OutboxRetry> failures)
    {
        var save = Rent(commands, Saves, static () => new NpgsqlOutboxSaveCommand(OutboxLayoutSql.Single, OutboxCompletion.MarkProcessed), lane.Save);
        try
        {
            var command = save.Bind(connection, transaction, confirmed.Span, failures.Span);
            if (prepare) await save.EnsurePreparedAsync(CancellationToken.None);
            await command.ExecuteNonQueryAsync();
        }
        finally { Release(commands, Saves, save); }
    }
}

/// <summary>
/// The five ways an outbox processing operation can manage its command and connection. Pinned is the removed slot design (connection held forever);
/// PooledPrepared is the current production path; the last two are the candidate fixes for its per-batch connection cost.
/// </summary>
public abstract class OutboxProcessingStrategyBenchmark : OutboxDatabaseBenchmarkBase
{
    [Benchmark] public Task FreshPrepared() => RunAsync(CommandSource.Fresh, prepare: true, ConnectionSource.PerUnit);
    [Benchmark] public Task PooledPrepared() => RunAsync(CommandSource.Pooled, prepare: true, ConnectionSource.PerUnit);
    [Benchmark] public Task PooledPreparedNoReset() => RunAsync(CommandSource.Pooled, prepare: true, ConnectionSource.PerUnitNoReset);
    [Benchmark] public Task PooledPreparedLaneConnection() => RunAsync(CommandSource.Pooled, prepare: true, ConnectionSource.Lane);
    [Benchmark(Baseline = true)] public Task Pinned() => RunAsync(CommandSource.Owned, prepare: true, ConnectionSource.Lane);
}
