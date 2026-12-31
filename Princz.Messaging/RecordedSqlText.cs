using System.Text;
using CommunityToolkit.Diagnostics;

namespace Princz.Messaging;

/// <summary>
/// Puts the SQL of an interpolated string together, and refuses a value where PostgreSQL would not read a parameter: it would take most
/// such texts and store <c>$1</c>, or another value. Runs once for each statement of the program.
/// </summary>
/// <remarks>It follows PostgreSQL's lexer as far as quotes, comments and names go. <c>standard_conforming_strings</c> is on, its default.</remarks>
internal static class RecordedSqlText
{
    /// <param name="parts">The literals of the interpolated string, and null for each value.</param>
    /// <exception cref="ArgumentException">A value stands inside a string, a quoted name or a comment, or touches a name or number.</exception>
    internal static string Build(string?[] parts)
    {
        var sql = new StringBuilder();
        // The text since the last value. The compiler can leave one text in two parts.
        var (hole, start) = (0, 0);
        for (var i = 0; i < parts.Length; i++)
        {
            if (parts[i] is { } text)
            {
                if (hole > 0 && sql.Length == start && text.Length > 0 && IsNamePart(text[0])) RefuseTouching();
                sql.Append(text);
                continue;
            }
            var before = sql.ToString(start, sql.Length - start);
            if (hole > 0 && before.Length == 0) RefuseTouching();
            if (!EndsOutsideQuotes(before))
                ThrowHelper.ThrowArgumentException("A value in braces is a parameter, so it cannot stand in a string, a quoted name or a comment. Leave the quotes out, or join texts with ||.");
            if (IsNamePart(before[^1])) RefuseTouching();
            sql.Append('$').Append(++hole);
            start = sql.Length;
        }
        return sql.ToString();
    }

    private static void RefuseTouching() =>
        ThrowHelper.ThrowArgumentException("A value in braces is a parameter, $1 in the text, so it cannot touch a name, a number, a $ or another value. A name of a table or column cannot be a value.");

    private static bool IsNameStart(char c) => char.IsAsciiLetter(c) || c is '_' or >= '\u0080';

    private static bool IsNamePart(char c) => IsNameStart(c) || char.IsAsciiDigit(c) || c == '$';

    // Whether a value after the text would be read as SQL. Everything that is open here is still open at the value, where it is refused, so
    // each text begins outside.
    private static bool EndsOutsideQuotes(string text)
    {
        // An E string goes on, with its backslashes, in the next string when only whitespace with a line break and -- comments are between.
        var (escapes, lineBreak) = (false, false);
        for (var i = 0; i < text.Length;)
        {
            var c = text[i];
            if (IsNamePart(c) && c != '$')
            {
                var start = i;
                while (i < text.Length && IsNamePart(text[i])) i++;
                escapes = i - start == 1 && c is 'e' or 'E' && i < text.Length && text[i] == '\'';
                lineBreak = escapes;
                continue;
            }
            var next = i + 1 < text.Length ? text[i + 1] : '\0';
            if (c == '-' && next == '-')
            {
                while (i < text.Length && text[i] is not ('\n' or '\r')) i++;
                if (i == text.Length) return false;
                continue;
            }
            if (char.IsWhiteSpace(c))
            {
                lineBreak |= c is '\n' or '\r';
                i++;
                continue;
            }
            var end = c switch
            {
                '\'' => EndOfQuote(text, i, escapes && lineBreak),
                '"' => EndOfQuote(text, i, backslashes: false),
                '/' when next == '*' => EndOfComment(text, i),
                '$' => EndOfDollar(text, i),
                _ => i + 1,
            };
            if (end < 0) return false;
            i = end;
            escapes = escapes && lineBreak && c == '\'';
            lineBreak = false;
        }
        return true;
    }

    // A doubled quote stands for one.
    private static int EndOfQuote(string text, int i, bool backslashes)
    {
        var quote = text[i++];
        for (; i < text.Length; i++)
        {
            if (backslashes && text[i] == '\\') i++;
            else if (text[i] == quote)
            {
                if (i + 1 >= text.Length || text[i + 1] != quote) return i + 1;
                i++;
            }
        }
        return -1;
    }

    // Comments of this kind can hold others.
    private static int EndOfComment(string text, int i)
    {
        var depth = 0;
        while (i + 1 < text.Length)
        {
            var step = (text[i], text[i + 1]) switch { ('/', '*') => 1, ('*', '/') => -1, _ => 0 };
            depth += step;
            i += step == 0 ? 1 : 2;
            if (depth == 0) return i;
        }
        return -1;
    }

    // $$…$$ or $tag$…$tag$; anything else, such as $1, is no quote.
    private static int EndOfDollar(string text, int i)
    {
        var tag = i + 1;
        if (tag < text.Length && IsNameStart(text[tag]))
            while (tag < text.Length && IsNamePart(text[tag]) && text[tag] != '$') tag++;
        if (tag == text.Length || text[tag] != '$') return i + 1;
        var delimiter = text[i..(tag + 1)];
        var end = text.IndexOf(delimiter, tag + 1, StringComparison.Ordinal);
        return end < 0 ? -1 : end + delimiter.Length;
    }
}
