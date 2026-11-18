namespace Princz.Outbox;

/// <summary>
/// Picks the serializer that writes a message type, so one host can store different types in different formats. A writer
/// stores each row with the <see cref="IOutboxSerializer.Format"/> of the serializer chosen for its type.
/// </summary>
/// <remarks>The registered <see cref="IOutboxSerializer"/> implements this when it has per-type serializers
/// (<c>OutboxSerializers</c>); writers test for it with <see cref="OutboxSerializerSelection.For"/>.</remarks>
public interface IOutboxSerializerSelector
{
    /// <summary>The serializer for <paramref name="messageType"/>. The same answer for the same type, for the selector's lifetime.</summary>
    IOutboxSerializer For(Type messageType);
}

/// <summary>Resolves the serializer a writer uses for one message type.</summary>
public static class OutboxSerializerSelection
{
    /// <summary>
    /// The serializer that writes <paramref name="messageType"/>: the selector's choice when <paramref name="serializer"/> is a
    /// <see cref="IOutboxSerializerSelector"/>, otherwise <paramref name="serializer"/> itself.
    /// </summary>
    public static IOutboxSerializer For(this IOutboxSerializer serializer, Type messageType) =>
        serializer is IOutboxSerializerSelector selector ? selector.For(messageType) : serializer;
}
