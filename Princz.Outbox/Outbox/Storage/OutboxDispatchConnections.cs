namespace Princz.Outbox.Outbox.Storage;

/// <summary>How the dispatcher gets its PostgreSQL connections.</summary>
public enum OutboxDispatchConnections
{
    /// <summary>A pooled connection per batch (<see cref="NpgsqlPooledOutboxStore"/>). Holds no connection between batches.</summary>
    Pooled,
    /// <summary>
    /// One held connection per lane, <see cref="Options.OutboxOptions.ConcurrentBatches"/> lanes (<see cref="NpgsqlLaneOutboxStore"/>).
    /// Faster reads in microbenchmarks; keeps those connections open while the application runs. End to end against a local
    /// server it measured no faster than <see cref="Pooled"/>, and after a server restart or killed backends each held lane
    /// fails one dispatch tick, so recovery takes longer with several lanes (experiment E10).
    /// </summary>
    Lanes,
}
