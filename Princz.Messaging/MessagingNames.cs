using System.Text;

namespace Princz.Messaging;

internal static class MessagingNames
{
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
