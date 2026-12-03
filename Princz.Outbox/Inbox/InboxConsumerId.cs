using System.Collections.Concurrent;

namespace Princz.Outbox;

/// <summary>
/// The default consumer half of the inbox dedup key: a 32-bit FNV-1a hash over the UTF-16 code units of a consumer type's
/// stable name. <c>InboxConsumer&lt;T&gt;.ConsumerId</c> defaults to <see cref="Of(Type)"/> of the consumer's type, so a
/// consumer on another transport that passes the same value to <see cref="InboxProcessor.ProcessAsync{TState}"/> shares its
/// markers.
/// </summary>
/// <remarks>
/// The value is stored in every inbox row, so it never changes between versions; tests pin it. Renaming or moving a consumer
/// type changes its id and re-admits messages still inside the inbox retention window; to keep an id across a rename, store
/// today's value as a constant. Two consumers of one message whose names hash alike share markers, so one skips what the
/// other processed; the odds are about n^2 / 2^33 for n consumers.
/// </remarks>
public static class InboxConsumerId
{
    // InboxConsumer<T> answers its usual type from a static field first (N28); this cache serves the other callers. It keeps
    // every consumer type alive, so a collectible assembly's consumer cannot unload; use a ConditionalWeakTable if consumers
    // ever come from one. N28 measured an array of the seen types scanned by reference: faster only up to about 4 types.
    private static readonly ConcurrentDictionary<Type, int> Ids = new();

    private const uint FnvOffsetBasis = 2166136261u;
    private const uint FnvPrime = 16777619u;
    private const int BitsPerByte = 8;

    /// <summary>
    /// The id of <paramref name="consumerType"/>: the hash of its full name, where a closed generic type spells its type
    /// arguments by namespace and name only, so an assembly version bump keeps the id. Cached per type, so a call allocates
    /// nothing after the first for that type.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="consumerType"/> is null.</exception>
    public static int Of(Type consumerType)
    {
        ArgumentNullException.ThrowIfNull(consumerType);
        return Ids.GetOrAdd(consumerType, static type => Hash(type));
    }

    internal static int Of(string name) => unchecked((int)Append(FnvOffsetBasis, name));

    /// <summary>The hash of <see cref="StableName"/> of <paramref name="type"/>, without building the name.</summary>
    internal static int Hash(Type type) => unchecked((int)Append(FnvOffsetBasis, type));

    /// <summary>
    /// The full name, except that closed generic types and arrays spell their arguments or elements by their stable names.
    /// Reflection's full name can embed assembly-qualified generic arguments whose versions may change.
    /// <see cref="Hash"/> must hash exactly these characters.
    /// </summary>
    internal static string StableName(Type type)
    {
        if (type.IsArray && type.GetElementType() is { } element)
        {
            var rank = type.GetArrayRank();
            var dimensions = rank == 1 && !type.IsSZArray ? "*" : new string(',', rank - 1);
            return $"{StableName(element)}[{dimensions}]";
        }

        return type.IsConstructedGenericType
            ? $"{type.GetGenericTypeDefinition().FullName}[{string.Join(',', type.GenericTypeArguments.Select(StableName))}]"
            : type.FullName ?? type.Name;
    }

    private static uint Append(uint hash, Type type)
    {
        if (type.IsArray && type.GetElementType() is { } element)
        {
            hash = Append(Append(hash, element), '[');
            var rank = type.GetArrayRank();
            if (rank == 1 && !type.IsSZArray) hash = Append(hash, '*');
            for (var dimension = 1; dimension < rank; dimension++) hash = Append(hash, ',');
            return Append(hash, ']');
        }

        if (!type.IsConstructedGenericType) return Append(hash, type.FullName ?? type.Name);
        hash = Append(hash, type.GetGenericTypeDefinition().FullName);
        hash = Append(hash, '[');
        var arguments = type.GenericTypeArguments;
        for (var i = 0; i < arguments.Length; i++)
        {
            if (i > 0) hash = Append(hash, ',');
            hash = Append(hash, arguments[i]);
        }
        return Append(hash, ']');
    }

    // FNV-1a over the UTF-16 code units, low byte first; a null string adds nothing, as interpolating it does.
    private static uint Append(uint hash, string? text)
    {
        foreach (var c in text.AsSpan()) hash = Append(hash, c);
        return hash;
    }

    private static uint Append(uint hash, char c)
    {
        hash = (hash ^ (byte)c) * FnvPrime;
        return (hash ^ (byte)(c >> BitsPerByte)) * FnvPrime;
    }

    private readonly record struct Entry(Type Type, int Id);
}
