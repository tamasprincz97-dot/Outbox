using System.Collections.Concurrent;

namespace Princz.Outbox;

/// <summary>The default <c>InboxConsumer&lt;T&gt;.ConsumerId</c>: 32-bit FNV-1a over the UTF-16 code units of the type's stable name.</summary>
internal static class InboxConsumerId
{
    // MassTransit builds a consumer per message, and a generic consumer's stable name is a new string each time.
    // ponytail: keeps every consumer type alive, so a collectible assembly's consumer cannot unload; use a
    // ConditionalWeakTable if consumers ever come from one.
    private static readonly ConcurrentDictionary<Type, int> Ids = new();

    internal static int Of(Type consumerType) => Ids.GetOrAdd(consumerType, static type => Of(StableName(type)));

    /// <summary>
    /// The full name, except that a closed generic type spells its arguments by their stable names: its own full name
    /// embeds each argument's assembly-qualified name, so bumping that assembly's version would change the id.
    /// </summary>
    internal static string StableName(Type type) =>
        type.IsConstructedGenericType
            ? $"{type.GetGenericTypeDefinition().FullName}[{string.Join(",", type.GenericTypeArguments.Select(StableName))}]"
            : type.FullName ?? type.Name;

    internal static int Of(string name)
    {
        var hash = 2166136261u;
        foreach (var c in name)
        {
            hash = (hash ^ (byte)c) * 16777619u;
            hash = (hash ^ (byte)(c >> 8)) * 16777619u;
        }
        return unchecked((int)hash);
    }
}
