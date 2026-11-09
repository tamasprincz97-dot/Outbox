namespace Princz.Outbox.Outbox.Storage;

/// <summary>How the dispatcher gets its PostgreSQL connections.</summary>
public enum OutboxDispatchConnections
{
    /// <summary>A pooled connection per batch (<see cref="NpgsqlPooledOutboxStore"/>). Holds no connection between batches.</summary>
    Pooled,
    /// <summary>
    /// One held connection per lane, <see cref="Options.OutboxOptions.ConcurrentBatches"/> lanes (<see cref="NpgsqlLaneOutboxStore"/>).
    /// Faster reads; keeps those connections open while the application runs.
    /// </summary>
    Lanes,
}
