namespace Princz.Outbox.Outbox.Storage;

/// <summary>How the dispatcher gets its PostgreSQL connections.</summary>
public enum OutboxDispatchConnections
{
    /// <summary>A pooled connection per batch (<see cref="NpgsqlPooledOutboxStore"/>). Holds no connection between batches.</summary>
    Pooled,
    /// <summary>
    /// One held connection per lane, <see cref="Options.OutboxOptions.ConcurrentBatches"/> lanes (<see cref="NpgsqlLaneOutboxStore"/>).
    /// Faster reads in microbenchmarks; keeps those connections open while the application runs. End to end against a local
    /// server it measured no faster than <see cref="Pooled"/>, and it recovers from a server restart or killed backends as
    /// fast: the first broken lane drops all idle ones, so one dispatch tick fails, not one per lane (experiment E10).
    /// </summary>
    Lanes,
}
