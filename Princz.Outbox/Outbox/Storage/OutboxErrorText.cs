namespace Princz.Outbox;

internal static class OutboxErrorText
{
    /// <summary>The longest <c>error</c> stored on a row, in characters. Every retry rewrites the state row, so the text stays
    /// short enough not to be TOASTed; the full exception goes to the log only.</summary>
    internal const int MaxLength = 2048;

    /// <summary>What a failed publish stores: <c>"{exception type}: {message}"</c>, capped at <see cref="MaxLength"/>.</summary>
    internal static string Describe(Exception error) => Describe(string.Empty, error);

    /// <summary>
    /// <paramref name="prefix"/>, then <see cref="Describe(Exception)"/>'s text, capped at <see cref="MaxLength"/> in one string:
    /// adding a prefix to a capped text would pass the cap and cost a second cut when it is stored.
    /// </summary>
    internal static string Describe(string prefix, Exception error)
    {
        var type = error.GetType().FullName ?? string.Empty;
        // A third-party Message override may return null.
        var message = error.Message ?? string.Empty;
        var total = (long)prefix.Length + type.Length + 2 + message.Length;
        if (total <= MaxLength) return string.Concat(prefix, type, ": ", message);
        // One string, cut while it is made: a long message is not formatted whole first.
        return string.Create(MaxLength, (Prefix: prefix, Type: type, Message: message), static (buffer, state) =>
        {
            var written = Append(buffer, 0, state.Prefix);
            written = Append(buffer, written, state.Type);
            written = Append(buffer, written, ": ");
            Append(buffer, written, state.Message);
        });
    }

    /// <summary>
    /// What a result that is not stored carries: the exception's type name, which the runtime already holds, so building the
    /// result allocates nothing. The dispatcher drops the text of an interruption not republished alone, which can occur once per message in flight.
    /// </summary>
    internal static string NameOf(Exception error) => error.GetType().FullName ?? error.GetType().Name;

    private static int Append(Span<char> buffer, int at, string text)
    {
        var count = Math.Min(text.Length, buffer.Length - at);
        text.AsSpan(0, count).CopyTo(buffer[at..]);
        return at + count;
    }

    /// <summary>A transport's own error text, cut to <see cref="MaxLength"/>.</summary>
    internal static string Cap(string text) => text.Length > MaxLength ? text[..MaxLength] : text;

    /// <summary>
    /// PostgreSQL text rejects NUL and Npgsql rejects unpaired surrogates, which truncation can create.
    /// A rejected error would lose the failure outcome, so the message would never reach its retry limit.
    /// </summary>
    internal static string ForStorage(string error)
    {
        var window = error.AsSpan(0, Math.Min(error.Length, MaxLength));
        // Only the chars that can be kept are looked at: a NUL past them cannot change the result.
        var at = NextSuspect(window);
        while (at >= 0)
        {
            // Only a well-formed pair inside the window keeps the fast path; a NUL, a lone half, or a pair the cut splits does not.
            if (!char.IsHighSurrogate(window[at]) || at + 1 >= window.Length || !char.IsLowSurrogate(window[at + 1]))
                return Repair(error, at);
            at += 2;
            var next = NextSuspect(window[at..]);
            at = next < 0 ? -1 : at + next;
        }
        return window.Length == error.Length ? error : error[..MaxLength];
    }

    /// <summary>The first NUL or surrogate, or -1.</summary>
    private static int NextSuspect(ReadOnlySpan<char> text)
    {
        // One range scan for both: everything from U+0001 to U+D7FF (ASCII, Latin, Cyrillic, CJK...) is safe.
        var at = text.IndexOfAnyExceptInRange('\u0001', '\uD7FF');
        if (at < 0 || text[at] < '\uE000') return at;
        // A char at U+E000 or above (private use, fullwidth forms, U+FFFD) is safe too; two exact scans then go on from it
        // rather than one stop per such char.
        var rest = text[at..];
        var nul = rest.IndexOf('\0');
        var half = rest.IndexOfAnyInRange('\uD800', '\uDFFF');
        var first = nul < 0 ? half : half < 0 ? nul : Math.Min(nul, half);
        return first < 0 ? -1 : at + first;
    }

    // Rare. The chars before `from` hold no NUL and only whole pairs, so they are kept as they are. From there NULs are dropped,
    // chars from past the first MaxLength move up as they make room, and only then are lone halves replaced: halves a NUL kept
    // apart join into one pair, as Replace-then-check did, and a pair the cut splits becomes U+FFFD.
    private static string Repair(string error, int from)
    {
        var rest = error.AsSpan(from);
        var length = from;
        while (length < MaxLength)
        {
            var want = Math.Min(rest.Length, MaxLength - length);
            var nul = rest[..want].IndexOf('\0');
            if (nul < 0) { length += want; break; }
            length += nul;
            rest = rest[(nul + 1)..];
        }
        return string.Create(length, (Error: error, From: from), static (buffer, state) =>
        {
            state.Error.AsSpan(0, state.From).CopyTo(buffer);
            var rest = state.Error.AsSpan(state.From);
            var filled = state.From;
            while (filled < buffer.Length)
            {
                var want = buffer.Length - filled;
                var nul = rest[..want].IndexOf('\0');
                if (nul < 0) { rest[..want].CopyTo(buffer[filled..]); break; }
                rest[..nul].CopyTo(buffer[filled..]);
                filled += nul;
                rest = rest[(nul + 1)..];
            }
            for (var j = state.From; j < buffer.Length; )
            {
                var next = buffer[j..].IndexOfAnyInRange('\uD800', '\uDFFF');
                if (next < 0) break;
                j += next;
                if (j + 1 < buffer.Length && char.IsSurrogatePair(buffer[j], buffer[j + 1])) j += 2;
                else buffer[j++] = '\uFFFD';
            }
        });
    }
}
