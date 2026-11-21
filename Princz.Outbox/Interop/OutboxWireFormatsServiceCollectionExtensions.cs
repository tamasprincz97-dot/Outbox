using CommunityToolkit.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Princz.Outbox;

public static class OutboxWireFormatsServiceCollectionExtensions
{
    /// <summary>
    /// Registers <paramref name="formats"/> and a start-up check. Call it in every host that declares the types: the hosts
    /// that write their rows as well as the dispatcher. The check fails the start when a registered type's serializer is not
    /// <see cref="SystemTextJsonOutboxSerializer"/> (every built-in format needs JSON with no encoding), and logs each type's
    /// format once at Information level. A host with no <see cref="IOutboxSerializer"/> writes no rows, so it is only logged.
    /// </summary>
    public static IServiceCollection AddOutboxWireFormats(this IServiceCollection services, OutboxWireFormats formats)
    {
        ArgumentNullException.ThrowIfNull(formats);
        if (services.Any(static d => d.ServiceType == typeof(OutboxWireFormats)))
            ThrowHelper.ThrowInvalidOperationException("Wire formats are already registered; one outbox has one registry.");
        services.AddSingleton(formats);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, OutboxWireFormatsCheck>());
        return services;
    }
}

/// <summary>The start-up check of <see cref="OutboxWireFormatsServiceCollectionExtensions.AddOutboxWireFormats"/>.</summary>
internal sealed partial class OutboxWireFormatsCheck(OutboxWireFormats formats, IOutboxSerializer? serializer = null, ILogger<OutboxWireFormatsCheck>? logger = null)
    : IHostedService
{
    private readonly ILogger _logger = logger ?? NullLogger<OutboxWireFormatsCheck>.Instance;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (var type in formats.Types)
        {
            // Exactly this serializer: a zstd wrapper reports its inner format, and a custom one cannot be read.
            if (serializer?.For(type) is { } writer and not SystemTextJsonOutboxSerializer)
                ThrowHelper.ThrowInvalidOperationException(
                    $"{type} has a wire format, which needs its rows stored as JSON with no encoding, but its serializer is " +
                    $"{writer.GetType().Name} ({writer.Format}). Register it with services.AddOutboxSerializers(defaultSerializer, " +
                    $"s => s.For<{type.Name}>(new SystemTextJsonOutboxSerializer(options))).");
            if (_logger.IsEnabled(LogLevel.Information))
            {
                var description = formats.Describe(type);
                LogWireFormat(_logger, description);
            }
        }
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(EventId = 0, Level = LogLevel.Information, Message = "Outbox wire format: {WireFormat}", SkipEnabledCheck = true)]
    private static partial void LogWireFormat(ILogger logger, string wireFormat);
}
