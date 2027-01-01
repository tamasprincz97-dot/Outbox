using CommunityToolkit.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Princz.Outbox;

public static class OutboxWireFormatsServiceCollectionExtensions
{
    /// <summary>
    /// Registers <paramref name="formats"/> and a start-up check. Call it in every host that declares the types: the hosts
    /// that write their rows as well as the dispatcher. The check fails the start when a registered type's serializer is not
    /// <see cref="SystemTextJsonOutboxSerializer"/> (every built-in format needs JSON, and only a type that is sent under its
    /// <see cref="MessageAttribute"/> may be compressed on top of it), is not one of
    /// <see cref="SystemTextJsonOutboxSerializer.CreateMassTransit"/> although its format has
    /// <see cref="MassTransitWireFormat.NativeContent"/>, or has no id registered
    /// with <see cref="MessageTypeHelper.Add"/>, logs a warning when a type's JSON options hold a <c>JsonStringEnumConverter</c>
    /// (its consumers must then read enums as strings), and logs each type's format once at Information level. A host with no <see cref="IOutboxSerializer"/> writes no rows, so the serializer
    /// check and the string-enum warning are skipped there; the type-id check, the publisher check below and the log still run.
    /// It also fails the start when the registered publisher is a built-in RabbitMQ, Kafka or NATS publisher whose options
    /// do not carry these same <paramref name="formats"/> (its <c>WireFormats</c>), since it would send plain messages.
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
internal sealed partial class OutboxWireFormatsCheck(OutboxWireFormats formats, IOutboxSerializer? serializer = null,
    ILogger<OutboxWireFormatsCheck>? logger = null, IOutboxPublisher? publisher = null)
    : IHostedService
{
    private readonly ILogger _logger = logger ?? NullLogger<OutboxWireFormatsCheck>.Instance;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        // Registering the formats and handing them to the publisher are two steps; a host that forgets the second would log
        // the formats here and send plain messages.
        if (publisher is IOutboxWireFormatsPublisher { WireFormats: var used } && !ReferenceEquals(used, formats))
            ThrowHelper.ThrowInvalidOperationException(
                $"Wire formats are registered, but the {publisher.GetType().Name} was built " +
                (used is null ? "without them" : "with another registry") +
                ", so it would not send them. Set its options' WireFormats to the instance passed to AddOutboxWireFormats.");
        foreach (var type in formats.Types)
        {
            // Rows carry the type id, so without one the type is never written or resolved and its format never applies.
            if (!MessageTypeHelper.IsRegistered(type))
                ThrowHelper.ThrowInvalidOperationException(
                    $"{type.FullName} has a wire format but no message type id in this process, so its rows can be neither " +
                    $"written nor matched to the format. Call MessageTypeHelper.Add(id, typeof({type.Name})) before the host starts.");
            var writer = serializer?.For(type);
            if (writer is IOutboxContentDecoder compressed && formats.TakesEncodedRows(type)) writer = compressed.Inner;
            // Exactly this serializer: a zstd wrapper reports its inner format, and a custom one cannot be read.
            if (writer is not null and not SystemTextJsonOutboxSerializer)
                ThrowHelper.ThrowInvalidOperationException(
                    $"{type} has a wire format, which needs its rows stored as JSON{(formats.TakesEncodedRows(type) ? "" : " with no encoding")}, but its serializer is " +
                    $"{writer.GetType().Name} ({writer.Format}). Register it with services.AddOutboxSerializers(defaultSerializer, " +
                    $"s => s.For<{type.Name}>(new SystemTextJsonOutboxSerializer(options))).");
            if (writer is SystemTextJsonOutboxSerializer { IsMassTransit: false } && formats.NeedsMassTransitSerializer(type))
                ThrowHelper.ThrowInvalidOperationException(
                    $"{type} has a wire format with NativeContent, but its serializer does not write MassTransit's native JSON. Register " +
                    $"it with services.AddOutboxSerializers(defaultSerializer, s => s.For<{type.Name}>(SystemTextJsonOutboxSerializer.CreateMassTransit())), " +
                    "or remove NativeContent.");
            // The stored JSON goes to the consumer as it is, so it reads the enums as strings only if its own settings do.
            if (writer is SystemTextJsonOutboxSerializer json && HasStringEnumConverter(json.Options) && _logger.IsEnabled(LogLevel.Warning))
                LogStringEnums(_logger, type);
            if (_logger.IsEnabled(LogLevel.Information))
            {
                var description = formats.Describe(type);
                LogWireFormat(_logger, description);
            }
        }
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private static bool HasStringEnumConverter(JsonSerializerOptions options)
    {
        foreach (var converter in options.Converters)
        {
            for (var t = converter.GetType(); t is not null; t = t.BaseType)
            {
                if (t == typeof(JsonStringEnumConverter) || (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(JsonStringEnumConverter<>)))
                    return true;
            }
        }
        return false;
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Warning, SkipEnabledCheck = true, Message =
        "Outbox wire format: {Type} is stored with a JsonStringEnumConverter, so its enums are sent as strings. Its MassTransit " +
        "or Wolverine consumers must read enums as strings too, or they fail to deserialize the message.")]
    private static partial void LogStringEnums(ILogger logger, Type type);

    [LoggerMessage(EventId = 0, Level = LogLevel.Information, Message = "Outbox wire format: {WireFormat}", SkipEnabledCheck = true)]
    private static partial void LogWireFormat(ILogger logger, string wireFormat);
}

/// <summary>A built-in publisher that can send wire formats: which registry it was built with, for the start-up check.</summary>
internal interface IOutboxWireFormatsPublisher
{
    OutboxWireFormats? WireFormats { get; }
}
