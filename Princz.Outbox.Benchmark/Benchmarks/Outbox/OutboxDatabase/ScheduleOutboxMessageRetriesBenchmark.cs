using BenchmarkDotNet.Attributes;
using Npgsql;

namespace Princz.Outbox.Benchmark.Outbox.OutboxDatabase;

/// <summary>Schedule 100 failed outbox messages for retry and end the transaction in one round trip.</summary>
[MeasuredRun(InvocationCount = OutboxDatabaseBenchmarkBase.Invocations)]
public class ScheduleOutboxMessageRetriesBenchmark : OutboxProcessingStrategyBenchmark
{
    [IterationSetup] public void Reset() => ResetRows();

    private protected override Task UnitAsync(Lane lane, NpgsqlConnection connection, NpgsqlTransaction transaction, CommandSource commands, bool prepare) =>
        SaveAsync(lane, connection, transaction, commands, prepare, ReadOnlyMemory<Guid>.Empty, lane.Failures.AsMemory(Offset, BatchSize));
}
