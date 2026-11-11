using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;
using DotNext.Threading;
using Princz.Outbox.Outbox.Storage;
using Princz.Outbox.Utils;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;

namespace Princz.Outbox.Outbox.BackgroundService;

/// <summary>
/// A channel with publisher confirmations whose sends wait for their own confirm. The client's per-message tracking
/// allocates a completion source, a dictionary node and a sequence-number header for every send; here each send borrows
/// a reusable waiter keyed by its sequence number, and one multiple-ack settles a whole range.
/// </summary>
/// <remarks>
/// Failures keep the client's exception types: a nack is a <see cref="PublishException"/>, an unroutable mandatory send a
/// <see cref="PublishReturnException"/> and a closed channel an <see cref="OperationInterruptedException"/>.
/// </remarks>
internal sealed class RabbitMqConfirmedChannel
{
    private readonly System.Threading.Lock _gate = new();
    private readonly Dictionary<ulong, ConfirmWaiter> _pending = new();
    private readonly Stack<ConfirmWaiter> _free = new();
    // Reading the next sequence number and sending must not interleave with another send on this channel.
    // ponytail: one send at a time per channel; the client serializes frame writes per connection anyway.
    private readonly AsyncExclusiveLock _send = new();
    private ShutdownEventArgs? _closed;
    // Every sequence number up to here has been settled by a multiple-ack, so the next one starts after it.
    private ulong _settledThrough;

    internal RabbitMqConfirmedChannel(IChannel channel)
    {
        Channel = channel;
        channel.BasicAcksAsync += OnAckAsync;
        channel.BasicNacksAsync += OnNackAsync;
        channel.BasicReturnAsync += OnReturnAsync;
        channel.ChannelShutdownAsync += OnShutdownAsync;
    }

    internal IChannel Channel { get; }

    /// <summary>
    /// False once the channel has shut down, even after connection recovery reopens it: the reopened channel numbers its
    /// publishes from 1 again, and this object's confirm state belongs to the old numbering. The publisher replaces it.
    /// </summary>
    internal bool IsOpen => Volatile.Read(ref _closed) is null && Channel.IsOpen;

    internal static CreateChannelOptions Options => new(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: false);

    /// <summary>
    /// Held while sending. A caller that sends a run of messages itself takes it once, reads the channel's next sequence
    /// number once and gives each message the following number through <see cref="Arm"/>: nothing else sends meanwhile.
    /// </summary>
    internal AsyncExclusiveLock SendLock => _send;

    /// <summary>Completes when the broker confirms this message. Memory and properties must stay valid until then.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    internal async ValueTask SendAsync(CachedString exchange, CachedString routingKey, string contentType, string? contentEncoding,
        string type, OutboxStoredMessage message, CancellationToken ct)
    {
        ConfirmWaiter waiter;
        await _send.AcquireAsync(ct);
        try
        {
            var sequence = await Channel.GetNextPublishSequenceNumberAsync(ct);
            waiter = Arm(sequence, message, contentType, contentEncoding, type);
            try { await Channel.BasicPublishAsync(exchange, routingKey, mandatory: true, waiter.Properties, message.Content, ct); }
            catch
            {
                Disarm(waiter);
                throw;
            }
        }
        finally { _send.Release(); }

        await waiter.WaitAsync(ct);
    }

    /// <summary>
    /// Registers the waiter of the message about to be sent as <paramref name="sequence"/>, under <see cref="SendLock"/>. Send
    /// with its <see cref="ConfirmWaiter.Properties"/>, then either await it once or, when the send failed, <see cref="Disarm"/> it.
    /// </summary>
    internal ConfirmWaiter Arm(ulong sequence, in OutboxStoredMessage message, string contentType, string? contentEncoding, string type)
    {
        lock (_gate)
        {
            if (_closed is { } reason) throw new OperationInterruptedException(reason);
            var waiter = _free.TryPop(out var reused) ? reused : new ConfirmWaiter(this);
            waiter.Arm(sequence, message, contentType, contentEncoding, type);
            _pending.Add(sequence, waiter);
            return waiter;
        }
    }

    /// <summary>The send failed, so nobody will wait: give back both the window's and the sender's share.</summary>
    internal void Disarm(ConfirmWaiter waiter)
    {
        bool removed;
        lock (_gate) removed = _pending.Remove(waiter.Sequence);
        if (removed) waiter.Release();
        waiter.Release();
    }

    internal void Recycle(ConfirmWaiter waiter)
    {
        lock (_gate) _free.Push(waiter);
    }

    private Task OnAckAsync(object sender, BasicAckEventArgs ack)
    {
        Settle(ack.DeliveryTag, ack.Multiple, nack: false);
        return Task.CompletedTask;
    }

    private Task OnNackAsync(object sender, BasicNackEventArgs nack)
    {
        Settle(nack.DeliveryTag, nack.Multiple, nack: true);
        return Task.CompletedTask;
    }

    private void Settle(ulong tag, bool multiple, bool nack)
    {
        lock (_gate)
        {
            if (!multiple)
            {
                if (_pending.Remove(tag, out var single)) Finish(single, nack);
                // Keeps the next multiple-ack's walk short after a run of in-order single acks.
                if (tag == _settledThrough + 1) _settledThrough = tag;
                return;
            }

            // Confirms arrive in order, so a multiple-ack covers every pending sequence number up to its tag. Each number is
            // visited by one multiple-ack at most; numbers already settled singly or disarmed are simply absent.
            for (var sequence = _settledThrough + 1; sequence <= tag; sequence++)
            {
                if (_pending.Remove(sequence, out var waiter)) Finish(waiter, nack);
            }
            if (tag > _settledThrough) _settledThrough = tag;
        }
    }

    private static void Finish(ConfirmWaiter waiter, bool nack)
    {
        waiter.TrySet(nack ? new PublishException(waiter.Sequence, isReturn: false) : waiter.Returned);
        waiter.Release();
    }

    /// <summary>The broker sends basic.return before the ack of the same message, so the waiter is still pending here.</summary>
    private Task OnReturnAsync(object sender, BasicReturnEventArgs returned)
    {
        if (!Guid.TryParse(returned.BasicProperties.MessageId, out var id)) return Task.CompletedTask;
        lock (_gate)
        {
            foreach (var waiter in _pending.Values)
            {
                if (waiter.Id != id) continue;
                waiter.Returned = new PublishReturnException(waiter.Sequence, "The broker returned an unroutable mandatory message.",
                    returned.Exchange, returned.RoutingKey, returned.ReplyCode, returned.ReplyText);
                break;
            }
        }
        return Task.CompletedTask;
    }

    private Task OnShutdownAsync(object sender, ShutdownEventArgs reason)
    {
        lock (_gate)
        {
            _closed = reason;
            foreach (var waiter in _pending.Values)
            {
                waiter.TrySet(new OperationInterruptedException(reason));
                waiter.Release();
            }
            _pending.Clear();
        }
        return Task.CompletedTask;
    }

    /// <summary>
    /// Owned by the sender until it has read the result and by the channel until a confirm, nack or shutdown settles its
    /// sequence number. Only when both have let go may the next send reuse it, so a late confirm never reaches a new message.
    /// </summary>
    internal sealed class ConfirmWaiter(RabbitMqConfirmedChannel owner) : IValueTaskSource
    {
        private ManualResetValueTaskSourceCore<bool> _core = new() { RunContinuationsAsynchronously = true };
        private CancellationTokenRegistration _cancellation;
        private int _owners;
        private int _settled;

        internal ulong Sequence { get; private set; }
        internal Guid Id { get; private set; }
        internal Exception? Returned;

        /// <summary>
        /// Reused with the waiter, including the header dictionary the client adds its sequence-number header to. The client
        /// is done with it once the send has been confirmed, which is before the waiter can be reused.
        /// </summary>
        internal BasicProperties Properties { get; } = new() { Persistent = true };

        internal void Arm(ulong sequence, in OutboxStoredMessage message, string contentType, string? contentEncoding, string type)
        {
            _core.Reset();
            Sequence = sequence;
            var id = message.Id;
            Id = id;
            Properties.ContentType = contentType;
            // Null clears the previous message's value on the reused properties.
            Properties.ContentEncoding = contentEncoding;
            // A fresh string per message: the client, a logger or a tracing listener may keep it after the confirm.
            Properties.MessageId = id.ToString("D");
            Properties.Type = type;
            // The enqueue time carried by the id, in seconds: a struct on the reused properties, so no allocation.
            Properties.Timestamp = new AmqpTimestamp(OutboxMessageIds.GetUnixMilliseconds(id) / 1000);
            // One string per correlated message; null clears the previous message's value.
            Properties.CorrelationId = message.CorrelationId?.ToString("D");
            Properties.Headers?.Clear();
            // The producer's stored traceparent, forwarded verbatim; untraced rows send no header.
            if (message.TraceParent is { } traceParent)
                (Properties.Headers ??= new Dictionary<string, object?>(1))["traceparent"] = traceParent;
            Returned = null;
            _settled = 0;
            _owners = 2;
        }

        /// <summary>True once a confirm, a nack, a shutdown or a cancellation has decided the result, so waiting returns at once.</summary>
        internal bool IsSettled => Volatile.Read(ref _settled) != 0;

        internal ValueTask WaitAsync(CancellationToken ct)
        {
            // A cancellation ends the wait at once; the channel keeps its share until the broker settles the sequence number.
            // A waiter already settled has nothing left to cancel.
            if (ct.CanBeCanceled && !IsSettled)
                _cancellation = ct.UnsafeRegister(static (state, token) => ((ConfirmWaiter)state!).TrySet(new OperationCanceledException(token)), this);
            return new ValueTask(this, _core.Version);
        }

        internal void TrySet(Exception? error)
        {
            if (Interlocked.Exchange(ref _settled, 1) != 0) return;
            if (error is null) _core.SetResult(true);
            else _core.SetException(error);
        }

        internal void Release()
        {
            if (Interlocked.Decrement(ref _owners) == 0) owner.Recycle(this);
        }

        public void GetResult(short token)
        {
            try { _core.GetResult(token); }
            finally
            {
                // Waits for a running cancellation callback, so it cannot settle the waiter's next use.
                _cancellation.Dispose();
                _cancellation = default;
                Release();
            }
        }

        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
            _core.OnCompleted(continuation, state, token, flags);
    }
}
