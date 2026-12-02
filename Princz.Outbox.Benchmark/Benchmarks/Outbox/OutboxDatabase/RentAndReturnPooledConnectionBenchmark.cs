using BenchmarkDotNet.Attributes;
using Npgsql;

namespace Princz.Outbox.Benchmark.Outbox.OutboxDatabase;

/// <summary>
/// Isolates what renting a warm pooled connection and returning it costs, with nothing else around it: one <c>SELECT 1</c>
/// per unit, with or without a transaction, on a connection held for the whole run (baseline) or rented and returned per unit.
/// The pool is warm before measuring (pilot and warm-up iterations open every connection the run needs), so no rented
/// variant opens a physical connection; <see cref="Unpooled"/> does, for contrast.
/// </summary>
[MemoryDiagnoser]
[GcServer(true)]
[MeasuredRun(WarmupCount = 3, IterationCount = 15)]
public class RentAndReturnPooledConnectionBenchmark
{
    [Params(1, 4)]
    public int Concurrency { get; set; }

    private NpgsqlDataSource _pooled = null!;
    private NpgsqlDataSource _noReset = null!;
    private NpgsqlDataSource _unpooled = null!;
    private NpgsqlDataSource _heldSource = null!;
    private NpgsqlConnection[] _held = null!;
    private Task[] _tasks = null!;

    [GlobalSetup]
    public void Setup()
    {
        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = "localhost", Port = 5432, Username = "postgres", Password = "postgres",
            Database = "outbox-mainflow-benchmark", MaxAutoPrepare = 0, Enlist = false, Timeout = 60,
        };
        _pooled = NpgsqlDataSource.Create(builder.ConnectionString);
        _noReset = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(builder.ConnectionString) { NoResetOnClose = true }.ConnectionString);
        _unpooled = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(builder.ConnectionString) { Pooling = false }.ConnectionString);
        // Held connections come from their own data source, so they never take an idle connection the rented variants use.
        _heldSource = NpgsqlDataSource.Create(builder.ConnectionString);
        _held = new NpgsqlConnection[Concurrency];
        for (var i = 0; i < Concurrency; i++) _held[i] = _heldSource.OpenConnection();
        _tasks = new Task[Concurrency];
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        foreach (var connection in _held) connection.Dispose();
        _pooled.Dispose();
        _noReset.Dispose();
        _unpooled.Dispose();
        _heldSource.Dispose();
    }

    [Benchmark(Baseline = true)] public Task Held() => Run(static (b, i) => b.HeldAsync(i, transaction: false));
    [Benchmark] public Task HeldInTransaction() => Run(static (b, i) => b.HeldAsync(i, transaction: true));
    [Benchmark] public Task Rented() => Run(static (b, _) => b.RentedAsync(b._pooled, query: true, transaction: false));
    [Benchmark] public Task RentedInTransaction() => Run(static (b, _) => b.RentedAsync(b._pooled, query: true, transaction: true));
    [Benchmark] public Task RentedNoReset() => Run(static (b, _) => b.RentedAsync(b._noReset, query: true, transaction: false));
    [Benchmark] public Task RentedWithoutQuery() => Run(static (b, _) => b.RentedAsync(b._pooled, query: false, transaction: false));
    [Benchmark] public Task Unpooled() => Run(static (b, _) => b.RentedAsync(b._unpooled, query: true, transaction: false));

    private Task Run(Func<RentAndReturnPooledConnectionBenchmark, int, Task> unit)
    {
        if (Concurrency == 1) return unit(this, 0);
        for (var i = 0; i < Concurrency; i++) _tasks[i] = unit(this, i);
        return Task.WhenAll(_tasks);
    }

    private Task HeldAsync(int lane, bool transaction) => QueryAsync(_held[lane], transaction);

    private async Task RentedAsync(NpgsqlDataSource source, bool query, bool transaction)
    {
        await using var connection = await source.OpenConnectionAsync();
        if (query) await QueryAsync(connection, transaction);
    }

    private static async Task QueryAsync(NpgsqlConnection connection, bool transaction)
    {
        await using var tx = transaction ? await connection.BeginTransactionAsync() : null;
        await using var command = new NpgsqlCommand("SELECT 1", connection, tx);
        await command.ExecuteScalarAsync();
        if (tx is not null) await tx.CommitAsync();
    }
}
