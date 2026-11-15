using System.Collections.Concurrent;

namespace Princz.Outbox;

/// <summary>The default <c>InboxConsumer&lt;T&gt;.ConsumerId</c>: 32-bit FNV-1a over the UTF-16 code units of the type's stable name.</summary>
internal static class InboxConsumerId
{
    // MassTransit builds a consumer per message, and a generic consumer's stable name is a new string each time.
    // ponytail: keeps every consumer type alive, so a collectible assembly's consumer cannot unload; use a
    // ConditionalWeakTable if consumers ever come from one.
    private static readonly ConcurrentDictionary<Type, int> Ids = new();

    private const uint FnvOffsetBasis = 2166136261u;
    private const uint FnvPrime = 16777619u;
    private const int BitsPerByte = 8;

    internal static int Of(Type consumerType) => Ids.GetOrAdd(consumerType, static type => Of(StableName(type)));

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
