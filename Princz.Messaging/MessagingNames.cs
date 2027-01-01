using System.Reflection;
using System.Text;
using CommunityToolkit.Diagnostics;
using Princz.Outbox;

namespace Princz.Messaging;

internal static class MessagingNames
{
    /// <summary>The name of a message on the wire: that of its <see cref="MessageAttribute"/>, and <c>orders.placed.v1.faulted</c> for a
    /// <see cref="Faulted{T}"/>.</summary>
    /// <exception cref="InvalidOperationException">It has none, or none that fits.</exception>
    internal static string Of(Type message)
    {
        if (!IsFault(message)) return OutboxWireFormats.NameOf(message);
        var failed = message.GenericTypeArguments[0];
        if (IsFault(failed)) ThrowHelper.ThrowInvalidOperationException($"{message} is never sent: a handler of a Faulted<T> that gives up causes no further one.");
        var name = Of(failed) + ".faulted";
        // As for the attribute.
        return Encoding.UTF8.GetByteCount(name) <= 127 ? name
            : ThrowHelper.ThrowInvalidOperationException<string>($"The name '{name}' of the faults of {failed} has more than 127 bytes. Give {failed} a name of at most 119 bytes.");
    }

    internal static bool IsFault(Type message) => message.IsGenericType && message.GetGenericTypeDefinition() == typeof(Faulted<>);

    /// <summary>The wire name of <paramref name="message"/>, or null when it has none.</summary>
    internal static string? TryOf(Type message)
    {
        if (!IsFault(message)) return message.GetCustomAttribute<MessageAttribute>(inherit: false)?.Name;
        var failed = message.GenericTypeArguments[0];
        if (IsFault(failed)) return null;
        return TryOf(failed) is { } inner && Encoding.UTF8.GetByteCount(inner) <= 119 ? inner + ".faulted" : null;
    }

    /// <summary><c>ShipOrder</c> becomes <c>ship-order</c>, and <c>Shipping.Service</c> becomes <c>shipping-service</c>. The names of queues
    /// come from it, so its answers must never change.</summary>
    internal static string Kebab(string name)
    {
        var text = new StringBuilder(name.Length + 8);
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (c is '.' or '_' or ' ' or '-')
            {
                if (text.Length > 0 && text[^1] != '-') text.Append('-');
                continue;
            }
            // Before a capital that follows a small letter or a digit, and before the last capital of an abbreviation: SMSMessage.
            if (char.IsUpper(c) && i > 0 && (!char.IsUpper(name[i - 1]) || (i + 1 < name.Length && char.IsLower(name[i + 1]))) && text.Length > 0 && text[^1] != '-')
                text.Append('-');
            text.Append(char.ToLowerInvariant(c));
        }
        return text.ToString().TrimEnd('-');
    }
}
