namespace Princz.Outbox.Inbox;

/// <summary>The default <see cref="InboxConsumer{T}.ConsumerId"/>: 32-bit FNV-1a over the UTF-16 code units of the type's stable name.</summary>
internal static class InboxConsumerId
{
    internal static int Of(Type consumerType) => Of(StableName(consumerType));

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
