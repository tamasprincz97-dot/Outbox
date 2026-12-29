using CommunityToolkit.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Npgsql.Replication;
using Npgsql.Replication.PgOutput;
using Npgsql.Replication.PgOutput.Messages;

namespace Princz.Outbox.Persistence.Npgsql;

/// <summary>
/// Wakes the worker by watching PostgreSQL's write-ahead log: a logical replication connection receives every commit that
/// inserted outbox rows, so a dispatcher in another process than the producers wakes within milliseconds of their commit.
/// Unlike LISTEN/NOTIFY the producers send nothing, so their commits take no notification lock. Opt in with
/// <c>AddOutboxWalWatcher</c>.
/// </summary>
/// <remarks>
/// <para>
/// The watcher only signals. The worker still claims rows with its usual query and keeps polling
/// (<see cref="OutboxOptions.PollInterval"/>), so a missed signal costs latency only, and nothing is published from
/// the log.
/// </para>
/// <para>
/// The first <see cref="WaitAsync"/> opens the replication connection, held for the watcher's life, so a producer-only
/// process never opens it. Its replication slot is temporary: PostgreSQL drops it with the connection, so a stopped
/// dispatcher never makes the server keep WAL. While connected, the watcher confirms everything it has received every
/// <see cref="StatusInterval"/>, because nothing is ever replayed from the slot. A dropped connection is reopened with a
/// growing delay (1 s doubling to 30 s); meanwhile the worker's poll carries on, and every (re)connect signals once.
/// </para>
/// <para>
/// The server needs <c>wal_level = logical</c>, a free replication slot and a free WAL sender; the role needs
/// <c>REPLICATION</c>; the connection must be direct (a transaction pooler cannot carry it). The publication is created on
/// connect when it is missing, which needs ownership of the outbox table and <c>CREATE</c> on the database. Otherwise
/// create it beforehand, for inserts only, on <c>outbox.outbox_messages</c> (<c>outbox.outbox_message_state</c> under the
/// Split layout), or on the same table of the schema that <c>AddOutboxSchema</c> set.
/// </para>
/// </remarks>
public sealed class NpgsqlWalOutboxNotifier : IOutboxNotifier, IAsyncDisposable, IDisposable
{
    /// <summary>The default publication name.</summary>
    public const string DefaultPublication = "outbox_wal";

    private readonly OutboxNotifier _local = new();
    private readonly string _connectionString;
    private readonly string _setupConnectionString;
    private readonly Func<OutboxLayoutSql> _sql;
    private readonly string? _publication;
    private readonly ILogger _logger;
    private readonly TimeProvider _timeProvider;
#pragma warning disable CA2213, S2930 // Never disposed: late waiters still read its token, and without a timer it holds nothing to release.
    private readonly CancellationTokenSource _stop = new();
#pragma warning restore CA2213, S2930
    private readonly Lock _gate = new();
    private Task? _watching;
    private int _connections;

    public NpgsqlWalOutboxNotifier(string connectionString, OutboxStorageLayout layout = OutboxStorageLayout.SingleTable,
        string? publication = null, ILogger? logger = null, TimeProvider? timeProvider = null, string schema = "outbox")
        : this(connectionString, Fixed(OutboxLayoutSql.For(layout, schema)), publication, logger, timeProvider) { }

    private static Func<OutboxLayoutSql> Fixed(OutboxLayoutSql sql) => () => sql;

    /// <summary>For the registration, which knows the layout and schema only once the container is built.</summary>
    internal NpgsqlWalOutboxNotifier(string connectionString, Func<OutboxLayoutSql> sql, string? publication, ILogger? logger, TimeProvider? timeProvider)
    {
        ArgumentException.ThrowIfNullOrEmpty(connectionString);
        _publication = publication is null ? null : ValidatePublication(publication);
        _connectionString = connectionString;
        _setupConnectionString = new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString;
        _sql = sql;
        _logger = logger ?? NullLogger.Instance;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    private OutboxLayoutSql Sql => field ??= _sql();

    /// <summary>The publication watched: a lowercase identifier of at most 63 characters. By default the schema of the outbox
    /// tables and <c>_wal</c>.</summary>
    public string Publication => _publication ?? OutboxSchemaName.Publication(Sql.Schema);

    /// <summary>How often the watcher tells the server that the WAL it has received is no longer needed. Default: 10 seconds.</summary>
    public TimeSpan StatusInterval { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>How many times the replication connection has been established (tests).</summary>
    internal int Connections => Volatile.Read(ref _connections);

    /// <summary>The current connection's slot (tests).</summary>
    internal string? SlotName { get; private set; }

    public void SignalNewMessages() => _local.SignalNewMessages();

    public ValueTask WaitAsync(CancellationToken ct)
    {
        if (_watching is null)
            lock (_gate) _watching ??= NpgsqlOutboxNotifier.StartDetached(() => WatchAsync(_stop.Token));
        return _local.WaitAsync(ct);
    }

    internal static string ValidatePublication(string publication)
    {
        ArgumentNullException.ThrowIfNull(publication);
        // The same rule as a notify channel: lowercase, so the quoted and unquoted names are the same publication.
        if (!NpgsqlOutboxNotifier.IsValidChannel(publication))
            ThrowHelper.ThrowArgumentException(nameof(publication), "A publication name must be a lowercase identifier ([a-z_][a-z0-9_]*) of at most 63 characters.");
        return publication;
    }

    private async Task WatchAsync(CancellationToken ct)
    {
        // The host can stop before this loop has read the schema from its container.
        try { _ = Sql; }
        catch (ObjectDisposedException) { return; }
        var failures = 0;
        using var wake = new OutboxWakeConnection(OutboxWakeConnection.Wal);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await EnsurePublicationAsync(ct);
                await using var connection = new LogicalReplicationConnection(_connectionString) { WalReceiverStatusInterval = StatusInterval };
                await connection.Open(ct);
                // Temporary: the server drops the slot with this connection, so a watcher that is down holds no WAL back.
                var slot = await connection.CreatePgOutputReplicationSlot("outbox_wal_" + Guid.NewGuid().ToString("N"),
                    temporarySlot: true, slotSnapshotInitMode: LogicalSlotSnapshotInitMode.NoExport, cancellationToken: ct);
                SlotName = slot.Name;
                wake.Set(true);
                // The first failure after a connection is its loss, not an attempt.
                var again = Interlocked.Increment(ref _connections) > 1;
                if (again || failures > 0) OutboxLogger.LogWalWatchReconnected(_logger, Publication, again ? failures - 1 : failures);
                failures = 0;
                // Anything committed while nobody watched. The slot streams from its creation, so nothing after this is missed.
                _local.SignalNewMessages();
                using var confirming = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var confirm = ConfirmReceivedAsync(connection, confirming.Token);
                try
                {
                    var inserted = false;
                    // A transaction arrives whole and only after its commit, so one signal per transaction that inserted.
                    await foreach (var message in connection.StartReplication(slot,
                        new PgOutputReplicationOptions(Publication, PgOutputProtocolVersion.V1, binary: true), ct))
                    {
                        if (message is InsertMessage)
                        {
                            inserted = true;
                        }
                        else if (message is CommitMessage && inserted)
                        {
                            inserted = false;
                            _local.SignalNewMessages();
                        }
                    }
                }
                finally
                {
                    await confirming.CancelAsync();
                    await confirm;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                wake.Set(false);
                var delay = TimeSpan.FromSeconds(Math.Min(30, 1 << Math.Min(failures++, 5)));
                OutboxLogger.LogWalWatchFailed(_logger, ex, Publication, delay);
                // A commit may have been missed with the connection.
                _local.SignalNewMessages();
                try { await Task.Delay(delay, _timeProvider, ct); }
                catch (OperationCanceledException) { return; }
            }
        }
    }

    // Nothing is replayed from the slot, so all WAL received counts as done. Unconfirmed, the server would keep every
    // segment written since the connection opened, including those of other tables, which reach here as keepalives only.
    private async Task ConfirmReceivedAsync(LogicalReplicationConnection connection, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(StatusInterval, _timeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(ct)) connection.SetReplicationStatus(connection.LastReceivedLsn);
        }
        catch (OperationCanceledException) { }
    }

    private async Task EnsurePublicationAsync(CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(_setupConnectionString);
        await connection.OpenAsync(ct);
        await using (var exists = new NpgsqlCommand("SELECT 1 FROM pg_publication WHERE pubname = $1", connection) { Parameters = { new() { Value = Publication } } })
            if (await exists.ExecuteScalarAsync(ct) is not null) return;
        // Inserts only: outcome updates and purges are never sent. From PostgreSQL 15 only the id is sent, so payloads do
        // not cross this connection; publishing through the root makes that column list apply to partitions too.
        var columns = connection.PostgreSqlVersion.Major >= 15 ? " (id)" : "";
        try
        {
            // Every writer inserts into the layout's last table in the transaction that saves a message; under Split that is
            // the state table, whose new rows are an id and nothing else.
            await using var create = new NpgsqlCommand(
                $"CREATE PUBLICATION \"{Publication}\" FOR TABLE {Sql.Prefix}{Sql.Tables[^1]}{columns} WITH (publish = 'insert', publish_via_partition_root = true)", connection);
            await create.ExecuteNonQueryAsync(ct);
        }
        // Another dispatcher created it first.
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.DuplicateObject) { }
    }

    /// <summary>Stops watching and waits until the connection is closed.</summary>
    public async ValueTask DisposeAsync() => await Stop();

    /// <summary>Stops watching; the connection closes in the background.</summary>
    public void Dispose() => _ = Stop();

    // The watch loop's task the first time, a completed task after that.
    private Task Stop()
    {
        lock (_gate)
        {
            if (_stop.IsCancellationRequested) return Task.CompletedTask;
#pragma warning disable CA1849, VSTHRD103 // Dispose is synchronous too, and the token's callbacks only wake waiters.
            _stop.Cancel();
#pragma warning restore CA1849, VSTHRD103
            return _watching ?? Task.CompletedTask;
        }
    }
}
