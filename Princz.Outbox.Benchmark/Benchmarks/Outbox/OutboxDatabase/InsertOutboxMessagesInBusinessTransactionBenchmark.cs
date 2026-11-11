using BenchmarkDotNet.Attributes;
using Npgsql;
using Princz.Outbox.Utils;

namespace Princz.Outbox.Benchmark.Outbox.OutboxDatabase;

/// <summary>
/// Insert outbox messages along with the business transaction (the Array writer's commit): one connection per unit of work (the business transaction's), 100 messages inserted with
/// UNNEST and the transaction ended in the same round trip. Lane connections do not apply: a writer must use the business
/// transaction's connection. Pooled is the Array writer before this change (pooled, never prepared); PooledPrepared is now.
/// Every unit commits fresh ids; the reset before each iteration deletes them, so the table stays at the seeded size.
/// </summary>
[InvocationCount(OutboxDatabaseBenchmarkBase.Invocations)]
public class InsertOutboxMessagesInBusinessTransactionBenchmark : OutboxDatabaseBenchmarkBase
{
    [IterationSetup] public void Reset() => ResetRows();

    [Benchmark] public Task Fresh() => RunAsync(CommandSource.Fresh, prepare: false, ConnectionSource.PerUnit);
    [Benchmark] public Task FreshPrepared() => RunAsync(CommandSource.Fresh, prepare: true, ConnectionSource.PerUnit);
    [Benchmark(Baseline = true)] public Task Pooled() => RunAsync(CommandSource.Pooled, prepare: false, ConnectionSource.PerUnit);
    [Benchmark] public Task PooledPrepared() => RunAsync(CommandSource.Pooled, prepare: true, ConnectionSource.PerUnit);
    [Benchmark] public Task PooledPreparedNoReset() => RunAsync(CommandSource.Pooled, prepare: true, ConnectionSource.PerUnitNoReset);

    private protected override async Task UnitAsync(Lane lane, NpgsqlConnection connection, NpgsqlTransaction transaction, CommandSource commands, bool prepare)
    {
        var insert = Rent(commands, Inserts, static () => new Princz.Outbox.Outbox.UnitOfWork.Npgsql.NpgsqlArrayWriteBuffer(Princz.Outbox.Outbox.Storage.OutboxLayoutSql.Single), lane.Insert);
        try
        {
            for (var i = 0; i < BatchSize; i++)
                insert.Add(OutboxMessageIds.New(), InsertedTypeId, i * PayloadBytes, PayloadBytes, Princz.Outbox.Serialization.OutboxContentEncoding.None);
            var command = insert.Bind(connection, transaction, lane.Payload, Princz.Outbox.Serialization.OutboxContentFormat.Raw, end: true);
            if (prepare) await command.EnsurePreparedAsync(CancellationToken.None);
            await command.ExecuteNonQueryAsync();
        }
        finally { Release(commands, Inserts, insert); }
    }
}
