using Npgsql;

namespace Princz.Outbox.Persistence.Npgsql;

public static class NpgsqlOutboxDataSourceExtensions
{
    /// <summary>
    /// Configures a data source for the outbox dispatcher (pass it as the <c>dispatchDataSource</c>):
    /// <list type="bullet">
    /// <item><c>Minimum Pool Size</c>: with <see cref="OutboxDispatchConnections.Pooled"/>, <paramref name="concurrentBatches"/> + 1,
    /// one warm connection per fresh lane (<see cref="OutboxOptions.ConcurrentBatches"/>) and one for the retry lane, so
    /// no batch waits for a physical connect after an idle spell. With <see cref="OutboxDispatchConnections.Lanes"/>, 0: the
    /// lanes hold their own connections open, so warm pooled ones would only sit idle beside them.</item>
    /// <item><c>Maximum Pool Size</c> = lanes + 3: the fresh lanes, the retry lane, and room for dead-letter reads, replays and
    /// the oldest-pending gauge next to them.</item>
    /// <item><c>No Reset On Close</c>: the dispatcher leaves no session state behind, so returning a connection skips the
    /// reset statements Npgsql would otherwise send with its next use.</item>
    /// <item><c>Enlist=false</c>: dispatch never joins an ambient <c>TransactionScope</c>, and opening skips that check.</item>
    /// <item><c>Pooling=true</c>, <c>Multiplexing=false</c>: the dispatcher prepares its statements per physical connection,
    /// which multiplexing does not allow. Npgsql 11 has no multiplexing, so there only <c>Pooling</c> is set.</item>
    /// <item><c>Keepalive=30</c>: the warm connections sit idle between drains; a keepalive every 30 s finds a dropped one
    /// before a batch does.</item>
    /// <item><c>Application Name=outbox-dispatcher</c>, unless one is set: dispatch sessions are easy to find in
    /// <c>pg_stat_activity</c>.</item>
    /// </list>
    /// Pass the same <paramref name="connections"/> mode as the outbox registration. Use it only for a data source the dispatcher owns. <c>synchronous_commit=off</c> stays a separate choice; see the README.
    /// </summary>
    public static NpgsqlDataSourceBuilder UseOutboxDispatchSettings(this NpgsqlDataSourceBuilder builder, int concurrentBatches,
        OutboxDispatchConnections connections) => builder.UseOutboxDispatchSettings(concurrentBatches, connections, isolatesDestinations: false);

    /// <summary>
    /// <see cref="UseOutboxDispatchSettings(NpgsqlDataSourceBuilder, int, OutboxDispatchConnections)"/> for a dispatcher with
    /// <see cref="OutboxOptions.DestinationTimeout"/> on: with <paramref name="isolatesDestinations"/> both pool sizes grow by one, for
    /// the early claim (<c>Minimum Pool Size</c> stays 0 with held lanes).
    /// </summary>
    public static NpgsqlDataSourceBuilder UseOutboxDispatchSettings(this NpgsqlDataSourceBuilder builder, int concurrentBatches,
        OutboxDispatchConnections connections, bool isolatesDestinations)
    {
        var early = isolatesDestinations ? 1 : 0;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(concurrentBatches);
        var settings = builder.ConnectionStringBuilder;
#pragma warning disable CS0618 // Keep existing Lanes configurations working during deprecation.
        settings.MinPoolSize = connections == OutboxDispatchConnections.Lanes ? 0 : concurrentBatches + 1 + early;
#pragma warning restore CS0618
        settings.MaxPoolSize = concurrentBatches + ConnectionsBesideFreshLanes + early;
        settings.NoResetOnClose = true;
        settings.Enlist = false;
        settings.Pooling = true;
        // By name: Npgsql 11 removed the setting, and a call to the property built against 10 throws MissingMethodException there.
        if (settings.ContainsKey("Multiplexing")) settings["Multiplexing"] = false;
        settings.KeepAlive = KeepAliveSeconds;
        if (string.IsNullOrEmpty(settings.ApplicationName)) settings.ApplicationName = "outbox-dispatcher";
        return builder;
    }

    // The retry lane, and room for dead-letter reads, replays and the oldest-pending gauge.
    private const int ConnectionsBesideFreshLanes = 3;
    private const int KeepAliveSeconds = 30;
}
