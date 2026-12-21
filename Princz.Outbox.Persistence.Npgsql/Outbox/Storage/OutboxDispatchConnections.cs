namespace Princz.Outbox.Persistence.Npgsql;

/// <summary>How the dispatcher gets its PostgreSQL connections.</summary>
public enum OutboxDispatchConnections
{
    /// <summary>A pooled connection per batch (<see cref="NpgsqlPooledOutboxStore"/>). Holds no connection between batches.</summary>
    Pooled,
    /// <summary>
    /// One held connection per lane (<see cref="NpgsqlLaneOutboxStore"/>). Keeps up to
    /// <see cref="OutboxOptions.ConcurrentBatches"/> + 1 idle lanes open while the application runs, the extra one for the
    /// retry lane. That limits idle lanes only: a batch that finds none opens another. End to end against a local
    /// server it measured no faster than <see cref="Pooled"/>, and it recovers from a server restart or killed backends as
    /// fast: the first broken lane drops all idle ones, so one dispatch tick fails, not one per lane (experiment E10). That also
    /// clears the data source's pool, so use a dedicated dispatch data source, not the one business writes use.
    /// </summary>
#pragma warning disable S1133 // Removal is planned after 0.2.0.
    [Obsolete("Use OutboxDispatchConnections.Pooled for new configurations.")]
    Lanes,
#pragma warning restore S1133
}
