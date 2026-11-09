using BenchmarkDotNet.Attributes;
using Npgsql;

namespace Princz.Outbox.Benchmark.Outbox.OutboxDatabase;

/// <summary>
/// One processing batch as production runs it, minus the publish (query pending messages, then mark them processed): one connection and transaction, the locking read, then
/// the completion of every row it read, ending the transaction in the save's round trip. Two round trips per batch.
/// Each committed batch leaves the pending set, so the next read takes the next oldest rows until the reset.
/// </summary>
[InvocationCount(OutboxDatabaseBenchmarkBase.Invocations)]
public class QueryAndMarkProcessedOutboxBatchBenchmark : OutboxProcessingStrategyBenchmark
{
    [IterationSetup] public void Reset() => ResetRows();

    private protected override async Task UnitAsync(Lane lane, NpgsqlConnection connection, NpgsqlTransaction transaction, CommandSource commands, bool prepare)
    {
        var read = await ReadAsync(lane, connection, transaction, commands, prepare);
        await SaveAsync(lane, connection, transaction, commands, prepare, lane.ReadIds.AsMemory(0, read), ReadOnlyMemory<Princz.Outbox.Outbox.Storage.OutboxRetry>.Empty);
    }
}
