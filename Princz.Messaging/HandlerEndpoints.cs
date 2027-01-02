using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using CommunityToolkit.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Princz.Outbox;
using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Messaging;

/// <summary>One handler class with everything that a receiver needs. A prefetch of 0 leaves it to the receiver.</summary>
internal sealed record HandlerEndpoint(Type Handler, string Queue, int ConsumerId, int GroupSize, int Concurrency, ushort Prefetch,
    IReadOnlyDictionary<string, HandlerRoute> Routes, TimeSpan? Timeout, Func<GroupLimits, GroupProcessor> CreateProcessor)
{
    /// <summary>Whether the class has <see cref="IHandleByKey{T,TKey}"/>, which is then for each of its messages.</summary>
    internal bool HasKey => MessagingBuilder.KeysOf(Handler).Length > 0;
}

/// <summary>Builds the endpoints when the host starts, by reflection, so that a delivery needs none. Owns the handlers that are one instance.</summary>
internal sealed class HandlerEndpoints(MessagingBuilder messaging, IServiceProvider services) : IAsyncDisposable, IDisposable
{
    private const string DeadLetters = ".dead-letters";

    // The limit of AMQP 0.9.1 for a name, less that of the dead-letter queue.
    private const int MaxQueueBytes = 255 - 13;

    private readonly Dictionary<Type, object> _instances = [];
    private readonly TransactionEnlistment[] _enlistments = [.. services.GetServices<TransactionEnlistment>()];
    private (Type Type, IHandlerFilter? Instance)[] _filters = [];
    private HandlerEndpoint[]? _all;

    internal IReadOnlyList<HandlerEndpoint> All => _all ??= Create();

    /// <summary>Makes each handler and each filter once: a service that is missing must fail the start, and not each message.</summary>
    internal async Task CheckHandlersAsync()
    {
        if (All.Any(static endpoint => MessagingBuilder.IsInTransaction(endpoint.Handler)))
        {
            await using var scope = services.CreateAsyncScope();
            await using var other = services.CreateAsyncScope();
            foreach (var enlistment in _enlistments) enlistment.Check(scope.ServiceProvider, other.ServiceProvider, services.GetRequiredService<MessagingDataSource>().Source);
        }
        foreach (var type in All.Select(static endpoint => endpoint.Handler).Concat(messaging.Filters))
        {
            // Those that are one instance exist already. By the exact type: a handler can derive from another one.
            if (_instances.ContainsKey(type) || DescriptorOf(type).Lifetime == ServiceLifetime.Singleton) continue;
            await using var scope = services.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService(type);
        }
    }

    private ServiceDescriptor DescriptorOf(Type handler) => messaging.Services.Last(service => MessagingBuilder.IsHandler(service, handler));

    internal static HandlerAttribute SettingsOf(Type handler) => handler.GetCustomAttribute<HandlerAttribute>(inherit: false) ?? new();

    internal static int GroupSizeOf(Type handler, HandlerAttribute settings) => MessagingBuilder.IsInTransaction(handler) ? 1 : settings.GroupSize;

    private HandlerEndpoint[] Create()
    {
        _filters = [.. messaging.Filters.Select(type => (type, (IHandlerFilter?)InstanceOf(type)))];
        var endpoints = messaging.Handlers.Select(Create).ToArray();
        foreach (var queue in endpoints.GroupBy(endpoint => endpoint.Queue, StringComparer.Ordinal))
            if (queue.Count() > 1)
                ThrowHelper.ThrowInvalidOperationException($"{string.Join(" and ", queue.Select(endpoint => endpoint.Handler))} have the same queue '{queue.Key}', so each would get messages of the other. Give one of them [Handler(Queue = \"…\")].");
        var queues = endpoints.ToDictionary(endpoint => endpoint.Queue, StringComparer.Ordinal);
        foreach (var endpoint in endpoints)
            if (queues.TryGetValue(endpoint.Queue + DeadLetters, out var other))
                ThrowHelper.ThrowInvalidOperationException($"{other.Handler} has the queue '{other.Queue}', which is where the dead letters of {endpoint.Handler} go. Give one of them another [Handler(Queue = \"…\")].");
        return endpoints;
    }

    private static string Checked(Type handler, string queue)
    {
        if (Encoding.UTF8.GetByteCount(queue) > MaxQueueBytes) ThrowHelper.ThrowInvalidOperationException($"The queue name '{queue}' has more than {MaxQueueBytes} bytes. Give {handler} a shorter [Handler(Queue = \"…\")].");
        if (queue.StartsWith("amq.", StringComparison.Ordinal)) ThrowHelper.ThrowInvalidOperationException($"The queue name '{queue}' begins with 'amq.', which the broker keeps for itself. Give {handler} another [Handler(Queue = \"…\")].");
        return queue;
    }

    private HandlerEndpoint Create(Type handler)
    {
        var settings = SettingsOf(handler);
        var instance = InstanceOf(handler);
        var queue = Checked(handler, settings.Queue ?? QueueOf(handler));
        var routes = MessagingBuilder.MessagesOf(handler).ToDictionary(MessagingNames.Of, message => Route(handler, message, instance, settings, queue), StringComparer.Ordinal);
        var consumerId = settings.OwnConsumerId ?? InboxConsumerId.Of(handler);
        var source = services.GetRequiredService<MessagingDataSource>().Source;
        var writer = services.GetRequiredService<NpgsqlOutboxWriter>();
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(handler);
        var scopes = instance is null || Array.Exists(_filters, static filter => filter.Instance is null) ? services.GetRequiredService<IServiceScopeFactory>() : null;
        var enlistments = _enlistments.Length > 0 && MessagingBuilder.IsInTransaction(handler) ? new TransactionEnlistments(_enlistments, services.GetRequiredService<IServiceScopeFactory>()) : null;
        var keyWaits = MessagingBuilder.KeysOf(handler).Length > 0 ? new KeyWaitLog() : null;
        var time = services.GetRequiredService<TimeProvider>();
        return new(handler, queue, consumerId, GroupSizeOf(handler, settings), settings.Concurrency, (ushort)settings.Prefetch, routes, settings.OwnTimeout,
            limits => new GroupProcessor(source, writer, consumerId, limits, time, logger, scopes, enlistments, keyWaits));
    }

    private string QueueOf(Type handler)
    {
        if (handler.IsGenericType) ThrowHelper.ThrowInvalidOperationException($"{handler} is generic, so its class name is no name for a queue. Add [Handler(Queue = \"…\")].");
        var service = messaging.Service ?? services.GetService<IHostEnvironment>()?.ApplicationName;
        if (string.IsNullOrWhiteSpace(service)) ThrowHelper.ThrowInvalidOperationException("The service has no name for its queues. Call ForService(\"shipping\").");
        return $"{MessagingNames.Kebab(service)}.{MessagingNames.Kebab(handler.Name)}";
    }

    private HandlerRoute Route(Type handler, Type message, object? instance, HandlerAttribute settings, string queue)
    {
        var serializer = services.GetRequiredService<IOutboxSerializer>().For(message);
        var decoder = serializer as IOutboxContentDecoder;
        if ((decoder?.Inner ?? serializer) is not SystemTextJsonOutboxSerializer json)
            return ThrowHelper.ThrowInvalidOperationException<HandlerRoute>($"{message} needs a SystemTextJsonOutboxSerializer, alone or inside a ZstdDictionaryOutboxSerializer: a named message is JSON on the wire.");
        JsonTypeInfo info = json.Options.GetTypeInfo(message);
        var route = (HandlerRoute)(MessagingBuilder.IsInTransaction(handler)
            ? instance is null
                ? Activator.CreateInstance(typeof(ScopedTransactionRoute<>).MakeGenericType(message), handler, info, settings.IsolationLevel)
                : Activator.CreateInstance(typeof(TransactionRoute<>).MakeGenericType(message), instance, info, settings.IsolationLevel)
            : instance is null
                ? Activator.CreateInstance(typeof(ScopedHandlerRoute<>).MakeGenericType(message), handler, info)
                : Activator.CreateInstance(typeof(HandlerRoute<>).MakeGenericType(message), instance, info))!;
        route.Decoder = decoder;
        if (MessagingBuilder.KeysOf(handler).FirstOrDefault(type => type.GenericTypeArguments[0] == message) is { } keyed) route.KeyOf = KeyOf(handler, keyed);
        if (_filters.Length > 0) route.Filters = new(queue, _filters);
        if (messaging.SendsFaults && !MessagingNames.IsFault(message)) route.Fault = new(MessageTypeHelper.GetIdFromType(typeof(Faulted<>).MakeGenericType(message)), queue);
        return route;
    }

    private Func<object, int?> KeyOf(Type handler, Type keyed) =>
        (Func<object, int?>)typeof(HandlerEndpoints).GetMethod(nameof(HashOf), BindingFlags.NonPublic | BindingFlags.Static)!
            .MakeGenericMethod([handler, .. keyed.GenericTypeArguments]).Invoke(null, [KeyHash.Seed(services.GetRequiredService<NpgsqlOutboxWriter>().Schema)])!;

    // One for each type, so that no key is boxed.
    private static Func<object, int?> HashOf<THandler, T, TKey>(uint seed) where THandler : IHandleByKey<T, TKey> => (Delegate)(Func<T, TKey>)THandler.KeyOf switch
    {
        Func<T, Guid> keyOf => message => KeyHash.Of(seed, keyOf((T)message)),
        Func<T, Guid?> keyOf => message => keyOf((T)message) is { } key ? KeyHash.Of(seed, key) : null,
        Func<T, int> keyOf => message => KeyHash.Of(seed, keyOf((T)message)),
        Func<T, int?> keyOf => message => keyOf((T)message) is { } key ? KeyHash.Of(seed, key) : null,
        Func<T, long> keyOf => message => KeyHash.Of(seed, keyOf((T)message)),
        Func<T, long?> keyOf => message => keyOf((T)message) is { } key ? KeyHash.Of(seed, key) : null,
        Func<T, string?> keyOf => message => keyOf((T)message) is { } key ? KeyHash.Of(seed, key) : null,
        _ => throw new UnreachableException($"{typeof(TKey)} was refused at the registration."),
    };

    // Null for a handler or a filter that needs a scope.
    private object? InstanceOf(Type handler)
    {
        // A class can be both.
        if (_instances.TryGetValue(handler, out var known)) return known;
        var descriptor = DescriptorOf(handler);
        if (descriptor is not MessagingBuilder.HandlerDescriptor) return descriptor.Lifetime == ServiceLifetime.Singleton ? services.GetRequiredService(handler) : null;
        if (!NeedsNoScope(handler)) return null;
        var instance = ActivatorUtilities.CreateInstance(services, handler);
        _instances.Add(handler, instance);
        return instance;
    }

    // Only when everything it asks for is surely a singleton. A transient service can hold a scoped one, and IServiceProvider stands
    // for whatever is asked of it.
    private bool NeedsNoScope(Type handler) => handler.GetConstructors() is [var constructor]
        && constructor.GetParameters().All(parameter => !parameter.IsDefined(typeof(FromKeyedServicesAttribute)) && IsSingleton(parameter.ParameterType));

    private bool IsSingleton(Type type)
    {
        if (type == typeof(IServiceScopeFactory)) return true;
        var definition = type.IsConstructedGenericType ? type.GetGenericTypeDefinition() : null;
        var registered = messaging.Services.LastOrDefault(service => !service.IsKeyedService && service.ServiceType == type)
            ?? messaging.Services.LastOrDefault(service => !service.IsKeyedService && service.ServiceType == definition);
        return registered?.Lifetime == ServiceLifetime.Singleton;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var instance in _instances.Values)
        {
            if (instance is IAsyncDisposable asynchronous) await asynchronous.DisposeAsync();
            else (instance as IDisposable)?.Dispose();
        }
        _instances.Clear();
    }

    // A container that is disposed synchronously. It refuses services that can only be disposed asynchronously, and so does this.
    public void Dispose()
    {
        foreach (var instance in _instances.Values)
        {
            if (instance is IDisposable synchronous) synchronous.Dispose();
            else if (instance is IAsyncDisposable) ThrowHelper.ThrowInvalidOperationException($"{instance.GetType()} can only be disposed asynchronously. Dispose the host with DisposeAsync.");
        }
        _instances.Clear();
    }
}
