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
    // The limit of the AMQP 0.9.1 specification for the name of an exchange.
    private const int MaxBytes = 127;
    private static readonly System.Text.UTF8Encoding Strict = new(false, throwOnInvalidBytes: true);

    /// <summary>Names a message.</summary>
    /// <param name="name">Not empty, without whitespace at either end or control characters, at most 127 bytes of UTF-8,
    /// and without the prefix <c>amq.</c>, which RabbitMQ keeps for itself.</param>
    public MessageAttribute(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (name.Length == 0 || char.IsWhiteSpace(name[0]) || char.IsWhiteSpace(name[^1]) || name.Any(char.IsControl)
            || name.StartsWith("amq.", StringComparison.Ordinal) || Strict.GetByteCount(name) > MaxBytes) // throws for half a surrogate pair
            throw new ArgumentException($"'{name}' cannot be a message name: use 1 to {MaxBytes} bytes, no control characters, no whitespace at either end, and not the prefix amq.", nameof(name));
        Name = name;
    }

    /// <summary>The name, compared by its exact characters.</summary>
    public string Name { get; }
}
