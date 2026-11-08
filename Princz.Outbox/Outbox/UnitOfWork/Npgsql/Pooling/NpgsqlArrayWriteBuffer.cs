using Microsoft.Extensions.ObjectPool;
using Npgsql;
using NpgsqlTypes;

namespace Princz.Outbox.Outbox.UnitOfWork.Npgsql;

internal sealed class NpgsqlArrayWriteBuffer : IDisposable
{
    private readonly List<Guid> _ids = new(16);
    private readonly List<DateTimeOffset> _timestamps = new(16);
    private readonly List<int> _types = new(16);
    private readonly List<ReadOnlyMemory<byte>> _contents = new(16);
    private readonly List<(int Offset, int Length)> _positions = new(16);

    // One reusable batch owns the insert and the COMMIT, so neither the parameters nor the batch are rebuilt per commit.
    private readonly NpgsqlBatch _batch = new();
    private readonly NpgsqlBatchCommand _commit = new("COMMIT");

    internal NpgsqlBatchCommand Insert { get; } = new("""
        INSERT INTO outbox.outbox_messages (id, occurred_on_utc, type_id, content)
        SELECT * FROM unnest($1::uuid[], $2::timestamptz[], $3::integer[], $4::bytea[])
        """);
    internal int Count => _ids.Count;
    internal bool CanRetain => _ids.Capacity <= 4096;

    internal NpgsqlArrayWriteBuffer()
    {
        Insert.Parameters.Add(new NpgsqlParameter<List<Guid>> { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, TypedValue = _ids });
        Insert.Parameters.Add(new NpgsqlParameter<List<DateTimeOffset>> { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.TimestampTz, TypedValue = _timestamps });
        Insert.Parameters.Add(new NpgsqlParameter<List<int>> { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Integer, TypedValue = _types });
        Insert.Parameters.Add(new NpgsqlParameter<List<ReadOnlyMemory<byte>>> { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bytea, TypedValue = _contents });
    }

    internal void Add(Guid id, DateTimeOffset timestamp, int typeId, int offset, int length)
    {
        _ids.Add(id);
        _timestamps.Add(timestamp);
        _types.Add(typeId);
        _positions.Add((offset, length));
    }

    /// <summary>
    /// Binds the reusable batch to this unit's connection and payloads. With <paramref name="commit"/>, one Sync covers the
    /// insert and the COMMIT, so a failed insert skips the COMMIT.
    /// </summary>
    internal NpgsqlBatch Bind(NpgsqlConnection connection, NpgsqlTransaction transaction, ReadOnlyMemory<byte> content, bool commit)
    {
        foreach (var (offset, length) in _positions)
            _contents.Add(content.Slice(offset, length));
        _batch.Connection = connection;
        _batch.Transaction = transaction;
        var commands = _batch.BatchCommands;
        commands.Clear();
        commands.Add(Insert);
        if (commit) commands.Add(_commit);
        return _batch;
    }

    internal void Reset()
    {
        _ids.Clear();
        _timestamps.Clear();
        _types.Clear();
        _positions.Clear();
        _contents.Clear(); // List.Clear releases every retained payload slice.
        _batch.Transaction = null;
        _batch.Connection = null;
    }

    public void Dispose() { Reset(); _batch.Dispose(); }
}

internal sealed class NpgsqlArrayWriteBufferPolicy : PooledObjectPolicy<NpgsqlArrayWriteBuffer>
{
    public override NpgsqlArrayWriteBuffer Create() => new();
    public override bool Return(NpgsqlArrayWriteBuffer value)
    {
        value.Reset();
        if (value.CanRetain) return true;
        value.Dispose();
        return false;
    }
}

