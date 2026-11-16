using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace Princz.Outbox.Transport.RabbitMq;

public sealed class RabbitMqOutboxPublisherOptions
{
    public string Exchange { get; set; } = string.Empty;
    public string RoutingKey { get; set; } = string.Empty;
    /// <summary>
    /// Optional routing key per message type id. Called the first time a message of that type is published, more than once
    /// when two publishes see the type first together, so it must give the same answer for the same type id; the result is
    /// cached for the publisher's lifetime. Null (or no map) means <see cref="RoutingKey"/>.
    /// </summary>
    public Func<int, string?>? RoutingKeyForType { get; set; }
    /// <summary>Overrides the content type of every message, which otherwise comes from the row's stored format.</summary>
    public string? ContentType { get; set; }
    /// <summary>Maps custom formats (1000 and above) to a content type. Known formats map through <see cref="OutboxContentTypes"/>
    /// without it; an unmapped format is sent as application/octet-stream.</summary>
    public IOutboxSerializer? Serializer { get; set; }
    public int ChannelCount { get; set; } = 4;
    /// <summary>
    /// Sends each payload from the batch's own memory instead of letting the client copy it (RabbitMQ.Client 7.3).
    /// Needs a store whose messages carry a <see cref="OutboxStoredMessage.ContentLease"/>, which the built-in stores do; a
    /// message without one is copied as before. Off by default. Not measured: see docs/performance/options.md.
    /// </summary>
    public bool ZeroCopyBody { get; set; }
}

/// <summary>Publishes stored wire bytes with persistence, mandatory routing and broker confirmations.</summary>
/// <remarks>
/// Concurrent publishes share a fixed set of channels, each awaiting its own confirmation; the caller
/// bounds how many are in flight. A batch (<see cref="PublishBatchAsync"/>) goes out on one channel, back to back, and its
/// confirmations are read together. A message closing a channel interrupts the others on it, so
/// <see cref="PublishAloneAsync"/> holds back every other send of this publisher while it republishes one.
/// The caller owns the connection and topology.
/// Each message's content-type and content-encoding come from its row's stored format and encoding, not from its bytes; an
/// explicit ContentType overrides the content type. Raw JSON consumers need raw-JSON configuration.
/// Each message also carries: message-id (the row id), type (the type id), timestamp (the time in the id, in seconds),
/// correlation-id (only for a row with a stored correlation id) and a <c>traceparent</c> header (only for a row enqueued under a
/// recorded Activity).
/// This adapter does not produce MassTransit's transport envelope.
/// </remarks>
public sealed class RabbitMqOutboxPublisher : IOutboxBatchPublisher, IAsyncDisposable
{
    private const int MaxChannelCount = 64;

#pragma warning disable CA1001 // The semaphore is never waited through a handle, so it holds nothing to release.
    private sealed class ChannelSlot(RabbitMqConfirmedChannel channel)
#pragma warning restore CA1001
    {
        internal volatile RabbitMqConfirmedChannel? Current = channel;
        internal readonly SemaphoreSlim Replacing = new(1, 1);
    }
    private readonly IConnection _connection;
    private readonly ChannelSlot[] _slots;
    private readonly CachedString _exchange;
    private readonly CachedString _routingKey;
    private readonly Func<int, string?>? _routingKeyForType;
    // Resolved once per type id; a hit allocates nothing.
    private readonly ConcurrentDictionary<int, CachedString> _routingKeys = new();
    private readonly string? _contentType;
    private readonly IOutboxSerializer? _serializer;
    // Every channel of this publisher is opened with it, the replacements too.
    private readonly bool _zeroCopy;
    private readonly Lock _gate = new();
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private uint _nextSlot;
    // Sends in flight, counted with interlocked operations. A sender counts itself in, then reads _gated; whoever sets
    // _gated (under _gate) then reads _active. Both steps are full fences, so at least one side sees the other: either the
    // sender backs out, or the isolation or disposal counts it and its Leave completes _quiet or _drained.
    private int _active;
    // 1 while a message is republished alone or once the publisher is disposed; written under _gate.
    private int _gated;
    // Set while a message is republished alone: new sends wait for it, and _quiet completes once those in flight end.
    private TaskCompletionSource? _isolation;
    private TaskCompletionSource? _quiet;
    private bool _disposed;
    private Task? _disposeTask;

    private RabbitMqOutboxPublisher(IConnection connection, RabbitMqConfirmedChannel[] channels, RabbitMqOutboxPublisherOptions options)
    {
        _connection = connection;
        _slots = Array.ConvertAll(channels, static channel => new ChannelSlot(channel));
        _exchange = new CachedString(options.Exchange);
        _routingKey = new CachedString(options.RoutingKey);
        _routingKeyForType = options.RoutingKeyForType;
        _contentType = options.ContentType;
        _serializer = options.Serializer;
        _zeroCopy = options.ZeroCopyBody;
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public static async ValueTask<RabbitMqOutboxPublisher> CreateAsync(IConnection connection,
        RabbitMqOutboxPublisherOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Exchange);
        ArgumentNullException.ThrowIfNull(options.RoutingKey);
        if (options.ContentType is not null) ArgumentException.ThrowIfNullOrWhiteSpace(options.ContentType);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.ChannelCount, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(options.ChannelCount, MaxChannelCount);
        var channels = new RabbitMqConfirmedChannel[options.ChannelCount];
        var created = 0;
        try
        {
            for (; created < channels.Length; created++)
            {
                channels[created] = new RabbitMqConfirmedChannel(
                    await connection.CreateChannelAsync(RabbitMqConfirmedChannel.Options, ct), options.ZeroCopyBody);
            }

            return new RabbitMqOutboxPublisher(connection, channels, options);
        }
        catch
        {
            for (var i = 0; i < created; i++) await channels[i].Channel.DisposeAsync();
            throw;
        }
    }

    /// <summary>Publishes one message and completes with its outcome once the broker has confirmed it.</summary>
    /// <remarks>
    /// Await the returned value exactly once to return the confirm waiter to its pool. The publisher finishes tracking the
    /// send when it settles, even if the caller reads the result later.
    /// </remarks>
    public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested) return ValueTask.FromCanceled<OutboxPublishResult>(ct);
        if (!TryEnter(out var isolation))
            return isolation is null ? new ValueTask<OutboxPublishResult>(Disposed) : PublishHeldBackAsync(message, isolation, ct);
        var slot = _slots[Interlocked.Increment(ref _nextSlot) % (uint)_slots.Length];
        // A closed channel is replaced on the async path.
        if (slot.Current is not { IsOpen: true } channel) return SendAsync(slot, message, ct);
        RabbitMqConfirmedChannel.ConfirmWaiter? waiter;
        ValueTask rest;
        try
        {
            waiter = channel.TrySend(_exchange, RoutingKeyFor(message.TypeId), ContentTypeOf(message),
                OutboxContentTypes.ContentEncoding(message.Encoding), OutboxWireText.TypeName(message.TypeId), message, ct, out rest);
        }
        catch (Exception ex)
        {
            // Classified with the outcomes of the async path (error path only).
            waiter = null;
#pragma warning disable CA2012 // TrySend threw, so it handed out no send; this one is awaited once, in EndSendAsync.
            rest = ValueTask.FromException(ex);
#pragma warning restore CA2012
        }
        return waiter is not null ? waiter.WaitAsync(this, ct) : EndSendAsync(rest);
    }

    /// <summary>A publish that found a message republished alone: it waits until that is done, as sending now could close its channel and fail it.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<OutboxPublishResult> PublishHeldBackAsync(OutboxStoredMessage message, Task? isolation, CancellationToken ct)
    {
        do
        {
            if (isolation is null) return Disposed;
            if (!await WaitHeldBackAsync(isolation, ct)) return OutboxPublishResult.NotSent;
        }
        while (!TryEnter(out isolation));
        return await SendAsync(_slots[Interlocked.Increment(ref _nextSlot) % (uint)_slots.Length], message, ct);
    }

    /// <summary>Ends a send that <see cref="PublishAsync"/> began and that had to wait, as <see cref="SendAsync"/> ends its own.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    internal async ValueTask<OutboxPublishResult> EndSendAsync(ValueTask sending)
    {
        try
        {
            await sending;
            return OutboxPublishResult.Published;
        }
        catch (Exception ex) when (TryClassify(ex, out var failure)) { return failure; }
        finally { Leave(); }
    }

    /// <summary>
    /// Counts one send, or one batch, as in flight. False while a message is republished alone (<paramref name="isolation"/>
    /// is what to wait for) and once the publisher is disposed (<paramref name="isolation"/> is null).
    /// </summary>
    private bool TryEnter(out Task? isolation)
    {
        while (true)
        {
            Interlocked.Increment(ref _active);
            if (Volatile.Read(ref _gated) == 0)
            {
                isolation = null;
                return true;
            }
            // Gated: back out, which may complete what the gate waits for.
            Leave();
            lock (_gate)
            {
                isolation = _disposed ? null : _isolation?.Task;
                if (_disposed || isolation is not null) return false;
            }
            // The isolation ended in between: try again.
        }
    }

    /// <summary>Ends what <see cref="TryEnter"/> counted.</summary>
    internal void Leave()
    {
        // Nobody waits for the count while the gate is open, so the last send takes the lock only when it is closed.
        if (Interlocked.Decrement(ref _active) != 0 || Volatile.Read(ref _gated) == 0) return;
        lock (_gate)
        {
            // A sender may have counted itself in meanwhile; it backs out or leaves through here too.
            if (Volatile.Read(ref _active) != 0) return;
            if (_disposed) _drained.TrySetResult();
            _quiet?.TrySetResult();
        }
    }

    /// <summary>
    /// Sends the batch on one channel. As many messages as the limit allows go out back to back under one hold of the
    /// channel's send lock, numbered from one read of its next sequence number; when the limit is reached the oldest
    /// confirmation is awaited. The broker confirms in sending order, so one wait usually settles a run of messages.
    /// </summary>
    /// <remarks>
    /// A channel that closes interrupts every message in flight on it, which the dispatcher republishes alone. The batch
    /// then replaces the channel and sends the rest on the new one. At the deadline, on an outage, or when the channel
    /// cannot be kept open, what was not sent yet stays <see cref="OutboxPublishStatus.NotSent"/> and is read again.
    /// ponytail: a batch's in-flight messages share one channel, so a message that closes it interrupts up to
    /// <paramref name="maxInFlight"/> others, against about a quarter of that on the per-message path's four channels.
    /// Spread a batch over channels if such messages are common.
    /// </remarks>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    public async ValueTask PublishBatchAsync(IReadOnlyList<OutboxStoredMessage> messages, Memory<OutboxPublishResult> results,
        int maxInFlight, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentOutOfRangeException.ThrowIfLessThan(results.Length, messages.Count);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxInFlight);
        ct.ThrowIfCancellationRequested();
        if (messages.Count == 0) return;
        while (!TryEnter(out var isolation))
        {
            if (isolation is null)
            {
                results.Span[..messages.Count].Fill(Disposed);
                return;
            }
            // Held back until the deadline: nothing was sent, so the results stay as the caller set them.
            if (!await WaitHeldBackAsync(isolation, ct)) return;
        }
        try { await SendBatchAsync(messages, results, maxInFlight, ct); }
        finally { Leave(); }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask SendBatchAsync(IReadOnlyList<OutboxStoredMessage> messages, Memory<OutboxPublishResult> results,
        int maxInFlight, CancellationToken ct)
    {
        var count = messages.Count;
        var slot = _slots[Interlocked.Increment(ref _nextSlot) % (uint)_slots.Length];
        var channel = slot.Current;
        // A closed channel is replaced once everything sent on it has been read, and the batch goes on with the new one.
        var broken = channel is not { IsOpen: true };
        // The waiters of the messages in flight, message i at i & mask: at most maxInFlight are, so a ring of that size holds
        // them. A null entry is a message whose send failed: its result is already written and nothing waits for it. A slot is
        // nulled when its waiter is read, so it never holds a waiter that belongs to an earlier message.
        var ring = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Min(count, maxInFlight));
        var mask = ring - 1;
        var waiters = ArrayPool<RabbitMqConfirmedChannel.ConfirmWaiter?>.Shared.Rent(ring);
        // Messages [settled, sent) are in flight. Sending stops for good at the deadline, an outage or a failure nobody can name.
        int sent = 0, settled = 0, replacedAt = -1;
        var stopped = false;
        try
        {
            while (settled < count)
            {
                stopped |= ct.IsCancellationRequested;
                if (broken && !stopped && settled == sent)
                {
                    // ponytail: a second closed channel without a message sent in between ends the batch (the rest is read
                    // again), so a channel that cannot stay open is not replaced in a loop.
                    RabbitMqConfirmedChannel? replacement = null;
                    if (sent != replacedAt)
                    {
                        replacedAt = sent;
                        try { replacement = await ReplaceClosedChannelAsync(slot, ct); }
                        catch (OperationCanceledException) { stopped = true; }
                        // No message was involved, as on the single path.
                        if (replacement is null && !stopped)
                            results.Span[sent..count].Fill(OutboxPublishResult.Outage("A RabbitMQ channel could not be opened."));
                    }
                    channel = replacement;
                    broken = false;
                    stopped |= replacement is null;
                }
                if (!stopped && !broken && sent < count && sent - settled < maxInFlight)
                {
                    // ! Not stopped, so there is a channel: a replacement that failed stopped the batch.
                    (sent, var run) = await SendRunAsync(channel!, messages, results, waiters, mask, sent,
                        Math.Min(count - sent, maxInFlight - (sent - settled)), ct);
                    broken |= run == RunChannelClosed;
                    stopped |= run == RunStop;
                }
                if (settled == sent)
                {
                    // Nothing is in flight: either nothing more will be sent, or the closed channel is replaced first.
                    if (stopped || sent == count) break;
                    continue;
                }
                // With more to send, only the oldest is waited for; the ones behind it that are settled too are read with it.
                var draining = stopped || broken || sent == count;
                do
                {
                    var waiter = waiters[settled & mask];
                    waiters[settled & mask] = null;
                    if (waiter is null)
                    {
                        settled++;
                        continue;
                    }
                    OutboxPublishResult result;
                    try
                    {
                        await waiter.WaitAsync(ct);
                        result = OutboxPublishResult.Published;
                    }
                    catch (OperationCanceledException ex) { result = OutboxPublishResult.Unavailable(OutboxErrorText.Describe(ex)); }
                    catch (Exception ex) { result = TryClassify(ex, out var failure) ? failure : OutboxPublishResult.Failed(OutboxErrorText.Describe(ex)); }
                    // The channel closed under this message, so everything else in flight on it is settled too.
                    if (result.Status == OutboxPublishStatus.Interrupted) broken = draining = true;
                    // No message can be sent at all.
                    if (result.Status == OutboxPublishStatus.Outage) stopped = draining = true;
                    results.Span[settled++] = result;
                }
                while (settled < sent && (draining || waiters[settled & mask] is not { IsSettled: false }));
            }
        }
        finally
        {
            // Empty on a normal exit; an exception leaves the messages in flight in it.
            waiters.AsSpan(0, ring).Clear();
            ArrayPool<RabbitMqConfirmedChannel.ConfirmWaiter?>.Shared.Return(waiters);
        }
    }

    // How a run of sends ended: every message went out, the channel closed, or nothing more may be sent.
    private const int RunSent = 0, RunChannelClosed = 1, RunStop = 2;

    /// <summary>
    /// Sends up to <paramref name="room"/> messages from index <paramref name="next"/> under one hold of the channel's send lock.
    /// Returns the index after the last message handled and how the run ended. A message whose send failed gets its result
    /// here and a null waiter. <paramref name="waiters"/> is the batch's ring: message i is at i &amp; <paramref name="mask"/>.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<(int Next, int Run)> SendRunAsync(RabbitMqConfirmedChannel channel, IReadOnlyList<OutboxStoredMessage> messages,
        Memory<OutboxPublishResult> results, RabbitMqConfirmedChannel.ConfirmWaiter?[] waiters, int mask, int next, int room, CancellationToken ct)
    {
        var sending = false;
        try
        {
            await channel.SendLock.AcquireAsync(ct);
            try
            {
                // The lock keeps every other send off the channel, so the run's sequence numbers follow this one.
                var sequence = await channel.Channel.GetNextPublishSequenceNumberAsync(ct);
                for (var end = next + room; next < end; next++)
                {
                    var message = messages[next];
                    sending = true;
                    var waiter = channel.Arm(sequence++, message, ContentTypeOf(message), OutboxContentTypes.ContentEncoding(message.Encoding),
                        OutboxWireText.TypeName(message.TypeId));
                    try { await channel.PublishAsync(_exchange, RoutingKeyFor(message.TypeId), waiter, message, ct); }
                    catch
                    {
                        channel.Disarm(waiter);
                        throw;
                    }
                    waiters[next & mask] = waiter;
                    sending = false;
                }
                return (next, RunSent);
            }
            finally { channel.SendLock.Release(); }
        }
        catch (Exception ex)
        {
            var canceled = ex is OperationCanceledException;
            if (sending)
            {
                // The failure belongs to the message being sent; the ones behind it have not been tried.
                var result = canceled ? OutboxPublishResult.Unavailable(OutboxErrorText.Describe(ex))
                    : TryClassify(ex, out var failure) ? failure : OutboxPublishResult.Failed(OutboxErrorText.Describe(ex));
                results.Span[next] = result;
                waiters[next++ & mask] = null;
                if (result.Status == OutboxPublishStatus.Outage) return (next, RunStop);
            }
            if (canceled) return (next, RunStop);
            if (!channel.IsOpen) return (next, RunChannelClosed);
            // The channel is open: a failure of that one message lets the rest go on; one with no message is not understood.
            return (next, sending ? RunSent : RunStop);
        }
    }

    /// <summary>
    /// Waits until every send already in flight has finished and holds back new ones, so nothing else shares a channel
    /// with this message and a failure is its own. Ordinary publishes are not limited outside this wait.
    /// </summary>
    /// <remarks>
    /// ponytail: isolation is publisher-wide. One channel close interrupts sends from every batch on it, and each of those
    /// then retries alone, one after another, each waiting for all other sends to finish, so throughput drops to about one
    /// confirm round trip per interrupted message until they are done. Isolate per channel slot if that shows up.
    /// </remarks>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<OutboxPublishResult> PublishAloneAsync(OutboxStoredMessage message, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var isolation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task quiet;
        while (true)
        {
            Task other;
            lock (_gate)
            {
                if (_disposed) return Disposed;
                if (_isolation is null)
                {
                    _isolation = isolation;
                    _quiet = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    Interlocked.Exchange(ref _gated, 1);
                    if (Volatile.Read(ref _active) == 0) _quiet.TrySetResult();
                    quiet = _quiet.Task;
                    break;
                }
                other = _isolation.Task;
            }
            if (!await WaitHeldBackAsync(other, ct)) return OutboxPublishResult.NotSent;
        }
        try
        {
            if (!await WaitHeldBackAsync(quiet, ct)) return OutboxPublishResult.NotSent;
            lock (_gate)
            {
                // Disposal may have started while nothing was in flight.
                if (_disposed) return Disposed;
                // The gate is closed, so no other send counts itself in for good.
                Interlocked.Increment(ref _active);
            }
            return await SendAsync(_slots[Interlocked.Increment(ref _nextSlot) % (uint)_slots.Length], message, ct);
        }
        finally
        {
            lock (_gate)
            {
                _isolation = null;
                _quiet = null;
                Volatile.Write(ref _gated, _disposed ? 1 : 0);
            }
            isolation.TrySetResult();
        }
    }

    /// <summary>
    /// Waits while other sends hold the publisher. False at the deadline: this message was never sent, so it is neither
    /// charged nor an outage.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<bool> WaitHeldBackAsync(Task other, CancellationToken ct)
    {
        try
        {
            await other.WaitAsync(ct);
            return true;
        }
        catch (OperationCanceledException) { return false; }
    }

    // Nothing was sent, so a dispatcher still running during host shutdown must not charge the message.
    private static readonly OutboxPublishResult Disposed = OutboxPublishResult.Outage("The publisher is disposed.");

    /// <summary>The caller has counted this send in <see cref="_active"/>; this ends it.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<OutboxPublishResult> SendAsync(ChannelSlot slot, OutboxStoredMessage message, CancellationToken ct)
    {
        try
        {
            var channel = slot.Current;
            if (channel is not { IsOpen: true })
            {
                // No message was involved; the slot stays empty and the next attempt tries again.
                channel = await ReplaceClosedChannelAsync(slot, ct);
                if (channel is null) return OutboxPublishResult.Outage("A RabbitMQ channel could not be opened.");
            }
            // Faults on broker nacks and mandatory returns, both classified below. The dispatch batch owns the memory until this
            // await completes; with ZeroCopyBody the client's hold on the batch's lease keeps it alive until the body is written.
            await channel.SendAsync(_exchange, RoutingKeyFor(message.TypeId), ContentTypeOf(message), OutboxContentTypes.ContentEncoding(message.Encoding),
                OutboxWireText.TypeName(message.TypeId), message, ct);
            return OutboxPublishResult.Published;
        }
        catch (Exception ex) when (TryClassify(ex, out var failure)) { return failure; }
        finally { Leave(); }
    }

    private string ContentTypeOf(in OutboxStoredMessage message) => OutboxWireText.ContentType(_contentType, _serializer, message.Format);

    /// <summary>The result of a failure this publisher can name. False for a cancellation and for anything it does not know, which are the caller's.</summary>
    internal bool TryClassify(Exception ex, out OutboxPublishResult result)
    {
        result = default;
        if (ex is OperationCanceledException) return false;
        // No message can be sent, whatever succeeded earlier, so this must not charge one.
        if (!_connection.IsOpen)
        {
            result = OutboxPublishResult.Outage(OutboxErrorText.Describe(ex));
            return true;
        }
        switch (ex)
        {
            // The exchange is fixed for this publisher, so these two replies mean no message can be sent.
            case OperationInterruptedException interrupted:
                result = interrupted.ShutdownReason?.ReplyCode is Constants.NotFound or Constants.AccessRefused
                    ? OutboxPublishResult.Outage(OutboxErrorText.Describe(ex))
                    : OutboxPublishResult.Interrupted(OutboxErrorText.Describe(ex));
                return true;
            // The exchange and routing key are fixed, so a missing binding returns every message. Reported as unavailable,
            // the dispatcher charges a return only when another message of the batch was confirmed; otherwise it is an outage.
            case PublishReturnException:
                result = OutboxPublishResult.Unavailable("The broker returned the message as unroutable. " + OutboxErrorText.Describe(ex));
                return true;
            // A broker nack belongs to this message.
            case PublishException:
                result = OutboxPublishResult.Failed(OutboxErrorText.Describe(ex));
                return true;
            default:
                return false;
        }
    }


    // ! The lambda runs only when _routingKeyForType is set; the first branch takes null.
    private CachedString RoutingKeyFor(int typeId) => _routingKeyForType is null ? _routingKey
        : _routingKeys.GetOrAdd(typeId, static (id, self) => self._routingKeyForType!(id) is { } key ? new CachedString(key) : self._routingKey, this);

    /// <summary>
    /// A channel-level broker exception does not trigger connection recovery, so one caller replaces the channel. Null when no
    /// channel could be opened.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<RabbitMqConfirmedChannel?> ReplaceClosedChannelAsync(ChannelSlot slot, CancellationToken ct)
    {
        await slot.Replacing.WaitAsync(ct);
        try
        {
            var closed = slot.Current;
            if (closed is { IsOpen: true }) return closed;
            slot.Current = null;
            // Other callers may still hold this channel. Aborting leaves them the close reason, unlike
            // disposing, and is what removes a closed channel from the connection's recovery list.
            if (closed is not null) await closed.Channel.AbortAsync(CancellationToken.None);
            var channel = new RabbitMqConfirmedChannel(
                await _connection.CreateChannelAsync(RabbitMqConfirmedChannel.Options, ct), _zeroCopy);
            slot.Current = channel;
            return channel;
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
        finally { slot.Replacing.Release(); }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate) return new ValueTask(_disposeTask ??= DisposeCoreAsync());
    }

    private async Task DisposeCoreAsync()
    {
        _disposed = true;
        Interlocked.Exchange(ref _gated, 1);
        if (Volatile.Read(ref _active) == 0) _drained.TrySetResult();
        await _drained.Task;
        List<Exception>? errors = null;
        foreach (var slot in _slots)
        {
            if (slot.Current?.Channel is not { } channel) continue;
            try
            {
                await channel.AbortAsync(CancellationToken.None);
                await channel.DisposeAsync();
            }
            catch (Exception ex) { (errors ??= []).Add(ex); }
        }
        if (errors is not null) OutboxThrowHelper.ThrowAggregate(errors);
    }
}
