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

    internal NpgsqlCommand Command { get; } = new("""
        INSERT INTO outbox.outbox_messages (id, occurred_on_utc, type_id, content)
        SELECT * FROM unnest($1::uuid[], $2::timestamptz[], $3::integer[], $4::bytea[])
        """);
    internal int Count => _ids.Count;
    internal bool CanRetain => _ids.Capacity <= 4096;

    internal NpgsqlArrayWriteBuffer()
    {
        Command.Parameters.Add(new NpgsqlParameter<List<Guid>> { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid });
        Command.Parameters.Add(new NpgsqlParameter<List<DateTimeOffset>> { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.TimestampTz });
        Command.Parameters.Add(new NpgsqlParameter<List<int>> { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Integer });
        Command.Parameters.Add(new NpgsqlParameter<List<ReadOnlyMemory<byte>>> { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bytea });
    }

    internal void Add(Guid id, DateTimeOffset timestamp, int typeId, int offset, int length)
    {
        _ids.Add(id);
        _timestamps.Add(timestamp);
        _types.Add(typeId);
        _positions.Add((offset, length));
    }

    internal void Bind(NpgsqlConnection connection, NpgsqlTransaction transaction, ReadOnlyMemory<byte> content)
    {
        Command.Connection = connection;
        Command.Transaction = transaction;
        foreach (var (offset, length) in _positions)
            _contents.Add(content.Slice(offset, length));
        ((NpgsqlParameter<List<Guid>>)Command.Parameters[0]).TypedValue = _ids;
        ((NpgsqlParameter<List<DateTimeOffset>>)Command.Parameters[1]).TypedValue = _timestamps;
        ((NpgsqlParameter<List<int>>)Command.Parameters[2]).TypedValue = _types;
        ((NpgsqlParameter<List<ReadOnlyMemory<byte>>>)Command.Parameters[3]).TypedValue = _contents;
    }

    /// <summary>One Sync covers both commands, so a failed insert skips the COMMIT.</summary>
    internal NpgsqlBatch CreateCommitBatch(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        var batch = new NpgsqlBatch(connection, transaction);
        var insert = new NpgsqlBatchCommand(Command.CommandText);
        foreach (NpgsqlParameter parameter in Command.Parameters) insert.Parameters.Add(parameter.Clone());
        batch.BatchCommands.Add(insert);
        batch.BatchCommands.Add(new NpgsqlBatchCommand("COMMIT"));
        return batch;
    }

    internal void Reset()
    {
        _ids.Clear();
        _timestamps.Clear();
        _types.Clear();
        _positions.Clear();
        _contents.Clear(); // List.Clear releases every retained payload slice.
        ((NpgsqlParameter<List<Guid>>)Command.Parameters[0]).TypedValue = null!;
        ((NpgsqlParameter<List<DateTimeOffset>>)Command.Parameters[1]).TypedValue = null!;
        ((NpgsqlParameter<List<int>>)Command.Parameters[2]).TypedValue = null!;
        ((NpgsqlParameter<List<ReadOnlyMemory<byte>>>)Command.Parameters[3]).TypedValue = null!;
        Command.Transaction = null;
        Command.Connection = null;
    }

    public void Dispose() { Reset(); Command.Dispose(); }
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

