using System.Buffers;

namespace Princz.Outbox.Outbox.Storage;

internal static class OutboxErrorText
{
    private const int MaxLength = 4000;
    private static readonly SearchValues<char> Surrogates = SearchValues.Create(
        string.Create('\uDFFF' - '\uD800' + 1, '\uD800', static (range, first) =>
        {
            for (var i = 0; i < range.Length; i++)
                range[i] = (char)(first + i);
        }));

    /// <summary>
    /// PostgreSQL text rejects NUL and Npgsql rejects unpaired surrogates, which truncation can create.
    /// A rejected error would lose the failure outcome, so the message would never reach its retry limit.
    /// </summary>
    internal static string ForStorage(string error)
    {
        var text = error.Replace("\0", string.Empty);
        var length = Math.Min(text.Length, MaxLength);
        var span = text.AsSpan(0, length);
        var surrogate = span.IndexOfAny(Surrogates);
        if (surrogate >= 0)
        {
            for (var i = surrogate; i < span.Length; i++)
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
