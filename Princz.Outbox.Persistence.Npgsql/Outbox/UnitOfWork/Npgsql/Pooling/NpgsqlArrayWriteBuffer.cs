using System.Buffers;
using System.Runtime.InteropServices;
using DotNext.Buffers;
using Npgsql;
using NpgsqlTypes;

namespace Princz.Outbox.Persistence.Npgsql;

/// <summary>
/// The Array writer's value lists, payload buffer and insert command, pooled per provider. It holds a connection only while
/// a unit of work commits; <see cref="NpgsqlPreparation"/> prepares the bound command on that connection.
/// </summary>
internal sealed class NpgsqlArrayWriteBuffer(OutboxLayoutSql sql) : IPooledResettable
{
    /// <summary>The unit's serialized payloads. A reset hands its array back to the shared pool, as disposing a writer did.</summary>
    internal PoolingArrayBufferWriter<byte> Payload { get; } = new(ArrayPool<byte>.Shared);

    private readonly List<Guid> _ids = new(16);
    private readonly List<int> _types = new(16);
    private readonly List<short> _encodings = new(16);
    private readonly List<short> _formats = new(16);
    // Null elements for rows without a trace, metadata or correlation: adding one allocates nothing once the list has grown.
    private readonly List<string?> _traceParents = new(16);
    private readonly List<string?> _metadata = new(16);
    private readonly List<Guid?> _correlations = new(16);
    private readonly List<ReadOnlyMemory<byte>> _contents = new(16);
    private readonly List<(int Offset, int Length)> _positions = new(16);

    // Two shapes, built on first use: the insert alone, and the insert with the statement that ends the transaction in the
    // same round trip. A provider uses only one. The insert alone has positional parameters, so moving it to another
    // connection finds that connection's statement; Npgsql re-parses named ones into a new SQL string on every move. The
    // two-statement shape keeps named parameters, which positional ones cannot replace across two statements.
    // Each shape has a twin with a format per row, for a commit whose rows differ in format (per-type serializers). A
    // commit with one format, which is every commit without per-type serializers, sends the scalar shape as before.
    private NpgsqlCommand? _insert, _insertAndEnd, _insertFormats, _insertFormatsAndEnd;
    // The one-line call's insert, which commits by itself and leaves a stored id alone.
    private NpgsqlCommand? _insertIfAbsent;
    private NpgsqlCommand? _schedule, _cancel;
    private NpgsqlCommand? _bound;
    // The insert of a recorded batch, which drops its prepared statement before every send (NpgsqlRecordedBatch).
    private NpgsqlBatchCommand? _recorded, _recordedFormats;
    // For one row: Npgsql allocates about 90 B for each array that it writes, 0.6 KB for this insert.
    private NpgsqlBatchWriteBuffer.Insert? _recordedRow, _row;
    private NpgsqlCommand? _insertRow; // with the parameters of _row

    internal int Count => _ids.Count;

    private const int FormatParameter = 3;

    // A parameter belongs to one command, so each shape has its own; all share the value lists.
    private NpgsqlCommand Create(string sql, bool named, bool perRowFormat)
    {
        var command = new NpgsqlCommand(sql);
        AddParameters(command.Parameters, named, perRowFormat);
        return command;
    }

    // Unnamed parameters are positional, in this order ($1 to $8).
    private void AddParameters(NpgsqlParameterCollection parameters, bool named, bool perRowFormat)
    {
        parameters.Add(new NpgsqlParameter<List<Guid>>(named ? "ids" : "", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { TypedValue = _ids });
        parameters.Add(new NpgsqlParameter<List<int>>(named ? "types" : "", NpgsqlDbType.Array | NpgsqlDbType.Integer) { TypedValue = _types });
        parameters.Add(new NpgsqlParameter<List<short>>(named ? "encodings" : "", NpgsqlDbType.Array | NpgsqlDbType.Smallint) { TypedValue = _encodings });
        // One value for the whole statement, set by Renew, unless the rows differ in format.
        parameters.Add(perRowFormat
            ? new NpgsqlParameter<List<short>>(named ? "formats" : "", NpgsqlDbType.Array | NpgsqlDbType.Smallint) { TypedValue = _formats }
            : new NpgsqlParameter<short>(named ? "format" : "", NpgsqlDbType.Smallint));
        parameters.Add(new NpgsqlParameter<List<string?>>(named ? "traceparents" : "", NpgsqlDbType.Array | NpgsqlDbType.Text) { TypedValue = _traceParents });
        parameters.Add(new NpgsqlParameter<List<Guid?>>(named ? "correlations" : "", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { TypedValue = _correlations });
        parameters.Add(new NpgsqlParameter<List<ReadOnlyMemory<byte>>>(named ? "contents" : "", NpgsqlDbType.Array | NpgsqlDbType.Bytea) { TypedValue = _contents });
        parameters.Add(new NpgsqlParameter<List<string?>>(named ? "metadata" : "", NpgsqlDbType.Array | NpgsqlDbType.Text) { TypedValue = _metadata });
    }

    internal void Add(Guid id, int typeId, int offset, int length, OutboxContentEncoding encoding, OutboxContentFormat format,
        string? traceParent = null, Guid? correlationId = null, string? metadata = null)
    {
        _ids.Add(id);
        _types.Add(typeId);
        _encodings.Add((short)encoding);
        _formats.Add((short)format);
        _traceParents.Add(traceParent);
        _metadata.Add(metadata);
        _correlations.Add(correlationId);
        _positions.Add((offset, length));
    }

    /// <summary>
    /// Binds the insert to this unit's connection and payloads. With <paramref name="end"/>, one Sync covers the insert and
    /// the COMMIT, so a failed insert skips the COMMIT. One row without it has a statement of its own.
    /// </summary>
    internal NpgsqlCommand Bind(NpgsqlConnection connection, NpgsqlTransaction transaction, ReadOnlyMemory<byte> content, bool end)
    {
        if (Count == 1 && !end)
        {
            _bound = _insertRow ??= new(sql.Insert);
            FillRow(_row ??= new(_bound.Parameters), content);
            return _bound.Bind(connection, transaction);
        }
        if (!Fill(content))
        {
            _bound = end
                ? _insertAndEnd ??= Create($"{sql.InsertUnnest};\nCOMMIT", named: true, perRowFormat: false)
                : _insert ??= Create(sql.InsertUnnestPositional, named: false, perRowFormat: false);
        }
        else
        {
            _bound = end
                ? _insertFormatsAndEnd ??= Create($"{sql.InsertUnnestFormats};\nCOMMIT", named: true, perRowFormat: true)
                : _insertFormats ??= Create(sql.InsertUnnestFormatsPositional, named: false, perRowFormat: true);
        }
        Renew(_bound.Parameters);
        return _bound.Bind(connection, transaction);
    }

    /// <summary>
    /// Binds the insert of the buffer's one message for the one-line call: without a transaction, so that PostgreSQL commits it
    /// by itself, and without effect when the id is stored.
    /// </summary>
    internal NpgsqlCommand BindInsertIfAbsent(NpgsqlConnection connection)
    {
        Fill(Payload.WrittenMemory);
        _bound = _insertIfAbsent ??= Create(sql.InsertIfAbsent, named: false, perRowFormat: false);
        Renew(_bound.Parameters);
        return _bound.Bind(connection, null);
    }

    /// <summary>The insert of a scheduled message, without its values.</summary>
    internal NpgsqlCommand BindSchedule(NpgsqlConnection connection, NpgsqlTransaction transaction) =>
        BindUnprepared(_schedule ??= new(sql.Schedule.Insert), connection, transaction);

    /// <summary>The delete of a scheduled message.</summary>
    internal NpgsqlCommand BindCancel(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid id)
    {
        NpgsqlOutboxWriter.Set((_cancel ??= new(sql.Schedule.Cancel)).Parameters, 0, NpgsqlDbType.Uuid, id);
        return BindUnprepared(_cancel, connection, transaction);
    }

    // The library does not prepare these, but Npgsql may. Setting the text again makes it look for the statement on this connection, as
    // for a new command.
    private NpgsqlCommand BindUnprepared(NpgsqlCommand command, NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
#pragma warning disable S1656 // Deliberate: the setter is what drops the prepared statement.
        command.CommandText = command.CommandText;
#pragma warning restore S1656
        return _bound = command.Bind(connection, transaction);
    }

    /// <summary>After an error: Npgsql can leave the command marked as being prepared (<see cref="NpgsqlRecordedBatch"/>).</summary>
    internal void DropSchedule() => _schedule = _cancel = null;

    /// <summary>The columns of the buffer's one message that the one-line call compares with a stored row.</summary>
    internal (int TypeId, OutboxContentFormat Format, OutboxContentEncoding Encoding, ReadOnlyMemory<byte> Content, string? Metadata) Single =>
        (_types[0], (OutboxContentFormat)_formats[0], (OutboxContentEncoding)_encodings[0], Payload.WrittenMemory, _metadata[0]);

    /// <summary>
    /// The positional insert as a batch command over this unit's payloads, for a batch that runs a business command first.
    /// It is built for each commit: a pooled one would keep the statement of the connection it last ran on, and would have
    /// to be reset before every commit, as <see cref="NpgsqlBatchWriteBuffer"/> does. The buffer keeps no reference to it.
    /// </summary>
    internal NpgsqlBatchCommand BindBatchCommand(ReadOnlyMemory<byte> content)
    {
        var perRowFormat = Fill(content);
        var command = CreateBatchCommand(perRowFormat);
        Renew(command.Parameters);
        return command;
    }

    /// <summary>The positional insert of the rows that are left, for a recorded batch. It may be bound again after rows have left.</summary>
    internal NpgsqlBatchCommand BindRecorded()
    {
        if (Count == 1) return BindRecordedRow();
        _contents.Clear();
        var command = Fill(Payload.WrittenMemory)
            ? _recordedFormats ??= CreateBatchCommand(perRowFormat: true)
            : _recorded ??= CreateBatchCommand(perRowFormat: false);
        Renew(command.Parameters);
        return command;
    }

    private NpgsqlBatchCommand BindRecordedRow()
    {
        var row = _recordedRow ??= new(sql.Insert);
        FillRow(row, Payload.WrittenMemory);
        return row.Command;
    }

    private void FillRow(in NpgsqlBatchWriteBuffer.Insert row, ReadOnlyMemory<byte> content)
    {
        var (offset, length) = _positions[0];
        row.Id.TypedValue = _ids[0];
        row.Type.TypedValue = _types[0];
        row.Format.TypedValue = _formats[0];
        row.Encoding.TypedValue = _encodings[0];
        row.Correlation.TypedValue = _correlations[0];
        row.TraceParent.TypedValue = _traceParents[0];
        row.Content.TypedValue = content.Slice(offset, length);
        row.Metadata.TypedValue = _metadata[0];
    }

    private NpgsqlBatchCommand CreateBatchCommand(bool perRowFormat)
    {
        var command = new NpgsqlBatchCommand(perRowFormat ? sql.InsertUnnestFormatsPositional : sql.InsertUnnestPositional);
        AddParameters(command.Parameters, named: false, perRowFormat);
        return command;
    }

    /// <summary>Takes rows out. Their payload bytes stay until the reset.</summary>
    internal void RemoveRange(int index, int count)
    {
        _ids.RemoveRange(index, count);
        _types.RemoveRange(index, count);
        _encodings.RemoveRange(index, count);
        _formats.RemoveRange(index, count);
        _traceParents.RemoveRange(index, count);
        _metadata.RemoveRange(index, count);
        _correlations.RemoveRange(index, count);
        _positions.RemoveRange(index, count);
    }

    /// <summary>One row with a copy of its payload.</summary>
    internal readonly record struct Row(Guid Id, int TypeId, OutboxContentFormat Format, OutboxContentEncoding Encoding, Guid? CorrelationId,
        string? Metadata, byte[] Content);

    /// <summary>Copies the rows, for a test of a handler.</summary>
    internal Row[] CopyRows()
    {
        var rows = new Row[Count];
        for (var i = 0; i < rows.Length; i++)
        {
            var (offset, length) = _positions[i];
            rows[i] = new(_ids[i], _types[i], (OutboxContentFormat)_formats[i], (OutboxContentEncoding)_encodings[i], _correlations[i], _metadata[i],
                Payload.WrittenMemory.Slice(offset, length).ToArray());
        }
        return rows;
    }

    /// <summary>Slices the payloads out of <paramref name="content"/>; true when the rows differ in format.</summary>
    private bool Fill(ReadOnlyMemory<byte> content)
    {
        foreach (var (offset, length) in _positions)
            _contents.Add(content.Slice(offset, length));
        var formats = CollectionsMarshal.AsSpan(_formats);
        return formats.Length > 0 && formats.ContainsAnyExcept(formats[0]);
    }

    private void Renew(NpgsqlParameterCollection parameters)
    {
        parameters.MeasureListsAgain();
        if (parameters[FormatParameter] is NpgsqlParameter<short> format) format.TypedValue = _formats.Count == 0 ? default : _formats[0];
    }

    public bool TryReset()
    {
        _ids.Clear();
        _types.Clear();
        _encodings.Clear();
        _formats.Clear();
        _traceParents.Clear();
        _metadata.Clear();
        _correlations.Clear();
        _positions.Clear();
        _contents.Clear(); // List.Clear releases every retained payload slice.
        _recordedRow?.Clear();
        _row?.Clear();
        if (_bound is not null && _bound == _schedule) NpgsqlOutboxWriter.ReleaseScheduled(_schedule.Parameters);
        _bound?.Unbind();
        _bound = null;
        Payload.Clear(); // after the slices and the command let go of it
        // ponytail: a buffer that grew past this many rows is dropped, so one huge commit does not stay pinned in the pool.
        const int RetainedRows = 4096;
        return _ids.Capacity <= RetainedRows;
    }

    public void Dispose()
    {
        TryReset();
        _insert?.Dispose();
        _insertRow?.Dispose();
        _insertAndEnd?.Dispose();
        _insertFormats?.Dispose();
        _insertFormatsAndEnd?.Dispose();
        _insertIfAbsent?.Dispose();
        _schedule?.Dispose();
        _cancel?.Dispose();
        Payload.Dispose();
    }
}
