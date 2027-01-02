using System.Globalization;
using System.Runtime.CompilerServices;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Princz.Messaging.RabbitMq;

/// <summary>A delivery with its tag and the session that owns the tag. Used again for later deliveries.</summary>
internal sealed class RabbitMqDelivery : Delivery
{
    internal RabbitMqSession Session { get; set; } = null!;

    internal ulong Tag { get; set; }

    /// <summary>The pooled array under <see cref="Delivery.Body"/>, or null when it is given back or there was no room for one.</summary>
    internal byte[]? Rented { get; set; }

    /// <summary>For the <see cref="BodyBudget"/>: the message has its answer, and its handler still reads the array.</summary>
    internal bool IsLeftBehind { get; set; }

    /// <summary>It has its key in <see cref="KeysInWork"/>, so no other delivery with this key goes on.</summary>
    internal bool HasKey { get; set; }

    /// <summary>The next one that waits for the same key.</summary>
    internal RabbitMqDelivery? NextOfKey { get; set; }

    // The neighbours in the list of the session.
    internal RabbitMqDelivery? Previous { get; set; }

    internal RabbitMqDelivery? Next { get; set; }
}

/// <summary>
/// One connection with one channel and its consumers: the generation of its delivery tags. A tag means something only on the channel it
/// came from, so a delivery is settled through the session it belongs to and never through the present one. A lost session is not
/// repaired: the receiver opens another.
/// </summary>
/// <remarks>
/// <para>The session keeps its unsettled deliveries in the order of their tags. That tells how far one acknowledgement can reach, and
/// what is left to give back at the end.</para>
/// <para>All answers go through one gate. An acknowledgement for several tags covers every lower one that the broker still waits for, so
/// it must not overtake the reject of one of them, and a tag must not be answered twice: the broker closes the channel for that.</para>
/// </remarks>
internal sealed class RabbitMqSession : IAsyncBasicConsumer
{
    // The first is that of the client for an answer. The second applies once nobody waits for the handlers any more.
    private static readonly TimeSpan CancelTimeout = TimeSpan.FromSeconds(20), CloseTimeout = TimeSpan.FromSeconds(5), AbortTimeout = TimeSpan.FromSeconds(1);

    private readonly IConnection _connection;
    private readonly RabbitMqReceiver _receiver;
    private readonly Lock _lock = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly TaskCompletionSource _lost = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _lastCallback = new(TaskCreationOptions.RunContinuationsAsynchronously);
    // A consumer was canceled, or there is no room for a message.
    private readonly TaskCompletionSource _over = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private RabbitMqDelivery? _first, _last;
    private int _outstanding;
    // Deliveries that a worker has taken and not settled.
    private int _taken;
    private TaskCompletionSource? _idle;
    // Ending: workers take nothing more. Closed: no answer is sent any more.
    private bool _ending, _closed;
    // One, and another one for each time that the receiver has more room.
    private readonly List<string> _consumerTags = [];
    private int _consumers, _canceled;
    // Null while the channel is only prepared.
    private Task? _consuming;

    internal RabbitMqSession(IConnection connection, IChannel channel, RabbitMqReceiver receiver)
    {
        _connection = connection;
        Channel = channel;
        _receiver = receiver;
        channel.ChannelShutdownAsync += (_, reason) =>
        {
            Lose(reason.Initiator == ShutdownInitiator.Application ? null : reason.Exception ?? new IOException(reason.ReplyText));
            return Task.CompletedTask;
        };
    }

    public IChannel Channel { get; }

    /// <summary>Ends when the channel is lost, when the broker cancelled a consumer, or when there was no room for a message.</summary>
    internal Task Ended => _ended ??= Task.WhenAny(_lost.Task, _over.Task);

    private Task? _ended;

    /// <summary>Why the channel was lost, if it was.</summary>
    internal Exception? LostBecause { get; private set; }

    /// <summary>There was no room for a message. It waits here without its body, so that the broker sends no other for it, until the end
    /// gives it back uncounted.</summary>
    internal bool IsFull { get; private set; }

    /// <summary>What was received and has no answer yet.</summary>
    internal int OutstandingCount
    {
        get { lock (_lock) return _outstanding; }
    }

    /// <summary>Begins to receive, or receives so many more. One call after the other.</summary>
    /// <remarks>The request itself is not canceled: the broker may have it, and then deliveries come, which <see cref="EndAsync"/> has to
    /// give back.</remarks>
    internal Task ConsumeAsync(string queue, ushort prefetch, CancellationToken ct) => (_consuming = ConsumeAsync(queue, prefetch)).WaitAsync(ct);

    private async Task ConsumeAsync(string queue, ushort prefetch)
    {
        // For the consumers that follow; one that is there keeps its own.
        await Channel.BasicQosAsync(0, prefetch, global: false, CancellationToken.None);
        Interlocked.Increment(ref _consumers);
        // The client makes a string of the tag for each delivery. It must be unique only in this channel, and that of the broker has 31 characters.
        var tag = _consumerTags.Count.ToString(CultureInfo.InvariantCulture);
        _consumerTags.Add(tag);
        await Channel.BasicConsumeAsync(queue, autoAck: false, tag, this, CancellationToken.None);
    }

    // The callbacks come one after another, in the order of their tags.
    public async Task HandleBasicDeliverAsync(string consumerTag, ulong deliveryTag, bool redelivered, string exchange, string routingKey,
        IReadOnlyBasicProperties properties, ReadOnlyMemory<byte> body, CancellationToken cancellationToken = default)
    {
        try
        {
            var settlement = Settlement.Return;
            // At the end it goes back with the others, so it needs no room here.
            var delivery = Volatile.Read(ref _ending) ? new() { Session = this } : _receiver.Read(properties, redelivered, body, this, out settlement);
            if (delivery is null)
            {
                // Without the gate: every tag that an acknowledgement can cover is lower, and the next callback waits for this one.
                await GiveBackAsync(deliveryTag, settlement);
                return;
            }
            delivery.Tag = deliveryTag;
            bool listed, queued = false;
            lock (_lock)
            {
                // After the end nobody reads the list, and its deliveries may already be in that of another session.
                listed = !_closed;
                if (listed)
                {
                    (delivery.Previous, delivery.Next) = (_last, null);
                    if (_last is null) _first = delivery;
                    else _last.Next = delivery;
                    _last = delivery;
                    _outstanding++;
                    // Under the lock: once the session hands nothing out, none of its deliveries can come into the buffer any more.
                    if (!_ending && delivery.Rented is null) IsFull = true;
                    else queued = !_ending && _receiver.Enqueue(delivery);
                }
            }
            if (IsFull) _over.TrySetResult();
            // A queued one belongs to its reader already. The end gives a listed one back to the broker and needs only its tag.
            if (!listed) _receiver.Release(delivery);
            else if (!queued) _receiver.ReturnBody(delivery);
        }
        catch (Exception e)
        {
            Lose(e);
        }
    }

    public Task HandleBasicConsumeOkAsync(string consumerTag, CancellationToken cancellationToken = default) => Task.CompletedTask;

    // Both come after the last delivery of their consumer.
    public Task HandleBasicCancelOkAsync(string consumerTag, CancellationToken cancellationToken = default) => HandleBasicCancelAsync(consumerTag, cancellationToken);

    public Task HandleBasicCancelAsync(string consumerTag, CancellationToken cancellationToken = default)
    {
        if (Interlocked.Increment(ref _canceled) == Volatile.Read(ref _consumers)) _lastCallback.TrySetResult();
        _over.TrySetResult();
        return Task.CompletedTask;
    }

    // The event of the channel tells it too, also without a consumer.
    public Task HandleChannelShutdownAsync(object channel, ShutdownEventArgs reason) => Task.CompletedTask;

    /// <summary>From now on workers get nothing more from this session, and it puts nothing into the buffer.</summary>
    internal void StopHandingOut()
    {
        lock (_lock) _ending = true;
    }

    /// <summary>Whether <see cref="TryTake"/> refuses everything from now on.</summary>
    internal bool IsEnding
    {
        get { lock (_lock) return _closed || _ending; }
    }

    /// <summary>Takes a delivery for a group, or refuses it because the broker has it back or gets it back. A refused one is still in the
    /// list of this session, so it must not be used again.</summary>
    internal bool TryTake()
    {
        lock (_lock)
        {
            if (_closed || _ending) return false;
            _taken++;
            return true;
        }
    }

    /// <summary>Sends the settlements of the deliveries from <paramref name="start"/> to <paramref name="end"/>, all of this session.
    /// Never throws: when the channel is gone, the broker delivers again and the markers show what was done.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    internal async ValueTask SettleAsync(List<Delivery> group, int start, int end)
    {
        await _gate.WaitAsync();
        try
        {
            if (!_closed) await AnswerAsync(group, start, end);
        }
        catch (Exception e)
        {
            Lose(e);
        }
        finally
        {
            _gate.Release();
            lock (_lock)
            {
                _taken -= end - start;
                if (_taken == 0) _idle?.TrySetResult();
            }
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask AnswerAsync(List<Delivery> group, int start, int end)
    {
        for (var i = start; i < end; i++)
        {
            var delivery = (RabbitMqDelivery)group[i];
            if (delivery.Settlement != Settlement.Acknowledge) await GiveBackAsync(delivery.Tag, delivery.Settlement);
        }
        // Below the lowest tag that is still open, one acknowledgement is enough.
        var open = Remove(group, start, end);
        // Lost since the first answer. The broker delivers these again, and their markers settle them.
        if (open == 0) return;
        var together = 0UL;
        for (var i = start; i < end; i++)
        {
            var delivery = (RabbitMqDelivery)group[i];
            if (delivery.Settlement != Settlement.Acknowledge) continue;
            if (delivery.Tag < open) together = Math.Max(together, delivery.Tag);
            else await Channel.BasicAckAsync(delivery.Tag, multiple: false, CancellationToken.None);
        }
        if (together != 0) await Channel.BasicAckAsync(together, multiple: true, CancellationToken.None);
    }

    // From RabbitMQ 4.3 a reject counts the attempt and a nack does not.
    private ValueTask GiveBackAsync(ulong tag, Settlement settlement) => settlement switch
    {
        Settlement.Reject => Channel.BasicRejectAsync(tag, requeue: true, CancellationToken.None),
        Settlement.DeadLetter => Channel.BasicRejectAsync(tag, requeue: false, CancellationToken.None),
        _ => Channel.BasicNackAsync(tag, multiple: false, requeue: true, CancellationToken.None),
    };

    /// <returns>The lowest tag that is still open, or 0 after the end.</returns>
    private ulong Remove(List<Delivery> group, int start, int end)
    {
        lock (_lock)
        {
            if (_closed) return 0;
            for (var i = start; i < end; i++)
            {
                var delivery = (RabbitMqDelivery)group[i];
                if (delivery.Previous is { } previous) previous.Next = delivery.Next;
                else _first = delivery.Next;
                if (delivery.Next is { } next) next.Previous = delivery.Previous;
                else _last = delivery.Previous;
                delivery.Previous = delivery.Next = null;
            }
            _outstanding -= end - start;
            return _first?.Tag ?? ulong.MaxValue;
        }
    }

    /// <summary>The channel is gone, or can no longer be trusted. Its deliveries come again.</summary>
    internal void Lose(Exception? reason)
    {
        lock (_lock)
        {
            if (_closed) return;
            _closed = true;
            LostBecause = reason;
        }
        _lost.TrySetResult();
    }

    /// <summary>
    /// Ends the session without costing a message an attempt: cancel, wait for the last delivery, let the running groups finish, give the
    /// rest back, close. Closing alone would count for every message without an answer. Never throws.
    /// </summary>
    /// <param name="abortWait">How long groups may go on after <paramref name="abort"/>. A handler can ignore its token.</param>
    /// <param name="abort">Canceled when the handlers are no longer waited for.</param>
    internal async Task EndAsync(TimeSpan abortWait, CancellationToken abort)
    {
        try
        {
            if (_consuming is not null && !_lastCallback.Task.IsCompleted && !_lost.Task.IsCompleted) await CancelConsumersAsync(_consuming, abort);
            using (var waiting = CancellationTokenSource.CreateLinkedTokenSource(abort))
            {
                await Task.WhenAny(RunningGroupsAsync(), _lost.Task, AfterAsync(abortWait, waiting.Token));
                await waiting.CancelAsync();
            }
            // A connection that takes no more bytes can hold the gate.
            using var timeout = new CancellationTokenSource(CloseTimeout);
            await _gate.WaitAsync(timeout.Token);
            try
            {
                ulong last;
                lock (_lock)
                {
                    // What a group still settles after this is dropped: its messages have gone back.
                    last = _closed ? 0 : _last?.Tag ?? 0;
                    _closed = true;
                }
                if (last != 0) await Channel.BasicNackAsync(last, multiple: true, requeue: true, timeout.Token);
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (Exception e)
        {
            Lose(e);
            await AbortAsync(_connection, Channel);
            return;
        }
        await CloseAsync();
    }

    // A broker that does not answer must not hold the end up. The client itself would wait for 20 s, whatever its token says.
    private async Task CancelConsumersAsync(Task consuming, CancellationToken abort)
    {
        using var timeout = new CancellationTokenSource(CancelTimeout);
        await using var _ = abort.UnsafeRegister(static timeout => ((CancellationTokenSource)timeout!).CancelAfter(CloseTimeout), timeout);
        await consuming.WaitAsync(timeout.Token);
        foreach (var tag in _consumerTags) await Channel.BasicCancelAsync(tag, noWait: false, CancellationToken.None).WaitAsync(timeout.Token);
        await Task.WhenAny(_lastCallback.Task, _lost.Task).WaitAsync(timeout.Token);
    }

    private Task RunningGroupsAsync()
    {
        lock (_lock)
        {
            _ending = true;
            if (_taken == 0) return Task.CompletedTask;
            _idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return _idle.Task;
        }
    }

    private static async Task AfterAsync(TimeSpan wait, CancellationToken abort)
    {
        await Task.Delay(Timeout.Infinite, abort).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await Task.Delay(wait, CancellationToken.None);
    }

    // The channel first and with an answer, so the broker has read every settlement.
    private async Task CloseAsync()
    {
        try
        {
            if (Channel.IsOpen) await Channel.CloseAsync(CancellationToken.None).WaitAsync(CloseTimeout);
        }
        catch (Exception)
        {
            // It is gone already, or the broker does not answer.
        }
        await AbortAsync(_connection, Channel);
    }

    /// <summary>Closes the connection without waiting for an answer of the broker. Never throws.</summary>
    internal static async Task AbortAsync(IConnection connection, IChannel? channel)
    {
        try
        {
            await AbortAndDisposeAsync(connection, channel).WaitAsync(CloseTimeout);
        }
        catch (Exception)
        {
            // It is gone already.
        }
    }

    private static async Task AbortAndDisposeAsync(IConnection connection, IChannel? channel)
    {
        // Disposing an open channel would ask the broker first.
        await connection.CloseAsync(Constants.ReplySuccess, "Goodbye", AbortTimeout, abort: true);
        if (channel is not null) await channel.DisposeAsync();
        await connection.DisposeAsync();
    }
}
