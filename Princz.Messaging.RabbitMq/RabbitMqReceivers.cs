using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;

namespace Princz.Messaging.RabbitMq;

/// <summary>Runs one <see cref="RabbitMqReceiver"/> for each handler of the host.</summary>
internal sealed partial class RabbitMqReceivers(HandlerEndpoints endpoints, Func<string, ConnectionFactory> connection, RabbitMqMessagingOptions options, TimeProvider time,
    ILoggerFactory loggers) : IHostedService, IAsyncDisposable
{
    private readonly ILogger _logger = loggers.CreateLogger<RabbitMqReceiver>();
    private RabbitMqReceiver[] _receivers = [];

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await endpoints.CheckHandlersAsync();
        _receivers = [.. endpoints.All.Select(Create)];
        try
        {
            await Task.WhenAll(_receivers.Select(receiver => receiver.StartAsync(cancellationToken, waitForBroker: false)));
        }
        catch
        {
            // The host does not stop a service whose start failed, and the others must not go on.
            await StopAsync(CancellationToken.None);
            throw;
        }
        foreach (var endpoint in endpoints.All) LogEndpoint(_logger, endpoint.Handler, endpoint.Queue, endpoint.ConsumerId, string.Join(", ", endpoint.Routes.Keys));
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.WhenAll(_receivers.Select(receiver => receiver.StopAsync(cancellationToken)));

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
}
