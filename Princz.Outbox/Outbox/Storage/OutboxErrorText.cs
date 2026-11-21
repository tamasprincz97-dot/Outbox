using System.Buffers;

namespace Princz.Outbox;

internal static class OutboxErrorText
{
    /// <summary>The longest <c>error</c> stored on a row, in characters. Every retry rewrites the state row, so the text stays
    /// short enough not to be TOASTed; the full exception goes to the log only.</summary>
    internal const int MaxLength = 2048;
    private static readonly SearchValues<char> Surrogates = SearchValues.Create(
        string.Create('\uDFFF' - '\uD800' + 1, '\uD800', static (range, first) =>
        {
            for (var i = 0; i < range.Length; i++)
                range[i] = (char)(first + i);
        }));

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
        var length = Math.Min(text.Length, MaxLength);
        var span = text.AsSpan(0, length);
        var first = span.IndexOfAny(Surrogates);
        if (first >= 0)
        {
            for (var i = first; i < span.Length; i++)
            {
                if (!char.IsSurrogate(span[i]))
                    continue;
                if (i + 1 < span.Length && char.IsSurrogatePair(span[i], span[i + 1]))
                {
                    i++;
                    continue;
                }

                return string.Create(length, (Text: text, FirstInvalid: i), static (buffer, state) =>
                {
                    state.Text.AsSpan(0, buffer.Length).CopyTo(buffer);
                    for (var j = state.FirstInvalid; j < buffer.Length; j++)
                    {
                        if (!char.IsSurrogate(buffer[j]))
                            continue;
                        if (j + 1 < buffer.Length && char.IsSurrogatePair(buffer[j], buffer[j + 1]))
                            j++;
                        else
                            buffer[j] = '\uFFFD';
                    }
                });
            }
        }

        return length == text.Length ? text : text[..length];
    }
}
