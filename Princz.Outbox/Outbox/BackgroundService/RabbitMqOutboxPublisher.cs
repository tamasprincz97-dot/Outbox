using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Princz.Outbox.Outbox.Storage;
using RabbitMQ.Client;

namespace Princz.Outbox.Outbox.BackgroundService;

public sealed class RabbitMqOutboxPublisherOptions
{
    public string Exchange { get; set; } = string.Empty;
    public string RoutingKey { get; set; } = string.Empty;
    public string ContentType { get; set; } = "application/json";
    public int ChannelCount { get; set; } = 4;
}

/// <summary>Publishes stored wire bytes with persistence, mandatory routing and broker confirmations.</summary>
/// <remarks>
/// Each channel has one exclusive in-flight publish. The caller owns the connection and topology.
/// Stored bytes must already match ContentType; raw JSON consumers need raw-JSON configuration.
/// This adapter does not produce MassTransit's transport envelope.
/// </remarks>
public sealed class RabbitMqOutboxPublisher : IOutboxPublisher, IAsyncDisposable
{
    private sealed class PublishLane(IChannel channel) { internal IChannel? Channel = channel; }
    private readonly IConnection _connection;
    private readonly PublishLane[] _lanes;
    private readonly Channel<PublishLane> _available;
    private readonly CachedString _exchange;
    private readonly CachedString _routingKey;
    private readonly string _contentType;
    private readonly object _gate = new();
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _active;
    private bool _disposed;
    private Task? _disposeTask;

    private RabbitMqOutboxPublisher(IConnection connection, IChannel[] channels, RabbitMqOutboxPublisherOptions options)
    {
        _connection = connection;
        _lanes = Array.ConvertAll(channels, static channel => new PublishLane(channel));
        _exchange = new CachedString(options.Exchange);
        _routingKey = new CachedString(options.RoutingKey);
        _contentType = options.ContentType;
        _available = Channel.CreateBounded<PublishLane>(channels.Length);
        foreach (var lane in _lanes) _available.Writer.TryWrite(lane);
    }

    public static async ValueTask<RabbitMqOutboxPublisher> CreateAsync(IConnection connection,
        RabbitMqOutboxPublisherOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Exchange);
        ArgumentNullException.ThrowIfNull(options.RoutingKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ContentType);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.ChannelCount, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(options.ChannelCount, 64);
        var channels = new IChannel[options.ChannelCount];
        var created = 0;
        try
        {
            for (; created < channels.Length; created++)
                channels[created] = await connection.CreateChannelAsync(new CreateChannelOptions(
                    publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true), ct).ConfigureAwait(false);
            return new RabbitMqOutboxPublisher(connection, channels, options);
        }
        catch
        {
            for (var i = 0; i < created; i++) await channels[i].DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    public async ValueTask PublishAsync(OutboxLeasedMessage message, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);
        PublishLane lane;
        try { lane = await _available.Reader.ReadAsync(ct).ConfigureAwait(false); }
        catch (ChannelClosedException) when (Volatile.Read(ref _disposed)) { throw new ObjectDisposedException(nameof(RabbitMqOutboxPublisher)); }
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _active++;
        }
        try
        {
            // A channel-level broker exception (for example a missing exchange) does not
            // trigger connection recovery. The exclusive lane recreates that channel on
            // its next attempt; a failed recreation leaves a retryable empty lane.
            var channel = lane.Channel;
            if (channel is null || !channel.IsOpen)
            {
                lane.Channel = null;
                if (channel is not null) await channel.DisposeAsync().ConfigureAwait(false);
                channel = await _connection.CreateChannelAsync(new CreateChannelOptions(
                    publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true), ct).ConfigureAwait(false);
                lane.Channel = channel;
            }
            var properties = new BasicProperties
            {
                Persistent = true,
                ContentType = _contentType,
                MessageId = message.Id.ToString("D"),
                Type = message.TypeId.ToString(CultureInfo.InvariantCulture)
            };
            // Built-in confirmation tracking faults on broker nacks and mandatory returns.
            // Memory stays owned by the dispatch batch until this await completes.
            await channel.BasicPublishAsync(_exchange, _routingKey, mandatory: true, properties, message.Content, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !_connection.IsOpen)
        {
            // A channel-level rejection leaves the connection open and stays a message failure.
            throw new OutboxPublisherUnavailableException("The RabbitMQ connection is closed.", ex);
        }
        finally
        {
            lock (_gate)
            {
                _active--;
                if (_disposed)
                {
                    if (_active == 0) _drained.TrySetResult();
                }
                else _available.Writer.TryWrite(lane);
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate) return new ValueTask(_disposeTask ??= DisposeCoreAsync());
    }

    private async Task DisposeCoreAsync()
    {
        _disposed = true;
        _available.Writer.TryComplete();
        if (_active == 0) _drained.TrySetResult();
        await _drained.Task.ConfigureAwait(false);
        List<Exception>? errors = null;
        foreach (var lane in _lanes)
        {
            if (lane.Channel is not { } channel) continue;
            try { await channel.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex) { (errors ??= []).Add(ex); }
        }
        if (errors is not null) throw new AggregateException(errors);
    }
}
