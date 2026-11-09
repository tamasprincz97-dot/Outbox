using Npgsql;

namespace Princz.Outbox.Benchmark.Outbox.OutboxDatabase;

/// <summary>
/// Query pending outbox messages: lock and read the 100 oldest eligible rows. The unit then rolls back, a round trip production does not
/// make (its save ends the transaction), so <see cref="QueryAndMarkProcessedOutboxBatchBenchmark"/> is the realistic total.
/// </summary>
public class QueryPendingOutboxMessagesBenchmark : OutboxProcessingStrategyBenchmark
{
    private protected override Task UnitAsync(Lane lane, NpgsqlConnection connection, NpgsqlTransaction transaction, CommandSource commands, bool prepare) =>
        ReadAsync(lane, connection, transaction, commands, prepare);
}
