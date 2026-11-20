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

    // Raised by ClearCache; a per-type cached id stamped with an older generation is looked up again. Starts at 1 so the
    // zero a field starts with never matches.
    private static int s_generation = 1;

    // The id in the low 32 bits, the generation it was read under in the high 32.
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
        return (int)(packed >> 32) == Volatile.Read(ref s_generation) ? (int)packed : CacheIdFromType<T>();
    }

    private static int CacheIdFromType<T>()
    {
        // The generation is read before the lookup: a clear that lands in between leaves this entry stale, never wrong.
        long generation = Volatile.Read(ref s_generation);
        var id = GetIdFromType(typeof(T));
        Volatile.Write(ref IdOf<T>.Packed, (generation << 32) | (uint)id);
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

    /// <summary>
    /// Clears all caches (useful for testing or dynamic assembly scenarios)
    /// </summary>
    internal static void ClearCache()
    {
        _typeToIdCache.Clear();
        _idToTypeCache.Clear();
        // After the clear, so a lookup under the new generation sees the cleared registry.
        Interlocked.Increment(ref s_generation);
    }
}
