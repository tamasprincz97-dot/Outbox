using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;

namespace Princz.Messaging.RabbitMq;

/// <summary>Runs one <see cref="RabbitMqReceiver"/> for each handler of the host.</summary>
internal sealed partial class RabbitMqReceivers(MessagingStorage storage, HandlerEndpoints endpoints, Func<string, ConnectionFactory> connection, RabbitMqMessagingOptions options, TimeProvider time,
    ILoggerFactory loggers) : IHostedLifecycleService, IAsyncDisposable
{
    private readonly ILogger _logger = loggers.CreateLogger<RabbitMqReceiver>();
    private readonly CancellationTokenSource _stopping = new();
    private RabbitMqReceiver[] _receivers = [];
    private Task _late = Task.CompletedTask;
    private volatile bool _began;
    private volatile Exception? _failed;

    internal IReadOnlyList<RabbitMqReceiver> All => _receivers;

    /// <summary>Before any other service of the host starts, so that no dispatcher runs on a storage that is refused.</summary>
    public Task StartingAsync(CancellationToken cancellationToken) => storage.CheckAsync(cancellationToken);

    /// <summary>Prepares every queue and only then receives from any, so a queue that is refused is found before a handler runs. While the
    /// database or the broker is away, both go on in the background.</summary>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await storage.CheckAsync(cancellationToken);
        await endpoints.CheckHandlersAsync();
        _receivers = [.. endpoints.All.Select(Create)];
        try
        {
            if (storage.Verified.IsCompletedSuccessfully && await TryPrepareAsync(cancellationToken))
            {
                await ActivateAsync(cancellationToken);
                return;
            }
        }
        catch (Exception e)
        {
            // The host does not stop a service whose start failed, and the others must not go on.
            await FailAsync(e);
            throw;
        }
        _late = StartLateAsync();
    }

    // The host runs already.
    private async Task StartLateAsync()
    {
        try
        {
            await storage.Verified.WaitAsync(_stopping.Token);
            await EachAsync(static (receiver, ct) => receiver.PrepareUntilReadyAsync(ct), _stopping.Token);
            await ActivateAsync(_stopping.Token);
        }
        catch (Exception) when (_stopping.IsCancellationRequested) { }
        catch (Exception e)
        {
            LogRefused(_logger, e);
            await FailAsync(e);
        }
    }

    // False when the broker is away for one of them.
    private async Task<bool> TryPrepareAsync(CancellationToken ct)
    {
        var away = 0;
        await EachAsync(async (receiver, ct) =>
        {
            if (await receiver.PrepareAsync(ct) is not null) Interlocked.Increment(ref away);
        }, ct);
        return away == 0;
    }

    private async Task ActivateAsync(CancellationToken ct)
    {
        await EachAsync(static (receiver, ct) => receiver.ActivateAsync(ct), ct);
        _began = true;
        foreach (var (endpoint, receiver) in endpoints.All.Zip(_receivers)) LogEndpoint(_logger, endpoint.Handler, endpoint.Queue, endpoint.ConsumerId, receiver.Prefetch, string.Join(", ", endpoint.Routes.Keys));
    }

    // The first failure cancels the others, and is the one that is thrown.
    private async Task EachAsync(Func<RabbitMqReceiver, CancellationToken, Task> step, CancellationToken ct)
    {
        using var all = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Exception? first = null;
        await Task.WhenAll(_receivers.Select(async receiver =>
        {
            try
            {
                await step(receiver, all.Token);
            }
            catch (Exception e)
            {
                if (Interlocked.CompareExchange(ref first, e, null) is null) await all.CancelAsync();
            }
        }));
        if (first is null) return;
        // A client can wrap the cancellation in an exception of its own.
        if (!RabbitMqRefusal.Is(first)) ct.ThrowIfCancellationRequested();
        ExceptionDispatchInfo.Throw(first);
    }

    // The handlers are canceled at once: a start that fails must end also when one of them waits for its token.
    private Task FailAsync(Exception error)
    {
        _failed = error;
        return StopReceiversAsync(new CancellationToken(canceled: true));
    }

    private Task StopReceiversAsync(CancellationToken ct) => Task.WhenAll(_receivers.Select(receiver => receiver.StopAsync(ct)));

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _stopping.CancelAsync();
        await _late;
        await StopReceiversAsync(cancellationToken);
    }

    /// <summary>From memory, without a question to the broker or the database.</summary>
    internal HealthCheckResult Health()
    {
        var refused = Queues(RabbitMqReceiverState.Refused);
        if (refused.Length > 0) return HealthCheckResult.Unhealthy($"Refused by the broker, and not tried again until the host is started again: {refused}.", _failed);
        if (_failed is { } error) return HealthCheckResult.Unhealthy("The receivers failed to start, and do not try again until the host is started again.", error);
        if (_stopping.IsCancellationRequested) return HealthCheckResult.Unhealthy("The receivers have stopped.");
        if (!_began) return HealthCheckResult.Unhealthy("The receivers have not begun. They wait for the database or the broker.");
        var stuck = Queues(RabbitMqReceiverState.Stuck);
        if (stuck.Length > 0) return HealthCheckResult.Unhealthy($"Too many handlers ignore that they were canceled: {stuck}. If they do not end, start the host again.");
        var away = Queues(RabbitMqReceiverState.Reconnecting);
        return away.Length > 0 ? HealthCheckResult.Degraded($"The connection is lost and is tried again: {away}.") : HealthCheckResult.Healthy();
    }

    private string Queues(RabbitMqReceiverState state) => string.Join(", ", _receivers.Where(receiver => receiver.State == state).Select(receiver => receiver.Queue));

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async ValueTask DisposeAsync() => await StopAsync(CancellationToken.None);

    private RabbitMqReceiver Create(HandlerEndpoint endpoint)
    {
        var timeout = endpoint.Timeout ?? options.HandlerTimeout;
        // A handler that hangs would never free its key, and the messages of that key would fill the prefetch.
        if (endpoint.HasKey && timeout == Timeout.InfiniteTimeSpan)
            throw new InvalidOperationException($"{endpoint.Handler} has IHandleByKey<T, TKey> and no time limit. Give it [Handler(TimeoutSeconds = …)], or the host a {nameof(RabbitMqMessagingOptions.HandlerTimeout)}.");
        return new(connection(endpoint.Queue), new()
        {
            Queue = new(endpoint.Queue) { DeliveryLimit = options.DeliveryLimit, RetryMinimum = options.RetryMinimum, RetryMaximum = options.RetryMaximum },
            Workers = endpoint.Concurrency,
            GroupSize = endpoint.GroupSize,
            // Groups of one would leave little room beside the messages that wait for a key.
            Prefetch = endpoint is { Prefetch: 0, HasKey: true } && MessagingBuilder.IsInTransaction(endpoint.Handler) ? (ushort)(endpoint.Concurrency * 16) : endpoint.Prefetch,
            MaxMessageBytes = options.MaxMessageBytes,
            MaxBufferedBytes = options.MaxBufferedBytes,
            ReconnectMinimum = options.ReconnectMinimum,
            UnknownNameWait = options.UnknownNameWait,
        }, endpoint.Routes, () => endpoint.CreateProcessor(new() { HandlerTimeout = timeout }), time, _logger);
    }

    [LoggerMessage(10, LogLevel.Information, "{Handler} receives from queue {Queue} as consumer {ConsumerId} with a prefetch of {Prefetch}: {MessageNames}.")]
    private static partial void LogEndpoint(ILogger logger, Type handler, string queue, int consumerId, ushort prefetch, string messageNames);

    [LoggerMessage(11, LogLevel.Error, "This host does not receive until it is started again: the database or the broker refuses it.")]
    private static partial void LogRefused(ILogger logger, Exception exception);
}
