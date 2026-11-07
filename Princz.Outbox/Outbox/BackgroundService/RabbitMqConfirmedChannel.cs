using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks.Sources;
using DotNext.Threading;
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
    private readonly object _gate = new();
    private readonly Dictionary<ulong, ConfirmWaiter> _pending = new();
    private readonly Stack<ConfirmWaiter> _free = new();
    // Reading the next sequence number and sending must not interleave with another send on this channel.
    // ponytail: one send at a time per channel; the client serializes frame writes per connection anyway.
    private readonly AsyncExclusiveLock _send = new();
    private ShutdownEventArgs? _closed;

    internal RabbitMqConfirmedChannel(IChannel channel)
    {
        Channel = channel;
        channel.BasicAcksAsync += OnAckAsync;
        channel.BasicNacksAsync += OnNackAsync;
        channel.BasicReturnAsync += OnReturnAsync;
        channel.ChannelShutdownAsync += OnShutdownAsync;
    }

    internal IChannel Channel { get; }

    internal static CreateChannelOptions Options => new(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: false);

    /// <summary>Completes when the broker confirms this message. Memory and properties must stay valid until then.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    internal async ValueTask SendAsync(CachedString exchange, CachedString routingKey, string contentType, string type, Guid id,
        ReadOnlyMemory<byte> body, CancellationToken ct)
    {
        ConfirmWaiter waiter;
        await _send.AcquireAsync(ct).ConfigureAwait(false);
        try
        {
            var sequence = await Channel.GetNextPublishSequenceNumberAsync(ct).ConfigureAwait(false);
            waiter = Arm(sequence, id, contentType, type);
            try { await Channel.BasicPublishAsync(exchange, routingKey, mandatory: true, waiter.Properties, body, ct).ConfigureAwait(false); }
            catch
            {
                Disarm(waiter);
                throw;
            }
        }
        finally { _send.Release(); }

        await waiter.WaitAsync(ct).ConfigureAwait(false);
    }

    private ConfirmWaiter Arm(ulong sequence, Guid id, string contentType, string type)
    {
        lock (_gate)
        {
            if (_closed is { } reason) throw new OperationInterruptedException(reason);
            var waiter = _free.TryPop(out var reused) ? reused : new ConfirmWaiter(this);
            waiter.Arm(sequence, id, contentType, type);
            _pending.Add(sequence, waiter);
            return waiter;
        }
    }

    /// <summary>The send failed, so nobody will wait: give back both the window's and the sender's share.</summary>
    private void Disarm(ConfirmWaiter waiter)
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
                return;
            }

            // Confirms arrive in order, so a multiple-ack covers every pending sequence number up to its tag.
            foreach (var (sequence, waiter) in _pending)
            {
                if (sequence > tag) continue;
                _pending.Remove(sequence);
                Finish(waiter, nack);
            }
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
        private const int MessageIdLength = 36;
        /// <summary>Mirrors the client's publisher source: an activity listener for that name also listens to this one.</summary>
        private static readonly System.Diagnostics.ActivitySource PublisherTracing = new("RabbitMQ.Client.Publisher");
        private readonly string _messageId = new('\0', MessageIdLength);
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

        internal void Arm(ulong sequence, Guid id, string contentType, string type)
        {
            _core.Reset();
            Sequence = sequence;
            Id = id;
            Properties.ContentType = contentType;
            Properties.MessageId = MessageIdText(id);
            Properties.Type = type;
            Properties.Headers?.Clear();
            Returned = null;
            _settled = 0;
            _owners = 2;
        }

        /// <summary>
        /// The AMQP client takes the message id only as a string. Ids are unique, so a string pool would never hit; instead each
        /// waiter rewrites its own 36-character string in place. Only the client's frame writer reads it, before the confirm
        /// that ends the waiter's use, unless publisher tracing is on: the client then keeps it as an activity tag.
        /// </summary>
        /// <remarks>
        /// ponytail: overwriting a string breaks its immutability contract; safe only while nothing else holds this
        /// instance. With a listener on the client's publisher source, every message gets a fresh string instead.
        /// </remarks>
        private string MessageIdText(Guid id)
        {
            if (PublisherTracing.HasListeners()) return id.ToString("D");
            var text = MemoryMarshal.CreateSpan(ref MemoryMarshal.GetReference(_messageId.AsSpan()), MessageIdLength);
            id.TryFormat(text, out _, "D");
            return _messageId;
        }

        internal ValueTask WaitAsync(CancellationToken ct)
        {
            // A cancellation ends the wait at once; the channel keeps its share until the broker settles the sequence number.
            if (ct.CanBeCanceled)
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
