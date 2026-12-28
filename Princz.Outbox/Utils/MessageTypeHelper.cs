using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using CommunityToolkit.Diagnostics;

namespace Princz.Outbox;

public static class MessageTypeHelper
{
    private static readonly ConcurrentDictionary<Type, int> _typeToIdCache = new();
    private static readonly ConcurrentDictionary<int, Type> _idToTypeCache = new();

    internal static ICollection<Type> RegisteredTypes => _typeToIdCache.Keys;

    /// <summary>Whether this process has an id registered for <paramref name="type"/>.</summary>
    internal static bool IsRegistered(Type type) => _typeToIdCache.ContainsKey(type);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void EnsureExactType<T>(T message) where T : IOutboxEvent
    {
        // A value-type T cannot hold an instance of a different type, and calling GetType would box it.
        if (!typeof(T).IsValueType) EnsureExactType(typeof(T), message);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void EnsureExactType(Type declaredType, object message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var actualType = message.GetType();
        if (declaredType != actualType) ThrowTypeMismatch(declaredType, actualType);
    }

    private static void ThrowTypeMismatch(Type declaredType, Type actualType) =>
        ThrowHelper.ThrowArgumentException("message",
            $"The declared outbox message type '{declaredType}' must match its runtime type '{actualType}'. Pass the event as '{actualType}'.");

    // The id in the low 32 bits; bit 32 is set once it is cached, because 0 is a valid id and the field starts at 0.
    private static class IdOf<T>
    {
        internal static long Packed;
    }

    /// <summary>
    /// Gets the id inside the lookup table for a type (cached per type in a generic static field)
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int GetIdFromType<T>()
    {
        var packed = Volatile.Read(ref IdOf<T>.Packed);
        return packed != 0 ? (int)packed : CacheIdFromType<T>();
    }

    private static int CacheIdFromType<T>()
    {
        var id = GetIdFromType(typeof(T));
        Volatile.Write(ref IdOf<T>.Packed, (1L << 32) | (uint)id);
        return id;
    }

    /// <summary>
    /// Gets the id inside the lookup table for a type (non-generic version, cached for performance)
    /// </summary>
    /// <exception cref="InvalidOperationException">The type is not registered.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int GetIdFromType(Type type)
    {
        return _typeToIdCache.TryGetValue(type, out var id) ? id : ThrowNotRegistered(type);
    }

    private static int ThrowNotRegistered(Type type) =>
        ThrowHelper.ThrowInvalidOperationException<int>($"Type {type.FullName} is not registered; call MessageTypeHelper.Add(id, typeof({type.Name})).");

    public static void Add(int id, Type type)
    {
        // A second type under one id would be stored as itself and read back as the first, so a different pairing throws.
        // ponytail: check-then-add is not atomic; registration runs at startup on one thread.
        if (_idToTypeCache.TryGetValue(id, out var registeredType) && registeredType != type)
            ThrowHelper.ThrowInvalidOperationException($"Message type id {id} is already registered for {registeredType.FullName}; it cannot also mean {type.FullName}.");
        if (_typeToIdCache.TryGetValue(type, out var registeredId) && registeredId != id)
            ThrowHelper.ThrowInvalidOperationException($"Type {type.FullName} is already registered under id {registeredId}; it cannot also use id {id}.");
        _typeToIdCache.TryAdd(type, id);
        _idToTypeCache.TryAdd(id, type);
    }

    /// <summary>Resolves a type from its id, or returns false when this process has none registered for it.</summary>
    public static bool TryGetTypeFromId(int id, [NotNullWhen(true)] out Type? type)
    {
        return _idToTypeCache.TryGetValue(id, out type);
    }

    private static readonly ConcurrentDictionary<Type, byte> _noSubscribers = new();
    // Read on every RabbitMQ send; ConcurrentDictionary.IsEmpty can take all its locks.
    private static volatile bool _anyNoSubscribers;

    /// <summary>
    /// Lets messages of <typeparamref name="T"/> count as published when RabbitMQ takes them but no queue is bound for them,
    /// for an event that nobody reads yet. Without it such a message is <see cref="OutboxPublishStatus.Failed"/>, and a dead
    /// letter after its last retry. Call it at startup in every process that dispatches.
    /// </summary>
    /// <remarks>
    /// It covers only "the exchange exists and nothing is bound": the direct RabbitMQ publishers on a named exchange (AMQP
    /// 0.9.1 sends such a type without the <c>mandatory</c> flag, and on AMQP 1.0 a released message on an open link counts
    /// as published) and the MassTransit bus publisher on RabbitMQ (no <c>Mandatory</c>). A missing exchange stays a failure.
    /// A direct publisher whose destination for the type is a queue refuses it when it is created, because RabbitMQ confirms
    /// a message to a queue that does not exist when the flag is off. It changes nothing on Kafka, NATS, Wolverine and the
    /// other MassTransit transports. The registry is static, as the type ids are.
    /// </remarks>
    public static void AllowNoSubscribers<T>() => AllowNoSubscribers(typeof(T));

    /// <inheritdoc cref="AllowNoSubscribers{T}"/>
    public static void AllowNoSubscribers(Type type)
    {
        ArgumentNullException.ThrowIfNull(type);
        _noSubscribers.TryAdd(type, 0);
        _anyNoSubscribers = true;
    }

    /// <summary>Whether the type of <paramref name="typeId"/> has <see cref="AllowNoSubscribers{T}"/>. Allocates nothing.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool AllowsNoSubscribers(int typeId) =>
        _anyNoSubscribers && _idToTypeCache.TryGetValue(typeId, out var type) && _noSubscribers.ContainsKey(type);

    /// <summary>The types with <see cref="AllowNoSubscribers{T}"/>.</summary>
    internal static ICollection<Type> TypesWithoutSubscribers => _noSubscribers.Keys;

    /// <summary>For tests: removes every <see cref="AllowNoSubscribers{T}"/>.</summary>
    internal static void ForgetNoSubscribers()
    {
        _anyNoSubscribers = false;
        _noSubscribers.Clear();
    }

    /// <summary>
    /// Throws <see cref="InvalidOperationException"/> for a type with <see cref="AllowNoSubscribers{T}"/> that a RabbitMQ
    /// publisher sends to a queue: its wire format names a queue, or it has no RabbitMQ destination of its own and the
    /// publisher's <paramref name="exchange"/> is empty. Freezes <paramref name="formats"/>.
    /// </summary>
    /// <remarks>ponytail: the registry is process-wide, so a host with a second RabbitMQ publisher that sends to a queue is
    /// refused even when that publisher never sends the type; pass the publisher's own types if such hosts appear.</remarks>
    internal static void RefuseNoSubscribersToAQueue(string exchange, OutboxWireFormats? formats)
    {
        if (!_anyNoSubscribers) return;
        foreach (var type in _noSubscribers.Keys)
        {
            var format = formats?.AmqpFormat(type);
            var queue = format?.Exchange is { } own ? (own.Length == 0 ? format.RoutingKey : null)
                : exchange.Length == 0 ? "named by the routing key" : null;
            if (queue is not null)
                ThrowHelper.ThrowInvalidOperationException($"{type.FullName} has MessageTypeHelper.AllowNoSubscribers(), but this " +
                    $"RabbitMQ publisher sends it to a queue ({queue}). RabbitMQ confirms a message to a queue that does not exist, " +
                    "so a mistyped name would count as published. Send the type to a named exchange, or remove AllowNoSubscribers.");
        }
    }
}
