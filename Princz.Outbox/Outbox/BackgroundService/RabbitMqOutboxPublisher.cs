using Princz.Outbox.Utils;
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
    /// <summary>Overrides the content type reported by <see cref="Serializer"/> for every message.</summary>
    public string? ContentType { get; set; }
    /// <summary>Identifies stored bytes, including legacy rows. Without it or an override, the legacy JSON content type is used.</summary>
    public IOutboxSerializer? Serializer { get; set; }
    public int ChannelCount { get; set; } = 4;
}

/// <summary>Publishes stored wire bytes with persistence, mandatory routing and broker confirmations.</summary>
/// <remarks>
/// Concurrent publishes share a fixed set of channels, each awaiting its own confirmation; the caller
/// bounds how many are in flight. The caller owns the connection and topology.
/// Stored bytes must match the serializer or explicit ContentType; raw JSON consumers need raw-JSON configuration.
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
    private readonly string? _contentType;
    private readonly IOutboxSerializer? _serializer;
    private readonly object _gate = new();
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private uint _nextSlot;
    private int _active;
    private bool _disposed;
    private Task? _disposeTask;

    private RabbitMqOutboxPublisher(IConnection connection, RabbitMqConfirmedChannel[] channels, RabbitMqOutboxPublisherOptions options)
    {
        _connection = connection;
        _slots = Array.ConvertAll(channels, static channel => new ChannelSlot(channel));
        _exchange = new CachedString(options.Exchange);
        _routingKey = new CachedString(options.RoutingKey);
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
                    await connection.CreateChannelAsync(RabbitMqConfirmedChannel.Options, ct).ConfigureAwait(false));
            return new RabbitMqOutboxPublisher(connection, channels, options);
        }
        catch
        {
            for (var i = 0; i < created; i++) await channels[i].Channel.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    public async ValueTask PublishAsync(OutboxStoredMessage message, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            // Nothing was sent, so a dispatcher still running during host shutdown must not charge the message.
            if (_disposed) OutboxThrowHelper.ThrowBrokerOutage("The publisher is disposed.", new ObjectDisposedException(nameof(RabbitMqOutboxPublisher)));
            _active++;
        }
        try
        {
            var slot = _slots[Interlocked.Increment(ref _nextSlot) % (uint)_slots.Length];
            var channel = slot.Current;
            if (channel is not { Channel.IsOpen: true }) channel = await ReplaceClosedChannelAsync(slot, ct).ConfigureAwait(false);
            var contentType = _contentType ?? _serializer?.GetContentType(message.Content.Span) ?? UnconfiguredContentType(message.Content.Span);
            // Faults on broker nacks and mandatory returns. Memory stays owned by the dispatch batch until this await completes.
            await channel.SendAsync(_exchange, _routingKey, contentType, message.TypeId.ToString(CultureInfo.InvariantCulture),
                message.Id, message.Content, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !_connection.IsOpen)
        {
            // No message can be sent, whatever succeeded earlier, so this must not charge one.
            OutboxThrowHelper.ThrowBrokerOutage("The RabbitMQ connection is closed.", ex);
        }
        catch (OperationInterruptedException ex)
        {
            // The exchange is fixed for this publisher, so these two replies mean no message can be sent.
            if (ex.ShutdownReason?.ReplyCode is Constants.NotFound or Constants.AccessRefused)
                OutboxThrowHelper.ThrowBrokerOutage("The RabbitMQ exchange is missing or not permitted.", ex);
            OutboxThrowHelper.ThrowPublishInterrupted("The RabbitMQ channel closed during publication.", ex);
        }
        finally
        {
            lock (_gate)
            {
                _active--;
                if (_disposed && _active == 0) _drained.TrySetResult();
            }
        }
    }

    /// <summary>Keeps the legacy JSON label for JSON events, and stops labelling bytes that cannot be a JSON object or array as JSON.</summary>
    internal static string UnconfiguredContentType(ReadOnlySpan<byte> body) =>
        body is [(byte)'{' or (byte)'[', ..] ? SystemTextJsonOutboxSerializer.ContentType : "application/octet-stream";

    /// <summary>A channel-level broker exception does not trigger connection recovery, so one caller replaces the channel.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<RabbitMqConfirmedChannel> ReplaceClosedChannelAsync(ChannelSlot slot, CancellationToken ct)
    {
        await slot.Replacing.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var closed = slot.Current;
            if (closed is { Channel.IsOpen: true }) return closed;
            slot.Current = null;
            // Other callers may still hold this channel. Aborting leaves them the close reason, unlike
            // disposing, and is what removes a closed channel from the connection's recovery list.
            if (closed is not null) await closed.Channel.AbortAsync(CancellationToken.None).ConfigureAwait(false);
            var channel = new RabbitMqConfirmedChannel(
                await _connection.CreateChannelAsync(RabbitMqConfirmedChannel.Options, ct).ConfigureAwait(false));
            slot.Current = channel;
            return channel;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // No message was involved; the slot stays empty and the next attempt tries again.
            return OutboxThrowHelper.ThrowBrokerOutage<RabbitMqConfirmedChannel>("A RabbitMQ channel could not be opened.", ex);
        }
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
        await _drained.Task.ConfigureAwait(false);
        List<Exception>? errors = null;
        foreach (var slot in _slots)
        {
            if (slot.Current?.Channel is not { } channel) continue;
            try
            {
                await channel.AbortAsync(CancellationToken.None).ConfigureAwait(false);
                await channel.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex) { (errors ??= []).Add(ex); }
        }
        if (errors is not null) OutboxThrowHelper.ThrowAggregate(errors);
    }
}
