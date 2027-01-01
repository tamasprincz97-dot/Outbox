using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RabbitMQ.Client;

namespace Princz.Outbox.Transport.RabbitMq;

/// <summary>
/// A RabbitMQ publisher that tells a destination that hangs, such as a quorum queue without a majority, from a broker that is
/// down, so that <c>OutboxOptions.DestinationTimeout</c> can be set. It owns two connections: one for the messages, and a side
/// connection for the probes of a paused destination and for destinations that may be the one that hangs.
/// </summary>
/// <remarks>
/// <para>When a message has had no answer for its limit, the publisher asks the broker on the message's channel, then on a channel
/// without messages, then with a message on a new connection. The first answer says what is silent: the destination, the channel, the
/// connection or the broker. A silent channel or connection is replaced, and the destinations that had messages on it go over the side
/// connection, each on a channel of its own, until they have answered once.</para>
/// <para>No channel holds more than 31 messages without an answer, because RabbitMQ stops reading a connection past 32 for one
/// queue on one channel. With more messages in flight than 31 for each channel, raise
/// <see cref="RabbitMqOutboxPublisherOptions.ChannelCount"/>.</para>
/// <para>A destination is an exchange with its routing key. When several of them lead to one queue, name them alike with
/// <c>OutboxOptions.DestinationForType</c>, or each is found and paused on its own.</para>
/// </remarks>
public sealed class RabbitMqIsolatingOutboxPublisher : IOutboxIsolatingPublisher, IOutboxWireFormatsPublisher, IAsyncDisposable
{
    /// <summary>Silent channels that stay open on one connection; at the next one the whole connection is replaced.</summary>
    internal const int MaxHeldChannels = 4;

    private static readonly Action<ILogger, string, TimeSpan, Exception?> LogPathReplaced = LoggerMessage.Define<string, TimeSpan>(LogLevel.Warning,
        new EventId(3, "RabbitMqPathReplaced"), "A RabbitMQ {Path} gave no answer for {Duration}, although the broker did, and was replaced.");
    private static readonly Action<ILogger, Exception?> LogNotOpened = LoggerMessage.Define(LogLevel.Warning,
        new EventId(4, "RabbitMqConnectionNotOpened"), "A RabbitMQ connection that the isolation of destinations needs could not be opened; it is tried again.");

    // Compared by reference: the message was on a path that was replaced, and nothing else is known about it.
    private static readonly string ReplacedText = new("The RabbitMQ channel or connection of this message was replaced.");
    private static readonly OutboxPublishResult Silent = OutboxPublishResult.Outage("RabbitMQ gives no answer.");

    private readonly Func<CancellationToken, Task<IConnection>> _connect;
    private readonly RabbitMqOutboxPublisherOptions _options;
    private readonly OutboxWireCache<RabbitMqWireFormat>? _wire;
    private readonly ILogger _logger;
    private readonly RabbitMqIsolationTimes _times;
    private readonly ConcurrentDictionary<int, string> _names = new();
    private readonly ConcurrentDictionary<string, string> _queueNames = new(StringComparer.Ordinal);
    // Destinations that had messages on a replaced path and have not answered since: they go over the side connection.
    private readonly ConcurrentDictionary<string, byte> _suspects = new(StringComparer.Ordinal);
    private readonly ConcurrentBag<RabbitMqHandOver> _handOvers = [];
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _gate = new();
    private volatile Path _main;
    private volatile Path? _side;
    private Task<Path?>? _openingSide;
    private long _sideFailedAt;
    private uint _next;
    // The limit of the last watched send, for a message sent alone, which gets none from the dispatcher.
    private long _limitTicks = TimeSpan.TicksPerSecond;
    // Watched sends in flight, and whether the watch sleeps because there were none.
    private int _sending;
    private int _asleep;
    private readonly SemaphoreSlim _wake = new(0);
    private readonly Task _watch;
    private bool _disposed;
    private Task? _disposeTask;

    /// <summary>A connection with its channels.</summary>
    private sealed class Path(RabbitMqOutboxPublisher publisher, RabbitMqOutboxPublisher.ChannelSlot control, bool isSide)
    {
        internal RabbitMqOutboxPublisher Publisher => publisher;
        internal IConnection Connection => publisher.Connection;
        /// <summary>The channel that carries no messages, for the question whether the connection still works.</summary>
        internal RabbitMqOutboxPublisher.ChannelSlot Control => control;
        internal bool IsSide => isSide;
        /// <summary>
        /// On the side connection: one channel for each destination, so that one that hangs holds only its own.
        /// ponytail: never removed; there is one for each destination that was ever silent or suspected.
        /// </summary>
        internal readonly ConcurrentDictionary<string, RabbitMqOutboxPublisher.ChannelSlot> Own = new(StringComparer.Ordinal);
        /// <summary>Channels taken out of use whose messages the broker may still answer. Locked by itself.</summary>
        internal readonly List<RabbitMqConfirmedChannel> Held = [];
        // Under the publisher's gate.
        internal Task<bool>? Replacing;
        internal long NotBefore;
        internal bool Retired;

        internal IEnumerable<RabbitMqConfirmedChannel> Channels()
        {
            var slots = isSide ? Own.Values : (IEnumerable<RabbitMqOutboxPublisher.ChannelSlot>)publisher.Slots;
            foreach (var slot in slots)
                if (slot.Current is { } channel) yield return channel;
            RabbitMqConfirmedChannel[] held;
            lock (Held) held = [.. Held];
            foreach (var channel in held) yield return channel;
        }
    }

    private RabbitMqIsolatingOutboxPublisher(Func<CancellationToken, Task<IConnection>> connect, RabbitMqOutboxPublisherOptions options,
        ILogger? logger, RabbitMqIsolationTimes times, Path main)
    {
        _connect = connect;
        _options = options;
        _wire = RabbitMqOutboxPublisher.WireCache(options);
        _logger = logger ?? NullLogger.Instance;
        _times = times;
        _main = main;
        // The watch must not keep the first caller's execution context.
        using (ExecutionContext.SuppressFlow()) _watch = Task.Run(WatchAsync);
    }

    /// <summary>Opens the first connection and its channels.</summary>
    /// <param name="connect">
    /// Opens a connection, and may declare the topology on it. It is called again for the side connection and whenever a connection
    /// is replaced, and must return a new connection each time. The publisher owns and disposes what it returns.
    /// </param>
    /// <param name="options">The options, as for <see cref="RabbitMqOutboxPublisher"/>.</param>
    /// <param name="ct">Cancels the opening.</param>
    public static ValueTask<RabbitMqIsolatingOutboxPublisher> CreateAsync(Func<CancellationToken, Task<IConnection>> connect,
        RabbitMqOutboxPublisherOptions options, CancellationToken ct = default) => CreateAsync(connect, options, null, RabbitMqIsolationTimes.Default, ct);

    internal static async ValueTask<RabbitMqIsolatingOutboxPublisher> CreateAsync(Func<CancellationToken, Task<IConnection>> connect,
        RabbitMqOutboxPublisherOptions options, ILogger? logger, RabbitMqIsolationTimes times, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connect);
        RabbitMqOutboxPublisher.Validate(options);
        var connection = await connect(ct) ?? throw NoConnection();
        try
        {
            var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection, options, logger, ct);
            return await AdoptAsync(connect, options, logger, times, publisher, ct);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    /// <summary>Takes over a publisher together with its connection.</summary>
    internal static async ValueTask<RabbitMqIsolatingOutboxPublisher> AdoptAsync(Func<CancellationToken, Task<IConnection>> connect,
        RabbitMqOutboxPublisherOptions options, ILogger? logger, RabbitMqIsolationTimes times, RabbitMqOutboxPublisher publisher, CancellationToken ct) =>
        new(connect, options, logger, times, new Path(publisher, await ControlAsync(publisher, ct), isSide: false));

    /// <summary>A channel without messages, open before it is needed: on a connection that stands still none can be opened.</summary>
    private static async Task<RabbitMqOutboxPublisher.ChannelSlot> ControlAsync(RabbitMqOutboxPublisher publisher, CancellationToken ct)
    {
        var slot = new RabbitMqOutboxPublisher.ChannelSlot(null);
        if (await publisher.ChannelOfAsync(slot, ct) is null) throw new InvalidOperationException(slot.OpenFailure);
        return slot;
    }

    private static InvalidOperationException NoConnection() => new("The connect function returned no connection.");

    OutboxWireFormats? IOutboxWireFormatsPublisher.WireFormats => _wire?.Formats;

    /// <inheritdoc cref="RabbitMqOutboxPublisher.SendsToQueues"/>
    public bool SendsToQueues => true;

    /// <summary>For tests: the destinations that go over the side connection, and the connections in use.</summary>
    internal ICollection<string> Suspects => _suspects.Keys;
    internal IConnection MainConnection => _main.Connection;
    internal IConnection? SideConnection => _side?.Connection;
    /// <summary>For tests: the most messages without an answer on one channel in use.</summary>
    internal int MostUnanswered => _main.Channels().Concat(_side?.Channels() ?? []).Select(static channel => channel.Unanswered).DefaultIfEmpty().Max();

    /// <summary>The exchange and the routing key of the type's messages.</summary>
    public string GetDestination(int typeId) => _names.TryGetValue(typeId, out var name) ? name : _names.GetOrAdd(typeId, NameOf(_options, _wire, typeId));

    /// <summary>The destination of the queue that the message names, or else of its type. Without a string for each message.</summary>
    private string DestinationOf(in OutboxStoredMessage message) => OutboxQueues.TryRead(message, out var queue) && queue is not null
        ? _queueNames.GetOrAdd(queue, static (queue, publisher) => ((IOutboxIsolatingPublisher)publisher).GetDestination(queue), this)
        : GetDestination(message.TypeId);

    internal static string NameOf(RabbitMqOutboxPublisherOptions options, OutboxWireCache<RabbitMqWireFormat>? wire, int typeId)
    {
        var (exchange, key) = wire?.Of(typeId) is { ExchangeName: { } named } format ? (named, format.RoutingKey.Value)
            : (options.Exchange, options.RoutingKeyForType?.Invoke(typeId) ?? options.RoutingKey);
        return exchange.Length == 0 ? "queue " + key : key.Length == 0 ? exchange : $"{exchange}/{key}";
    }

    /// <summary>Publishes over the first connection, without a limit; a dispatcher that isolates destinations does not call it.</summary>
    public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default) =>
        _main.Publisher.PublishAsync(message, ct);

    /// <summary>Publishes over the side connection on a channel of the message's destination, so nothing else has to wait for it.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<OutboxPublishResult> PublishAloneAsync(OutboxStoredMessage message, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var watch = new RabbitMqWatch(new OutboxSendLimit(new TimeSpan(Volatile.Read(ref _limitTicks))), DestinationOf(message));
        BeginSend();
        try { return await SendOnSideAsync(message, watch, alone: true, ct); }
        finally { Interlocked.Decrement(ref _sending); }
    }

    /// <inheritdoc/>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<OutboxPublishResult> PublishWithinAsync(OutboxStoredMessage message, OutboxSendLimit limit, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var watch = new RabbitMqWatch(limit, DestinationOf(message));
        BeginSend();
        try
        {
            if (!limit.IsProbe)
            {
                if (Volatile.Read(ref _limitTicks) != limit.Timeout.Ticks) Volatile.Write(ref _limitTicks, limit.Timeout.Ticks);
                if (!_suspects.ContainsKey(watch.Destination))
                {
                    var result = await SendOnMainAsync(message, watch, ct);
                    if (!IsReplaced(result)) return result;
                }
            }
            return await SendOnSideAsync(message, watch, alone: false, ct);
        }
        finally { Interlocked.Decrement(ref _sending); }
    }

    private static bool IsReplaced(in OutboxPublishResult result) => ReferenceEquals(result.Error, ReplacedText);
    private static RabbitMqVerdictException Replaced() => new(OutboxPublishResult.Interrupted(ReplacedText));

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<OutboxPublishResult> SendOnMainAsync(OutboxStoredMessage message, RabbitMqWatch watch, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            var main = _main;
            if (SlotWithRoom(main) is { } slot)
            {
                var result = await SendOnAsync(main, slot, message, watch, alone: false, ct);
                // The connection was replaced under this message, before or after it was sent.
                if (result is { Status: OutboxPublishStatus.Outage } && _main != main) continue;
                if (result is { } known) return known;
            }
            if (Stopwatch.GetElapsedTime(started) >= watch.Limit.Timeout) return OutboxPublishResult.NotSent;
            // ponytail: polls for room. With the defaults, 32 in flight on 4 channels of 31, it never gets here.
            await Task.Delay(_times.RoomPoll, ct);
        }
    }

    private RabbitMqOutboxPublisher.ChannelSlot? SlotWithRoom(Path main)
    {
        var slots = main.Publisher.Slots;
        for (var i = 0; i < slots.Length; i++)
        {
            var slot = slots[Interlocked.Increment(ref _next) % (uint)slots.Length];
            if (slot.Current is not { } channel || channel.Unanswered < RabbitMqConfirmedChannel.MaxUnanswered) return slot;
        }
        return null;
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<OutboxPublishResult> SendOnSideAsync(OutboxStoredMessage message, RabbitMqWatch watch, bool alone, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            // Without a side connection nothing was sent: no outage, because the other destinations do not need it.
            if (await SideAsync(watch.Limit.Timeout, ct) is not { } side) return OutboxPublishResult.NotSent;
            var slot = side.Own.GetOrAdd(watch.Destination, static _ => new RabbitMqOutboxPublisher.ChannelSlot(null));
            RenewOwn(slot);
            var result = await SendOnAsync(side, slot, message, watch, alone, ct);
            if (result is { } known && !IsReplaced(known) && !(known.Status == OutboxPublishStatus.Outage && _side != side))
            {
                // An answer of any kind: the destination goes back to the shared channels.
                if (known.Status is OutboxPublishStatus.Published or OutboxPublishStatus.Failed) _suspects.TryRemove(watch.Destination, out _);
                return known;
            }
            if (result is null && Stopwatch.GetElapsedTime(started) >= watch.Limit.Timeout) return OutboxPublishResult.NotSent;
            await Task.Delay(_times.RoomPoll, ct);
        }
    }

    /// <summary>
    /// Replaces the channel of a destination before its messages without an answer can stop the side connection. The broker does not
    /// answer the close of a channel that a queue holds, so nobody waits for it.
    /// </summary>
    private static void RenewOwn(RabbitMqOutboxPublisher.ChannelSlot slot)
    {
        if (slot.Current is not { } channel || channel.Abandoned < RabbitMqConfirmedChannel.MaxAbandoned) return;
        if (Interlocked.CompareExchange(ref slot.Current, null, channel) != channel) return;
        channel.DecideAll(Replaced());
        _ = CloseQuietlyAsync(channel);
    }

    /// <summary>One send with its limit. Null when it was not sent, because the channel had no room or the client did not take it in time.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<OutboxPublishResult?> SendOnAsync(Path path, RabbitMqOutboxPublisher.ChannelSlot slot, OutboxStoredMessage message,
        RabbitMqWatch watch, bool alone, CancellationToken ct)
    {
        if (!_handOvers.TryTake(out var handOver)) handOver = new RabbitMqHandOver();
        var expired = false;
        try
        {
            var result = await path.Publisher.PublishWatchedAsync(slot, message, watch, handOver, alone, ct);
            expired = result is null && handOver.Token.IsCancellationRequested;
            return result;
        }
        finally
        {
            if (handOver.TryReset()) _handOvers.Add(handOver);
            // Nothing of this message is on the way whose silence would raise a question.
            if (expired) _ = CheckAsync(path);
        }
    }

    private void BeginSend()
    {
        Interlocked.Increment(ref _sending);
        if (Volatile.Read(ref _asleep) == 1 && Interlocked.Exchange(ref _asleep, 0) == 1) _wake.Release();
    }

    /// <summary>
    /// Looks for sends past their limit, so that a send costs no timer. A limit is seen up to one tick late.
    /// </summary>
    private async Task WatchAsync()
    {
        using var timer = new PeriodicTimer(_times.Tick);
        try
        {
            while (true)
            {
                if (Volatile.Read(ref _sending) == 0)
                {
                    Interlocked.Exchange(ref _asleep, 1);
                    // A send that began before it could see the flag is found here; otherwise it wakes the watch.
                    if (Volatile.Read(ref _sending) == 0 || Interlocked.Exchange(ref _asleep, 0) == 0) await _wake.WaitAsync(_stop.Token);
                }
                await timer.WaitForNextTickAsync(_stop.Token);
                Look(_main);
                if (_side is { } side) Look(side);
            }
        }
        catch (OperationCanceledException) { /* The publisher is disposed. */ }
    }

    private void Look(Path path)
    {
        foreach (var channel in path.Channels())
            if (channel.TakeOverdue() is { } overdue) _ = JudgeAsync(path, channel, overdue);
        lock (path.Held)
        {
            for (var i = path.Held.Count - 1; i >= 0; i--)
            {
                var channel = path.Held[i];
                if (channel is { IsOpen: true, Unanswered: > 0 }) continue;
                path.Held.RemoveAt(i);
                _ = CloseQuietlyAsync(channel);
            }
        }
    }

    /// <summary>Asks what is silent and ends the waits of <paramref name="overdue"/> accordingly. Never throws.</summary>
    private async Task JudgeAsync(Path path, RabbitMqConfirmedChannel channel, List<ulong> overdue)
    {
        var verdict = Silent;
        try
        {
            if (path.Publisher.BlockedText is { } blocked) verdict = OutboxPublishResult.Outage(blocked);
            else if (await channel.AnswersAsync(_times.Question))
            {
                await Task.Delay(_times.Grace, _stop.Token);
                foreach (var sequence in overdue) channel.Decide(sequence, new RabbitMqVerdictException(OutboxPublishResult.NoAnswer), mayKeepWaiting: true);
                // It holds too many messages that nobody waits for: the others on it go on, and new ones go to another channel.
                if (!path.IsSide && channel.Abandoned >= RabbitMqConfirmedChannel.MaxAbandoned && !TryHold(path, channel)) _ = ReplaceAsync(path);
                return;
            }
            else if (await ControlAnswersAsync(path))
            {
                await Task.Delay(_times.Grace, _stop.Token);
                // Only this destination uses the channel, and it stays in use: the broker goes on with it once the queue is back.
                if (path.IsSide) verdict = OutboxPublishResult.NoAnswer;
                else if (TryHold(path, channel))
                {
                    channel.AddDestinations(_suspects);
                    channel.DecideAll(Replaced());
                    return;
                }
                else if (await ReplacedInTimeAsync(path)) return;
            }
            else if (await ReplacedInTimeAsync(path)) return;
        }
        catch (Exception)
        {
            // Disposal, or a question that failed with its connection: an outage, which costs no message anything.
        }
        foreach (var sequence in overdue) channel.Decide(sequence, new RabbitMqVerdictException(verdict));
    }

    /// <summary>A path on which the client could not even hand over a message.</summary>
    private async Task CheckAsync(Path path)
    {
        try
        {
            if (path.Publisher.BlockedText is null && !await ControlAnswersAsync(path)) await ReplaceAsync(path);
        }
        catch (Exception) { /* The next message asks again. */ }
    }

    private async Task<bool> ControlAnswersAsync(Path path)
    {
        // A control channel that the broker closed is opened again, which is a question too.
        var opening = path.Publisher.ChannelOfAsync(path.Control, _stop.Token).AsTask();
        try { return await opening.WaitAsync(_times.Question) is { } control && await control.AnswersAsync(_times.Question); }
        catch (TimeoutException) { return false; }
    }

    private async Task<bool> ReplacedInTimeAsync(Path path)
    {
        try { return await ReplaceAsync(path).WaitAsync(_times.Question); }
        // It goes on, and later messages find the new connection.
        catch (TimeoutException) { return false; }
    }

    /// <summary>
    /// Takes a channel out of use. It stays open, because the broker would not answer its close and may still answer its messages.
    /// False when the connection holds enough of them already.
    /// </summary>
    private bool TryHold(Path path, RabbitMqConfirmedChannel channel)
    {
        lock (path.Held)
        {
            if (path.Held.Contains(channel)) return true;
            if (path.Held.Count >= MaxHeldChannels) return false;
            path.Held.Add(channel);
        }
        foreach (var slot in path.Publisher.Slots) Interlocked.CompareExchange(ref slot.Current, null, channel);
        Report("channel");
        return true;
    }

    /// <summary>
    /// Replaces a connection once a new one has shown that the broker answers. False when it does not, or when the last
    /// replacement was a moment ago. One attempt runs at a time, and every caller gets its result.
    /// </summary>
    private Task<bool> ReplaceAsync(Path path)
    {
        lock (_gate)
        {
            if (path.Retired) return Task.FromResult(true);
            if (path.Replacing is { IsCompleted: false } running) return running;
            if (_disposed || Environment.TickCount64 < path.NotBefore) return Task.FromResult(false);
            using (ExecutionContext.SuppressFlow()) return path.Replacing = Task.Run(() => ReplaceCoreAsync(path));
        }
    }

    private async Task<bool> ReplaceCoreAsync(Path path)
    {
        var fresh = await TryOpenAsync(path.IsSide, check: true);
        lock (_gate)
        {
            if (fresh is null || _disposed) path.NotBefore = Environment.TickCount64 + (long)_times.OpenHold.TotalMilliseconds;
            else
            {
                fresh.NotBefore = Environment.TickCount64 + (long)_times.ReplaceHold.TotalMilliseconds;
                path.Retired = true;
                // Before the new connection is in use, so a destination that may hang does not go there.
                if (!path.IsSide)
                    foreach (var channel in path.Channels()) channel.AddDestinations(_suspects);
                if (path.IsSide) _side = fresh;
                else _main = fresh;
            }
        }
        if (fresh is null) return false;
        if (!path.Retired)
        {
            await CloseAsync(fresh);
            return false;
        }
        foreach (var channel in path.Channels()) channel.DecideAll(Replaced());
        Report("connection");
        _ = CloseAsync(path);
        return true;
    }

    /// <summary>The side connection, opened when first needed. Null when that fails or takes longer than <paramref name="patience"/>.</summary>
    private ValueTask<Path?> SideAsync(TimeSpan patience, CancellationToken ct)
    {
        if (_side is { Connection.IsOpen: true } side) return new(side);
        Task<Path?> opening;
        lock (_gate)
        {
            if (_side is { Connection.IsOpen: true } opened) return new(opened);
            if (_disposed) return default;
            if (_openingSide is { IsCompleted: false } running) opening = running;
            else
            {
                if (_sideFailedAt != 0 && Stopwatch.GetElapsedTime(_sideFailedAt) < _times.OpenHold) return WaitNoneAsync(patience, ct);
                using (ExecutionContext.SuppressFlow()) opening = _openingSide = Task.Run(OpenSideAsync);
            }
        }
        return WaitAsync(opening, patience, ct);
    }

    // As long as an attempt would take, so that rows without a side connection are not read again at once.
    private static async ValueTask<Path?> WaitNoneAsync(TimeSpan patience, CancellationToken ct)
    {
        await Task.Delay(patience, ct);
        return null;
    }

    private static async ValueTask<Path?> WaitAsync(Task<Path?> opening, TimeSpan patience, CancellationToken ct)
    {
        try { return await opening.WaitAsync(patience, ct); }
        catch (TimeoutException) { return null; }
    }

    private async Task<Path?> OpenSideAsync()
    {
        var side = await TryOpenAsync(isSide: true, check: false);
        Path? old = null;
        lock (_gate)
        {
            if (side is null) _sideFailedAt = Stopwatch.GetTimestamp();
            else if (!_disposed)
            {
                _sideFailedAt = 0;
                old = _side;
                if (old is not null) old.Retired = true;
                _side = side;
            }
        }
        if (side is not null && _side != side)
        {
            await CloseAsync(side);
            return null;
        }
        if (old is not null) _ = CloseAsync(old);
        return side;
    }

    /// <summary>A new connection with its channels. Null when it cannot be opened, or when <paramref name="check"/> finds that the broker stores nothing.</summary>
    private async Task<Path?> TryOpenAsync(bool isSide, bool check)
    {
        IConnection? connection = null;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        limit.CancelAfter(_times.OpenLimit);
        try
        {
            connection = await _connect(limit.Token) ?? throw NoConnection();
            if (ReferenceEquals(connection, _main.Connection) || ReferenceEquals(connection, _side?.Connection))
            {
                // It is in use, so it is not this attempt's to close.
                connection = null;
                throw new InvalidOperationException("The connect function returned a connection that the publisher already uses. It must open a new one each time.");
            }
            if (!check || await TakesMessagesAsync(connection, limit.Token))
            {
                var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection, _options, _logger, limit.Token, isSide ? 1 : null);
                return new Path(publisher, isSide ? publisher.Slots[0] : await ControlAsync(publisher, limit.Token), isSide);
            }
        }
        catch (Exception ex)
        {
            if (!_stop.IsCancellationRequested) Log(() => LogNotOpened(_logger, ex));
        }
        if (connection is not null) await CloseQuietlyAsync(connection);
        return null;
    }

    /// <summary>
    /// The last question: a message to a queue that does not exist, on a connection of its own. Any answer counts, a refusal too.
    /// <c>basic.qos</c> will not do here: during a memory alarm it is answered on a connection that has not published, and a message is not.
    /// </summary>
    private async Task<bool> TakesMessagesAsync(IConnection connection, CancellationToken ct)
    {
        var channel = await connection.CreateChannelAsync(RabbitMqConfirmedChannel.Options, ct);
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        channel.BasicReturnAsync += (_, _) => Answer();
        channel.BasicAcksAsync += (_, _) => Answer();
        channel.BasicNacksAsync += (_, _) => Answer();
        channel.ChannelShutdownAsync += (_, reason) => reason.Initiator == ShutdownInitiator.Peer && connection.IsOpen ? Answer() : Task.CompletedTask;
        await channel.BasicPublishAsync(string.Empty, "princz.outbox.check." + Guid.NewGuid().ToString("N"), mandatory: true, ReadOnlyMemory<byte>.Empty, ct);
        try { await answered.Task.WaitAsync(_times.CheckAnswer, ct); }
        catch (TimeoutException) { return false; }
        _ = CloseQuietlyAsync(channel);
        return true;

        Task Answer()
        {
            answered.TrySetResult();
            return Task.CompletedTask;
        }
    }

    private void Report(string path)
    {
        try { OutboxInstrumentation.PathsReplaced.Add(1, new KeyValuePair<string, object?>("outbox.path", path)); }
        catch (Exception) { /* A listener of the application must not stop the repair. */ }
        Log(() => LogPathReplaced(_logger, path, new TimeSpan(Volatile.Read(ref _limitTicks)), null));
    }

    private static void Log(Action write)
    {
        try { write(); }
        catch (Exception) { /* Nor must its logger. */ }
    }

    private static async Task CloseQuietlyAsync(RabbitMqConfirmedChannel channel) => await CloseQuietlyAsync(channel.Channel);

    private static async Task CloseQuietlyAsync(IChannel channel)
    {
        try { await channel.AbortAsync(CancellationToken.None); }
        catch (Exception) { /* It is given up either way. */ }
    }

    private static async Task CloseQuietlyAsync(IConnection connection)
    {
        try
        {
            await connection.AbortAsync(TimeSpan.FromSeconds(5));
            await connection.DisposeAsync();
        }
        catch (Exception) { /* It is given up either way. */ }
    }

    /// <summary>The connection first: the broker may not answer the close of a channel, and with the connection all of them end.</summary>
    private static async Task CloseAsync(Path path)
    {
        await path.Publisher.DrainAsync();
        await CloseQuietlyAsync(path.Connection);
        try { await path.Publisher.DisposeAsync(); }
        catch (Exception) { /* Its channels have ended with the connection. */ }
    }

    /// <summary>Waits for the messages in flight, then closes both connections.</summary>
    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _disposed = true;
            return new ValueTask(_disposeTask ??= DisposeCoreAsync());
        }
    }

    private async Task DisposeCoreAsync()
    {
        await Task.Yield();
        Task? replacing, openingSide;
        lock (_gate) (replacing, openingSide) = (_main.Replacing, _openingSide);
        // The watch goes on until the messages in flight have ended: it is what ends the wait of a silent one.
        await _main.Publisher.DrainAsync();
        if (_side is { } draining) await draining.Publisher.DrainAsync();
        await _stop.CancelAsync();
        await _watch;
        if (replacing is not null) await replacing;
        if (openingSide is not null) await openingSide;
        await CloseAsync(_main);
        if (_side is { } side)
        {
            if (side.Replacing is { } renewing) await renewing;
            await CloseAsync(side);
        }
        // Not disposed: a question that is still open may read the token.
    }
}

/// <summary>The times of the questions to the broker. Constants for an application; tests shorten some.</summary>
internal sealed record RabbitMqIsolationTimes
{
    internal static readonly RabbitMqIsolationTimes Default = new();

    /// <summary>How often the watch looks for sends past their limit.</summary>
    internal TimeSpan Tick { get; init; } = TimeSpan.FromMilliseconds(50);
    /// <summary>The longest wait for the answer to one question.</summary>
    internal TimeSpan Question { get; init; } = TimeSpan.FromMilliseconds(500);
    /// <summary>How long a send stays open after the questions, for an answer that is just arriving.</summary>
    internal TimeSpan Grace { get; init; } = TimeSpan.FromMilliseconds(250);
    /// <summary>The wait for the answer to the check message, which the waiting sends do not all sit out.</summary>
    internal TimeSpan CheckAnswer { get; init; } = TimeSpan.FromSeconds(3);
    internal TimeSpan OpenLimit { get; init; } = TimeSpan.FromSeconds(10);
    /// <summary>After an attempt to open a connection that failed.</summary>
    internal TimeSpan OpenHold { get; init; } = TimeSpan.FromSeconds(1);
    /// <summary>From one replaced connection to the next.</summary>
    internal TimeSpan ReplaceHold { get; init; } = TimeSpan.FromSeconds(5);
    internal TimeSpan RoomPoll { get; init; } = TimeSpan.FromMilliseconds(20);
}

/// <summary>Cancels a send that the client has not taken over within its limit. Reused while it has not fired.</summary>
internal sealed class RabbitMqHandOver
{
    private readonly CancellationTokenSource _source = new();
    private CancellationTokenRegistration _batch;
    private bool _started;

    internal CancellationToken Token => _source.Token;

    internal void StartLimit(TimeSpan limit, CancellationToken batch)
    {
        _started = true;
        _batch = batch.UnsafeRegister(static state => ((CancellationTokenSource)state!).Cancel(), _source); // ! The source given here.
        _source.CancelAfter(limit);
    }

    internal bool TryReset()
    {
        if (!_started) return true;
        _started = false;
        _batch.Dispose();
        _batch = default;
        if (_source.TryReset()) return true;
        _source.Dispose();
        return false;
    }
}
