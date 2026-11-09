using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Princz.Outbox.Utils
{
    public static class MessageTypeHelper
    {
        private static readonly ConcurrentDictionary<Type, int> _typeToIdCache = new();
        private static readonly ConcurrentDictionary<int, Type> _IdToTypeCache = new();

        /// <summary>
        /// Gets the id inside the lookup table for a type (cached for performance)
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int GetIdFromType<T>()
        {
            return _typeToIdCache[typeof(T)];
        }

        /// <summary>
        /// Gets the id inside the lookup table for a type (non-generic version, cached for performance)
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int GetIdFromType(Type type)
        {
            return _typeToIdCache[type];
        }

        public static void Add(int id, Type type)
        {
            _typeToIdCache.TryAdd(type, id);
            _IdToTypeCache.TryAdd(id, type);
        }

        /// <summary>Resolves a type from its id, or returns false when this process has none registered for it.</summary>
        public static bool TryGetTypeFromId(int id, [NotNullWhen(true)] out Type? type)
        {
            return _IdToTypeCache.TryGetValue(id, out type);
        }

        /// <summary>
        /// Clears all caches (useful for testing or dynamic assembly scenarios)
        /// </summary>
        public static void ClearCache()
        {
            _typeToIdCache.Clear();
            _IdToTypeCache.Clear();
        }
    }
}
