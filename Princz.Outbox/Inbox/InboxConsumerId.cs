using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Princz.Outbox;

/// <summary>
/// The default consumer half of the inbox dedup key: a 32-bit FNV-1a hash over the UTF-16 code units of a consumer type's
/// stable name. <c>InboxConsumer&lt;T&gt;.ConsumerId</c> defaults to <see cref="Of(Type)"/> of the consumer's type, so a
/// consumer on another transport that passes the same value to <c>InboxProcessor.ProcessAsync</c> shares its
/// markers.
/// </summary>
/// <remarks>
/// The value is stored in every inbox row, so it never changes between versions; tests pin it. Renaming or moving a consumer
/// type changes its id and re-admits messages still inside the inbox retention window; <see cref="Name"/> keeps the id across a
/// rename. Two consumers of one message whose names hash alike share markers, so one skips what the
/// other processed; the odds are about n^2 / 2^33 for n consumers. Only a consumer with a <see cref="Name"/> is checked for it.
/// </remarks>
public static class InboxConsumerId
{
    // InboxConsumer<T> answers its usual type from a static field first (N28); this cache serves the other callers. It keeps
    // every consumer type alive, so a collectible assembly's consumer cannot unload; use a ConditionalWeakTable if consumers
    // ever come from one. N28 measured an array of the seen types scanned by reference: faster only up to about 4 types.
    private static readonly ConcurrentDictionary<Type, int> Ids = new();

    // The types that Name gave an id, by id. Under Gate.
    private static readonly Dictionary<int, Type> Named = [];

    // Held to give a type its id, so that two types at the same time cannot both take one. A later use reads Ids without it.
    private static readonly Lock Gate = new();

    private const uint FnvOffsetBasis = 2166136261u;
    private const uint FnvPrime = 16777619u;
    private const int BitsPerByte = 8;

    /// <summary>
    /// The id of <paramref name="consumerType"/>: the hash of its full name, where a closed generic type spells its type
    /// arguments by namespace and name only, so an assembly version bump keeps the id. Cached per type, so a call allocates
    /// nothing after the first for that type.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="consumerType"/> is null.</exception>
    /// <exception cref="InvalidOperationException">The type has no <see cref="Name"/>, and another type's name has the same id.</exception>
    public static int Of(Type consumerType)
    {
        ArgumentNullException.ThrowIfNull(consumerType);
        return Ids.TryGetValue(consumerType, out var id) ? id : FirstUse(consumerType, out _);
    }

    private static int FirstUse(Type consumerType, out bool added)
    {
        lock (Gate)
        {
            added = !Ids.TryGetValue(consumerType, out var id);
            if (added) Ids[consumerType] = id = Unshared(consumerType, Hash(consumerType));
            return id;
        }
    }

    /// <summary>As <see cref="Of(Type)"/>; the first use of a type without a <see cref="Name"/> logs the call that keeps its id.</summary>
    internal static int Of(Type consumerType, ILogger logger)
    {
        if (Ids.TryGetValue(consumerType, out var id)) return id;
        id = FirstUse(consumerType, out var added);
        if (added) OutboxLogger.LogInboxConsumerUnnamed(logger, consumerType, id, StableName(consumerType));
        return id;
    }

    /// <summary>
    /// Gives a consumer type a fixed name and returns its id, which <see cref="Of(Type)"/> returns from then on. The class can
    /// then be renamed or moved without a change of its id. The first name of a consumer that already has markers must be its
    /// present full type name, which gives the present id. For a closed generic type that is not <see cref="Type.FullName"/>, which
    /// has the assembly versions of the type arguments: the error for that name says the right one. Call it at startup, before the
    /// consumer's first message.
    /// </summary>
    /// <param name="consumerType">The consumer's type.</param>
    /// <param name="name">The name, compared by its exact characters. Never change it.</param>
    /// <exception cref="ArgumentException"><paramref name="name"/> is null or blank, or the <see cref="Type.FullName"/> of a type
    /// whose id comes from another name.</exception>
    /// <exception cref="InvalidOperationException">The type is already in use with another id, or another consumer type in
    /// this process has the same id: one of the two would skip what the other processed.</exception>
    public static int Name(Type consumerType, string name)
    {
        ArgumentNullException.ThrowIfNull(consumerType);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name == consumerType.FullName && StableName(consumerType) is var stable && stable != name)
            throw new ArgumentException($"This name has the assembly versions of the type arguments, and gives another id than the consumer has now. Use \"{stable}\".", nameof(name));
        lock (Gate)
        {
            var id = Unshared(consumerType, Of(name));
            foreach (var (type, used) in Ids)
            {
                if (used == id && type != consumerType) throw Shared(consumerType, type, id);
            }
            if (Ids.TryGetValue(consumerType, out var present) && present != id)
                throw new InvalidOperationException(
                    $"Inbox consumer {consumerType} is already in use with the id {present}, so the name '{name}' (id {id}) comes too late or is a second name.");
            Ids[consumerType] = id;
            Named[id] = consumerType;
            return id;
        }
    }

    // An id that Name gave to another type is refused. Under Gate.
    private static int Unshared(Type type, int id) =>
        Named.TryGetValue(id, out var other) && other != type ? throw Shared(type, other, id) : id;

    private static InvalidOperationException Shared(Type type, Type other, int id) => new(
        $"Inbox consumers {type} and {other} have the same id {id}, so one would skip what the other processed. Give one of them another name with InboxConsumerId.Name.");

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
