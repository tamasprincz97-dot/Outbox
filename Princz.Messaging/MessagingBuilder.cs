using System.Reflection;
using CommunityToolkit.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Princz.Outbox;
using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Messaging;

/// <summary>What <see cref="MessagingServiceCollectionExtensions.AddMessaging"/> registers. The order of the calls does not matter.</summary>
public sealed class MessagingBuilder
{
    private readonly List<Type> _handlers = [];
    private readonly HashSet<Type> _messages = [];
    private readonly Dictionary<int, Type> _consumers = [];
    private Action? _storage, _transport;

    internal MessagingBuilder(IServiceCollection services) => Services = services;

    /// <summary>The services of the host.</summary>
    public IServiceCollection Services { get; }

    internal IReadOnlyList<Type> Handlers => _handlers;

    /// <summary>What this host handles or sends, each with a <see cref="MessageAttribute"/>.</summary>
    internal IReadOnlyCollection<Type> Messages => _messages;

    internal OutboxWireFormats Formats { get; private set; } = null!;

    internal string? Service { get; private set; }

    /// <summary>
    /// Names the service. Its queues begin with this name in kebab case. Without this call it is the application name of the host, which
    /// is by default the name of the entry assembly: another name later means new queues, and what waits in the old ones stays there.
    /// </summary>
    /// <param name="name">The same in every instance.</param>
    public MessagingBuilder ForService(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        Service = name;
        return this;
    }

    /// <summary>
    /// Keeps the outbox and the inbox in PostgreSQL, over a data source of its own that is also registered as the
    /// <see cref="NpgsqlDataSource"/> of the host, unless there is one, and disposed with it.
    /// </summary>
    /// <param name="connectionString">Gets <c>Include Failed Batched Command=true</c>, which names the statement that failed.</param>
    public MessagingBuilder UseNpgsql(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        var settings = new NpgsqlConnectionStringBuilder(connectionString) { IncludeFailedBatchedCommand = true };
        return UseStorage(() =>
        {
            var source = NpgsqlDataSource.Create(settings);
            // By a factory, because a container does not dispose an instance that it was given.
            Services.AddSingleton(_ => new OwnedDataSource(source));
            Services.TryAddSingleton(sp => sp.GetRequiredService<OwnedDataSource>().Source);
            AddStorage(source);
        });
    }

    /// <summary>
    /// Keeps the outbox and the inbox in PostgreSQL. <c>AddOutboxSchema</c>, <c>AddOutboxStorageLayout</c> and
    /// <c>Configure&lt;OutboxOptions&gt;</c> apply, before or after this call.
    /// </summary>
    /// <param name="dataSource">Built with <c>Include Failed Batched Command=true</c>. The caller owns it.</param>
    /// <exception cref="ArgumentException">The data source lacks that setting.</exception>
    public MessagingBuilder UseNpgsql(NpgsqlDataSource dataSource)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        GroupProcessor.EnsureNamesFailedCommands(dataSource, nameof(dataSource));
        return UseStorage(() => AddStorage(dataSource));
    }

    private MessagingBuilder UseStorage(Action register)
    {
        if (_storage is not null) ThrowHelper.ThrowInvalidOperationException("The storage is set already. Call UseNpgsql once.");
        _storage = register;
        return this;
    }

    private void AddStorage(NpgsqlDataSource source)
    {
        Services.AddNpgsqlOutboxServices(source);
        Services.AddOutboxProcessorBackgroundService();
        Services.AddOutboxCleanupService();
        Services.AddSingleton(new MessagingDataSource(source));
        // What the handlers really use. The outbox services keep the store that was registered first.
        OutboxRegistration.Add(Services, new(nameof(MessagingServiceCollectionExtensions.AddMessaging), typeof(MessagingDataSource),
            static sp => (sp.GetRequiredService<MessagingDataSource>().Source.CreateConnection(), sp.GetRequiredService<NpgsqlOutboxWriter>().Sql)));
        Services.AddSingleton<MessagingStorage>();
    }

    /// <summary>For a transport package: how it registers its publisher and its receivers. Called when everything else is known.</summary>
    internal MessagingBuilder UseTransport(Action register)
    {
        if (_transport is not null) ThrowHelper.ThrowInvalidOperationException("The transport is set already. Call UseRabbitMq once.");
        _transport = register;
        return this;
    }

    /// <summary>
    /// Adds every <see cref="IHandle{T}"/> class of <paramref name="assembly"/>, also those that are not public, and every type there with a
    /// <see cref="MessageAttribute"/>. Messages of another assembly that this host only sends need <see cref="AddMessages"/>.
    /// </summary>
    public MessagingBuilder AddHandlers(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        foreach (var type in assembly.GetTypes())
            if (type is { IsClass: true, IsAbstract: false, ContainsGenericParameters: false } && MessagesOf(type).Any()) AddHandler(type);
        return AddMessages(assembly);
    }

    /// <summary>Adds one handler class and the messages that it handles.</summary>
    /// <typeparam name="THandler">A class with <see cref="IHandle{T}"/>, once or several times. It gets one queue for all of them.</typeparam>
    public MessagingBuilder AddHandler<THandler>() where THandler : class => AddHandler(typeof(THandler));

    /// <summary>Adds every type of <paramref name="assembly"/> with a <see cref="MessageAttribute"/>, so that this host can send it.</summary>
    public MessagingBuilder AddMessages(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        foreach (var type in assembly.GetTypes())
            if (type.IsDefined(typeof(MessageAttribute), inherit: false)) _messages.Add(type);
        return this;
    }

    /// <summary>Adds one message, so that this host can send it.</summary>
    /// <typeparam name="T">A type with a <see cref="MessageAttribute"/>.</typeparam>
    public MessagingBuilder AddMessage<T>()
    {
        _messages.Add(typeof(T));
        return this;
    }

    private MessagingBuilder AddHandler(Type handler)
    {
        if (_handlers.Contains(handler)) return this;
        Type[] messages = [.. MessagesOf(handler)];
        if (messages.Length == 0) ThrowHelper.ThrowInvalidOperationException($"{handler} is no handler: it needs IHandle<T>.");
        var settings = HandlerEndpoints.SettingsOf(handler);
        if (settings.Queue is not null && string.IsNullOrWhiteSpace(settings.Queue)) ThrowHelper.ThrowInvalidOperationException($"{handler}: [Handler(Queue = …)] needs a name.");
        if (settings.GroupSize is < 1 or > 1_000) ThrowHelper.ThrowInvalidOperationException($"{handler}: [Handler(GroupSize = {settings.GroupSize})] must be from 1 to 1000.");
        if (settings.Concurrency is < 1 or > 1_000 || settings.Concurrency * settings.GroupSize > ushort.MaxValue)
            ThrowHelper.ThrowInvalidOperationException($"{handler}: [Handler(Concurrency = {settings.Concurrency})] must be from 1 to 1000, and with GroupSize {settings.GroupSize} at most {ushort.MaxValue} messages.");
        var id = settings.OwnConsumerId ?? InboxConsumerId.Of(handler);
        if (!_consumers.TryAdd(id, handler))
            ThrowHelper.ThrowInvalidOperationException($"{handler} and {_consumers[id]} have the same consumer number {id}, so one would skip what the other processed. Give one of them another [Handler(ConsumerId = …)].");
        _handlers.Add(handler);
        _messages.UnionWith(messages);
        return this;
    }

    internal static IEnumerable<Type> MessagesOf(Type handler) => handler.GetInterfaces()
        .Where(type => type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IHandle<>)).Select(type => type.GenericTypeArguments[0]);

    internal void Register()
    {
        if (_storage is null) ThrowHelper.ThrowInvalidOperationException("The messaging library needs a database. Call UseNpgsql.");
        if (_transport is null) ThrowHelper.ThrowInvalidOperationException("The messaging library needs a broker. Call UseRabbitMq of the package Princz.Messaging.RabbitMq.");
        var known = Services.FirstOrDefault(static service => service.ServiceType == typeof(OutboxWireFormats) && !service.IsKeyedService);
        Formats = known?.ImplementationInstance as OutboxWireFormats ?? new();
        foreach (var message in _messages) Formats.Named(message);
        if (known is null) Services.AddOutboxWireFormats(Formats);
        if (!Services.Any(static service => service.ServiceType == typeof(IOutboxSerializer) && !service.IsKeyedService))
            Services.AddSystemTextJsonSerializer(System.Text.Json.JsonSerializerOptions.Web);
        _storage();
        Services.AddSingleton(this);
        Services.AddSingleton<HandlerEndpoints>();
        // Scoped is right for each of them. HandlerEndpoints makes one instance of those that allow it.
        foreach (var handler in _handlers)
            if (!Services.Any(service => service.ServiceType == handler)) Services.Add(new HandlerDescriptor(handler));
        _transport();
    }

    /// <summary>Tells the registration of this library from one of the application, whose lifetime is a decision.</summary>
    internal sealed class HandlerDescriptor(Type handler) : ServiceDescriptor(handler, handler, ServiceLifetime.Scoped);

    private sealed class OwnedDataSource(NpgsqlDataSource source) : IAsyncDisposable, IDisposable
    {
        internal NpgsqlDataSource Source => source;

        public ValueTask DisposeAsync() => source.DisposeAsync();

        public void Dispose() => source.Dispose();
    }
}

/// <summary>The data source of the recorded batches.</summary>
internal sealed record MessagingDataSource(NpgsqlDataSource Source);
