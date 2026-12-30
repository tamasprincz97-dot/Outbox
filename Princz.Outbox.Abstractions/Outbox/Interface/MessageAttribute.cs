namespace Princz.Outbox;

/// <summary>
/// The name of a message on the wire, for example <c>orders.placed.v1</c>. It names the exchange and tells a consumer how to read
/// the body, so it does not change when the class is renamed or moved.
/// </summary>
/// <remarks>Never change it, and never give it to a message with another meaning: messages under the old name can still wait in a
/// queue or in the outbox. A new meaning gets a new name.</remarks>
// Internal until the messaging packages read it: alone it changes nothing.
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, Inherited = false)]
internal sealed class MessageAttribute : Attribute
{
    // RabbitMQ allows an exchange no longer name.
    private const int MaxBytes = 127;

    /// <summary>Names a message.</summary>
    /// <param name="name">Not empty, without whitespace at either end, and at most 127 bytes of UTF-8.</param>
    public MessageAttribute(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (name.Length == 0 || char.IsWhiteSpace(name[0]) || char.IsWhiteSpace(name[^1]) || System.Text.Encoding.UTF8.GetByteCount(name) > MaxBytes)
            throw new ArgumentException($"'{name}' cannot be a message name: use 1 to {MaxBytes} bytes without whitespace at either end.", nameof(name));
        Name = name;
    }

    /// <summary>The name, compared by its exact characters.</summary>
    public string Name { get; }
}
