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

    internal IReadOnlyList<RabbitMqReceiver> All => _receivers;

    /// <summary>Before any other service of the host starts, so that no dispatcher runs on a storage that is refused.</summary>
    public Task StartingAsync(CancellationToken cancellationToken) => storage.CheckAsync(cancellationToken);

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await storage.CheckAsync(cancellationToken);
        await endpoints.CheckHandlersAsync();
        _receivers = [.. endpoints.All.Select(Create)];
        if (!storage.Verified.IsCompletedSuccessfully)
        {
            _late = StartLateAsync();
            return;
        }
        try
        {
            await StartReceiversAsync(cancellationToken);
        }
        catch
        {
            // The host does not stop a service whose start failed, and the others must not go on.
            await StopAsync(CancellationToken.None);
            throw;
        }
    }

    // The host runs already.
    private async Task StartLateAsync()
    {
        try
        {
            await storage.Verified.WaitAsync(_stopping.Token);
            await StartReceiversAsync(_stopping.Token);
        }
        catch (Exception) when (_stopping.IsCancellationRequested) { }
        catch (Exception e)
        {
            LogRefused(_logger, e);
            await Task.WhenAll(_receivers.Select(receiver => receiver.StopAsync(CancellationToken.None)));
        }
    }

    private async Task StartReceiversAsync(CancellationToken ct)
    {
        await Task.WhenAll(_receivers.Select(receiver => receiver.StartAsync(ct, waitForBroker: false)));
        foreach (var endpoint in endpoints.All) LogEndpoint(_logger, endpoint.Handler, endpoint.Queue, endpoint.ConsumerId, string.Join(", ", endpoint.Routes.Keys));
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _stopping.CancelAsync();
        await _late;
        await Task.WhenAll(_receivers.Select(receiver => receiver.StopAsync(cancellationToken)));
    }

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async ValueTask DisposeAsync() => await StopAsync(CancellationToken.None);

    private RabbitMqReceiver Create(HandlerEndpoint endpoint) => new(connection(endpoint.Queue), new()
    {
        Queue = new(endpoint.Queue) { DeliveryLimit = options.DeliveryLimit, RetryMinimum = options.RetryMinimum, RetryMaximum = options.RetryMaximum },
        Workers = endpoint.Concurrency,
        GroupSize = endpoint.GroupSize,
        ReconnectMinimum = options.ReconnectMinimum,
        UnknownNameWait = options.UnknownNameWait,
    }, endpoint.Routes, endpoint.CreateProcessor, time, _logger);

    [LoggerMessage(10, LogLevel.Information, "{Handler} receives from queue {Queue} as consumer {ConsumerId}: {MessageNames}.")]
    private static partial void LogEndpoint(ILogger logger, Type handler, string queue, int consumerId, string messageNames);

    [LoggerMessage(11, LogLevel.Error, "This host does not receive until it is started again: its handlers cannot run here.")]
    private static partial void LogRefused(ILogger logger, Exception exception);
}
