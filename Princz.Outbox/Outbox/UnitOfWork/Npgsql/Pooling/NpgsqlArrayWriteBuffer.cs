using Npgsql;
using NpgsqlTypes;
using Princz.Outbox.Utils;

namespace Princz.Outbox.Outbox.UnitOfWork.Npgsql;

/// <summary>
/// The Array writer's value lists and its insert command, pooled per provider. It holds a connection only while a unit of
/// work commits; <see cref="NpgsqlPreparation"/> prepares the bound command on that connection.
/// </summary>
internal sealed class NpgsqlArrayWriteBuffer : IPooledResettable
{
    internal const string InsertSql = """
        INSERT INTO outbox.outbox_messages (id, occurred_on_utc, type_id, content)
        SELECT * FROM unnest(@ids::uuid[], @occurred::timestamptz[], @types::integer[], @contents::bytea[])
        """;

    private readonly List<Guid> _ids = new(16);
    private readonly List<DateTimeOffset> _timestamps = new(16);
    private readonly List<int> _types = new(16);
    private readonly List<ReadOnlyMemory<byte>> _contents = new(16);
    private readonly List<(int Offset, int Length)> _positions = new(16);

    // Two shapes, built on first use: the insert alone, and the insert with the statement that ends the transaction in the
    // same round trip. A provider uses only one. One multi-statement command, not a batch: a pooled prepared batch command
    // cannot move to another connection.
    private NpgsqlCommand? _insert, _insertAndEnd;
    private NpgsqlCommand? _bound;

    internal int Count => _ids.Count;

    // A parameter belongs to one command, so each shape has its own; both share the value lists.
    private NpgsqlCommand Create(string sql) => new(sql)
    {
        Parameters =
        {
            new NpgsqlParameter<List<Guid>>("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { TypedValue = _ids },
            new NpgsqlParameter<List<DateTimeOffset>>("occurred", NpgsqlDbType.Array | NpgsqlDbType.TimestampTz) { TypedValue = _timestamps },
            new NpgsqlParameter<List<int>>("types", NpgsqlDbType.Array | NpgsqlDbType.Integer) { TypedValue = _types },
            new NpgsqlParameter<List<ReadOnlyMemory<byte>>>("contents", NpgsqlDbType.Array | NpgsqlDbType.Bytea) { TypedValue = _contents },
        }
    };

    internal void Add(Guid id, DateTimeOffset timestamp, int typeId, int offset, int length)
    {
        _ids.Add(id);
        _timestamps.Add(timestamp);
        _types.Add(typeId);
        _positions.Add((offset, length));
    }

    /// <summary>
    /// Binds the insert to this unit's connection and payloads. With <paramref name="end"/>, one Sync covers the insert and
    /// the COMMIT, so a failed insert skips the COMMIT.
    /// </summary>
    internal NpgsqlCommand Bind(NpgsqlConnection connection, NpgsqlTransaction transaction, ReadOnlyMemory<byte> content, bool end)
    {
        foreach (var (offset, length) in _positions)
            _contents.Add(content.Slice(offset, length));
        _bound = end ? _insertAndEnd ??= Create($"{InsertSql};\nCOMMIT") : _insert ??= Create(InsertSql);
        return _bound.Bind(connection, transaction);
    }

    public bool TryReset()
    {
        _ids.Clear();
        _timestamps.Clear();
        _types.Clear();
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
