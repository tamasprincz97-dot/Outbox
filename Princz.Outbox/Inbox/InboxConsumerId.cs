namespace Princz.Outbox.Inbox;

/// <summary>The default <see cref="InboxConsumer{T}.ConsumerId"/>: 32-bit FNV-1a over the UTF-16 code units of the type's full name.</summary>
internal static class InboxConsumerId
{
    internal static int Of(Type consumerType) => Of(consumerType.FullName ?? consumerType.Name);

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
