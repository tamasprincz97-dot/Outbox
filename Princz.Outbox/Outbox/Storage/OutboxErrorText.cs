using System.Text;

namespace Princz.Outbox;

internal static class OutboxErrorText
{
    /// <summary>The longest <c>error</c> stored on a row, in characters. Every retry rewrites the state row, so the text stays
    /// short enough not to be TOASTed; the full exception goes to the log only.</summary>
    internal const int MaxLength = 2048;

    /// <summary>What a failed publish stores: <c>"{exception type}: {message}"</c>, capped at <see cref="MaxLength"/>.</summary>
    internal static string Describe(Exception error)
    {
        var type = error.GetType().FullName ?? string.Empty;
        var message = error.Message;
        // One string, cut while it is made: a long message is not formatted whole first.
        var room = MaxLength - type.Length - 2;
        if (room >= message.Length) return string.Concat(type, ": ", message);
        return room >= 0 ? string.Concat(type.AsSpan(), ": ", message.AsSpan(0, room)) : (type + ": ")[..MaxLength];
    }

    /// <summary>A transport's own error text, cut to <see cref="MaxLength"/>.</summary>
    internal static string Cap(string text) => text.Length > MaxLength ? text[..MaxLength] : text;

    /// <summary>
    /// PostgreSQL text rejects NUL and Npgsql rejects unpaired surrogates, which truncation can create.
    /// A rejected error would lose the failure outcome, so the message would never reach its retry limit.
    /// </summary>
    internal static string ForStorage(string error)
    {
        var text = error.Replace("\0", string.Empty, StringComparison.Ordinal);
        if (text.Length > MaxLength) text = text[..MaxLength];
        // Only text with a surrogate can hold an unpaired one; the round trip replaces those with U+FFFD.
        return text.AsSpan().ContainsAnyInRange('\uD800', '\uDFFF') ? Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(text)) : text;
    }
}
