using CommunityToolkit.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Npgsql.Replication;
using Npgsql.Replication.PgOutput;
using Npgsql.Replication.PgOutput.Messages;
using Princz.Outbox.Logging;
using Princz.Outbox.Outbox.Storage;

namespace Princz.Outbox.Outbox.BackgroundService;

/// <summary>
/// Wakes the worker by watching PostgreSQL's write-ahead log: a logical replication connection receives every commit that
/// inserted outbox rows, so a dispatcher in another process than the producers wakes within milliseconds of their commit.
/// Unlike LISTEN/NOTIFY the producers send nothing, so their commits take no notification lock. Opt in with
/// <c>AddOutboxWalWatcher</c>.
/// </summary>
/// <remarks>
/// <para>
/// The watcher only signals. The worker still claims rows with its usual query and keeps polling
/// (<see cref="Options.OutboxOptions.PollInterval"/>), so a missed signal costs latency only, and nothing is published from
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
/// Split layout).
/// </para>
/// </remarks>
public sealed class NpgsqlWalOutboxNotifier : IOutboxNotifier, IAsyncDisposable, IDisposable
{
    /// <summary>The default publication name.</summary>
    public const string DefaultPublication = "outbox_wal";

    private readonly OutboxNotifier _local = new();
    private readonly string _connectionString;
    private readonly string _setupConnectionString;
    private readonly string _table;
    private readonly ILogger _logger;
    private readonly TimeProvider _timeProvider;
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _gate = new();
    private Task? _watching;
    private int _connections;

    public NpgsqlWalOutboxNotifier(string connectionString, OutboxStorageLayout layout = OutboxStorageLayout.SingleTable,
        string publication = DefaultPublication, ILogger? logger = null, TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(connectionString);
        Publication = ValidatePublication(publication);
        _connectionString = connectionString;
        _setupConnectionString = new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString;
        // Every writer inserts into the layout's last table in the transaction that saves a message; under Split that is
        // the state table, whose new rows are an id and nothing else.
        _table = OutboxLayoutSql.For(layout).Tables[^1];
        _logger = logger ?? NullLogger.Instance;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>The publication watched: a lowercase identifier of at most 63 characters.</summary>
    public string Publication { get; }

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
            lock (_gate) _watching ??= WatchAsync(_stop.Token);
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
        var failures = 0;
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
                failures = 0;
                Interlocked.Increment(ref _connections);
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
                        if (message is InsertMessage) inserted = true;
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
            await using var create = new NpgsqlCommand(
                $"CREATE PUBLICATION \"{Publication}\" FOR TABLE outbox.{_table}{columns} WITH (publish = 'insert', publish_via_partition_root = true)", connection);
            await create.ExecuteNonQueryAsync(ct);
        }
        // Another dispatcher created it first.
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.DuplicateObject) { }
    }

    /// <summary>Stops watching and waits until the connection is closed.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Stop() is { } watching) await watching;
    }

    /// <summary>Stops watching; the connection closes in the background.</summary>
    public void Dispose() => Stop();

    private Task? Stop()
    {
        lock (_gate)
        {
            if (_stop.IsCancellationRequested) return null;
            _stop.Cancel();
            return _watching;
        }
    }
}
