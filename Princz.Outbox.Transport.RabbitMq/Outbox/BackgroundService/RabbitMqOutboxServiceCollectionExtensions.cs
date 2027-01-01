using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RabbitMQ.Client;

namespace Princz.Outbox.Transport.RabbitMq;

/// <summary>Registers the RabbitMQ publisher with a connection it makes itself, on the first publish.</summary>
public static class RabbitMqOutboxServiceCollectionExtensions
{
    /// <summary>
    /// Registers a <see cref="RabbitMqOutboxPublisher"/> as the <see cref="IOutboxPublisher"/> that connects on its first
    /// publish, so the host starts while the broker is down. Until it is connected, every message is an
    /// <see cref="OutboxPublishStatus.Outage"/>, which spends no retry. An <see cref="IOutboxPublisher"/> registered before
    /// this call wins, and then neither argument is used.
    /// </summary>
    /// <param name="services">The host's services.</param>
    /// <param name="connect">
    /// Opens the connection, and may declare the topology on it. The publisher owns what it returns and disposes it with
    /// itself, but it never sees a connection that <paramref name="connect"/> opened and then threw: dispose that one before
    /// throwing, or it stays open. Make one attempt, without retrying inside: once an attempt outlives a publish deadline,
    /// later publishes are answered as an outage until it ends. Its token is canceled only by disposal, not by a publish
    /// deadline; pass it on, because disposal waits for the attempt. A failed attempt is not repeated within a second. After
    /// the first success it is never called again: the client's automatic recovery handles later drops, so with recovery
    /// turned off a closed connection stays closed. The exception is <c>OutboxOptions.DestinationTimeout</c>: when it is set, the
    /// publisher needs a second connection and replaces one that stands still, so this function is called again and must return a
    /// new connection each time.
    /// </param>
    /// <param name="configure">Sets the options, which are checked here, before the host is built.</param>
    public static IServiceCollection AddRabbitMqOutboxPublisher(this IServiceCollection services,
        Func<IServiceProvider, CancellationToken, Task<IConnection>> connect, Action<RabbitMqOutboxPublisherOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(connect);
        ArgumentNullException.ThrowIfNull(configure);
        if (services.Any(static descriptor => descriptor.ServiceType == typeof(IOutboxPublisher))) return services;
        var options = new RabbitMqOutboxPublisherOptions();
        configure(options);
        RabbitMqOutboxPublisher.Validate(options);
        services.TryAdd(ServiceDescriptor.Singleton<IOutboxPublisher, RabbitMqConnectingPublisher>(sp => new RabbitMqConnectingPublisher(sp, connect, options,
            sp.GetService<ILoggerFactory>()?.CreateLogger<RabbitMqOutboxPublisher>() ?? NullLogger<RabbitMqOutboxPublisher>.Instance)));
        return services;
    }
}

/// <summary>
/// A <see cref="RabbitMqOutboxPublisher"/> made on the first publish, over a connection it owns. Once it exists, each call is
/// passed on after one null check.
/// </summary>
internal sealed class RabbitMqConnectingPublisher : IOutboxBatchPublisher, IOutboxIsolatingPublisher, IAsyncDisposable, IOutboxWireFormatsPublisher
{
    // The time a failed attempt answers for, so the messages of one batch do not each try again.
    private const long FailureHoldMs = 1000;

    private static readonly Action<ILogger, string, Exception?> LogNotConnected = LoggerMessage.Define<string>(LogLevel.Warning,
        new EventId(1, "RabbitMqNotConnected"), "{Reason}; messages are released as an outage until a connection is made.");

    private static readonly OutboxPublishResult Disposed = OutboxPublishResult.Outage("The publisher is disposed.");

    private const string OverdueText = "RabbitMQ is not connected: the connection attempt had not finished by the publish deadline.";
    private static readonly OutboxPublishResult Overdue = OutboxPublishResult.Outage(OverdueText);

    private readonly IServiceProvider _services;
    private readonly Func<IServiceProvider, CancellationToken, Task<IConnection>> _connect;
    private readonly RabbitMqOutboxPublisherOptions _options;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _disposing = new();
    private readonly Lock _gate = new();
    private volatile RabbitMqOutboxPublisher? _publisher;
    private IConnection? _connection;
    // Takes the publisher and its connection over at the first send with a limit, which only a dispatcher that isolates makes.
    private volatile RabbitMqIsolatingOutboxPublisher? _isolating;
    private Task<RabbitMqIsolatingOutboxPublisher>? _adopting;
    /// <summary>For tests: what isolates, once a send with a limit was made.</summary>
    internal RabbitMqIsolatingOutboxPublisher? Isolating => _isolating;
    private readonly OutboxWireCache<RabbitMqWireFormat>? _wire;
    private Task<OutboxPublishResult>? _attempt;
    // The running attempt once it has outlived a caller's deadline: later callers do not wait for it, so a batch does not
    // hold its rows and its database connection for a whole deadline once more.
    private Task<OutboxPublishResult>? _overdue;
    private OutboxPublishResult _failure;
    private long _failedUntil;
    // The last reason logged, with the type of its innermost exception: a broker that stays down is logged once, not once
    // a second.
    private string? _logged;
    private bool _disposed;
    private Task? _disposeTask;

    internal RabbitMqConnectingPublisher(IServiceProvider services, Func<IServiceProvider, CancellationToken, Task<IConnection>> connect,
        RabbitMqOutboxPublisherOptions options, ILogger logger)
    {
        // A registry this transport cannot send throws here, when the publisher is resolved, not at the first publish.
        _wire = RabbitMqOutboxPublisher.WireCache(options);
        _services = services;
        _connect = connect;
        _options = options;
        _logger = logger;
    }

    OutboxWireFormats? IOutboxWireFormatsPublisher.WireFormats => _options.WireFormats;

    public bool SendsToQueues => true;

    public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default) =>
        _publisher is { } publisher ? publisher.PublishAsync(message, ct) : PublishConnectingAsync(message, alone: false, ct);

    public ValueTask<OutboxPublishResult> PublishAloneAsync(OutboxStoredMessage message, CancellationToken ct = default) =>
        _isolating is { } isolating ? isolating.PublishAloneAsync(message, ct)
            : _publisher is { } publisher ? publisher.PublishAloneAsync(message, ct) : PublishConnectingAsync(message, alone: true, ct);

    public string GetDestination(int typeId) => RabbitMqIsolatingOutboxPublisher.NameOf(_options, _wire, typeId);

    public ValueTask<OutboxPublishResult> PublishWithinAsync(OutboxStoredMessage message, OutboxSendLimit limit, CancellationToken ct = default) =>
        _isolating is { } isolating ? isolating.PublishWithinAsync(message, limit, ct) : PublishIsolatingAsync(message, limit, ct);

    private async ValueTask<OutboxPublishResult> PublishIsolatingAsync(OutboxStoredMessage message, OutboxSendLimit limit, CancellationToken ct)
    {
        var connected = await ConnectAsync(ct);
        if (connected.Status != OutboxPublishStatus.Published || _publisher is not { } publisher) return connected;
        Task<RabbitMqIsolatingOutboxPublisher> adopting;
        lock (_gate)
        {
            if (_disposed) return Disposed;
            if (_adopting is null or { IsFaulted: true } or { IsCanceled: true })
            {
                using (ExecutionContext.SuppressFlow()) _adopting = Task.Run(() => AdoptAsync(publisher));
            }
            adopting = _adopting;
        }
        RabbitMqIsolatingOutboxPublisher isolating;
        try { isolating = await adopting.WaitAsync(ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested) { return OutboxPublishResult.Outage(OutboxErrorText.Describe(ex)); }
        return await isolating.PublishWithinAsync(message, limit, ct);
    }

    private async Task<RabbitMqIsolatingOutboxPublisher> AdoptAsync(RabbitMqOutboxPublisher publisher) =>
        _isolating = await RabbitMqIsolatingOutboxPublisher.AdoptAsync(token => _connect(_services, token), _options, _logger,
            RabbitMqIsolationTimes.Default, publisher, _disposing.Token);

    public ValueTask PublishBatchAsync(IReadOnlyList<OutboxStoredMessage> messages, Memory<OutboxPublishResult> results, int maxInFlight,
        CancellationToken ct = default) =>
        _publisher is { } publisher
            ? publisher.PublishBatchAsync(messages, results, maxInFlight, ct)
            : PublishBatchConnectingAsync(messages, results, maxInFlight, ct);

    private async ValueTask<OutboxPublishResult> PublishConnectingAsync(OutboxStoredMessage message, bool alone, CancellationToken ct)
    {
        var connected = await ConnectAsync(ct);
        // Published means the publisher is set, and it is never unset.
        if (connected.Status != OutboxPublishStatus.Published || _publisher is not { } publisher) return connected;
        return alone ? await publisher.PublishAloneAsync(message, ct) : await publisher.PublishAsync(message, ct);
    }

    private async ValueTask PublishBatchConnectingAsync(IReadOnlyList<OutboxStoredMessage> messages, Memory<OutboxPublishResult> results,
        int maxInFlight, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentOutOfRangeException.ThrowIfLessThan(results.Length, messages.Count);
        var connected = await ConnectAsync(ct);
        if (connected.Status == OutboxPublishStatus.Published && _publisher is { } publisher)
            await publisher.PublishBatchAsync(messages, results, maxInFlight, ct);
        else results.Span[..messages.Count].Fill(connected);
    }

    /// <summary>
    /// Waits for the connection: <see cref="OutboxPublishResult.Published"/> once the publisher exists, otherwise the outage to
    /// report. Joins a running attempt unless it has outlived a caller's deadline, or starts one unless the last one failed
    /// less than a second ago.
    /// </summary>
    private async ValueTask<OutboxPublishResult> ConnectAsync(CancellationToken ct)
    {
        Task<OutboxPublishResult> attempt;
        lock (_gate)
        {
            if (_publisher is not null) return OutboxPublishResult.Published;
            if (_disposed) return Disposed;
            if (_attempt is not null && _attempt == _overdue) return Overdue;
            if (_attempt is null)
            {
                if (Environment.TickCount64 < _failedUntil) return _failure;
                // The attempt lives as long as the publisher, so it must not keep the first caller's execution context (its
                // async locals, Activity.Current and logging scopes), nor pass it on to the connection's own work.
                using (ExecutionContext.SuppressFlow()) _attempt = AttemptAsync();
            }
            attempt = _attempt;
        }
        try { return await attempt.WaitAsync(ct); }
        // The attempt goes on without this caller, and a publish after it ends uses its result.
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            bool log;
            lock (_gate)
            {
                if (_attempt == attempt) _overdue = attempt;
                log = _logged != OverdueText;
                _logged = OverdueText;
            }
            if (log) Log(OverdueText, null);
            return Overdue;
        }
    }

    /// <summary>One attempt, shared by every caller that waits for it. Never throws, and never with a failing logger either.</summary>
    private async Task<OutboxPublishResult> AttemptAsync()
    {
        // Started under the lock: connect runs after it is released, and _attempt is set before the attempt can clear it.
        await Task.Yield();
        var token = _disposing.Token;
        IConnection? connection = null;
        try
        {
            connection = await _connect(_services, token)
                ?? throw new InvalidOperationException("The connect function returned no connection.");
            // A connection that arrived after disposal began opens no channel.
            token.ThrowIfCancellationRequested();
            var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection, _options, _logger, token);
            lock (_gate)
            {
                _attempt = null;
                if (!_disposed)
                {
                    _connection = connection;
                    _publisher = publisher;
                    return OutboxPublishResult.Published;
                }
            }
            await publisher.DisposeAsync();
            throw new OperationCanceledException(token);
        }
        catch (Exception ex)
        {
            if (connection is not null)
            {
                // No publisher holds it, so it is this attempt's to dispose.
                try { await connection.DisposeAsync(); }
                catch (Exception) { /* The attempt's own error is the one to report. */ }
            }
            var reason = "RabbitMQ is not connected: " + OutboxErrorText.Describe(ex);
            var failure = OutboxPublishResult.Outage(reason);
            // A refused connection and a refused login can give the same text; the innermost exception tells them apart.
            var logKey = reason + " (" + ex.GetBaseException().GetType().FullName + ")";
            lock (_gate)
            {
                _attempt = null;
                if (_disposed) return Disposed;
                _failure = failure;
                _failedUntil = Environment.TickCount64 + FailureHoldMs;
                if (logKey == _logged) return failure;
                _logged = logKey;
            }
            Log(reason, ex);
            return failure;
        }
    }

    private void Log(string reason, Exception? ex)
    {
        try
        {
            if (_logger.IsEnabled(LogLevel.Warning)) LogNotConnected(_logger, reason, ex);
        }
        catch (Exception)
        {
            // The result is the outage either way; a logger that throws must not turn it into an exception for every waiter.
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate) return new ValueTask(_disposeTask ??= DisposeCoreAsync());
    }

    /// <summary>Cancels and waits for a running attempt, then disposes the publisher and after it the connection.</summary>
    private async Task DisposeCoreAsync()
    {
        Task? attempt, adopting;
        lock (_gate)
        {
            _disposed = true;
            (attempt, adopting) = (_attempt, _adopting);
        }
        await _disposing.CancelAsync();
        if (attempt is not null) await attempt;
        if (adopting is not null)
        {
            try { await adopting; }
            catch (Exception) { /* The publisher is still this one's to dispose. */ }
        }
        if (_isolating is { } isolating)
        {
            // It owns the publisher and the connection now.
            await isolating.DisposeAsync();
            _disposing.Dispose();
            return;
        }
        // The attempt has ended, so these no longer change. A channel whose close timed out throws from the publisher's
        // disposal; the connection is still disposed.
        try
        {
            if (_publisher is { } publisher) await publisher.DisposeAsync();
        }
        finally
        {
            try
            {
                if (_connection is { } connection) await connection.DisposeAsync();
            }
            finally { _disposing.Dispose(); }
        }
    }
}
