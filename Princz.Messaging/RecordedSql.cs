using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text;
using CommunityToolkit.Diagnostics;
using Npgsql;

namespace Princz.Messaging;

/// <summary>The interpolated string of <see cref="MessageContext.Execute"/>. The compiler makes it; do not use it yourself.</summary>
[InterpolatedStringHandler]
[EditorBrowsable(EditorBrowsableState.Never)]
public ref struct RecordedSql
{
    private readonly RecordedSqlPool _pool;
    private readonly int _literalLength;
    private readonly int _holes;
    private RecordedSqlPool.Shape? _shape;
    private RecordedSqlPool.Pooled? _pooled;
    // The known text that agrees with every part so far, or null while a new one is put together.
    private RecordedSqlPool.Text? _text;
    private List<string?>? _parts;
    private int _part;
    private int _hole;

    public RecordedSql(int literalLength, int formattedCount, MessageContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _pool = context.Pool;
        _literalLength = literalLength;
        _holes = formattedCount;
    }

    public void AppendLiteral(string value)
    {
        if (_shape is null)
        {
            _shape = _pool.ShapeOf(value, _literalLength, _holes);
            _pooled = _shape.Rent();
            _text = _shape.Texts.Count > 0 ? _shape.Texts[0] : null;
            if (_text is null) _parts = [];
        }
        Next(value);
    }

    /// <summary>A value in braces. It has no overload with a format or an alignment, because the value is not text.</summary>
    public void AppendFormatted<T>(T value)
    {
        if (_pooled is null)
            ThrowHelper.ThrowArgumentException("A recorded statement begins with INSERT, UPDATE, DELETE, MERGE, SELECT or WITH, not with a value.");
        Next(null);
        _pooled.Set(_hole++, value);
    }

    // Null stands for a value.
    private void Next(string? part)
    {
        if (_text is not null && _text.Parts[_part] != part) Diverge(part);
        _parts?.Add(part);
        _part++;
    }

    // Another call has the same first part, length and number of values. Its commands fit this one as well; only the text differs.
    private void Diverge(string? part)
    {
        var known = _text!.Parts.AsSpan(0, _part);
        foreach (var text in _shape!.Texts)
        {
            if (text.Parts[_part] != part || !known.SequenceEqual(text.Parts.AsSpan(0, _part))) continue;
            _text = text;
            return;
        }
        _parts = [.. known];
        _text = null;
    }

    internal NpgsqlBatchCommand Record(bool one)
    {
        if (_shape is null || _pooled is null)
            return ThrowHelper.ThrowArgumentException<NpgsqlBatchCommand>("The statement is empty.");
        if (_text is null) _shape.Texts.Add(_text = new([.. _parts!]));
        _pooled.Command.CommandText = one ? _text.OneSql : _text.Sql;
        _pooled.One = one;
        _pool.Used.Add(_pooled);
        return _pooled.Command;
    }
}

/// <summary>
/// The statements of one worker, by the parts of their interpolated strings, and their commands. The parts are constants of the
/// program, so the pool grows to a fixed size. Not thread-safe.
/// </summary>
internal sealed class RecordedSqlPool
{
    private readonly Dictionary<(string First, int Length, int Holes), Shape> _shapes = [];

    /// <summary>The commands that were recorded since the last <see cref="Return"/>.</summary>
    internal List<Pooled> Used { get; } = new(16);

    internal Shape ShapeOf(string first, int length, int holes)
    {
        if (!_shapes.TryGetValue((first, length, holes), out var shape)) _shapes[(first, length, holes)] = shape = new();
        return shape;
    }

    /// <summary>Whether <paramref name="command"/> came from <see cref="MessageContext.ExecuteOne"/>.</summary>
    internal bool IsOne(NpgsqlBatchCommand? command)
    {
        foreach (var used in Used)
            if (ReferenceEquals(used.Command, command)) return used.One;
        return false;
    }

    /// <summary>Takes the used commands back, without their values. After an error of Npgsql itself they are dropped instead,
    /// because it can leave them marked as being prepared (<c>NpgsqlRecordedBatch</c>).</summary>
    internal void Return(bool reusable)
    {
        if (reusable)
            foreach (var used in Used) used.Return();
        Used.Clear();
    }

    /// <summary>The texts that share their first part, length and number of values, and commands that fit each of them.</summary>
    internal sealed class Shape
    {
        private readonly Stack<Pooled> _free = new();

        internal List<Text> Texts { get; } = new(1);

        internal Pooled Rent() => _free.TryPop(out var pooled) ? pooled : new(this);

        internal void Return(Pooled pooled) => _free.Push(pooled);
    }

    internal sealed class Text(string?[] parts)
    {
        internal string?[] Parts { get; } = parts;

        internal string Sql { get; } = Build(parts);

        // The affected rows are known only after the commit, so PostgreSQL checks them: 22012 ends the transaction.
        internal string OneSql => field ??= $"WITH changed AS ({Sql}\nRETURNING 1) SELECT 1 / CASE WHEN count(*) = 1 THEN 1 ELSE 0 END FROM changed";

        private static string Build(string?[] parts)
        {
            var sql = new StringBuilder();
            var (hole, inside) = (0, '\0');
            foreach (var part in parts)
            {
                if (part is null)
                {
                    // PostgreSQL would take it, and store the text $1.
                    if (inside == '\'') ThrowHelper.ThrowArgumentException("A value in braces is a parameter, so it cannot stand between quotes. Leave the quotes out, or join texts with ||.");
                    sql.Append('$').Append(++hole);
                }
                else
                {
                    inside = Scan(part, inside);
                    sql.Append(part);
                }
            }
            return sql.ToString();
        }

        // What the text ends in: ' a string, " a name, - a comment to the end of the line, * a comment, or 0. A doubled quote closes and
        // opens again.
        private static char Scan(string text, char inside)
        {
            for (var i = 0; i < text.Length; i++)
            {
                var next = i + 1 < text.Length ? text[i + 1] : '\0';
                inside = (inside, text[i]) switch
                {
                    ('\0', '\'' or '"') => text[i],
                    ('\0', '-') when next == '-' => '-',
                    ('\0', '/') when next == '*' => '*',
                    ('-', '\n') or ('\'', '\'') or ('"', '"') => '\0',
                    ('*', '*') when next == '/' => '\0',
                    _ => inside,
                };
            }
            return inside;
        }
    }

    internal sealed class Pooled(Shape shape)
    {
        // How to drop a value that is or holds a reference; null for the others. The pool lives long and must not keep messages alive.
        private readonly List<Action<NpgsqlParameter>?> _clear = [];

        internal NpgsqlBatchCommand Command { get; } = new();

        internal bool One { get; set; }

        internal void Set<T>(int index, T value)
        {
            var parameters = Command.Parameters;
            if (index < parameters.Count && parameters[index] is NpgsqlParameter<T> known)
            {
                known.TypedValue = value;
                return;
            }
            var parameter = new NpgsqlParameter<T> { TypedValue = value };
            var clear = RuntimeHelpers.IsReferenceOrContainsReferences<T>() ? Clearing<T>.Clear : null;
            if (index < parameters.Count)
            {
                parameters[index] = parameter;
                _clear[index] = clear;
                return;
            }
            parameters.Add(parameter);
            _clear.Add(clear);
        }

        internal void Return()
        {
            for (var i = 0; i < _clear.Count; i++) _clear[i]?.Invoke(Command.Parameters[i]);
            shape.Return(this);
        }

        private static class Clearing<T>
        {
            internal static readonly Action<NpgsqlParameter> Clear = static parameter => ((NpgsqlParameter<T>)parameter).TypedValue = default;
        }
    }
}
