using System.Data;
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
    // More than the different statements that one connection sees: the group itself has seven, and the handlers add theirs.
    private const string PreparedByDefault = "Max Auto Prepare=50;Auto Prepare Min Usages=2;";

    private static readonly Type[] KeyTypes = [typeof(Guid), typeof(int), typeof(long), typeof(string)];

    private readonly List<Type> _handlers = [];
    private readonly HashSet<Type> _messages = [];
    private readonly List<Type> _filters = [];
    private readonly Dictionary<int, Type> _consumers = [];
    private Action? _storage, _transport;

    internal MessagingBuilder(IServiceCollection services) => Services = services;

    /// <summary>The services of the host.</summary>
    public IServiceCollection Services { get; }

    internal IReadOnlyList<Type> Handlers => _handlers;

    /// <summary>What runs around each of them, the outermost first.</summary>
    internal IReadOnlyList<Type> Filters => _filters;

    /// <summary>What this host handles or sends, each with a <see cref="MessageAttribute"/>.</summary>
    internal IReadOnlyCollection<Type> Messages => _messages;

    internal OutboxWireFormats Formats { get; private set; } = null!;

    internal string? Service { get; private set; }

    internal bool SendsFaults { get; private set; }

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
    /// Sends a <see cref="Faulted{T}"/> for each message on which a handler of this host gives up, so that other services can react, for
    /// example cancel the order. Without this call a message only becomes a dead letter.
    /// </summary>
    /// <remarks>Each one holds the message once more, and is a row of the outbox until it is sent. The broker gets one more exchange for each
    /// message that is handled here. A message that is too large, damaged or without an id, and one with an unknown name, never causes one.
    /// A subscriber needs no call. A dispatcher in a process of its own needs <c>AddMessage&lt;Faulted&lt;T&gt;&gt;()</c>.</remarks>
    public MessagingBuilder PublishFaults()
    {
        SendsFaults = true;
        return this;
    }

    /// <summary>
    /// Keeps the outbox and the inbox in PostgreSQL, over a data source of its own that ends with the host. It is also the
    /// <see cref="NpgsqlDataSource"/> of the host, unless there is one.
    /// </summary>
    /// <param name="connectionString">Gets <c>Include Failed Batched Command=true</c>, which names the statement that failed. Unless it says
    /// otherwise, it also gets <c>Max Auto Prepare=50</c> and <c>Auto Prepare Min Usages=2</c>, so that the server parses each statement once for a
    /// connection and not for every group. The server keeps the plans of each connection: at most <c>Maximum Pool Size</c> × 50. Write
    /// <c>Max Auto Prepare=0</c> for a PgBouncer in transaction mode that is older than 1.21 or has <c>max_prepared_statements=0</c>.</param>
    public MessagingBuilder UseNpgsql(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        var settings = WithDefaults(connectionString);
        // The pool is made with the container, which would not report this before the start.
        if (string.IsNullOrWhiteSpace(settings.Host)) ThrowHelper.ThrowArgumentException(nameof(connectionString), "The connection string has no Host.");
        return UseStorage(() =>
        {
            // By a factory: a container disposes only what it made.
            Services.AddSingleton(_ => new MessagingDataSource(NpgsqlDataSource.Create(settings), isGiven: false));
            Services.TryAddSingleton(static sp => sp.GetRequiredService<MessagingDataSource>().Source);
            AddStorage();
        });
    }

    /// <summary>
    /// Keeps the outbox and the inbox in PostgreSQL. <c>AddOutboxSchema</c>, <c>AddOutboxStorageLayout</c> and
    /// <c>Configure&lt;OutboxOptions&gt;</c> apply, before or after this call.
    /// </summary>
    /// <param name="dataSource">Built with <c>Include Failed Batched Command=true</c>, and for speed with <c>Max Auto Prepare=50;Auto Prepare Min
    /// Usages=2</c>, which the other overload sets itself. The caller owns it.</param>
    /// <exception cref="ArgumentException">The data source lacks that setting.</exception>
    public MessagingBuilder UseNpgsql(NpgsqlDataSource dataSource)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        GroupProcessor.EnsureNamesFailedCommands(dataSource, nameof(dataSource));
        return UseStorage(() =>
        {
            // An instance, which the container leaves to its owner.
            Services.AddSingleton(new MessagingDataSource(dataSource, isGiven: true));
            AddStorage();
        });
    }

    // In front, because the last one of two equal keywords counts, in every spelling that Npgsql knows.
    internal static NpgsqlConnectionStringBuilder WithDefaults(string connectionString) =>
        new(PreparedByDefault + connectionString) { IncludeFailedBatchedCommand = true };

    private MessagingBuilder UseStorage(Action register)
    {
        if (_storage is not null) ThrowHelper.ThrowInvalidOperationException("The storage is set already. Call UseNpgsql once.");
        _storage = register;
        return this;
    }

    private void AddStorage()
    {
        Services.AddNpgsqlOutboxServicesOver(static sp => sp.GetRequiredService<MessagingDataSource>().Source);
        Services.AddOutboxProcessorBackgroundService();
        Services.AddOutboxCleanupService();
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
    /// Adds every <see cref="IHandle{T}"/> and <see cref="IHandleInTransaction{T}"/> class of <paramref name="assembly"/>, also those that are not public, and every type there with a
    /// <see cref="MessageAttribute"/>. Messages of another assembly that this host only sends need <see cref="AddMessages"/>.
    /// </summary>
    public MessagingBuilder AddHandlers(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        foreach (var type in assembly.GetTypes())
            if (type is { IsClass: true, IsAbstract: false, ContainsGenericParameters: false } && (MessagesOf(type).Any() || KeysOf(type).Length > 0)) AddHandler(type);
        return AddMessages(assembly);
    }

    /// <summary>Adds one handler class and the messages that it handles.</summary>
    /// <typeparam name="THandler">A class with <see cref="IHandle{T}"/> or <see cref="IHandleInTransaction{T}"/>, once or several times, but not both. It gets one queue for all of them.</typeparam>
    public MessagingBuilder AddHandler<THandler>() where THandler : class => AddHandler(typeof(THandler));

    /// <summary>Runs <typeparamref name="TFilter"/> around every handler of this host. The first one that is added is the outermost.</summary>
    /// <typeparam name="TFilter">Added once, however often it is named. Its lifetime is that of a handler: see <see cref="IHandlerFilter"/>.</typeparam>
    public MessagingBuilder Use<TFilter>() where TFilter : class, IHandlerFilter
    {
        if (!_filters.Contains(typeof(TFilter))) _filters.Add(typeof(TFilter));
        return this;
    }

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
        if (messages.Length == 0) ThrowHelper.ThrowInvalidOperationException($"{handler} is no handler: it needs IHandle<T> or IHandleInTransaction<T>.");
        var settings = HandlerEndpoints.SettingsOf(handler);
        var inTransaction = IsInTransaction(handler);
        // They have one queue, and a queue has one way to commit.
        if (inTransaction && HandledBy(handler, typeof(IHandle<>)).Any()) ThrowHelper.ThrowInvalidOperationException($"{handler} has both IHandle<T> and IHandleInTransaction<T>. Make two classes of it.");
        if (inTransaction && settings.OwnGroupSize is not (null or 1)) ThrowHelper.ThrowInvalidOperationException($"{handler}: [Handler(GroupSize = {settings.GroupSize})] must be 1, because IHandleInTransaction<T> has one transaction for each message.");
        if (!inTransaction && settings.OwnIsolationLevel is not null) ThrowHelper.ThrowInvalidOperationException($"{handler}: [Handler(IsolationLevel = …)] needs IHandleInTransaction<T>. The statements of IHandle<T> are committed in one batch.");
        if (settings.IsolationLevel is not (IsolationLevel.ReadCommitted or IsolationLevel.RepeatableRead or IsolationLevel.Serializable or IsolationLevel.Snapshot))
            ThrowHelper.ThrowInvalidOperationException($"{handler}: [Handler(IsolationLevel = {settings.IsolationLevel})] must be ReadCommitted, RepeatableRead, Snapshot or Serializable.");
        CheckKeys(handler, messages, settings);
        var groupSize = HandlerEndpoints.GroupSizeOf(handler, settings);
        if (settings.Queue is not null && string.IsNullOrWhiteSpace(settings.Queue)) ThrowHelper.ThrowInvalidOperationException($"{handler}: [Handler(Queue = …)] needs a name.");
        if (settings.GroupSize is < 1 or > 1_000) ThrowHelper.ThrowInvalidOperationException($"{handler}: [Handler(GroupSize = {settings.GroupSize})] must be from 1 to 1000.");
        if (settings.OwnPrefetch is < 1 or > ushort.MaxValue) ThrowHelper.ThrowInvalidOperationException($"{handler}: [Handler(Prefetch = {settings.Prefetch})] must be from 1 to {ushort.MaxValue}.");
        if (settings.Concurrency is < 1 or > 1_000 || settings.Concurrency * groupSize > ushort.MaxValue)
            ThrowHelper.ThrowInvalidOperationException($"{handler}: [Handler(Concurrency = {settings.Concurrency})] must be from 1 to 1000, and with GroupSize {groupSize} at most {ushort.MaxValue} messages.");
        if (settings.OwnTimeoutSeconds is < -1 or 0 or > int.MaxValue / 1_000)
            ThrowHelper.ThrowInvalidOperationException($"{handler}: [Handler(TimeoutSeconds = {settings.TimeoutSeconds})] must be from 1 to {int.MaxValue / 1_000}, or -1 for no limit.");
        var id = settings.OwnConsumerId ?? InboxConsumerId.Of(handler);
        if (!_consumers.TryAdd(id, handler))
            ThrowHelper.ThrowInvalidOperationException($"{handler} and {_consumers[id]} have the same consumer number {id}, so one would skip what the other processed. Give one of them another [Handler(ConsumerId = …)].");
        _handlers.Add(handler);
        _messages.UnionWith(messages);
        return this;
    }

    // The receiver checks the time limit, which can come from the host.
    private static void CheckKeys(Type handler, Type[] messages, HandlerAttribute settings)
    {
        var keyed = KeysOf(handler);
        if (keyed.Length == 0) return;
        Type[] keys = [.. keyed.Select(static type => Nullable.GetUnderlyingType(type.GenericTypeArguments[1]) ?? type.GenericTypeArguments[1]).Distinct()];
        if (keys.Length > 1) ThrowHelper.ThrowInvalidOperationException($"{handler} has keys of the types {string.Join(" and ", keys.AsEnumerable())}, which are never equal. Use one type.");
        if (!KeyTypes.Contains(keys[0])) ThrowHelper.ThrowInvalidOperationException($"{handler} has a key of the type {keys[0]}. It must be a Guid, an int, a long or a string. For an id type of your own, return its value.");
        foreach (var message in messages)
            if (keyed.Count(type => type.GenericTypeArguments[0] == message) != 1)
                ThrowHelper.ThrowInvalidOperationException($"{handler} needs exactly one IHandleByKey<{message.Name}, …>, because a class has a key for each of its messages or for none. Let KeyOf return null for a message that need not wait.");
        foreach (var type in keyed)
            if (!messages.Contains(type.GenericTypeArguments[0]))
                ThrowHelper.ThrowInvalidOperationException($"{handler} has a key for {type.GenericTypeArguments[0]}, which it does not handle. It needs IHandle<T> or IHandleInTransaction<T> for it.");
        if (settings.IsolationLevel != IsolationLevel.ReadCommitted)
            ThrowHelper.ThrowInvalidOperationException($"{handler}: [Handler(IsolationLevel = {settings.IsolationLevel})] must be ReadCommitted for a class with IHandleByKey<T, TKey>. A stricter level can read what was there before the message got its key.");
    }

    /// <summary>Each <see cref="IHandleByKey{T,TKey}"/> of the class.</summary>
    internal static Type[] KeysOf(Type handler) => Array.FindAll(handler.GetInterfaces(), static type => type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IHandleByKey<,>));

    internal static IEnumerable<Type> MessagesOf(Type handler) => HandledBy(handler, typeof(IHandle<>)).Concat(HandledBy(handler, typeof(IHandleInTransaction<>)));

    internal static bool IsInTransaction(Type handler) => HandledBy(handler, typeof(IHandleInTransaction<>)).Any();

    private static IEnumerable<Type> HandledBy(Type handler, Type definition) => handler.GetInterfaces()
        .Where(type => type.IsGenericType && type.GetGenericTypeDefinition() == definition).Select(type => type.GenericTypeArguments[0]);

    internal void Register()
    {
        if (_storage is null) ThrowHelper.ThrowInvalidOperationException("The messaging library needs a database. Call UseNpgsql.");
        if (_transport is null) ThrowHelper.ThrowInvalidOperationException("The messaging library needs a broker. Call UseRabbitMq of the package Princz.Messaging.RabbitMq.");
        var known = Services.FirstOrDefault(static service => service.ServiceType == typeof(OutboxWireFormats) && !service.IsKeyedService);
        Formats = known?.ImplementationInstance as OutboxWireFormats ?? new();
        if (SendsFaults)
            foreach (var message in _handlers.SelectMany(MessagesOf))
                if (!MessagingNames.IsFault(message)) _messages.Add(typeof(Faulted<>).MakeGenericType(message));
        foreach (var message in _messages)
        {
            Formats.Named(message, MessagingNames.Of(message));
            // Who sends a fault does not know whether anybody wants it. In each process that can dispatch it.
            if (MessagingNames.IsFault(message)) MessageTypeHelper.AllowNoSubscribers(message);
        }
        if (known is null) Services.AddOutboxWireFormats(Formats);
        if (!Services.Any(static service => service.ServiceType == typeof(IOutboxSerializer) && !service.IsKeyedService))
            Services.AddSystemTextJsonSerializer(System.Text.Json.JsonSerializerOptions.Web);
        _storage();
        Services.AddSingleton(this);
        Services.AddSingleton<HandlerEndpoints>();
        // Scoped is right for each of them. HandlerEndpoints makes one instance of those that allow it.
        foreach (var handler in _handlers.Concat(_filters))
            if (!Services.Any(service => IsHandler(service, handler))) Services.Add(new HandlerDescriptor(handler));
        _transport();
    }

    /// <summary>Whether this is what a receiver gets when it asks for <paramref name="handler"/>, unless a later one is. It asks without a key.</summary>
    internal static bool IsHandler(ServiceDescriptor service, Type handler) => !service.IsKeyedService && service.ServiceType == handler;

    /// <summary>Tells the registration of this library from one of the application, whose lifetime is a decision.</summary>
    internal sealed class HandlerDescriptor(Type handler) : ServiceDescriptor(handler, handler, ServiceLifetime.Scoped);
}

/// <summary>The data source of the recorded batches and of the outbox. A container that made this object ends the source with it.</summary>
/// <remarks>A container that also gave the source out as <see cref="NpgsqlDataSource"/> disposes it a second time, which does nothing.</remarks>
internal sealed class MessagingDataSource(NpgsqlDataSource source, bool isGiven) : IAsyncDisposable, IDisposable
{
    internal NpgsqlDataSource Source => source;

    /// <summary>The application made it, with its own settings.</summary>
    internal bool IsGiven => isGiven;

    public ValueTask DisposeAsync() => source.DisposeAsync();

    public void Dispose() => source.Dispose();
}
