using System.Text.RegularExpressions;
using CommunityToolkit.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Princz.Outbox.Logging;

namespace Princz.Outbox.Outbox.BackgroundService;

/// <summary>
/// Wakes the worker through PostgreSQL LISTEN/NOTIFY, so a dispatcher in another process than the producers wakes within
/// milliseconds of their commit instead of at its next poll. Opt in with <c>AddOutboxListenNotify</c>; the producers'
/// Npgsql and EF writers then send <c>NOTIFY</c> in their transaction (delivered at commit) on <see cref="Channel"/>.
/// </summary>
/// <remarks>
/// The first <see cref="WaitAsync"/> opens one dedicated connection, held for the notifier's life, so a producer-only process
/// never opens it. A dropped connection is reopened with a growing delay (1 s doubling to 30 s); meanwhile the worker's poll
/// carries on, and every (re)connect signals once, so messages committed while nobody listened are drained. Local signals
/// (producers in the same process) work as with <see cref="OutboxNotifier"/>. Give it a data source whose pool nothing
/// clears (not the dispatch source under <c>Lanes</c>); set <c>Keepalive</c> on it if a firewall drops idle connections:
/// the notifier also pings every 30 s of silence.
/// </remarks>
public sealed partial class NpgsqlOutboxNotifier : IOutboxNotifier, IAsyncDisposable, IDisposable
{
    /// <summary>The default channel name.</summary>
    public const string DefaultChannel = "outbox";

    private static readonly TimeSpan PingAfter = TimeSpan.FromSeconds(30);
    private readonly OutboxNotifier _local = new();
    private readonly NpgsqlDataSource _dataSource;
    private readonly ILogger _logger;
    private readonly TimeProvider _timeProvider;
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _gate = new();
    private Task? _listening;
    private int _connections;

    public NpgsqlOutboxNotifier(NpgsqlDataSource dataSource, string channel = DefaultChannel, ILogger? logger = null, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        Channel = ValidateChannel(channel);
        _dataSource = dataSource;
        _logger = logger ?? NullLogger.Instance;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>The LISTEN channel: a lowercase identifier of at most 63 characters.</summary>
    public string Channel { get; }

    /// <summary>How many times the LISTEN connection has been established (tests).</summary>
    internal int Connections => Volatile.Read(ref _connections);

    public void SignalNewMessages() => _local.SignalNewMessages();

    public ValueTask WaitAsync(CancellationToken ct)
    {
        if (_listening is null)
            lock (_gate) _listening ??= ListenAsync(_stop.Token);
        return _local.WaitAsync(ct);
    }

    /// <summary>The statement a writer adds to its transaction to wake listeners on <paramref name="channel"/>.</summary>
    internal static string NotifySql(string channel) => $"NOTIFY \"{ValidateChannel(channel)}\"";

    internal static string ValidateChannel(string channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        if (!IsValidChannel(channel))
            ThrowHelper.ThrowArgumentException(nameof(channel), "A notify channel must be a lowercase identifier ([a-z_][a-z0-9_]*) of at most 63 characters.");
        return channel;
    }

    /// <summary>A lowercase identifier, so the quoted and unquoted names are the same channel.</summary>
    internal static bool IsValidChannel(string channel) => ChannelPattern().IsMatch(channel);

    [GeneratedRegex("^[a-z_][a-z0-9_]{0,62}$")]
    private static partial Regex ChannelPattern();

    private async Task ListenAsync(CancellationToken ct)
    {
        var failures = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var connection = await _dataSource.OpenConnectionAsync(ct);
                connection.Notification += (_, _) => _local.SignalNewMessages();
                await using (var listen = new NpgsqlCommand($"LISTEN \"{Channel}\"", connection))
                    await listen.ExecuteNonQueryAsync(ct);
                failures = 0;
                Interlocked.Increment(ref _connections);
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
                var delay = TimeSpan.FromSeconds(Math.Min(30, 1 << Math.Min(failures++, 5)));
                OutboxLogger.LogListenFailed(_logger, ex, Channel, delay);
                // A notification may have been lost with the connection.
                _local.SignalNewMessages();
                try { await Task.Delay(delay, _timeProvider, ct); }
                catch (OperationCanceledException) { return; }
            }
        }
    }

    /// <summary>Stops listening and waits until the connection is closed.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Stop() is { } listening) await listening;
    }

    /// <summary>Stops listening; the connection closes in the background.</summary>
    public void Dispose() => Stop();

    private Task? Stop()
    {
        lock (_gate)
        {
            if (_stop.IsCancellationRequested) return null;
            _stop.Cancel();
            return _listening;
        }
    }
}
