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
    // MassTransit builds a consumer per message, and a generic consumer's stable name is a new string each time.
    // ponytail: keeps every consumer type alive, so a collectible assembly's consumer cannot unload; use a
    // ConditionalWeakTable if consumers ever come from one.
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
        return Ids.GetOrAdd(consumerType, static type => Of(StableName(type)));
    }

    internal static int Of(string name)
    {
        var hash = FnvOffsetBasis;
        foreach (var c in name)
        {
            hash = (hash ^ (byte)c) * FnvPrime;
            hash = (hash ^ (byte)(c >> BitsPerByte)) * FnvPrime;
        }
        return unchecked((int)hash);
    }

    /// <summary>
    /// The full name, except that a closed generic type spells its arguments by their stable names: its own full name
    /// embeds each argument's assembly-qualified name, so bumping that assembly's version would change the id.
    /// </summary>
    internal static string StableName(Type type) =>
        type.IsConstructedGenericType
            ? $"{type.GetGenericTypeDefinition().FullName}[{string.Join(',', type.GenericTypeArguments.Select(StableName))}]"
            : type.FullName ?? type.Name;
}
