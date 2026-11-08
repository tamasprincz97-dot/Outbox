using CommunityToolkit.Diagnostics;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Princz.Outbox.Utils
{
    public static class MessageTypeHelper
    {
        // Bidirectional caching
        private static readonly ConcurrentDictionary<Type, string> _typeToNameCache = new();
        private static readonly ConcurrentDictionary<string, Type> _nameToTypeCache = new(StringComparer.Ordinal);

        private static readonly ConcurrentDictionary<Type, int> _typeToIdCache = new();
        private static readonly ConcurrentDictionary<int, Type> _IdToTypeCache = new();

        /// <summary>
        /// Gets the assembly-qualified name for a type (cached for performance)
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        [Obsolete("The library maps messages by integer type id only. Removed in 2.0.")]
        public static string GetNameFromType<T>()
        {
            return _typeToNameCache.GetOrAdd(typeof(T), static type => type.AssemblyQualifiedName!);
        }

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

        /// <summary>
        /// Gets the assembly-qualified name for a type (non-generic version)
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        [Obsolete("The library maps messages by integer type id only. Removed in 2.0.")]
        public static string GetNameFromType(Type type)
        {
            return _typeToNameCache.GetOrAdd(type, static t => t.AssemblyQualifiedName!);
        }

        /// <summary>
        /// Resolves a type from its assembly-qualified name (cached for performance)
        /// </summary>
        [Obsolete("The library maps messages by integer type id only. Removed in 2.0.")]
        public static Type GetTypeFromName(string typeName)
        {
            return _nameToTypeCache.GetOrAdd(typeName, static name =>
            {
                var type = Type.GetType(name, throwOnError: false);
                if (type == null)
                {
                    ThrowHelper.ThrowInvalidOperationException(
                        $"Unable to resolve type '{name}'. Ensure the assembly is loaded.");
                }
                return type;
            });
        }

        /// <summary>
        /// Resolves a type from its assembly-qualified name (cached for performance)
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Type GetTypeFromId(int id)
        {
            return _IdToTypeCache[id];
        }

        /// <summary>
        /// Tries to resolve a type from its name without throwing
        /// </summary>
        [Obsolete("The library maps messages by integer type id only. Removed in 2.0.")]
        public static bool TryGetTypeFromName(string typeName, [NotNullWhen(true)] out Type? type)
        {
            if (_nameToTypeCache.TryGetValue(typeName, out type))
            {
                return true;
            }

            type = Type.GetType(typeName, throwOnError: false);
            if (type != null)
            {
                _nameToTypeCache.TryAdd(typeName, type);
                return true;
            }

            return false;
        }

        /// <summary>
        /// Clears all caches (useful for testing or dynamic assembly scenarios)
        /// </summary>
        public static void ClearCache()
        {
            _typeToNameCache.Clear();
            _nameToTypeCache.Clear();
            _typeToIdCache.Clear();
            _IdToTypeCache.Clear();
        }
    }
}
