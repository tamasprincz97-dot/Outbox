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
}
