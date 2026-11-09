using BenchmarkDotNet.Attributes;
using Npgsql;

namespace Princz.Outbox.Benchmark.Outbox.OutboxDatabase;

/// <summary>Mark 100 published outbox messages processed and end the transaction in one round trip.</summary>
[InvocationCount(OutboxDatabaseBenchmarkBase.Invocations)]
public class MarkOutboxMessagesProcessedBenchmark : OutboxProcessingStrategyBenchmark
{
    [IterationSetup] public void Reset() => ResetRows();

    private protected override Task UnitAsync(Lane lane, NpgsqlConnection connection, NpgsqlTransaction transaction, CommandSource commands, bool prepare) =>
        SaveAsync(lane, connection, transaction, commands, prepare, lane.Ids.AsMemory(Offset, BatchSize), ReadOnlyMemory<Princz.Outbox.Outbox.Storage.OutboxRetry>.Empty);
}
