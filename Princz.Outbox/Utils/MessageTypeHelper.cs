using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using CommunityToolkit.Diagnostics;

namespace Princz.Outbox.Utils
{
    public static class MessageTypeHelper
    {
        private static readonly ConcurrentDictionary<Type, int> _typeToIdCache = new();
        private static readonly ConcurrentDictionary<int, Type> _idToTypeCache = new();

        /// <summary>
        /// Gets the id inside the lookup table for a type (cached for performance)
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int GetIdFromType<T>() => GetIdFromType(typeof(T));

        /// <summary>
        /// Gets the id inside the lookup table for a type (non-generic version, cached for performance)
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        /// <exception cref="InvalidOperationException">The type is not registered.</exception>
        public static int GetIdFromType(Type type)
        {
            return _typeToIdCache.TryGetValue(type, out var id) ? id : ThrowNotRegistered(type);
        }

        private static int ThrowNotRegistered(Type type) =>
            ThrowHelper.ThrowInvalidOperationException<int>($"Type {type.FullName} is not registered; call MessageTypeHelper.Add(id, typeof({type.Name})).");

        public static void Add(int id, Type type)
        {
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
        }
    }
}
