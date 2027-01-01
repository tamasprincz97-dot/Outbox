using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;

namespace Princz.Outbox.Transport.RabbitMq;

public sealed class RabbitMqOutboxPublisherOptions
{
    public string Exchange { get; set; } = string.Empty;
    public string RoutingKey { get; set; } = string.Empty;
    /// <summary>
    /// Optional routing key per message type id. Called the first time a message of that type is published, more than once
    /// when two publishes see the type first together, so it must give the same answer for the same type id; the result is
    /// cached for the publisher's lifetime. Null (or no map) means <see cref="RoutingKey"/>. A key over 255 UTF-8 bytes
    /// (the AMQP 0.9.1 limit) fails every publish of that type, and each failure is charged to its message.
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
#pragma warning disable S1133 // Removal is planned after 0.2.0.
    [Obsolete("Leave this option unset to use the publisher's default body handling.")]
    public bool ZeroCopyBody { get; set; }
#pragma warning restore S1133
    /// <summary>
    /// Sends the registered types to MassTransit or Wolverine consumers, each in its own format and to its own destination;
    /// a type without an entry is sent as without it. With a registry, every type id this publisher sends must be registered
    /// in <see cref="MessageTypeHelper"/>: a row of an unregistered type id is <see cref="OutboxPublishStatus.UnknownType"/>.
    /// A row of a formatted type that is not stored as JSON with no encoding is <see cref="OutboxPublishStatus.Rejected"/>, and
    /// a missing destination the format chose is <see cref="OutboxPublishStatus.Failed"/>. Checked when the publisher is
    /// created: a type this transport cannot send throws.
    /// </summary>
    public OutboxWireFormats? WireFormats { get; set; }
    /// <summary>
    /// How long a format's exchange that the broker reported missing is treated as missing: its messages are
    /// <see cref="OutboxPublishStatus.Failed"/> without a send, and the first one after it tries again. Positive; 5 seconds
    /// by default, the dispatcher's default first retry interval, so a retried row is the probe. Set it to your first retry
    /// interval when you change that.
    /// </summary>
    public TimeSpan MissingExchangeRetryDelay { get; set; } = TimeSpan.FromSeconds(5);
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
/// Each message also carries: message-id (the outside id when the row has one, else the row id), type (the type id), timestamp (the time in the id, in seconds),
/// correlation-id (only for a row with a stored correlation id) and a <c>traceparent</c> header (only for a row enqueued under a
/// recorded Activity).
/// With <see cref="RabbitMqOutboxPublisherOptions.WireFormats"/>, a registered type is sent in its MassTransit or Wolverine
/// format instead (the MassTransit envelope, raw JSON with MassTransit's headers, or Wolverine's type name), to the
/// destination the format names; a missing destination of a format is the message's failure, not an outage.
/// While the broker blocks the connection (a memory or disk alarm), a new publish or batch is an
/// <see cref="OutboxPublishStatus.Outage"/> at once, and a message in flight whose wait the token ends is one too; a
/// connection already blocked before <see cref="CreateAsync(IConnection, RabbitMqOutboxPublisherOptions, CancellationToken)"/>
/// is noticed only at the broker's next notice.
/// Once a send to an exchange and routing key passed its deadline unanswered, as with a quorum queue without a majority, a new
/// send there on that channel is <see cref="OutboxPublishStatus.Unavailable"/> without being sent while that destination has 31
/// unanswered messages or the channel holds 16 that passed their deadline, so RabbitMQ does not stop reading the connection.
/// </remarks>
public sealed class RabbitMqOutboxPublisher : IOutboxBatchPublisher, IAsyncDisposable, IOutboxWireFormatsPublisher
{
    private const int MaxChannelCount = 64;

#pragma warning disable CA1001 // The semaphore is never waited through a handle, so it holds nothing to release.
    internal sealed class ChannelSlot(RabbitMqConfirmedChannel? channel)
#pragma warning restore CA1001
    {
        internal volatile RabbitMqConfirmedChannel? Current = channel;
        internal readonly SemaphoreSlim Replacing = new(1, 1);
        // Why the last replacement failed, for the outage it causes; read only after a replacement returned null.
        internal volatile string? OpenFailure;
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
    private readonly ILogger? _logger;
    // Null keeps every path as without wire formats; checked once per send.
    private readonly OutboxWireCache<RabbitMqWireFormat>? _wire;
    OutboxWireFormats? IOutboxWireFormatsPublisher.WireFormats => _wire?.Formats;
    // For messages that name a queue: at most one for each type and queue that the process knows.
    private readonly ConcurrentDictionary<(int TypeId, string Queue), RabbitMqWireFormat> _toQueues = new();
    /// <summary>True: such a message goes through the default exchange with the queue as its routing key, always <c>mandatory</c>. A queue
    /// that does not exist is <see cref="OutboxPublishResult.MissingDestination"/>.</summary>
    public bool SendsToQueues => true;
    // Format exchanges the broker reported missing, by name, until a TickCount64 deadline.
    private readonly ConcurrentDictionary<string, long> _missingUntil = new(StringComparer.Ordinal);
    // Set once a mark was ever written, so a confirmed send looks for a mark to clear only then.
    private volatile bool _marked;
    private readonly long _missingDelayMs;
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
    // The outage text while the broker blocks publishing on the connection (a memory or disk alarm), null otherwise. Made once
    // per blocked period, so a publish refused while blocked allocates nothing.
    private volatile string? _blocked;
    // Kept, so disposal removes exactly these from the caller's connection and it does not keep this publisher alive.
    private readonly AsyncEventHandler<ConnectionBlockedEventArgs> _onBlocked;
    private readonly AsyncEventHandler<AsyncEventArgs> _onUnblocked;
    private readonly AsyncEventHandler<ShutdownEventArgs> _onShutdown;

    private RabbitMqOutboxPublisher(IConnection connection, RabbitMqConfirmedChannel[] channels, RabbitMqOutboxPublisherOptions options,
        OutboxWireCache<RabbitMqWireFormat>? wire, ILogger? logger)
    {
        _connection = connection;
        _logger = logger;
        _slots = Array.ConvertAll(channels, static channel => new ChannelSlot(channel));
        _exchange = new CachedString(options.Exchange);
        _routingKey = new CachedString(options.RoutingKey);
        _routingKeyForType = options.RoutingKeyForType;
        _contentType = options.ContentType;
        _serializer = options.Serializer;
#pragma warning disable CS0618 // Keep the configured opt-in working during deprecation.
        _zeroCopy = options.ZeroCopyBody;
#pragma warning restore CS0618
        _wire = wire;
        _missingDelayMs = (long)Math.Ceiling(options.MissingExchangeRetryDelay.TotalMilliseconds);
        // A blocked connection takes every send and confirms none until the alarm clears, so each would wait for the
        // dispatcher's deadline. ponytail: a connection that was already blocked before this publisher subscribed is noticed
        // only at the broker's next notice; probe it at creation if that matters.
        _onBlocked = (_, args) =>
        {
            _blocked = "RabbitMQ blocks publishing on this connection: " + args.Reason;
            return Task.CompletedTask;
        };
        _onUnblocked = (_, _) =>
        {
            _blocked = null;
            return Task.CompletedTask;
        };
        // A recovered connection starts unblocked; the broker notifies again if its alarm still holds.
        _onShutdown = (_, _) =>
        {
            _blocked = null;
            return Task.CompletedTask;
        };
        connection.ConnectionBlockedAsync += _onBlocked;
        connection.ConnectionUnblockedAsync += _onUnblocked;
        connection.ConnectionShutdownAsync += _onShutdown;
    }

    public static ValueTask<RabbitMqOutboxPublisher> CreateAsync(IConnection connection,
        RabbitMqOutboxPublisherOptions options, CancellationToken ct = default) => CreateAsync(connection, options, null, ct);

    /// <summary><see cref="CreateAsync(IConnection, RabbitMqOutboxPublisherOptions, CancellationToken)"/> with the log of the host.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    internal static async ValueTask<RabbitMqOutboxPublisher> CreateAsync(IConnection connection,
        RabbitMqOutboxPublisherOptions options, ILogger? logger, CancellationToken ct, int? channelCount = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        Validate(options);
        // Before any channel is opened: this throws for a registry the publisher cannot send.
        var wire = WireCache(options);
        var channels = new RabbitMqConfirmedChannel[channelCount ?? options.ChannelCount];
        var created = 0;
        try
        {
            for (; created < channels.Length; created++)
            {
#pragma warning disable CS0618 // Keep the configured opt-in working during deprecation.
                channels[created] = new RabbitMqConfirmedChannel(
                    await connection.CreateChannelAsync(RabbitMqConfirmedChannel.Options, ct), options.ZeroCopyBody, logger);
#pragma warning restore CS0618
            }

            return new RabbitMqOutboxPublisher(connection, channels, options, wire, logger);
        }
        catch
        {
            for (var i = 0; i < created; i++) await channels[i].Channel.DisposeAsync();
            throw;
        }
    }

    /// <summary>The checks of the options that need no broker; <see cref="CreateAsync"/> and the registration both make them.</summary>
    internal static void Validate(RabbitMqOutboxPublisherOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Exchange);
        ArgumentNullException.ThrowIfNull(options.RoutingKey);
        if (options.ContentType is not null) ArgumentException.ThrowIfNullOrWhiteSpace(options.ContentType);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.ChannelCount, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(options.ChannelCount, MaxChannelCount);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.MissingExchangeRetryDelay, TimeSpan.Zero);
    }

    /// <summary>
    /// The resolved wire formats, or null without a registry. Throws for a registry this transport cannot send, and freezes it.
    /// Also throws for a type with <see cref="MessageTypeHelper.AllowNoSubscribers{T}"/> that this publisher sends to a queue.
    /// </summary>
    internal static OutboxWireCache<RabbitMqWireFormat>? WireCache(RabbitMqOutboxPublisherOptions options)
    {
        var wire = options.WireFormats is { } formats
            ? new OutboxWireCache<RabbitMqWireFormat>(formats, static format => new RabbitMqWireFormat(format)) : null;
        MessageTypeHelper.RefuseNoSubscribersToAQueue(options.Exchange, options.WireFormats);
        return wire;
    }

    /// <summary>Publishes one message and completes with its outcome once the broker has confirmed it.</summary>
    /// <remarks>
    /// Await the returned value exactly once to return the confirm waiter to its pool. The publisher finishes tracking the
    /// send when it settles, even if the caller reads the result later.
    /// </remarks>
    public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested) return ValueTask.FromCanceled<OutboxPublishResult>(ct);
        // Before TryEnter: a message that is not sent is not counted in flight.
        if (!TryWire(message, out var wire, out var outcome)) return new ValueTask<OutboxPublishResult>(outcome);
        if (IsBlocked(out var blocked)) return new ValueTask<OutboxPublishResult>(blocked);
        if (!TryEnter(out var isolation))
            return isolation is null ? new ValueTask<OutboxPublishResult>(Disposed) : PublishHeldBackAsync(message, wire, isolation, ct);
        var slot = _slots[Interlocked.Increment(ref _nextSlot) % (uint)_slots.Length];
        // A closed channel is replaced on the async path.
        if (slot.Current is not { IsOpen: true } channel) return SendAsync(slot, message, wire, ct);
        RabbitMqConfirmedChannel.ConfirmWaiter? waiter;
        ValueTask rest;
        try
        {
            waiter = channel.TrySend(ExchangeOf(wire), RoutingKeyOf(wire, message.TypeId), ContentTypeOf(message, wire),
                OutboxContentTypes.ContentEncoding(message.Encoding), TypeOf(wire, message.TypeId), wire, message, ct, out rest);
        }
        catch (Exception ex)
        {
            // Classified with the outcomes of the async path (error path only).
            waiter = null;
#pragma warning disable CA2012 // TrySend threw, so it handed out no send; this one is awaited once, in EndSendAsync.
            rest = ValueTask.FromException(ex);
#pragma warning restore CA2012
        }
        return waiter is not null ? waiter.WaitAsync(this, ct) : EndSendAsync(rest, wire);
    }

    /// <summary>A publish that found a message republished alone: it waits until that is done, as sending now could close its channel and fail it.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<OutboxPublishResult> PublishHeldBackAsync(OutboxStoredMessage message, RabbitMqWireFormat? wire, Task? isolation,
        CancellationToken ct)
    {
        do
        {
            if (isolation is null) return Disposed;
            if (!await WaitHeldBackAsync(isolation, ct)) return OutboxPublishResult.NotSent;
        }
        while (!TryEnter(out isolation));
        // The message republished alone may have marked this format's exchange while this one waited.
        if (wire is not null && IsMarked(wire, out var marked))
        {
            Leave();
            return marked;
        }
        return await SendAsync(_slots[Interlocked.Increment(ref _nextSlot) % (uint)_slots.Length], message, wire, ct);
    }

    /// <summary>Ends a send that <see cref="PublishAsync"/> began and that had to wait, as <see cref="SendAsync"/> ends its own.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    internal async ValueTask<OutboxPublishResult> EndSendAsync(ValueTask sending, RabbitMqWireFormat? wire)
    {
        try
        {
            await sending;
            Found(wire);
            return OutboxPublishResult.Published;
        }
        catch (Exception ex) when (TryClassify(ex, wire, out var failure)) { return failure; }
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
    /// then replaces the channel and sends the rest on the new one. When no replacement can be opened, what was not sent yet
    /// is an <see cref="OutboxPublishStatus.Outage"/>. At the deadline, on another outage, or when the new channel closes
    /// before a message was sent on it, what was not sent yet keeps the result the caller set
    /// (<see cref="OutboxPublishStatus.NotSent"/> from the dispatcher) and is read again.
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
        if (IsBlocked(out var blocked))
        {
            results.Span[..messages.Count].Fill(blocked);
            return;
        }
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
        // A null entry is a message whose send failed: its result is already written and nothing waits for it.
        var waiters = ArrayPool<RabbitMqConfirmedChannel.ConfirmWaiter?>.Shared.Rent(count);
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
                            results.Span[sent..count].Fill(OutboxPublishResult.Outage(slot.OpenFailure));
                    }
                    channel = replacement;
                    broken = false;
                    stopped |= replacement is null;
                }
                if (!stopped && !broken && sent < count && sent - settled < maxInFlight)
                {
                    // ! Not stopped, so there is a channel: a replacement that failed stopped the batch.
                    (sent, var run) = await SendRunAsync(channel!, messages, results, waiters, sent,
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
                    if (waiters[settled] is not { } waiter)
                    {
                        settled++;
                        continue;
                    }
                    OutboxPublishResult result;
                    // Read before the wait: once it returns, the waiter may be recycled for another send.
                    var wire = waiter.Wire;
                    try
                    {
                        await waiter.WaitAsync(ct);
                        Found(wire);
                        result = OutboxPublishResult.Published;
                    }
                    // A blocked connection confirms nothing, so a message in flight when the block began is the same outage.
                    catch (OperationCanceledException ex)
                    {
                        result = _blocked is { } blocked ? OutboxPublishResult.Outage(blocked) : OutboxPublishResult.Unavailable(OutboxErrorText.Describe(ex));
                    }
                    catch (Exception ex) { result = TryClassify(ex, wire, out var failure) ? failure : OutboxPublishResult.Failed(OutboxErrorText.Describe(ex)); }
                    // The channel closed under this message, so everything else in flight on it is settled too.
                    if (result.Status == OutboxPublishStatus.Interrupted) broken = draining = true;
                    // No message can be sent at all.
                    if (result.Status == OutboxPublishStatus.Outage) stopped = draining = true;
                    results.Span[settled++] = result;
                    // A 404 that one format message owned closed the channel with no Interrupted result.
                    if (channel is not { IsOpen: true }) broken = draining = true;
                }
                while (settled < sent && (draining || waiters[settled] is not { IsSettled: false }));
            }
        }
        finally
        {
            waiters.AsSpan(0, count).Clear();
            ArrayPool<RabbitMqConfirmedChannel.ConfirmWaiter?>.Shared.Return(waiters);
        }
    }

    // How a run of sends ended: every message went out, the channel closed, or nothing more may be sent.
    private const int RunSent = 0, RunChannelClosed = 1, RunStop = 2;

    /// <summary>
    /// Sends up to <paramref name="room"/> messages from index <paramref name="next"/> under one hold of the channel's send lock.
    /// Returns the index after the last message handled and how the run ended. A message whose send failed gets its result
    /// here and a null waiter.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<(int Next, int Run)> SendRunAsync(RabbitMqConfirmedChannel channel, IReadOnlyList<OutboxStoredMessage> messages,
        Memory<OutboxPublishResult> results, RabbitMqConfirmedChannel.ConfirmWaiter?[] waiters, int next, int room, CancellationToken ct)
    {
        var sending = false;
        RabbitMqWireFormat? sendingWire = null;
        try
        {
            await channel.SendLock.WaitAsync(ct);
            try
            {
                // The lock keeps every other send off the channel, so the run's sequence numbers follow this one.
                var sequence = await channel.Channel.GetNextPublishSequenceNumberAsync(ct);
                for (var end = next + room; next < end; next++)
                {
                    var message = messages[next];
                    // A message that is not sent takes no sequence number; nothing waits for it.
                    if (!TryWire(message, out var wire, out var outcome))
                    {
                        results.Span[next] = outcome;
                        waiters[next] = null;
                        continue;
                    }
                    sending = true;
                    sendingWire = wire;
                    var exchange = ExchangeOf(wire);
                    var routingKey = RoutingKeyOf(wire, message.TypeId);
                    RabbitMqConfirmedChannel.ConfirmWaiter waiter;
                    try
                    {
                        waiter = channel.Arm(sequence, exchange, routingKey, message, ContentTypeOf(message, wire),
                            OutboxContentTypes.ContentEncoding(message.Encoding), TypeOf(wire, message.TypeId), wire);
                    }
                    // Like a message its format keeps back: not sent, no sequence number, and the run goes on.
                    catch (RabbitMqDestinationStalledException stalled) when (TryClassify(stalled, wire, out var refused))
                    {
                        results.Span[next] = refused;
                        waiters[next] = null;
                        sending = false;
                        // The connection is down: no message can be sent, as at the other outages below.
                        if (refused.Status == OutboxPublishStatus.Outage) return (next + 1, RunStop);
                        continue;
                    }
                    sequence++;
                    try { await channel.PublishAsync(exchange, routingKey, waiter, message, ct); }
                    catch
                    {
                        channel.Disarm(waiter);
                        throw;
                    }
                    waiters[next] = waiter;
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
                    : TryClassify(ex, sendingWire, out var failure) ? failure : OutboxPublishResult.Failed(OutboxErrorText.Describe(ex));
                results.Span[next] = result;
                waiters[next++] = null;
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
        if (!TryWire(message, out var wire, out var outcome)) return outcome;
        if (IsBlocked(out var blocked)) return blocked;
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
            // Another message alone may have marked this format's exchange while this one waited.
            if (wire is not null && IsMarked(wire, out var marked)) return marked;
            lock (_gate)
            {
                // Disposal may have started while nothing was in flight.
                if (_disposed) return Disposed;
                // The gate is closed, so no other send counts itself in for good.
                Interlocked.Increment(ref _active);
            }
            return await SendAsync(_slots[Interlocked.Increment(ref _nextSlot) % (uint)_slots.Length], message, wire, ct, alone: true);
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

    /// <summary>
    /// True with an <see cref="OutboxPublishStatus.Outage"/> while the broker blocks publishing on the connection. A disposed
    /// publisher answers as disposed instead.
    /// </summary>
    private bool IsBlocked(out OutboxPublishResult outage)
    {
        outage = default;
        if (_blocked is not { } text || Volatile.Read(ref _disposed)) return false;
        outage = OutboxPublishResult.Outage(text);
        return true;
    }

    /// <summary>The caller has counted this send in <see cref="_active"/>; this ends it.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<OutboxPublishResult> SendAsync(ChannelSlot slot, OutboxStoredMessage message, RabbitMqWireFormat? wire, CancellationToken ct,
        bool alone = false)
    {
        try
        {
            var channel = slot.Current;
            if (channel is not { IsOpen: true })
            {
                // No message was involved; the slot stays empty and the next attempt tries again.
                channel = await ReplaceClosedChannelAsync(slot, ct);
                if (channel is null) return OutboxPublishResult.Outage(slot.OpenFailure);
            }
            // Faults on broker nacks and mandatory returns, both classified below. The dispatch batch owns the memory until this
            // await completes; with ZeroCopyBody the client's hold on the batch's lease keeps it alive until the body is written.
            await channel.SendAsync(ExchangeOf(wire), RoutingKeyOf(wire, message.TypeId), ContentTypeOf(message, wire),
                OutboxContentTypes.ContentEncoding(message.Encoding), TypeOf(wire, message.TypeId), wire, message, ct);
            Found(wire);
            return OutboxPublishResult.Published;
        }
        catch (Exception ex) when (TryClassify(ex, wire, alone, out var failure)) { return failure; }
        finally { Leave(); }
    }

    // For RabbitMqIsolatingOutboxPublisher, which owns the connections and asks the broker about silent sends.
    internal IConnection Connection => _connection;
    internal ChannelSlot[] Slots => _slots;
    /// <summary>The outage text while the broker blocks the connection, null otherwise.</summary>
    internal string? BlockedText => _blocked;

    /// <summary>The slot's channel; a closed or a missing one is opened first. Null when that fails.</summary>
    internal ValueTask<RabbitMqConfirmedChannel?> ChannelOfAsync(ChannelSlot slot, CancellationToken ct) =>
        slot.Current is { IsOpen: true } channel ? new(channel) : ReplaceClosedChannelAsync(slot, ct);

    /// <summary>
    /// Publishes over <paramref name="slot"/> with a limit that its owner watches. Null, with nothing sent, when the channel has no
    /// room or when <paramref name="handOver"/> fires before the client has taken the message.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    internal async ValueTask<OutboxPublishResult?> PublishWatchedAsync(ChannelSlot slot, OutboxStoredMessage message, RabbitMqWatch watch,
        RabbitMqHandOver handOver, bool alone, CancellationToken ct)
    {
        if (!TryWire(message, out var wire, out var outcome)) return outcome;
        if (IsBlocked(out var blocked)) return blocked;
        // Nothing is republished alone on this publisher, so it is closed only by disposal.
        if (!TryEnter(out _)) return Disposed;
        try
        {
            var handing = HandOverAsync(slot, message, watch, wire, handOver.Token);
            // Almost always done by now; only a send that has to wait needs the timer and the link to the batch's token.
            if (!handing.IsCompleted) handOver.StartLimit(watch.Limit.Timeout, ct);
            RabbitMqConfirmedChannel.ConfirmWaiter? waiter;
            try { waiter = await handing; }
            catch (OperationCanceledException) when (_blocked is null && !ct.IsCancellationRequested) { return null; }
            if (waiter is null) return slot.OpenFailure is { } failure && slot.Current is null ? OutboxPublishResult.Outage(failure) : null;
            await waiter.WaitAsync(ct);
            Found(wire);
            return OutboxPublishResult.Published;
        }
        catch (Exception ex) when (TryClassify(ex, wire, alone, out var failure)) { return failure; }
        finally { Leave(); }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<RabbitMqConfirmedChannel.ConfirmWaiter?> HandOverAsync(ChannelSlot slot, OutboxStoredMessage message, RabbitMqWatch watch,
        RabbitMqWireFormat? wire, CancellationToken ct) =>
        await ChannelOfAsync(slot, ct) is not { } channel ? null
            : await channel.HandOverAsync(ExchangeOf(wire), RoutingKeyOf(wire, message.TypeId), ContentTypeOf(message, wire),
                OutboxContentTypes.ContentEncoding(message.Encoding), TypeOf(wire, message.TypeId), wire, message, watch, ct);

    /// <summary>
    /// The message's wire format (null: the publisher's own), or false with the outcome when it must not be sent: its type id
    /// or its queue is not registered, the row cannot take the format, or the format's exchange is marked missing.
    /// </summary>
    private bool TryWire(in OutboxStoredMessage message, out RabbitMqWireFormat? wire, out OutboxPublishResult outcome)
    {
        outcome = default;
        wire = null;
        if (_wire is not null && !_wire.TryGet(message, out wire, out outcome)) return false;
        if (!OutboxQueues.TryRead(message, out var queue))
        {
            outcome = OutboxPublishResult.UnknownType;
            return false;
        }
        if (queue is not null)
            wire = _toQueues.TryGetValue((message.TypeId, queue), out var known) ? known : _toQueues.GetOrAdd((message.TypeId, queue), new RabbitMqWireFormat(wire, queue));
        return wire is null || !IsMarked(wire, out outcome);
    }

    /// <summary>
    /// True while the format's exchange is marked missing, with the outcome (<see cref="StillMissing"/>). A mark only delays:
    /// once it has expired, every message of the exchange is sent again (interop design, section 5).
    /// </summary>
    private bool IsMarked(RabbitMqWireFormat wire, out OutboxPublishResult outcome)
    {
        outcome = default;
        if (!_marked || wire.ExchangeName is not { Length: > 0 } exchange || !_missingUntil.TryGetValue(exchange, out var until)) return false;
        var now = Environment.TickCount64;
        if (now >= until)
        {
            // Only the deadline that was read: a 404 on another thread may have just written a newer one.
            _missingUntil.TryRemove(KeyValuePair.Create(exchange, until));
            return false;
        }
        outcome = StillMissing(wire, exchange, until - now);
        return true;
    }

    private static OutboxPublishResult StillMissing(RabbitMqWireFormat wire, string exchange, long remainingMs) =>
        wire.Missing($"The exchange '{exchange}' did not exist when a message was last sent to it; it is tried again " +
                     $"{TimeSpan.FromMilliseconds(remainingMs):g} from now.");

    /// <summary>The broker took a message of <paramref name="wire"/>'s exchange, so a mark on it is stale.</summary>
    internal void Found(RabbitMqWireFormat? wire)
    {
        if (wire is null || !_marked || wire.ExchangeName is not { Length: > 0 } exchange) return;
        if (_missingUntil.ContainsKey(exchange)) _missingUntil.TryRemove(exchange, out _);
    }

    private void MarkMissing(string exchange)
    {
        _missingUntil[exchange] = Environment.TickCount64 + _missingDelayMs;
        _marked = true;
    }

    // A format's destination, type name and content type win over the publisher's own for that type (interop design, section 2).
    private CachedString ExchangeOf(RabbitMqWireFormat? wire) => wire?.Exchange ?? _exchange;
    private CachedString RoutingKeyOf(RabbitMqWireFormat? wire, int typeId) => wire?.Exchange is not null ? wire.RoutingKey : RoutingKeyFor(typeId);
    private string ContentTypeOf(in OutboxStoredMessage message, RabbitMqWireFormat? wire) =>
        wire?.ContentType ?? OutboxWireText.ContentType(_contentType, _serializer, message.Format);
    private static string TypeOf(RabbitMqWireFormat? wire, int typeId) => wire?.TypeName ?? OutboxWireText.TypeName(typeId);

    /// <summary>
    /// The result of a failure this publisher can name. False for anything it does not know and for a cancellation while the
    /// connection is not blocked, which are the caller's. <paramref name="wire"/> is the message's format: a destination it
    /// chose that does not exist is the message's failure, where the publisher's own fixed destination is an outage.
    /// </summary>
    internal bool TryClassify(Exception ex, RabbitMqWireFormat? wire, out OutboxPublishResult result) => TryClassify(ex, wire, alone: false, out result);

    internal bool TryClassify(Exception ex, RabbitMqWireFormat? wire, bool alone, out OutboxPublishResult result)
    {
        result = default;
        if (ex is OperationCanceledException)
        {
            // A blocked connection confirms nothing, so a send in flight when the block began is the same outage.
            if (_blocked is not { } blocked) return false;
            result = OutboxPublishResult.Outage(blocked);
            return true;
        }
        if (ex is RabbitMqVerdictException verdict)
        {
            result = verdict.Result;
            return true;
        }
        // No message can be sent, whatever succeeded earlier, so this must not charge one.
        if (!_connection.IsOpen)
        {
            result = OutboxPublishResult.Outage(OutboxErrorText.Describe(ex));
            return true;
        }
        switch (ex)
        {
            // The only message in flight when a 404 closed its channel, sent to its format's exchange: that exchange is missing.
            // Marked, so the type's next messages fail without closing a channel until the mark expires.
            // Alone, the message just sent is the one the 404 is about: a channel closes at once on a 404, so an earlier message
            // cannot cause it, even when a waiter whose sender stopped waiting is still counted in flight.
            case RabbitMqFormatDestinationException when alone && wire?.ExchangeName is not { Length: > 0 }:
                result = OutboxPublishResult.Outage(OutboxErrorText.Describe(ex));
                return true;
            case RabbitMqFormatDestinationException { OwnMessage: var own } when (own || alone) && wire?.ExchangeName is { Length: > 0 } exchange:
                MarkMissing(exchange);
                result = wire.Missing(OutboxErrorText.Describe($"The exchange '{exchange}' does not exist. ", ex));
                return true;
            // Others were in flight too, so the close may be theirs: republished alone, each finds out.
            case RabbitMqFormatDestinationException:
                result = OutboxPublishResult.Interrupted(alone ? OutboxErrorText.Describe(ex) : OutboxErrorText.NameOf(ex));
                return true;
            // A send on a channel that a 404 closed before its shutdown was handled: the message that closed it may have been a
            // format's, so this one is republished alone rather than taken for the publisher's own exchange.
            case AlreadyClosedException closed when _wire is not null && closed.ShutdownReason?.ReplyCode == Constants.NotFound:
                result = OutboxPublishResult.Interrupted(alone ? OutboxErrorText.Describe(ex) : OutboxErrorText.NameOf(ex));
                return true;
            // The publisher's own exchange is fixed, so these two replies mean no message can be sent.
            case OperationInterruptedException interrupted:
                result = interrupted.ShutdownReason?.ReplyCode is Constants.NotFound or Constants.AccessRefused
                    ? OutboxPublishResult.Outage(OutboxErrorText.Describe(ex))
                    : OutboxPublishResult.Interrupted(alone ? OutboxErrorText.Describe(ex) : OutboxErrorText.NameOf(ex));
                return true;
            // A format's queue that does not exist, or a format's exchange with nothing bound: the message's own failure.
            case PublishReturnException when wire?.ExchangeName is not null:
                result = wire.Missing(OutboxErrorText.Describe(
                    "The broker returned the message as unroutable: its queue does not exist, or nothing is bound to its exchange. ", ex));
                return true;
            // No queue took it on the publisher's own exchange: the broker answered, so this is the message's failure, charged
            // and a dead letter after the last retry (W7). A type with AllowNoSubscribers is sent without the flag and never
            // returned.
            case PublishReturnException:
                result = OutboxPublishResult.Failed(OutboxErrorText.Describe(
                    "The broker returned the message as unroutable: no queue is bound for it. ", ex));
                return true;
            // The broker has not answered this destination's earlier messages on the channel: nothing was sent. Plain Unavailable,
            // not a missing destination: the queue exists, and when no destination answers the dispatcher must see an outage.
            // Nor is anything known against a message whose publish number came back under another id.
            case RabbitMqDestinationStalledException or RabbitMqUnmatchedReturnException:
                result = OutboxPublishResult.Unavailable(ex.Message);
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
                await _connection.CreateChannelAsync(RabbitMqConfirmedChannel.Options, ct), _zeroCopy, _logger);
            slot.Current = channel;
            return channel;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            slot.OpenFailure = OutboxErrorText.Describe("A RabbitMQ channel could not be opened. ", ex);
            return null;
        }
        finally { slot.Replacing.Release(); }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate) return new ValueTask(_disposeTask ??= DisposeCoreAsync());
    }

    /// <summary>Refuses new sends and waits for those in flight.</summary>
    internal Task DrainAsync()
    {
        lock (_gate)
        {
            _disposed = true;
            Interlocked.Exchange(ref _gated, 1);
            if (Volatile.Read(ref _active) == 0) _drained.TrySetResult();
        }
        return _drained.Task;
    }

    private async Task DisposeCoreAsync()
    {
        // Called under the gate, which the drain may take again.
        await DrainAsync();
        try
        {
            _connection.ConnectionBlockedAsync -= _onBlocked;
            _connection.ConnectionUnblockedAsync -= _onUnblocked;
            _connection.ConnectionShutdownAsync -= _onShutdown;
        }
        catch (Exception)
        {
            // The caller owns the connection and may have disposed it already; a dead connection raises nothing more.
        }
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
