using System.Runtime.InteropServices;
using BenchmarkDotNet.Attributes;
using Npgsql;
using NpgsqlTypes;
using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Outbox.Benchmark.Micro;

/// <summary>
/// New idea 19: the Batch writer's pooled buffer clears every insert it has ever cached when it goes back to its pool, so
/// after one large unit of work every later commit walks up to 1024 of them. Both arms bind one row to the library's
/// buffer and reset it: control on a copy of the old buffer that once served 1024 rows, the arm on the library's buffer
/// that only ever served one, which is what clearing just the bound inserts costs. No connection: the bind only stores the references it is given.
/// </summary>
public class N19_ResetBoundInserts : MicroBenchmark
{
    private readonly WalkAllBuffer _afterLargeUnit = new(OutboxLayoutSql.Single);
    private readonly NpgsqlBatchWriteBuffer _smallUnitsOnly = new(OutboxLayoutSql.Single);
    private readonly ReadOnlyMemory<byte> _content = new byte[1024 * 16];
    private OutboxContentMetadata[] _oneRow = null!;

    [GlobalSetup]
    public void Setup()
    {
        var ids = Ids(1024);
        var rows = new OutboxContentMetadata[1024];
        for (var i = 0; i < rows.Length; i++) rows[i] = new OutboxContentMetadata(ids[i], 1, i * 16, 16, OutboxContentEncoding.None, OutboxContentFormat.Raw);
        _oneRow = [rows[0]];
        // ! Bind stores the connection and the transaction and never calls them; TryReset drops them again.
        _afterLargeUnit.Bind(null!, null!, rows, _content, end: true);
        _afterLargeUnit.TryReset();
        if (_afterLargeUnit.Cached != 1024) throw new InvalidOperationException("The large unit was not cached.");
    }

    [Benchmark(Baseline = true, OperationsPerInvoke = Repeats)]
    public bool Control()
    {
        var retained = true;
        for (var repeat = 0; repeat < Repeats; repeat++)
        {
            _afterLargeUnit.Bind(null!, null!, _oneRow, _content, end: true);
            retained &= _afterLargeUnit.TryReset();
        }
        return retained;
    }

    [Benchmark(OperationsPerInvoke = Repeats)]
    public bool BoundOnly()
    {
        var retained = true;
        for (var repeat = 0; repeat < Repeats; repeat++)
        {
            _smallUnitsOnly.Bind(null!, null!, _oneRow, _content, end: true);
            retained &= _smallUnitsOnly.TryReset();
        }
        return retained;
    }

    /// <summary>The library's NpgsqlBatchWriteBuffer before N19: TryReset walks every cached insert.</summary>
    private sealed class WalkAllBuffer(OutboxLayoutSql sql)
    {
        private readonly NpgsqlBatch _batch = new();
        private readonly List<Insert> _inserts = [];
        private readonly NpgsqlBatchCommand _commit = new("COMMIT");
        private const int MaxRetained = 1024;

        [StructLayout(LayoutKind.Auto)]
        private readonly struct Insert
        {
            internal readonly NpgsqlParameter<Guid> Id = new() { NpgsqlDbType = NpgsqlDbType.Uuid };
            internal readonly NpgsqlParameter<int> Type = new() { NpgsqlDbType = NpgsqlDbType.Integer };
            internal readonly NpgsqlParameter<short> Format = new() { NpgsqlDbType = NpgsqlDbType.Smallint };
            internal readonly NpgsqlParameter<short> Encoding = new() { NpgsqlDbType = NpgsqlDbType.Smallint };
            internal readonly NpgsqlParameter<Guid?> Correlation = new() { NpgsqlDbType = NpgsqlDbType.Uuid };
            internal readonly NpgsqlParameter<string?> TraceParent = new() { NpgsqlDbType = NpgsqlDbType.Text };
            internal readonly NpgsqlParameter<ReadOnlyMemory<byte>> Content = new() { NpgsqlDbType = NpgsqlDbType.Bytea };
            internal readonly NpgsqlParameter<string?> Metadata = new() { NpgsqlDbType = NpgsqlDbType.Text };
            internal readonly NpgsqlBatchCommand Command;

            internal Insert(string text) => Command = new(text)
            {
                Parameters = { Id, Type, Format, Encoding, Correlation, TraceParent, Content, Metadata },
            };
        }

        private static NpgsqlBatchCommand Reset(NpgsqlBatchCommand command)
        {
#pragma warning disable S1656 // Deliberate: the setter is what drops the prepared statement.
            command.CommandText = command.CommandText;
#pragma warning restore S1656
            return command;
        }

        internal int Cached => _inserts.Count;

        internal NpgsqlBatch Bind(NpgsqlConnection connection, NpgsqlTransaction transaction, ReadOnlySpan<OutboxContentMetadata> rows,
            ReadOnlyMemory<byte> content, bool end)
        {
            var commands = _batch.BatchCommands;
            while (_inserts.Count < rows.Length) _inserts.Add(new Insert(sql.Insert));
            var inserts = CollectionsMarshal.AsSpan(_inserts)[..rows.Length];
            for (var i = 0; i < inserts.Length; i++)
            {
                ref readonly var insert = ref inserts[i];
                ref readonly var row = ref rows[i];
                insert.Id.TypedValue = row.MessageId;
                insert.Type.TypedValue = row.TypeId;
                insert.Format.TypedValue = (short)row.Format;
                insert.Encoding.TypedValue = (short)row.Encoding;
                insert.Correlation.TypedValue = row.CorrelationId;
                insert.TraceParent.TypedValue = row.TraceParent;
                insert.Content.TypedValue = content.Slice(row.Offset, row.Size);
                commands.Add(Reset(insert.Command));
            }
            if (end) commands.Add(Reset(_commit));
            _batch.Connection = connection;
            _batch.Transaction = transaction;
            return _batch;
        }

        internal bool TryReset()
        {
            _batch.BatchCommands.Clear();
            _batch.Transaction = null;
            _batch.Connection = null;
            foreach (ref readonly var insert in CollectionsMarshal.AsSpan(_inserts))
            {
                insert.Content.TypedValue = default;
                insert.TraceParent.TypedValue = null;
            }
            return _inserts.Count <= MaxRetained;
        }
    }
}

/// <summary>
/// New idea 20: the EF unit of work serialises its commit and its dispose with a semaphore; the Npgsql units claim the
/// same states with a compare-exchange. One unit's lifetime without its database work, on the library's lifetime object.
/// </summary>
public class N20_WriterLifetimeGate : MicroBenchmark
{
    [Benchmark(Baseline = true, OperationsPerInvoke = Repeats)]
    public async Task<bool> Control()
    {
        var disposed = true;
        for (var repeat = 0; repeat < Repeats; repeat++)
        {
            var lifetime = new OutboxWriterLifetime();
            await lifetime.Operation.WaitAsync();
            try
            {
                lifetime.BeginCommit();
                lifetime.CommitFailed();
            }
            finally { lifetime.Operation.Release(); }
            await lifetime.Operation.WaitAsync();
            try { disposed &= lifetime.BeginDispose(); }
            finally { lifetime.Operation.Release(); }
        }
        return disposed;
    }

    [Benchmark(OperationsPerInvoke = Repeats)]
    public async Task<bool> CompareExchange()
    {
        var disposed = true;
        for (var repeat = 0; repeat < Repeats; repeat++)
        {
            var lifetime = new OutboxWriterLifetime();
            lifetime.BeginCommit();
            lifetime.CommitFailed();
            disposed &= await lifetime.BeginDisposeAsync();
        }
        return disposed;
    }
}

/// <summary>
/// New idea 21: every writer reads the clock for each message it adds, to check the id's time. The clock only moves
/// forward, so an id under an earlier reading's upper bound is under the current one; the arm reads the clock once and
/// again only for an id above the bound it kept. No maximum age, as by default. <see cref="Count"/> is the ids of one unit
/// of work; one operation is 128 messages in units of that size, so divide by 128 for the time per message. At one id per
/// unit the arm reads the clock as often as control and adds a compare.
/// </summary>
public class N21_ClockPerMessage : MicroBenchmark
{
    private static readonly TimeSpan Skew = TimeSpan.FromMinutes(1);
    private static readonly long FloorMs = OutboxMessageIds.MinTimestamp.ToUnixTimeMilliseconds();
    private readonly TimeProvider _time = TimeProvider.System;
    private Guid[] _ids = null!;

    private const int MessageCount = 128;

    [Params(1, 128)]
    public int Count { get; set; }

    [GlobalSetup]
    public void Setup() => _ids = [.. Enumerable.Range(0, MessageCount).Select(_ => OutboxMessageIds.New())];

    [Benchmark(Baseline = true)]
    public int Control()
    {
        for (var unit = 0; unit < MessageCount; unit += Count)
            foreach (var id in _ids.AsSpan(unit, Count)) OutboxMessageIds.EnsureTimeOrdered(id, _time.GetUtcNow(), Skew);
        return _ids.Length;
    }

    [Benchmark]
    public int KeptUpperBound()
    {
        for (var unit = 0; unit < MessageCount; unit += Count)
        {
            var upperMs = long.MinValue;
            foreach (var id in _ids.AsSpan(unit, Count))
            {
                var ms = OutboxMessageIds.GetUnixMilliseconds(id);
                if (ms <= upperMs && ms >= FloorMs) continue;
                var now = _time.GetUtcNow();
                OutboxMessageIds.EnsureTimeOrdered(id, now, Skew);
                upperMs = (now + Skew).ToUnixTimeMilliseconds();
            }
        }
        return _ids.Length;
    }
}
