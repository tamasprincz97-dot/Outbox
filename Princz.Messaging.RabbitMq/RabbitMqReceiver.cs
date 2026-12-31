using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Princz.Outbox;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace Princz.Messaging.RabbitMq;

/// <summary>The settings of a <see cref="RabbitMqReceiver"/>.</summary>
internal sealed record RabbitMqReceiverOptions
{
    internal required RabbitMqQueue Queue { get; init; }

    /// <summary>How many groups run at the same time.</summary>
    internal int Workers { get; init; } = 8;

    /// <summary>The most messages of one commit. A worker takes what is there and does not wait for more.</summary>
    internal int GroupSize { get; init; } = 16;

    /// <summary>The first wait before a new connection. It doubles up to <see cref="ReconnectMaximum"/>, and half of it is random.</summary>
    internal TimeSpan ReconnectMinimum { get; init; } = TimeSpan.FromSeconds(1);

    internal TimeSpan ReconnectMaximum { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How long a stop whose time is over still waits for the handlers, after it cancelled them.</summary>
    internal TimeSpan AbortWait { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>How old a message with an unknown name may be and still go back uncounted. Longer than a deployment, in which old
    /// instances receive what only the new ones know. After it the attempts count, so a name that nobody handles ends as a dead letter.</summary>
    internal TimeSpan UnknownNameWait { get; init; } = TimeSpan.FromDays(1);

    // A full group for each worker, and with groups of one a second message that waits for it.
    internal ushort Prefetch => checked((ushort)(Workers * Math.Max(2, GroupSize)));
}

/// <summary>
/// Receives the messages of one queue, runs them in groups through a <see cref="GroupProcessor"/> for each worker, and tells the broker
/// how each ended. Keeps itself connected.
/// </summary>
/// <remarks>The recovery of RabbitMQ.Client is off: it would keep one channel object over several channels of the broker, and a tag needs to know
/// its own. See <see cref="RabbitMqSession"/>.</remarks>
internal sealed partial class RabbitMqReceiver : IAsyncDisposable
{
    private static readonly long LastSecond = DateTimeOffset.MaxValue.ToUnixTimeSeconds();

    private readonly ConnectionFactory _factory;
    private readonly RabbitMqReceiverOptions _options;
    private readonly FrozenDictionary<string, HandlerRoute> _routes;
    private readonly Func<GroupProcessor> _createProcessor;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly Channel<RabbitMqDelivery> _buffer = System.Threading.Channels.Channel.CreateUnbounded<RabbitMqDelivery>(); // The prefetch is its bound.
    private readonly ConcurrentQueue<RabbitMqDelivery> _free = new();
    private readonly CancellationTokenSource _stopping = new(), _abort = new();
    private readonly List<Task> _endings = [];
    private Task _workers = Task.CompletedTask, _running = Task.CompletedTask;
    private volatile RabbitMqSession? _session;
    private readonly UnknownNameLog _unknownLog = new();
    private long _returnedUnknown;

    /// <summary>Creates a receiver, which connects in <see cref="StartAsync"/>.</summary>
    /// <param name="factory">For a connection of its own. Its automatic recovery is turned off.</param>
    /// <param name="options">The queue and the limits.</param>
    /// <param name="routes">The handler for each message name. The names are the exchanges too.</param>
    /// <param name="createProcessor">Called once for each worker, which disposes it.</param>
    /// <param name="time">The clock of the waits.</param>
    /// <param name="logger">Gets lost connections, and messages that no handler sees.</param>
    internal RabbitMqReceiver(ConnectionFactory factory, RabbitMqReceiverOptions options, IReadOnlyDictionary<string, HandlerRoute> routes,
        Func<GroupProcessor> createProcessor, TimeProvider time, ILogger logger)
    {
        factory.AutomaticRecoveryEnabled = factory.TopologyRecoveryEnabled = false;
        _factory = factory;
        _options = options;
        _routes = routes.ToFrozenDictionary(StringComparer.Ordinal);
        _createProcessor = createProcessor;
        _time = time;
        _logger = new QuietLogger(logger);
    }

    /// <summary>The present session, or null while there is no connection.</summary>
    internal RabbitMqSession? Session => _session;

    /// <summary>How many deliveries went back because their name is unknown here.</summary>
    internal long ReturnedUnknown => Volatile.Read(ref _returnedUnknown);

    /// <summary>Connects, creates what is missing on the broker, and begins to receive.</summary>
    /// <param name="ct">Ends the start.</param>
    /// <param name="waitForBroker">False returns also when the broker cannot be reached, and connects later.</param>
    /// <exception cref="InvalidOperationException">The broker is too old.</exception>
    /// <exception cref="RabbitMQ.Client.Exceptions.RabbitMQClientException">The broker cannot be reached, or the queue exists with other arguments.</exception>
    internal async Task StartAsync(CancellationToken ct, bool waitForBroker = true)
    {
        // First, because a processor refuses a data source that it cannot use.
        var processors = new List<GroupProcessor>(_options.Workers);
        try
        {
            while (processors.Count < _options.Workers) processors.Add(_createProcessor());
            _session = await OpenAsync(ct);
        }
        catch (BrokerUnreachableException e) when (!waitForBroker && !IsRefusal(e))
        {
            LogNotConnected(_logger, e, _options.Queue.Name);
        }
        catch
        {
            foreach (var processor in processors) processor.Dispose();
            throw;
        }
        _workers = Task.WhenAll(processors.Select(processor => Task.Run(() => WorkAsync(processor), CancellationToken.None)));
        _running = Task.Run(StayConnectedAsync, CancellationToken.None);
    }

    // The broker answered, and will answer the same the next time.
    private static bool IsRefusal(BrokerUnreachableException error)
    {
        for (var inner = error.InnerException; inner is not null; inner = inner.InnerException)
            if (inner is PossibleAuthenticationFailureException or AuthenticationFailureException) return true;
        return false;
    }

    /// <summary>Finishes the running groups and gives everything else back uncounted. Can be called more than once.</summary>
    /// <param name="ct">Canceled when the handlers are no longer waited for; they are then canceled, and their messages go back.</param>
    internal async Task StopAsync(CancellationToken ct)
    {
        await using var _ = ct.UnsafeRegister(static abort => ((CancellationTokenSource)abort!).Cancel(), _abort);
        await _stopping.CancelAsync();
        await _running;
    }

    public async ValueTask DisposeAsync() => await StopAsync(CancellationToken.None);

    private async Task<RabbitMqSession> OpenAsync(CancellationToken ct)
    {
        var connection = await _factory.CreateConnectionAsync(ct);
        try
        {
            RabbitMqQueue.EnsureVersion(connection.ServerProperties);
            // One callback at a time: the tags reach the session in their order, and the answer to a cancel after the last delivery.
            var channel = await connection.CreateChannelAsync(new CreateChannelOptions(false, false, consumerDispatchConcurrency: 1), ct);
            await _options.Queue.DeclareAsync(channel, _routes.Keys, ct);
            var session = new RabbitMqSession(connection, channel, this);
            await session.ConsumeAsync(_options.Queue.Name, _options.Prefetch, ct);
            return session;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private async Task StayConnectedAsync()
    {
        var stop = Task.Delay(Timeout.Infinite, _stopping.Token);
        // Null when the broker was away at the start.
        _session ??= await OpenAgainAsync();
        while (_session is { } session)
        {
            await Task.WhenAny(session.Ended, stop);
            if (_stopping.IsCancellationRequested) break;
            LogLost(_logger, session.LostBecause, _options.Queue.Name);
            _session = null;
            // Beside the new one: a group that runs may still finish, and its answers need this channel if it lives.
            _endings.RemoveAll(ending => ending.IsCompleted);
            _endings.Add(session.EndAsync(_options.AbortWait, _abort.Token));
            _session = await OpenAgainAsync();
        }
        if (_session is { } last) _endings.Add(last.EndAsync(_options.AbortWait, _abort.Token));
        await Task.WhenAll(_endings);
        _buffer.Writer.TryComplete();
        if (await Task.WhenAny(_workers, AfterAbortAsync()) != _workers) LogAbandoned(_logger, _options.Queue.Name);
    }

    private async Task AfterAbortAsync()
    {
        await Task.Delay(Timeout.Infinite, _abort.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        // The sessions have waited for the handlers already. This is for a worker that is just finishing.
        await Task.Delay(TimeSpan.FromSeconds(1), CancellationToken.None);
    }

    // Null when the receiver stops.
    private async Task<RabbitMqSession?> OpenAgainAsync()
    {
        var wait = _options.ReconnectMinimum;
        while (true)
        {
            try
            {
                await Task.Delay(wait * (0.5 + (Random.Shared.NextDouble() / 2)), _time, _stopping.Token);
                return await OpenAsync(_stopping.Token);
            }
            catch (Exception) when (_stopping.IsCancellationRequested)
            {
                return null;
            }
            catch (Exception e)
            {
                LogNotConnected(_logger, e, _options.Queue.Name);
            }
            wait = wait * 2 < _options.ReconnectMaximum ? wait * 2 : _options.ReconnectMaximum;
        }
    }

    /// <summary>Copies a message, whose body is valid only during the callback. Null when no handler can see it.</summary>
    /// <param name="properties">The id and the name are read, and for an unknown name the time.</param>
    /// <param name="body">The body.</param>
    /// <param name="settlement">For null: what to tell the broker.</param>
    internal RabbitMqDelivery? Read(IReadOnlyBasicProperties properties, ReadOnlyMemory<byte> body, out Settlement settlement)
    {
        settlement = Settlement.DeadLetter;
        if (!Guid.TryParse(properties.MessageId, out var id) || id == Guid.Empty)
        {
            LogUnreadable(_logger, _options.Queue.Name);
            return null;
        }
        if (properties.Type is not { } name || !_routes.TryGetValue(name, out var route))
        {
            settlement = ForUnknownName(id, properties);
            return null;
        }
        if (!_free.TryDequeue(out var delivery)) delivery = new();
        delivery.Rented = ArrayPool<byte>.Shared.Rent(body.Length);
        body.CopyTo(delivery.Rented);
        (delivery.MessageId, delivery.Route, delivery.Body) = (id, route, delivery.Rented.AsMemory(0, body.Length));
        return delivery;
    }

    // A newer instance may know the name. The broker's count cannot tell a deployment from a mistake, but the age of the event can.
    private Settlement ForUnknownName(Guid id, IReadOnlyBasicProperties properties)
    {
        var now = _time.GetUtcNow();
        var name = properties.IsTypePresent() ? properties.Type : null;
        var counted = name is null || !IsYoung(id, properties, now);
        (counted ? OutboxInstrumentation.InboxUnknownNamesCounted : OutboxInstrumentation.InboxUnknownNamesReturned).Add(1);
        if (!counted) Interlocked.Increment(ref _returnedUnknown);
        // It comes again after each delay, so a line for each time would fill the log.
        if (_unknownLog.Allows(name, counted, now))
        {
            if (counted) LogUnknown(_logger, id, name, _options.Queue.Name);
            else LogReturnedUnknown(_logger, id, name!, _options.Queue.Name, _options.UnknownNameWait);
        }
        return counted ? Settlement.Reject : Settlement.Return;
    }

    // The timestamp is the time of the outbox row, in whole seconds. The id may come from outside and says something only when there is no
    // timestamp: a random one has a time that is almost never near now (about 1 in 1.6 million for a day).
    private bool IsYoung(Guid id, IReadOnlyBasicProperties properties, DateTimeOffset now)
    {
        long time;
        if (properties.IsTimestampPresent())
        {
            var seconds = properties.Timestamp.UnixTime;
            // Wrong, and no reason to believe the id. Also before the multiplication.
            if (seconds < 0 || seconds > LastSecond) return false;
            time = seconds * TimeSpan.MillisecondsPerSecond;
        }
        else
        {
            time = OutboxMessageIds.GetUnixMilliseconds(id);
        }
        // In both directions: a time far ahead would keep the message for ever.
        return Math.Abs(now.ToUnixTimeMilliseconds() - time) < _options.UnknownNameWait.TotalMilliseconds;
    }

    internal void Enqueue(RabbitMqDelivery delivery) => _buffer.Writer.TryWrite(delivery);

    private async Task WorkAsync(GroupProcessor processor)
    {
        using var _ = processor;
        var group = new List<Delivery>(_options.GroupSize);
        var reader = _buffer.Reader;
        while (await reader.WaitToReadAsync(CancellationToken.None))
        {
            while (group.Count < _options.GroupSize && reader.TryRead(out var delivery))
            {
                if (delivery.Session.TryTake()) group.Add(delivery);
                else ReturnBody(delivery);
            }
            if (group.Count == 0) continue;
            await processor.ProcessAsync(group, _abort.Token);
            // After a reconnect the group can hold the end of one session and the beginning of the next.
            for (int start = 0, end; start < group.Count; start = end)
            {
                var session = ((RabbitMqDelivery)group[start]).Session;
                end = start + 1;
                while (end < group.Count && ReferenceEquals(((RabbitMqDelivery)group[end]).Session, session)) end++;
                await session.SettleAsync(group, start, end);
            }
            foreach (var delivery in group) Release((RabbitMqDelivery)delivery);
            group.Clear();
        }
    }

    // Only the worker that read it from the buffer gives it back.
    private void Release(RabbitMqDelivery delivery)
    {
        ReturnBody(delivery);
        (delivery.Session, delivery.Original) = (null!, null);
        _free.Enqueue(delivery);
    }

    private static void ReturnBody(RabbitMqDelivery delivery)
    {
        ArrayPool<byte>.Shared.Return(delivery.Rented);
        (delivery.Rented, delivery.Body) = ([], default);
    }

    /// <summary>A log that throws must not end the loop that keeps the receiver connected.</summary>
    private sealed class QuietLogger(ILogger inner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => inner.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => inner.IsEnabled(logLevel);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            try
            {
                inner.Log(logLevel, eventId, state, exception, formatter);
            }
            catch (Exception)
            {
                // There is nowhere left to tell it.
            }
        }
    }

    [LoggerMessage(1, LogLevel.Warning, "The channel of queue {Queue} has ended. Its messages without an answer come again.")]
    private static partial void LogLost(ILogger logger, Exception? exception, string queue);

    [LoggerMessage(2, LogLevel.Warning, "Queue {Queue} cannot be received from. The next try follows.")]
    private static partial void LogNotConnected(ILogger logger, Exception exception, string queue);

    [LoggerMessage(3, LogLevel.Warning, "A message in queue {Queue} has no id that is a GUID, so it is a dead letter.")]
    private static partial void LogUnreadable(ILogger logger, string queue);

    [LoggerMessage(4, LogLevel.Warning, "Message {MessageId} is a {MessageName}, which has no handler here. It goes back to queue {Queue}, and the attempt counts. Others of this name are not logged for a minute.")]
    private static partial void LogUnknown(ILogger logger, Guid messageId, string? messageName, string queue);

    [LoggerMessage(6, LogLevel.Warning, "Message {MessageId} is a {MessageName}, which has no handler here. It goes back to queue {Queue} for an instance that has one, and the attempts count once it is {Wait} old. Others of this name are not logged for a minute.")]
    private static partial void LogReturnedUnknown(ILogger logger, Guid messageId, string messageName, string queue, TimeSpan wait);

    [LoggerMessage(5, LogLevel.Error, "A handler of queue {Queue} ignores its cancellation and is left behind. Its messages have gone back to the broker.")]
    private static partial void LogAbandoned(ILogger logger, string queue);
}
