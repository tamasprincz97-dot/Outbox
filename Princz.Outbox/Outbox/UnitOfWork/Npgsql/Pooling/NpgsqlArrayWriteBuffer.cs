using Npgsql;
using NpgsqlTypes;
using Princz.Outbox.Outbox.Storage;
using Princz.Outbox.Serialization;
using Princz.Outbox.Utils;

namespace Princz.Outbox.Outbox.UnitOfWork.Npgsql;

/// <summary>
/// The Array writer's value lists and its insert command, pooled per provider. It holds a connection only while a unit of
/// work commits; <see cref="NpgsqlPreparation"/> prepares the bound command on that connection.
/// </summary>
internal sealed class NpgsqlArrayWriteBuffer(OutboxLayoutSql sql, string? notifySql = null) : IPooledResettable
{
    // The layout's UNNEST insert, and the NOTIFY when listeners are woken: one multi-statement command either way, also
    // with the COMMIT.
    private readonly string _insertSql = notifySql is null ? sql.InsertUnnest : $"{sql.InsertUnnest};\n{notifySql}";

    private readonly List<Guid> _ids = new(16);
    private readonly List<int> _types = new(16);
    private readonly List<short> _encodings = new(16);
    // Null elements for untraced or uncorrelated rows: adding one allocates nothing once the list has grown.
    private readonly List<string?> _traceParents = new(16);
    private readonly List<Guid?> _correlations = new(16);
    private readonly List<ReadOnlyMemory<byte>> _contents = new(16);
    private readonly List<(int Offset, int Length)> _positions = new(16);

    // Two shapes, built on first use: the insert alone, and the insert with the statement that ends the transaction in the
    // same round trip. A provider uses only one. One multi-statement command, not a batch: a pooled prepared batch command
    // cannot move to another connection.
    private NpgsqlCommand? _insert, _insertAndEnd;
    private NpgsqlCommand? _bound;

    internal int Count => _ids.Count;

    private const int FormatParameter = 3;

    // A parameter belongs to one command, so each shape has its own; both share the value lists.
    private NpgsqlCommand Create(string sql) => new(sql)
    {
        Parameters =
        {
            new NpgsqlParameter<List<Guid>>("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { TypedValue = _ids },
            new NpgsqlParameter<List<int>>("types", NpgsqlDbType.Array | NpgsqlDbType.Integer) { TypedValue = _types },
            new NpgsqlParameter<List<short>>("encodings", NpgsqlDbType.Array | NpgsqlDbType.Smallint) { TypedValue = _encodings },
            // Constant per serializer, so one value for the whole statement; set by Bind.
            new NpgsqlParameter<short>("format", NpgsqlDbType.Smallint),
            new NpgsqlParameter<List<string?>>("traceparents", NpgsqlDbType.Array | NpgsqlDbType.Text) { TypedValue = _traceParents },
            new NpgsqlParameter<List<Guid?>>("correlations", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { TypedValue = _correlations },
            new NpgsqlParameter<List<ReadOnlyMemory<byte>>>("contents", NpgsqlDbType.Array | NpgsqlDbType.Bytea) { TypedValue = _contents },
        }
    };

    internal void Add(Guid id, int typeId, int offset, int length, OutboxContentEncoding encoding,
        string? traceParent = null, Guid? correlationId = null)
    {
        _ids.Add(id);
        _types.Add(typeId);
        _encodings.Add((short)encoding);
        _traceParents.Add(traceParent);
        _correlations.Add(correlationId);
        _positions.Add((offset, length));
    }

    /// <summary>
    /// Binds the insert to this unit's connection and payloads. With <paramref name="end"/>, one Sync covers the insert and
    /// the COMMIT, so a failed insert skips the COMMIT.
    /// </summary>
    internal NpgsqlCommand Bind(NpgsqlConnection connection, NpgsqlTransaction transaction, ReadOnlyMemory<byte> content,
        OutboxContentFormat format, bool end)
    {
        foreach (var (offset, length) in _positions)
            _contents.Add(content.Slice(offset, length));
        _bound = end ? _insertAndEnd ??= Create($"{_insertSql};\nCOMMIT") : _insert ??= Create(_insertSql);
        ((NpgsqlParameter<short>)_bound.Parameters[FormatParameter]).TypedValue = (short)format;
        return _bound.Bind(connection, transaction);
    }

    public bool TryReset()
    {
        _ids.Clear();
        _types.Clear();
        _encodings.Clear();
        _traceParents.Clear();
        _correlations.Clear();
        _positions.Clear();
        _contents.Clear(); // List.Clear releases every retained payload slice.
        _bound?.Unbind();
        _bound = null;
        return _ids.Capacity <= 4096;
    }

    public void Dispose()
    {
        TryReset();
        _insert?.Dispose();
        _insertAndEnd?.Dispose();
    }
}
