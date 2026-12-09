using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;
using Princz.Outbox;
using Proto.Promises;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;

namespace Outbox.Comparisons;

/// <summary>
/// The publisher pair of decision D4 (docs/performance/protopromise-results-2026-12-02.md): RabbitMqOutboxPublisher's
/// per-message slow path, with every message sent through it, in two copies that differ only in their async return types.
/// The publisher's layer awaits the channel's layer, which takes the send lock, reads the sequence number, arms a reusable
/// confirm waiter, hands the frames to the client, releases the lock and awaits the confirm
/// (RabbitMqOutboxPublisher.SendAsync and RabbitMqConfirmedChannel.SendAsync; micro item P03).
/// </summary>
/// <remarks>
/// <para>
/// <c>-layers</c> writes both layers as <c>async ValueTask</c> with <see cref="PoolingAsyncValueTaskMethodBuilder"/>, as the
/// library does. <c>-promise</c> writes both as <c>async Promise</c> and hands the publisher's promise to the dispatcher
/// through <c>AsValueTask()</c>, because <see cref="IOutboxPublisher"/> keeps <see cref="ValueTask"/> (D3); this is P03's
/// <c>PromiseFlowingContext</c> arm. Everything else is one code path: the same confirmed channels (publisher confirms on,
/// the client's tracking off, a waiter per send settled by single or multiple acks, its result set on the thread pool), the
/// same lock as the library (<see cref="SemaphoreSlim"/> with a count of one since decision D1), the same
/// properties and the same 4 channels.
/// </para>
/// <para>
/// Not the shipped publisher: that one first tries a synchronous send (<c>RabbitMqConfirmedChannel.TrySend</c>) and, when
/// nothing had to wait, hands the confirm waiter itself to the dispatcher, so the usual message runs no async method of its
/// own. These two rows force the layered path for every message, which is where a promise can change anything. Compare
/// <c>-promise</c> with <c>-layers</c>; <c>RabbitMQ.Client-confirmed-raw-p16</c> shows where the shipped code stands. Left out
/// because both arms would carry them unchanged: wire formats, the alone republish, channel replacement, the in-flight
/// count the shipped publisher keeps for disposal, and the <c>traceparent</c> header and <c>Headers</c> of
/// <c>ConfirmWaiter.Arm</c>, so stored messages with a trace parent publish a little less here than in <c>-raw-p16</c>.
/// </para>
/// </remarks>
internal sealed class LayeredRabbitMqPublisher : IOutboxPublisher, IAsyncDisposable
{
    private readonly MirrorConfirmedChannel[] _channels;
    private readonly bool _promise;
    private readonly CachedString _exchange = new(string.Empty);
    private readonly CachedString _routingKey;
    private readonly ConcurrentDictionary<int, string> _typeNames = new();
    private uint _next;

    private LayeredRabbitMqPublisher(MirrorConfirmedChannel[] channels, string routingKey, bool promise)
    {
        _channels = channels;
        _routingKey = new CachedString(routingKey);
        _promise = promise;
    }

    internal static async Task<LayeredRabbitMqPublisher> CreateAsync(IConnection connection, string routingKey, int channelCount, bool promise)
    {
        var channels = new MirrorConfirmedChannel[channelCount];
        for (var i = 0; i < channels.Length; i++)
            channels[i] = new MirrorConfirmedChannel(await connection.CreateChannelAsync(MirrorConfirmedChannel.Options));
        return new LayeredRabbitMqPublisher(channels, routingKey, promise);
    }

    public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested) return ValueTask.FromCanceled<OutboxPublishResult>(ct);
        var channel = _channels[Interlocked.Increment(ref _next) % (uint)_channels.Length];
        return _promise ? SendPromise(channel, message, ct).AsValueTask() : SendAsync(channel, message, ct);
    }

    // The publisher's layer, -layers.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(OutboxAsyncLowering.PooledRuntimeAsync)]
    private async ValueTask<OutboxPublishResult> SendAsync(MirrorConfirmedChannel channel, OutboxStoredMessage message, CancellationToken ct)
    {
        try
        {
            await channel.SendAsync(_exchange, _routingKey, ContentTypeOf(message), OutboxContentTypes.ContentEncoding(message.Encoding),
                TypeOf(message.TypeId), message, ct);
            return OutboxPublishResult.Published;
        }
        catch (Exception ex) when (TryClassify(ex, out var failure)) { return failure; }
    }

    // The publisher's layer, -promise: the same body.
    private async Promise<OutboxPublishResult> SendPromise(MirrorConfirmedChannel channel, OutboxStoredMessage message, CancellationToken ct)
    {
        try
        {
            await channel.SendPromise(_exchange, _routingKey, ContentTypeOf(message), OutboxContentTypes.ContentEncoding(message.Encoding),
                TypeOf(message.TypeId), message, ct);
            return OutboxPublishResult.Published;
        }
        catch (Exception ex) when (TryClassify(ex, out var failure)) { return failure; }
    }

    private static string ContentTypeOf(in OutboxStoredMessage message) =>
        OutboxContentTypes.ContentType(message.Format) ?? "application/octet-stream";

    private string TypeOf(int typeId) =>
        _typeNames.GetOrAdd(typeId, static id => id.ToString(System.Globalization.CultureInfo.InvariantCulture));

    // The shipped publisher's classification for its own fixed destination, without wire formats. A cancellation and anything
    // else stay the dispatcher's.
    private static bool TryClassify(Exception ex, out OutboxPublishResult result)
    {
        switch (ex)
        {
            case OperationInterruptedException:
                result = OutboxPublishResult.Interrupted(ex.Message);
                return true;
            case PublishReturnException:
                result = OutboxPublishResult.Unavailable("The broker returned the message as unroutable. " + ex.Message);
                return true;
            case PublishException:
                result = OutboxPublishResult.Failed(ex.Message);
                return true;
            default:
                result = default;
                return false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var channel in _channels) await channel.Channel.DisposeAsync();
    }
}

/// <summary>
/// The minimal shape of RabbitMqConfirmedChannel (internal to the transport): publisher confirms with the client's tracking
/// off, one send at a time under the send lock, a reusable waiter per send keyed by its sequence number.
/// </summary>
#pragma warning disable CA1001 // The send lock holds nothing to dispose, as in the library.
internal sealed class MirrorConfirmedChannel
#pragma warning restore CA1001
{
    private readonly System.Threading.Lock _gate = new();
    private MirrorConfirmWaiter?[] _pending = new MirrorConfirmWaiter?[64];
    private readonly Stack<MirrorConfirmWaiter> _free = new();
    // Never disposed, as in the library: SemaphoreSlim.Dispose does not wake queued waiters.
    private readonly SemaphoreSlim _send = new(1, 1);
    private ShutdownEventArgs? _closed;
    private ulong _settledThrough;

    internal MirrorConfirmedChannel(IChannel channel)
    {
        Channel = channel;
        channel.BasicAcksAsync += (_, ack) => { Settle(ack.DeliveryTag, ack.Multiple, nack: false); return Task.CompletedTask; };
        channel.BasicNacksAsync += (_, nack) => { Settle(nack.DeliveryTag, nack.Multiple, nack: true); return Task.CompletedTask; };
        channel.BasicReturnAsync += OnReturnAsync;
        channel.ChannelShutdownAsync += OnShutdownAsync;
    }

    internal IChannel Channel { get; }

    internal static CreateChannelOptions Options => new(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: false);

    // The channel's layer, -layers.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    [RuntimeAsyncMethodGeneration(OutboxAsyncLowering.PooledRuntimeAsync)]
    internal async ValueTask SendAsync(CachedString exchange, CachedString routingKey, string contentType, string? contentEncoding,
        string type, OutboxStoredMessage message, CancellationToken ct)
    {
        MirrorConfirmWaiter waiter;
        await _send.WaitAsync(ct);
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

    // The channel's layer, -promise: the same body.
    internal async Promise SendPromise(CachedString exchange, CachedString routingKey, string contentType, string? contentEncoding,
        string type, OutboxStoredMessage message, CancellationToken ct)
    {
        MirrorConfirmWaiter waiter;
        await _send.WaitAsync(ct);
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

    private MirrorConfirmWaiter Arm(ulong sequence, in OutboxStoredMessage message, string contentType, string? contentEncoding, string type)
    {
        lock (_gate)
        {
            if (_closed is { } reason) throw new OperationInterruptedException(reason);
            var waiter = _free.TryPop(out var reused) ? reused : new MirrorConfirmWaiter(this);
            waiter.Arm(sequence, message, contentType, contentEncoding, type);
            while (_pending[sequence & (ulong)(_pending.Length - 1)] is not null) _pending = Grown(_pending);
            _pending[sequence & (ulong)(_pending.Length - 1)] = waiter;
            return waiter;
        }
    }

    private void Disarm(MirrorConfirmWaiter waiter)
    {
        bool removed;
        lock (_gate) removed = TryRemove(waiter.Sequence, out _);
        if (removed) waiter.Release();
        waiter.Release();
    }

    private bool TryRemove(ulong sequence, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out MirrorConfirmWaiter? waiter)
    {
        ref var slot = ref _pending[sequence & (ulong)(_pending.Length - 1)];
        waiter = slot;
        if (waiter is null || waiter.Sequence != sequence)
        {
            waiter = null;
            return false;
        }
        slot = null;
        return true;
    }

    private static MirrorConfirmWaiter?[] Grown(MirrorConfirmWaiter?[] pending)
    {
        for (var length = pending.Length * 2; ; length *= 2)
        {
            var grown = new MirrorConfirmWaiter?[length];
            var fits = true;
            foreach (var waiter in pending)
            {
                if (waiter is null) continue;
                ref var slot = ref grown[waiter.Sequence & (ulong)(length - 1)];
                if (slot is not null)
                {
                    fits = false;
                    break;
                }
                slot = waiter;
            }
            if (fits) return grown;
        }
    }

    internal void Recycle(MirrorConfirmWaiter waiter)
    {
        lock (_gate) _free.Push(waiter);
    }

    private void Settle(ulong tag, bool multiple, bool nack)
    {
        lock (_gate)
        {
            if (!multiple)
            {
                if (TryRemove(tag, out var single)) Finish(single, nack);
                if (tag == _settledThrough + 1) _settledThrough = tag;
                return;
            }
            for (var sequence = _settledThrough + 1; sequence <= tag; sequence++)
            {
                if (TryRemove(sequence, out var waiter)) Finish(waiter, nack);
            }
            if (tag > _settledThrough) _settledThrough = tag;
        }
    }

    private static void Finish(MirrorConfirmWaiter waiter, bool nack)
    {
        waiter.TrySet(nack ? new PublishException(waiter.Sequence, isReturn: false) : waiter.Returned);
        waiter.Release();
    }

    private Task OnReturnAsync(object sender, BasicReturnEventArgs returned)
    {
        if (!Guid.TryParse(returned.BasicProperties.MessageId, out var id)) return Task.CompletedTask;
        lock (_gate)
        {
            foreach (var waiter in _pending)
            {
                if (waiter is null || waiter.Id != id) continue;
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
            foreach (var waiter in _pending)
            {
                if (waiter is null) continue;
                waiter.TrySet(new OperationInterruptedException(reason));
                waiter.Release();
            }
            Array.Clear(_pending);
        }
        return Task.CompletedTask;
    }
}

/// <summary>
/// RabbitMqConfirmedChannel.ConfirmWaiter without the fast-send hand-off and wire formats: owned by the sender until it has
/// read the result and by the channel until the broker settles the sequence number; the result is set on the thread pool
/// with the waiter as the work item.
/// </summary>
internal sealed class MirrorConfirmWaiter(MirrorConfirmedChannel owner) : IValueTaskSource, IThreadPoolWorkItem
{
#pragma warning disable S3459 // A mutable struct that starts from its default value; its own methods write it.
    private ManualResetValueTaskSourceCore<bool> _core;
#pragma warning restore S3459
    private CancellationTokenRegistration _cancellation;
    private int _owners;
    private int _settled;
    private Exception? _error;

    internal ulong Sequence { get; private set; }
    internal Guid Id { get; private set; }
    internal Exception? Returned;
    internal BasicProperties Properties { get; } = new() { Persistent = true };

    internal void Arm(ulong sequence, in OutboxStoredMessage message, string contentType, string? contentEncoding, string type)
    {
        _core.Reset();
        Sequence = sequence;
        Id = message.Id;
        Properties.ContentType = contentType;
        Properties.ContentEncoding = contentEncoding;
        Properties.MessageId = message.Id.ToString("D");
        Properties.Type = type;
        Properties.Timestamp = new AmqpTimestamp(OutboxMessageIds.GetUnixMilliseconds(message.Id) / TimeSpan.MillisecondsPerSecond);
        Properties.CorrelationId = message.CorrelationId?.ToString("D");
        Returned = null;
        _settled = 0;
        _owners = 2;
    }

    internal ValueTask WaitAsync(CancellationToken ct)
    {
        if (ct.CanBeCanceled && Volatile.Read(ref _settled) == 0)
            _cancellation = ct.UnsafeRegister(static (state, token) => ((MirrorConfirmWaiter)state!).TrySet(new OperationCanceledException(token)), this);
        return new ValueTask(this, _core.Version);
    }

    internal void TrySet(Exception? error)
    {
        if (Interlocked.Exchange(ref _settled, 1) != 0) return;
        _error = error;
        Interlocked.Increment(ref _owners);
        ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
    }

    void IThreadPoolWorkItem.Execute()
    {
        var error = _error;
        _error = null;
        try
        {
            if (error is null) _core.SetResult(true);
            else _core.SetException(error);
        }
        finally { Release(); }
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
            _cancellation.Dispose();
            _cancellation = default;
            Release();
        }
    }

    public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

    public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
        _core.OnCompleted(continuation, state, token, flags);
}
