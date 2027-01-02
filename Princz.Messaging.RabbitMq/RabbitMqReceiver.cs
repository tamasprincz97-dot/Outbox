using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text;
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
    internal ushort Prefetch
    {
        get => field > 0 ? field : checked((ushort)(Workers * Math.Max(2, GroupSize)));
        init;
    }

    /// <summary>A larger message is a dead letter. Null for no limit.</summary>
    internal int? MaxMessageBytes { get; init; }

    /// <summary>The most bytes in arrays for bodies. Only with <see cref="MaxMessageBytes"/>. Null for no limit.</summary>
    internal long? MaxBufferedBytes { get; init; }
}

/// <summary>What a health check tells of a receiver.</summary>
internal enum RabbitMqReceiverState
{
    /// <summary>It has not begun to receive.</summary>
    Waiting,
    Receiving,

    /// <summary>It has received, lost its connection, and tries again.</summary>
    Reconnecting,

    /// <summary>Too many handlers ignore that they were canceled. It receives again when enough of them have ended.</summary>
    Stuck,

    /// <summary>The broker refused it. It does not try again.</summary>
    Refused,
    Stopped,
}

/// <summary>
/// Receives the messages of one queue, runs them in groups through a <see cref="GroupProcessor"/> for each worker, and tells the broker
/// how each ended. Keeps itself connected.
/// </summary>
/// <remarks>The recovery of RabbitMQ.Client is off: it would keep one channel object over several channels of the broker, and a tag needs to know
/// its own. See <see cref="RabbitMqSession"/>.</remarks>
internal sealed partial class RabbitMqReceiver : IAsyncDisposable
{
    /// <summary>How many handlers may be left behind before the receiver stops. One message that always hangs leaves six with the default
    /// delivery limit, until it is a dead letter.</summary>
    internal const int MostLeftBehind = 8;

    private static readonly long LastSecond = DateTimeOffset.MaxValue.ToUnixTimeSeconds();

    private readonly ConnectionFactory _factory;
    private readonly RabbitMqReceiverOptions _options;
    private readonly FrozenDictionary<string, HandlerRoute> _routes;
    private readonly Func<GroupProcessor> _createProcessor;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly Channel<RabbitMqDelivery> _buffer = System.Threading.Channels.Channel.CreateUnbounded<RabbitMqDelivery>(); // The prefetch is its bound.
    private readonly ConcurrentQueue<RabbitMqDelivery> _free = new();
    private readonly ArrayPool<byte> _bodies;
    private readonly CancellationTokenSource _stopping = new(), _abort = new();
    private readonly List<Task> _endings = [];
    // One step at a time: a stop waits for the preparation or activation that it canceled.
    private readonly SemaphoreSlim _step = new(1, 1);
    // Who has it waits for the next message.
    private readonly SemaphoreSlim _turn = new(1, 1);
    private readonly List<GroupProcessor> _processors = [];
    private Task? _workers, _running;
    private volatile RabbitMqReceiverState _state;
    private volatile Exception? _refused;
    private volatile RabbitMqSession? _session;
    private readonly UnknownNameLog _unknownLog = new(), _unknownContentLog = new(), _unreadableContentLog = new();
    private readonly HandlersLeftBehind _leftBehind = new(MostLeftBehind);
    private readonly UnknownNameLog _tooLargeLog = new(), _noIdLog = new();
    private readonly BodyBudget? _budget;
    private readonly KeyValuePair<string, object?> _queueTag;
    private readonly byte[] _queueName;
    private long _returnedUnknown;

    /// <summary>Creates a receiver, which connects in <see cref="PrepareAsync"/>.</summary>
    /// <param name="factory">For a connection of its own. Its automatic recovery is turned off.</param>
    /// <param name="options">The queue and the limits.</param>
    /// <param name="routes">The handler for each message name. The names are the exchanges too.</param>
    /// <param name="createProcessor">Called once for each worker, which disposes it.</param>
    /// <param name="time">The clock of the waits.</param>
    /// <param name="logger">Gets lost connections, and messages that no handler sees.</param>
    /// <param name="bodies">Lends the arrays for the bodies; the shared pool when null.</param>
    internal RabbitMqReceiver(ConnectionFactory factory, RabbitMqReceiverOptions options, IReadOnlyDictionary<string, HandlerRoute> routes,
        Func<GroupProcessor> createProcessor, TimeProvider time, ILogger logger, ArrayPool<byte>? bodies = null)
    {
        factory.AutomaticRecoveryEnabled = factory.TopologyRecoveryEnabled = false;
        _factory = factory;
        _options = options;
        Prefetch = options.Prefetch;
        if (options.MaxBufferedBytes is { } bytes)
        {
            var array = RabbitMqMessagingOptions.ArrayFor(options.MaxMessageBytes!.Value);
            // Each worker decompresses one message at a time, into an array that it gives back before the handler begins.
            var decoding = routes.Values.Any(static route => route.Decoder is not null) ? options.Workers : 0;
            var most = (int)Math.Min(int.MaxValue, (bytes / array) - decoding);
            if (most < 1)
                throw new InvalidOperationException($"{nameof(RabbitMqMessagingOptions.MaxBufferedBytes)} = {bytes} leaves no room for a message of queue {options.Queue.Name}: its {options.Workers} workers need an array of {array} bytes each to decompress.");
            Prefetch = (ushort)Math.Min(Prefetch, most);
            _budget = new(most, Prefetch);
        }
        _queueTag = new("messaging.destination.name", Queue);
        _queueName = Encoding.UTF8.GetBytes(Queue);
        _routes = routes.ToFrozenDictionary(StringComparer.Ordinal);
        if (routes.Values.Any(static route => route.KeyOf is not null)) Keys = new(_buffer.Writer);
        KeyValuePair<string, object?>[] tags = [new("messaging.system.name", "rabbitmq"), _queueTag];
        _createProcessor = () =>
        {
            var processor = createProcessor();
            processor.Tags = tags;
            return processor;
        };
        _time = time;
        _logger = new QuietLogger(logger);
        _bodies = bodies ?? ArrayPool<byte>.Shared;
    }

    /// <summary>The present session, or null while there is no connection.</summary>
    internal RabbitMqSession? Session => _session;

    /// <summary>How many messages the broker sends ahead when nothing else holds the memory for them.</summary>
    internal ushort Prefetch { get; }

    /// <summary>How many deliveries went back because their name is unknown here.</summary>
    internal long ReturnedUnknown => Volatile.Read(ref _returnedUnknown);

    /// <summary>Which keys a worker has now, and what waits for them. Null when the handler has no key.</summary>
    internal KeysInWork? Keys { get; }

    internal string Queue => _options.Queue.Name;

    internal RabbitMqReceiverState State => _refused is not null ? RabbitMqReceiverState.Refused
        : _stopping.IsCancellationRequested ? RabbitMqReceiverState.Stopped
        : _state == RabbitMqReceiverState.Reconnecting && _budget is { IsStuck: true } ? RabbitMqReceiverState.Stuck : _state;

    /// <summary>Connects, and creates what is missing on the broker, without receiving anything. Can be called again after a connection that
    /// did not come about.</summary>
    /// <returns>Null when the receiver is ready, or why the broker is away.</returns>
    /// <exception cref="InvalidOperationException">The broker is too old.</exception>
    /// <exception cref="RabbitMQ.Client.Exceptions.RabbitMQClientException">The broker refuses the login, or the queue exists with other arguments.</exception>
    internal async Task<Exception?> PrepareAsync(CancellationToken ct)
    {
        using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, _stopping.Token);
        await _step.WaitAsync(either.Token);
        try
        {
            // First, because a processor refuses a data source that it cannot use.
            while (_processors.Count < _options.Workers) _processors.Add(_createProcessor());
            _session ??= await OpenAsync(either.Token);
            return null;
        }
        catch (Exception e) when (e is not OperationCanceledException && RabbitMqRefusal.Is(e))
        {
            _refused = e;
            throw;
        }
        catch (Exception e) when (_processors.Count == _options.Workers && !either.IsCancellationRequested)
        {
            LogNotConnected(_logger, e, Queue);
            return e;
        }
        finally
        {
            _step.Release();
        }
    }

    /// <summary>As <see cref="PrepareAsync"/>, again and again while the broker is away.</summary>
    internal async Task PrepareUntilReadyAsync(CancellationToken ct)
    {
        for (var wait = _options.ReconnectMinimum; await PrepareAsync(ct) is not null; wait = Longer(wait)) await DelayAsync(wait, ct);
    }

    /// <summary>Begins to receive. A connection that was lost since the preparation is opened again in the background.</summary>
    internal async Task ActivateAsync(CancellationToken ct)
    {
        using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, _stopping.Token);
        await _step.WaitAsync(either.Token);
        try
        {
            var session = _session ?? throw new InvalidOperationException("The receiver is not prepared.");
            _workers = Task.WhenAll(_processors.Select(processor => Task.Run(() => KeepWorkingAsync(processor), CancellationToken.None)));
            try
            {
                await BeginAsync(session, either.Token);
            }
            catch (Exception e) when (!either.IsCancellationRequested && !RabbitMqRefusal.Is(e))
            {
                session.Lose(e);
            }
            _state = RabbitMqReceiverState.Receiving;
            _running = Task.Run(StayConnectedAsync, CancellationToken.None);
        }
        catch (Exception e) when (!either.IsCancellationRequested)
        {
            _refused = e;
            throw;
        }
        finally
        {
            _step.Release();
        }
    }

    /// <summary>Prepares and activates. After a failure the receiver has ended.</summary>
    /// <exception cref="InvalidOperationException">The broker is too old.</exception>
    /// <exception cref="RabbitMQ.Client.Exceptions.RabbitMQClientException">The broker cannot be reached, or the queue exists with other arguments.</exception>
    internal async Task StartAsync(CancellationToken ct)
    {
        try
        {
            if (await PrepareAsync(ct) is { } away) ExceptionDispatchInfo.Throw(away);
            await ActivateAsync(ct);
        }
        catch
        {
            await StopAsync(new CancellationToken(canceled: true));
            throw;
        }
    }

    /// <summary>Finishes the running groups and gives everything else back uncounted. Can be called more than once.</summary>
    /// <param name="ct">Canceled when the handlers are no longer waited for; they are then canceled, and their messages go back.</param>
    internal async Task StopAsync(CancellationToken ct)
    {
        await using var _ = ct.UnsafeRegister(static abort => ((CancellationTokenSource)abort!).Cancel(), _abort);
        await _stopping.CancelAsync();
        await _step.WaitAsync(CancellationToken.None);
        try
        {
            // Without the loop nobody else ends what a preparation has opened.
            _running ??= EndAsync();
        }
        finally
        {
            _step.Release();
        }
        await _running;
    }

    public async ValueTask DisposeAsync() => await StopAsync(CancellationToken.None);

    private async Task<RabbitMqSession> OpenAsync(CancellationToken ct)
    {
        var connection = await _factory.CreateConnectionAsync(ct);
        IChannel? channel = null;
        try
        {
            RabbitMqQueue.EnsureVersion(connection.ServerProperties);
            // One callback at a time: the tags reach the session in their order, and the answer to a cancel after the last delivery.
            // The client looks at the token only before it sends, and then waits up to 20 s for the answer.
            channel = await connection.CreateChannelAsync(new CreateChannelOptions(false, false, consumerDispatchConcurrency: 1), ct).WaitAsync(ct);
            await _options.Queue.DeclareAsync(channel, _routes.Keys, ct).WaitAsync(ct);
            return new RabbitMqSession(connection, channel, this);
        }
        catch
        {
            await RabbitMqSession.AbortAsync(connection, channel);
            throw;
        }
    }

    // Waits here and never in a callback: the client would go on reading into a queue that has no limit.
    private async Task BeginAsync(RabbitMqSession session, CancellationToken ct)
    {
        _budget?.Begin(session);
        await session.ConsumeAsync(Queue, _budget is null ? Prefetch : await _budget.GrowAsync().WaitAsync(ct), ct);
    }

    private async Task StayConnectedAsync()
    {
        var stop = Task.Delay(Timeout.Infinite, _stopping.Token);
        while (_session is { } session)
        {
            var tooMany = _leftBehind.TooMany;
            if (_budget is null) await Task.WhenAny(session.Ended, tooMany, stop);
            else
            {
                var more = _budget.GrowAsync();
                await Task.WhenAny(session.Ended, tooMany, stop, more);
                if (more.IsCompleted && !session.Ended.IsCompleted && !tooMany.IsCompleted && !_stopping.IsCancellationRequested)
                {
                    try
                    {
                        await session.ConsumeAsync(Queue, await more, _stopping.Token);
                    }
                    catch (Exception e) when (!_stopping.IsCancellationRequested)
                    {
                        session.Lose(e);
                    }
                    // Not lost: the end still gives its messages back uncounted.
                    catch (Exception) { }
                    continue;
                }
            }
            if (_stopping.IsCancellationRequested) break;
            var stuck = tooMany.IsCompleted;
            if (stuck) LogStuck(_logger, Queue, MostLeftBehind);
            else if (session.IsFull) LogFull(_logger, Queue);
            else LogLost(_logger, session.LostBecause, Queue);
            _state = stuck ? RabbitMqReceiverState.Stuck : RabbitMqReceiverState.Reconnecting;
            _session = null;
            Retire(session);
            // Without a session, so another instance gets the messages.
            if (stuck) await Task.WhenAny(_leftBehind.Room, stop);
            _session = await OpenAgainAsync();
        }
        await EndAsync();
    }

    private async Task EndAsync()
    {
        if (_session is { } last) _endings.Add(last.EndAsync(_options.AbortWait, _abort.Token));
        await Task.WhenAll(_endings);
        // A handler that never returns can keep every worker from doing it.
        ReturnWaiting();
        _buffer.Writer.TryComplete();
        if (_workers is null) foreach (var processor in _processors) processor.Dispose();
        else if (await Task.WhenAny(_workers, AfterAbortAsync()) != _workers) LogAbandoned(_logger, Queue);
    }

    /// <summary>Ends a session beside the next one: a group that runs may still finish, and its answers need this channel if it lives. What
    /// waits for a worker leaves the memory now, or each reconnect with busy workers would add a prefetch.</summary>
    private void Retire(RabbitMqSession session)
    {
        session.StopHandingOut();
        ReturnWaiting();
        _endings.RemoveAll(ending => ending.IsCompleted);
        _endings.Add(session.EndAsync(_options.AbortWait, _abort.Token));
    }

    // Only while no session hands anything out: everything in the buffer is then refused. A worker can read beside this, and each delivery
    // reaches one of the two.
    private void ReturnWaiting()
    {
        // First, or a group that ends beside this could still bring one of them into the buffer.
        if (Keys is not null) foreach (var delivery in Keys.DropWaiting()) ReturnBody(delivery);
        while (_buffer.Reader.TryRead(out var delivery)) ReturnBody(delivery);
    }

    private async Task AfterAbortAsync()
    {
        await Task.Delay(Timeout.Infinite, _abort.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        // The sessions have waited for the handlers already. This is for a worker that is just finishing.
        await Task.Delay(TimeSpan.FromSeconds(1), CancellationToken.None);
    }

    // Null when the receiver stops, or when the broker refuses it.
    private async Task<RabbitMqSession?> OpenAgainAsync()
    {
        for (var wait = _options.ReconnectMinimum; ; wait = Longer(wait))
        {
            try
            {
                await DelayAsync(wait, _stopping.Token);
                var session = await OpenAsync(_stopping.Token);
                try
                {
                    await BeginAsync(session, _stopping.Token);
                }
                catch
                {
                    // The broker can have begun to deliver.
                    Retire(session);
                    throw;
                }
                _state = RabbitMqReceiverState.Receiving;
                return session;
            }
            catch (Exception) when (_stopping.IsCancellationRequested)
            {
                return null;
            }
            catch (Exception e) when (RabbitMqRefusal.Is(e))
            {
                _refused = e;
                LogRefused(_logger, e, Queue);
                return null;
            }
            catch (Exception e)
            {
                LogNotConnected(_logger, e, Queue);
            }
        }
    }

    // Half of the wait is random.
    private Task DelayAsync(TimeSpan wait, CancellationToken ct) => Task.Delay(wait * (0.5 + (Random.Shared.NextDouble() / 2)), _time, ct);

    private TimeSpan Longer(TimeSpan wait) => wait * 2 < _options.ReconnectMaximum ? wait * 2 : _options.ReconnectMaximum;

    /// <summary>Copies a message, whose body is valid only during the callback. Null when no handler can see it.</summary>
    /// <param name="properties">The id, the name, the trace and the correlation id are read, and for an unknown name the time.</param>
    /// <param name="redelivered">What the broker says about it.</param>
    /// <param name="body">The body.</param>
    /// <param name="session">Where it came from.</param>
    /// <param name="settlement">For null: what to tell the broker.</param>
    /// <returns>Without an array when there is no room for one.</returns>
    internal RabbitMqDelivery? Read(IReadOnlyBasicProperties properties, bool redelivered, ReadOnlyMemory<byte> body, RabbitMqSession session, out Settlement settlement)
    {
        settlement = Settlement.DeadLetter;
        if (!Guid.TryParse(properties.MessageId, out var id) || id == Guid.Empty)
        {
            OutboxInstrumentation.InboxMessagesWithoutId.Add(1, _queueTag);
            if (_noIdLog.Allows(null, counted: true, _time.GetUtcNow())) LogUnreadable(_logger, Queue);
            return null;
        }
        if (properties.Type is not { } name || !_routes.TryGetValue(name, out var route))
        {
            settlement = ForUnknownName(id, properties);
            return null;
        }
        if (body.Length > _options.MaxMessageBytes)
        {
            OutboxInstrumentation.InboxMessagesTooLarge.Add(1, _queueTag);
            if (_tooLargeLog.Allows(name, counted: true, _time.GetUtcNow())) LogTooLarge(_logger, id, name, body.Length, _options.MaxMessageBytes.Value, Queue);
            return null;
        }
        var decodedBytes = 0;
        if (!IsPlain(properties.ContentEncoding) && !TryReadHeader(id, name, route, properties, body.Span, out decodedBytes, out settlement)) return null;
        if (!_free.TryDequeue(out var delivery)) delivery = new();
        (delivery.MessageId, delivery.Route, delivery.Session) = (id, route, session);
        // Also null, because the object had another message before.
        delivery.TraceParent = properties.Headers?.TryGetValue("traceparent", out var trace) == true ? trace as byte[] : null;
        delivery.CorrelationId = Guid.TryParse(properties.CorrelationId, out var correlation) && correlation != Guid.Empty ? correlation : null;
        delivery.DecodedBytes = decodedBytes;
        ReadCount(delivery, redelivered, properties.Headers);
        if (_budget?.TryTake(session) == false) return delivery;
        delivery.Rented = _bodies.Rent(body.Length);
        body.CopyTo(delivery.Rented);
        delivery.Body = delivery.Rented.AsMemory(0, body.Length);
        return delivery;
    }

    /// <summary>Which attempt this is. Sets everything, because the object had another message before.</summary>
    /// <remarks>The broker replaces <c>x-acquired-count</c> at each redelivery, but <c>x-delivery-count</c> only once something counted. Until
    /// then a message that came from somewhere else, such as a dead-letter queue, still has the number that it brought along.</remarks>
    private void ReadCount(RabbitMqDelivery delivery, bool redelivered, IDictionary<string, object?>? headers)
    {
        var limit = _options.Queue.DeliveryLimit;
        object? deaths = null;
        var replayed = headers?.TryGetValue("x-death", out deaths) == true;
        var delivered = redelivered ? CountOf(headers, "x-delivery-count") : 0;
        var counted = Math.Min(delivered, redelivered ? CountOf(headers, "x-acquired-count") : 0);
        delivery.Counted = (int)Math.Clamp(counted, 0, int.MaxValue - 1);
        delivery.IsLast = counted >= limit;
        // Not after a replay. A shovel inside one broker takes the old count along, and the number of a dead letter can stand for ours until the
        // first failure, so the handler would never run. What ended the process was reported before the first replay.
        delivery.IsSpare = !replayed && delivered == limit + 1 && counted == delivered;
        delivery.IsReplayed = replayed;
        delivery.Round = replayed ? RoundOf(deaths) : default;
    }

    private static long CountOf(IDictionary<string, object?>? headers, string name) =>
        headers?.TryGetValue(name, out var value) == true ? value switch { long number => number, int number => number, _ => 0 } : 0;

    // Not every way back raises the count, and not every way changes the time. There is an entry for each reason.
    private (long Count, long Time) RoundOf(object? deaths)
    {
        var round = (Count: 0L, Time: 0L);
        if (deaths is not System.Collections.IEnumerable entries) return round;
        foreach (var entry in entries)
        {
            if (entry is not IDictionary<string, object?> death || !death.TryGetValue("queue", out var queue) || queue is not byte[] name || !name.AsSpan().SequenceEqual(_queueName)) continue;
            round.Count = unchecked(round.Count + CountOf(death, "count"));
            if (death.TryGetValue("time", out var time) && time is AmqpTimestamp at) round.Time = Math.Max(round.Time, at.UnixTime);
        }
        return round;
    }

    // Other systems name the character set here, or say that there is nothing to undo.
    private static bool IsPlain(string? encoding) => string.IsNullOrEmpty(encoding)
        || encoding.Equals("utf-8", StringComparison.OrdinalIgnoreCase) || encoding.Equals("identity", StringComparison.OrdinalIgnoreCase);

    /// <summary>Looks at the header of a compressed body, so that nothing is copied or rented for one that no handler can see.</summary>
    /// <returns>False with the answer for the broker.</returns>
    private bool TryReadHeader(Guid id, string name, HandlerRoute route, IReadOnlyBasicProperties properties, ReadOnlySpan<byte> body, out int decodedBytes, out Settlement settlement)
    {
        decodedBytes = 0;
        settlement = Settlement.DeadLetter;
        var encoding = properties.ContentEncoding!;
        if (route.Decoder is not { } decoder || !encoding.Equals(OutboxContentTypes.ContentEncoding(decoder.Encoding), StringComparison.OrdinalIgnoreCase))
        {
            settlement = ForUnknownContent(id, name, properties, 0);
            return false;
        }
        var limit = _options.MaxMessageBytes ?? int.MaxValue;
        switch (decoder.Inspect(body, limit, out var size, out var dictionary))
        {
            case OutboxContentState.Readable:
                decodedBytes = (int)size;
                return true;
            case OutboxContentState.UnknownDictionary:
                settlement = ForUnknownContent(id, name, properties, dictionary);
                return false;
            case OutboxContentState.TooLarge:
                OutboxInstrumentation.InboxMessagesTooLarge.Add(1, _queueTag);
                if (_tooLargeLog.Allows(name, counted: true, _time.GetUtcNow())) LogTooLargeDecoded(_logger, id, name, size, Queue);
                return false;
            default:
                if (_unreadableContentLog.Allows(name, counted: true, _time.GetUtcNow())) LogUnreadableContent(_logger, id, name, encoding, Queue);
                return false;
        }
    }

    // A newer instance may know the name. The broker's count cannot tell a deployment from a mistake, but the age of the event can.
    private Settlement ForUnknownName(Guid id, IReadOnlyBasicProperties properties)
    {
        var now = _time.GetUtcNow();
        var name = properties.IsTypePresent() ? properties.Type : null;
        var counted = CountUnknown(known: name is not null, id, properties, now);
        // It comes again after each delay, so a line for each time would fill the log.
        if (_unknownLog.Allows(name, counted, now))
        {
            if (counted) LogUnknown(_logger, id, name, Queue);
            else LogReturnedUnknown(_logger, id, name!, Queue, _options.UnknownNameWait);
        }
        return counted ? Settlement.Reject : Settlement.Return;
    }

    // The same: a publisher that compresses, or has a new dictionary, was deployed before this instance.
    private Settlement ForUnknownContent(Guid id, string name, IReadOnlyBasicProperties properties, uint dictionary)
    {
        var now = _time.GetUtcNow();
        var counted = CountUnknown(known: true, id, properties, now);
        if (_unknownContentLog.Allows(name, counted, now)) LogUnknownContent(_logger, id, name, properties.ContentEncoding!, dictionary, Queue, counted ? "counts" : "does not count");
        return counted ? Settlement.Reject : Settlement.Return;
    }

    private bool CountUnknown(bool known, Guid id, IReadOnlyBasicProperties properties, DateTimeOffset now)
    {
        var counted = !known || !IsYoung(id, properties, now);
        (counted ? OutboxInstrumentation.InboxUnknownNamesCounted : OutboxInstrumentation.InboxUnknownNamesReturned).Add(1);
        if (!counted) Interlocked.Increment(ref _returnedUnknown);
        return counted;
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

    /// <summary>Hands a delivery to the workers. From then on the one who reads it from the buffer owns its array.</summary>
    /// <returns>False after the end of the receiver; the array then stays with the caller.</returns>
    internal bool Enqueue(RabbitMqDelivery delivery) => _buffer.Writer.TryWrite(delivery);

    /// <summary>One worker for its whole life. When a handler is left behind, it goes on with another processor and settles the group.</summary>
    private async Task KeepWorkingAsync(GroupProcessor processor)
    {
        // What was current at the start of the host would be the trace of every event.
        Activity.Current = null;
        while (true)
        {
            var group = new List<Delivery>(_options.GroupSize);
            var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            // On a thread of its own, which the handler can block.
            var work = Task.Run(() => WorkAsync(processor, group, settled.Task), CancellationToken.None);
            if (await Task.WhenAny(processor.LeftBehind, work) == work)
            {
                await work;
                return;
            }
            var lost = processor;
            _leftBehind.Add();
            OutboxInstrumentation.InboxHandlersLeftBehind.Add(1, _queueTag);
            LogLeftBehind(_logger, lost.Current.MessageId, lost.Current.Route.HandlerType, Queue);
            processor = _createProcessor();
            await processor.SettleLeftBehindAsync(lost, group, _abort.Token);
            // The handler can still read the body of its own message.
            _budget?.LeaveBehind((RabbitMqDelivery)lost.Current);
            foreach (var delivery in group)
                if (delivery != lost.Current) ReturnBody((RabbitMqDelivery)delivery);
            await SettleAsync(group);
            // The handler can commit nothing any more, and one that never ends must not keep its key.
            Keys?.End((RabbitMqDelivery)lost.Current);
            foreach (var delivery in group)
                if (delivery != lost.Current) Release((RabbitMqDelivery)delivery);
            settled.SetResult();
        }
    }

    private async Task WorkAsync(GroupProcessor processor, List<Delivery> group, Task settled)
    {
        using var _ = processor;
        while (await TakeAsync(group))
        {
            if (group.Count == 0) continue;
            if (!await processor.ProcessAsync(group, _abort.Token))
            {
                await settled;
                Release((RabbitMqDelivery)processor.Current);
                OutboxInstrumentation.InboxHandlersLeftBehind.Add(-1, _queueTag);
                _leftBehind.Remove();
                return;
            }
            // Before the answers, for which the broker sends the next messages.
            foreach (var delivery in group) ReturnBody((RabbitMqDelivery)delivery);
            await SettleAsync(group);
            foreach (var delivery in group) Release((RabbitMqDelivery)delivery);
            group.Clear();
        }
    }

    /// <summary>Waits for a message and takes what is there, up to one group. A message wakes everyone who waits for the buffer, so only one
    /// worker does, and passes the turn on before its handlers begin.</summary>
    /// <returns>False when the buffer has ended. The group can be empty: everything was refused, or waits for a key.</returns>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<bool> TakeAsync(List<Delivery> group)
    {
        var reader = _buffer.Reader;
        await _turn.WaitAsync(CancellationToken.None);
        try
        {
            if (!await reader.WaitToReadAsync(CancellationToken.None)) return false;
            while (group.Count < _options.GroupSize && reader.TryRead(out var delivery))
            {
                if (Keys is not null)
                {
                    // One that has waited has its key and its message already.
                    if (!delivery.HasKey) delivery.Route.ReadKey(delivery);
                    if (!Keys.TryBegin(delivery)) continue;
                }
                if (delivery.Session.TryTake()) group.Add(delivery);
                else ReturnBody(delivery);
            }
            return true;
        }
        finally
        {
            _turn.Release();
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private static async ValueTask SettleAsync(List<Delivery> group)
    {
        // After a reconnect the group can hold the end of one session and the beginning of the next.
        for (int start = 0, end; start < group.Count; start = end)
        {
            var session = ((RabbitMqDelivery)group[start]).Session;
            end = start + 1;
            while (end < group.Count && ReferenceEquals(((RabbitMqDelivery)group[end]).Session, session)) end++;
            await session.SettleAsync(group, start, end);
        }
    }

    /// <summary>Gives the array back and keeps the object for another message. Only for its one owner, and only when no session has it in its
    /// list any more.</summary>
    internal void Release(RabbitMqDelivery delivery)
    {
        ReturnBody(delivery);
        // The list of a lost session is not taken apart, so the neighbours can still be set.
        (delivery.Session, delivery.Original, delivery.Failure, delivery.TraceParent, delivery.Previous, delivery.Next) = (null!, null, null, null, null, null);
        _free.Enqueue(delivery);
    }

    /// <summary>Gives only the array and the key back, if they are not back yet. The object can still stand in the list of its session, which needs
    /// its tag.</summary>
    internal void ReturnBody(RabbitMqDelivery delivery)
    {
        if (Keys is not null)
        {
            // They are left when its handler did not run.
            (delivery.Message, delivery.KeyFailure) = (null, null);
            Keys.End(delivery);
        }
        if (delivery.Rented is not { } rented) return;
        (delivery.Rented, delivery.Body) = (null, default);
        _bodies.Return(rented);
        _budget?.Return(delivery);
    }

    /// <summary>Counts the handlers that ignored their cancellation and still run.</summary>
    private sealed class HandlersLeftBehind(int most)
    {
        private readonly Lock _lock = new();
        private int _count;
        private TaskCompletionSource _tooMany = New(), _room = New();

        /// <summary>Ends when there are <c>most</c> of them.</summary>
        internal Task TooMany
        {
            get { lock (_lock) return _tooMany.Task; }
        }

        /// <summary>Ends when there are fewer again.</summary>
        internal Task Room
        {
            get { lock (_lock) return _room.Task; }
        }

        internal void Add()
        {
            lock (_lock)
            {
                if (++_count != most) return;
                _room = New();
                _tooMany.SetResult();
            }
        }

        internal void Remove()
        {
            lock (_lock)
            {
                if (_count-- != most) return;
                _tooMany = New();
                _room.SetResult();
            }
        }

        private static TaskCompletionSource New() => new(TaskCreationOptions.RunContinuationsAsynchronously);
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

    [LoggerMessage(7, LogLevel.Error, "The broker refuses queue {Queue}. This host does not receive from it until it is started again.")]
    private static partial void LogRefused(ILogger logger, Exception exception, string queue);

    [LoggerMessage(3, LogLevel.Warning, "A message in queue {Queue} has no id that is a GUID, so it is a dead letter. Others are not logged for a minute.")]
    private static partial void LogUnreadable(ILogger logger, string queue);

    [LoggerMessage(4, LogLevel.Warning, "Message {MessageId} is a {MessageName}, which has no handler here. It goes back to queue {Queue}, and the attempt counts. Others of this name are not logged for a minute.")]
    private static partial void LogUnknown(ILogger logger, Guid messageId, string? messageName, string queue);

    [LoggerMessage(6, LogLevel.Warning, "Message {MessageId} is a {MessageName}, which has no handler here. It goes back to queue {Queue} for an instance that has one, and the attempts count once it is {Wait} old. Others of this name are not logged for a minute.")]
    private static partial void LogReturnedUnknown(ILogger logger, Guid messageId, string messageName, string queue, TimeSpan wait);

    [LoggerMessage(5, LogLevel.Error, "A handler of queue {Queue} ignores its cancellation and is left behind. Its messages have gone back to the broker.")]
    private static partial void LogAbandoned(ILogger logger, string queue);

    [LoggerMessage(8, LogLevel.Error, "Message {MessageId} is left behind in {Handler}, which is over its time and ignores that it was canceled. The attempt counts, and the rest of its group goes back to queue {Queue} uncounted. What the handler still does is not committed.")]
    private static partial void LogLeftBehind(ILogger logger, Guid messageId, Type handler, string queue);

    [LoggerMessage(9, LogLevel.Error, "Queue {Queue} is not received from: {Count} handlers ignore that they were canceled. It goes on when one of them has ended; if none does, start the host again.")]
    private static partial void LogStuck(ILogger logger, string queue, int count);

    [LoggerMessage(12, LogLevel.Warning, "Message {MessageId}, a {MessageName}, has {Bytes} bytes and is a dead letter: MaxMessageBytes is {MaxMessageBytes}. Others of this name are not logged for a minute. Queue {Queue}.")]
    private static partial void LogTooLarge(ILogger logger, Guid messageId, string messageName, int bytes, int maxMessageBytes, string queue);

    [LoggerMessage(14, LogLevel.Warning, "Message {MessageId}, a {MessageName}, has {Bytes} bytes when it is decompressed, which is more than MaxMessageBytes or the limit of the serializer, and is a dead letter. Others of this name are not logged for a minute. Queue {Queue}.")]
    private static partial void LogTooLargeDecoded(ILogger logger, Guid messageId, string messageName, long bytes, string queue);

    [LoggerMessage(15, LogLevel.Warning, "Message {MessageId}, a {MessageName}, is not the {Encoding} that its content-encoding says, and is a dead letter. Others of this name are not logged for a minute. Queue {Queue}.")]
    private static partial void LogUnreadableContent(ILogger logger, Guid messageId, string messageName, string encoding, string queue);

    [LoggerMessage(16, LogLevel.Warning, "Message {MessageId}, a {MessageName}, cannot be decoded here: content-encoding {Encoding}, dictionary {Dictionary}. It goes back for an instance that can, and this attempt {Counts}. Register the serializer and the dictionary before a publisher uses them. Others of this name are not logged for a minute. Queue {Queue}.")]
    private static partial void LogUnknownContent(ILogger logger, Guid messageId, string messageName, string encoding, uint dictionary, string queue, string counts);

    [LoggerMessage(13, LogLevel.Warning, "Queue {Queue} has reached MaxBufferedBytes, because handlers that were left behind still hold their messages. It is received from again with a smaller prefetch, and nothing counts.")]
    private static partial void LogFull(ILogger logger, string queue);
}
