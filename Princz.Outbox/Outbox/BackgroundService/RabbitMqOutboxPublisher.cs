using Princz.Outbox.Utils;
using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using Princz.Outbox.Outbox.Storage;
using Princz.Outbox.Serialization;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace Princz.Outbox.Outbox.BackgroundService;

public sealed class RabbitMqOutboxPublisherOptions
{
    public string Exchange { get; set; } = string.Empty;
    public string RoutingKey { get; set; } = string.Empty;
    /// <summary>
    /// Optional routing key per message type id. Called once per type id, the first time a message of that type is published;
    /// the result is cached for the publisher's lifetime. Null (or no map) means <see cref="RoutingKey"/>.
    /// </summary>
    public Func<int, string?>? RoutingKeyForType { get; set; }
    /// <summary>Overrides the content type of every message, which otherwise comes from the row's stored format.</summary>
    public string? ContentType { get; set; }
    /// <summary>Maps custom formats (1000 and above) to a content type. Known formats map through <see cref="OutboxContentTypes"/>
    /// without it; an unmapped format is sent as application/octet-stream.</summary>
    public IOutboxSerializer? Serializer { get; set; }
    public int ChannelCount { get; set; } = 4;
}

/// <summary>Publishes stored wire bytes with persistence, mandatory routing and broker confirmations.</summary>
/// <remarks>
/// Concurrent publishes share a fixed set of channels, each awaiting its own confirmation; the caller
/// bounds how many are in flight. A message closing a channel interrupts the others on it, so
/// <see cref="PublishAloneAsync"/> holds back every other send of this publisher while it republishes one.
/// The caller owns the connection and topology.
/// Each message's content-type and content-encoding come from its row's stored format and encoding, not from its bytes; an
/// explicit ContentType overrides the content type. Raw JSON consumers need raw-JSON configuration.
/// Each message also carries: message-id (the row id), type (the type id), timestamp (the time in the id, in seconds),
/// correlation-id (only for a row with a stored correlation id) and a <c>traceparent</c> header (only for a row enqueued under a
/// recorded Activity).
/// This adapter does not produce MassTransit's transport envelope.
/// </remarks>
public sealed class RabbitMqOutboxPublisher : IOutboxPublisher, IAsyncDisposable
{
    private sealed class ChannelSlot(RabbitMqConfirmedChannel channel)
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
    private readonly Lock _gate = new();
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private uint _nextSlot;
    // Sends in flight, counted under _gate.
    private int _active;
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
        ArgumentOutOfRangeException.ThrowIfGreaterThan(options.ChannelCount, 64);
        var channels = new RabbitMqConfirmedChannel[options.ChannelCount];
        var created = 0;
        try
        {
            for (; created < channels.Length; created++)
                channels[created] = new RabbitMqConfirmedChannel(
                    await connection.CreateChannelAsync(RabbitMqConfirmedChannel.Options, ct));
            return new RabbitMqOutboxPublisher(connection, channels, options);
        }
        catch
        {
            for (var i = 0; i < created; i++) await channels[i].Channel.DisposeAsync();
            throw;
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        while (true)
        {
            Task isolation;
            lock (_gate)
            {
                if (_disposed) return Disposed;
                if (_isolation is null)
                {
                    _active++;
                    break;
                }
                isolation = _isolation.Task;
            }
            // A message is being republished alone; sending now could close its channel and fail it.
            if (!await WaitHeldBackAsync(isolation, ct)) return OutboxPublishResult.NotSent;
        }
        return await SendAsync(message, ct);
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
                    if (_active == 0) _quiet.TrySetResult();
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
                _active++;
            }
            return await SendAsync(message, ct);
        }
        finally
        {
            lock (_gate)
            {
                _isolation = null;
                _quiet = null;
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
    private async ValueTask<OutboxPublishResult> SendAsync(OutboxStoredMessage message, CancellationToken ct)
    {
        try
        {
            var slot = _slots[Interlocked.Increment(ref _nextSlot) % (uint)_slots.Length];
            var channel = slot.Current;
            if (channel is not { Channel.IsOpen: true })
            {
                // No message was involved; the slot stays empty and the next attempt tries again.
                channel = await ReplaceClosedChannelAsync(slot, ct);
                if (channel is null) return OutboxPublishResult.Outage("A RabbitMQ channel could not be opened.");
            }
            var contentType = _contentType ?? OutboxContentTypes.ContentType(message.Format)
                ?? _serializer?.GetContentType(message.Format) ?? OutboxContentTypes.OctetStream;
            // Faults on broker nacks and mandatory returns, both classified below. Memory stays owned by the dispatch batch until this await completes.
            await channel.SendAsync(_exchange, RoutingKeyFor(message.TypeId), contentType, OutboxContentTypes.ContentEncoding(message.Encoding),
                message.TypeId.ToString(CultureInfo.InvariantCulture), message, ct);
            return OutboxPublishResult.Published;
        }
        // No message can be sent, whatever succeeded earlier, so this must not charge one.
        catch (Exception ex) when (ex is not OperationCanceledException && !_connection.IsOpen)
        {
            return OutboxPublishResult.Outage(OutboxErrorText.Describe(ex));
        }
        catch (OperationInterruptedException ex)
        {
            // The exchange is fixed for this publisher, so these two replies mean no message can be sent.
            return ex.ShutdownReason?.ReplyCode is Constants.NotFound or Constants.AccessRefused
                ? OutboxPublishResult.Outage(OutboxErrorText.Describe(ex))
                : OutboxPublishResult.Interrupted(OutboxErrorText.Describe(ex));
        }
        // The exchange and routing key are fixed, so a missing binding returns every message. Reported as unavailable,
        // the dispatcher charges a return only when another message of the batch was confirmed; otherwise it is an outage.
        catch (PublishReturnException ex)
        {
            return OutboxPublishResult.Unavailable("The broker returned the message as unroutable. " + OutboxErrorText.Describe(ex));
        }
        // A broker nack belongs to this message.
        catch (PublishException ex) { return OutboxPublishResult.Failed(OutboxErrorText.Describe(ex)); }
        finally
        {
            lock (_gate)
            {
                if (--_active == 0)
                {
                    if (_disposed) _drained.TrySetResult();
                    _quiet?.TrySetResult();
                }
            }
        }
    }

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
            if (closed is { Channel.IsOpen: true }) return closed;
            slot.Current = null;
            // Other callers may still hold this channel. Aborting leaves them the close reason, unlike
            // disposing, and is what removes a closed channel from the connection's recovery list.
            if (closed is not null) await closed.Channel.AbortAsync(CancellationToken.None);
            var channel = new RabbitMqConfirmedChannel(
                await _connection.CreateChannelAsync(RabbitMqConfirmedChannel.Options, ct));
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
        if (_active == 0) _drained.TrySetResult();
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
