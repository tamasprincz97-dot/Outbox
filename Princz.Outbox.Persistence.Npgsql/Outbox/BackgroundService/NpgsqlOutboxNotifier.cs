using System.Buffers;
using CommunityToolkit.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Princz.Outbox.Persistence.Npgsql;

/// <summary>
/// Wakes the worker through PostgreSQL LISTEN/NOTIFY, so a dispatcher in another process than the producers wakes within
/// milliseconds of their commit instead of at its next poll. Opt in with <c>AddOutboxListenNotify</c> in the producer and
/// the dispatcher processes. A producer's signal, raised after its commit, is sent as <c>NOTIFY</c> on <see cref="Channel"/>.
/// </summary>
/// <remarks>
/// The NOTIFY is not part of the producer's transaction: PostgreSQL makes every notifying transaction take one
/// cluster-wide lock for the length of its commit, which serialises the producers' commits (experiment E13). Instead one
/// background sender runs it on a pooled connection, and one NOTIFY covers every signal since the previous one. A failed
/// NOTIFY is logged and costs latency only, because the rows are committed and the listeners poll.
/// The first <see cref="WaitAsync"/> opens one dedicated connection, held for the notifier's life, so a producer-only process
/// never opens it. A dropped connection is reopened with a growing delay (1 s doubling to 30 s); meanwhile the worker's poll
/// carries on, and every (re)connect signals once, so messages committed while nobody listened are drained. Local signals
/// (producers in the same process) work as with <see cref="OutboxNotifier"/>. Give it a data source whose pool nothing
/// clears (not the dispatch source under <c>Lanes</c>); set <c>Keepalive</c> on it if a firewall drops idle connections:
/// the notifier also pings every 30 s of silence.
/// </remarks>
public sealed class NpgsqlOutboxNotifier : IOutboxNotifier, IAsyncDisposable, IDisposable
{
    /// <summary>The default channel name.</summary>
    public const string DefaultChannel = "outbox";

    private static readonly TimeSpan PingAfter = TimeSpan.FromSeconds(30);
    private readonly OutboxNotifier _local = new();
    private readonly NpgsqlDataSource _dataSource;
    private readonly ILogger _logger;
    private readonly TimeProvider _timeProvider;
#pragma warning disable CA2213, S2930 // Never disposed: late signals still read its token, and without a timer it holds nothing to release.
    private readonly CancellationTokenSource _stop = new();
#pragma warning restore CA2213, S2930
    private readonly Lock _gate = new();
    // Signals not yet sent as NOTIFY: any number of them before the sender's next round make one NOTIFY.
    private readonly OutboxNotifier _unsent = new();
    private readonly Func<string> _channel;
    private string? _notifySql;
    // One delegate for every LISTEN connection, not one per reconnect.
    private readonly NotificationEventHandler _onNotification;
    private Task? _listening;
    private Task? _sending;
    private int _connections;

    public NpgsqlOutboxNotifier(NpgsqlDataSource dataSource, string channel = DefaultChannel, ILogger? logger = null, TimeProvider? timeProvider = null)
        : this(dataSource, () => channel, logger, timeProvider) => ValidateChannel(channel);

    /// <summary>For the registration, which knows the channel only once the container is built.</summary>
    internal NpgsqlOutboxNotifier(NpgsqlDataSource dataSource, Func<string> channel, ILogger? logger, TimeProvider? timeProvider)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        _channel = channel;
        _dataSource = dataSource;
        _logger = logger ?? NullLogger.Instance;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _onNotification = (_, _) => _local.SignalNewMessages();
    }

    /// <summary>The LISTEN channel: a lowercase identifier of at most 63 characters.</summary>
    public string Channel => field ??= ValidateChannel(_channel());

    // A lowercase identifier, so it needs no escaping. The NOTIFY carries nothing worth a WAL flush, so its commit does not wait
    // for one.
    private string NotifySql => _notifySql ??= $"SELECT set_config('synchronous_commit', 'off', true), pg_notify('{Channel}', '')";

    /// <summary>How many times the LISTEN connection has been established (tests).</summary>
    internal int Connections => Volatile.Read(ref _connections);

    public void SignalNewMessages()
    {
        _local.SignalNewMessages();
        _unsent.SignalNewMessages();
        if (_sending is null)
            lock (_gate) _sending ??= StartDetached(() => SendAsync(_stop.Token));
    }

    /// <summary>Wakes the local waiter only, so a worker's poll does not wake every other dispatcher.</summary>
    public void Wake() => _local.SignalNewMessages();

    public ValueTask WaitAsync(CancellationToken ct)
    {
        if (_listening is null)
            lock (_gate) _listening ??= StartDetached(() => ListenAsync(_stop.Token));
        return _local.WaitAsync(ct);
    }

    /// <summary>
    /// Starts a loop that outlives its first caller, so without that caller's context: its connection would join the caller's
    /// <c>TransactionScope</c> and can abort it, and the caller's trace and async locals would live as long as the loop.
    /// </summary>
    internal static Task StartDetached(Func<Task> loop)
    {
        using (ExecutionContext.SuppressFlow()) return Task.Run(loop, CancellationToken.None);
    }

    internal static string ValidateChannel(string channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        if (!IsValidChannel(channel))
            ThrowHelper.ThrowArgumentException(nameof(channel), "A notify channel must be a lowercase identifier ([a-z_][a-z0-9_]*) of at most 63 characters.");
        return channel;
    }

    /// <summary>A lowercase identifier, so the quoted and unquoted names are the same channel.</summary>
    internal static bool IsValidChannel(string channel) =>
        channel.Length is > 0 and <= MaxIdentifierLength && !char.IsAsciiDigit(channel[0]) && !channel.AsSpan().ContainsAnyExcept(IdentifierCharacters);

    // PostgreSQL truncates longer identifiers.
    private const int MaxIdentifierLength = 63;
    private static readonly SearchValues<char> IdentifierCharacters = SearchValues.Create("abcdefghijklmnopqrstuvwxyz0123456789_");

    private async Task ListenAsync(CancellationToken ct)
    {
        // The host can stop before this loop has read the schema from its container.
        try { _ = Channel; }
        catch (ObjectDisposedException) { return; }
        var failures = 0;
        using var wake = new OutboxWakeConnection(OutboxWakeConnection.ListenNotify);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var connection = await _dataSource.OpenConnectionAsync(ct);
                connection.Notification += _onNotification;
                await using (var listen = new NpgsqlCommand($"LISTEN \"{Channel}\"", connection))
                    await listen.ExecuteNonQueryAsync(ct);
                wake.Set(true);
                // The first failure after a connection is its loss, not an attempt.
                var again = Interlocked.Increment(ref _connections) > 1;
                if (again || failures > 0) OutboxLogger.LogListenReconnected(_logger, Channel, again ? failures - 1 : failures);
                failures = 0;
                // Anything committed while nobody listened.
                _local.SignalNewMessages();
                await using var ping = new NpgsqlCommand("SELECT 1", connection);
                while (true)
                {
                    // Notifications arrive through the event while waiting; silence is checked with a ping, so a dead
                    // connection is noticed.
                    if (!await connection.WaitAsync(PingAfter, ct)) await ping.ExecuteNonQueryAsync(ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                wake.Set(false);
                var delay = TimeSpan.FromSeconds(Math.Min(30, 1 << Math.Min(failures++, 5)));
                OutboxLogger.LogListenFailed(_logger, ex, Channel, delay);
                // A notification may have been lost with the connection.
                _local.SignalNewMessages();
                try { await Task.Delay(delay, _timeProvider, ct); }
                catch (OperationCanceledException) { return; }
            }
        }
    }

    private async Task SendAsync(CancellationToken ct)
    {
        // As in ListenAsync.
        try { _ = Channel; }
        catch (ObjectDisposedException) { return; }
        // One command for every round: a data source command opens its own connection object for each execution and closes
        // it with the reader, so the object is reused. A failed round may leave that object in any state, so the next round
        // starts with a new command.
        NpgsqlCommand? notify = null;
        try
        {
            while (true)
            {
                try
                {
                    await _unsent.WaitAsync(ct);
                    notify ??= _dataSource.CreateCommand(NotifySql);
                    // The reader, not ExecuteNonQuery, which wraps it in one more Task per round.
                    await using var reader = await notify.ExecuteReaderAsync(ct);
                    while (await reader.NextResultAsync(ct)) { }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    if (notify is not null) await notify.DisposeAsync();
                    notify = null;
                    OutboxLogger.LogNotifyFailed(_logger, ex, Channel);
                    // Bounds the attempts and the log while the database cannot be reached; signals raised meanwhile wait.
                    try { await Task.Delay(TimeSpan.FromSeconds(1), _timeProvider, ct); }
                    catch (OperationCanceledException) { return; }
                }
            }
        }
        finally { if (notify is not null) await notify.DisposeAsync(); }
    }

    /// <summary>Stops listening and sending, and waits until the connections are released.</summary>
    public async ValueTask DisposeAsync()
    {
        var (listening, sending) = Stop();
        if (listening is not null) await listening;
        if (sending is not null) await sending;
    }

    /// <summary>Stops listening and sending; the connections are released in the background.</summary>
    public void Dispose() => Stop();

    private (Task? Listening, Task? Sending) Stop()
    {
        lock (_gate)
        {
            if (_stop.IsCancellationRequested) return default;
            _stop.Cancel();
            return (_listening, _sending);
        }
    }
}
