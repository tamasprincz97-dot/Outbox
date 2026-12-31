// Prototype of the receive runtime. Throwaway: no reconnect, no logs, no metrics.
using System.Collections.Frozen; using System.Runtime.CompilerServices; using System.Text; using System.Buffers; using System.Text.Json; using System.Text.Json.Serialization.Metadata; using System.Threading.Channels;
using Npgsql; using NpgsqlTypes; using RabbitMQ.Client; using Princz.Outbox;
namespace Hot;

public interface IHandle<T> { ValueTask HandleAsync(T message, MessageContext context, CancellationToken ct); }

/// One recorded SQL statement; pooled with its typed parameters.
sealed class Template(string first, int holes)
{
    public readonly string First = first; public readonly int Holes = holes; public string? Sql; public string[] Literals = []; readonly Stack<NpgsqlBatchCommand> _free = new();
    public NpgsqlBatchCommand Rent() => _free.TryPop(out var c) ? c : new NpgsqlBatchCommand();
    public void Return(NpgsqlBatchCommand c) => _free.Push(c);
}

[InterpolatedStringHandler]
public ref struct SqlHandler
{
    readonly MessageContext _ctx; readonly int _holes; Template? _t; NpgsqlBatchCommand? _cmd; int _i, _lit; StringBuilder? _build; List<string>? _lits;
    public SqlHandler(int literalLength, int formattedCount, MessageContext ctx) { _ctx = ctx; _holes = formattedCount; }
    public void AppendLiteral(string s)
    {
        if (_t is null) { _t = _ctx.TemplateOf(s, _holes); _cmd = _t.Rent(); if (_t.Sql is null) { _build = new(); _lits = []; } }
        else if (_build is null && !ReferenceEquals(_t.Literals[_lit], s) && _t.Literals[_lit] != s) throw new InvalidOperationException("two statements share a first part"); // the real one chains here
        _build?.Append(s); _lits?.Add(s); _lit++;
    }
    public void AppendFormatted<T>(T value)
    {
        var ps = _cmd!.Parameters;
        if (_i < ps.Count) ((NpgsqlParameter<T>)ps[_i]).TypedValue = value; else ps.Add(new NpgsqlParameter<T> { TypedValue = value });
        _i++; _build?.Append('$').Append(_i);
    }
    internal void Done()
    {
        if (_build is not null) { _t!.Sql = _build.ToString(); _t.Literals = _lits!.ToArray(); }
        _cmd!.CommandText = _t!.Sql!; _ctx.Add(_cmd, _t);
    }
}

public sealed class MessageContext
{
    readonly List<(NpgsqlBatchCommand Cmd, Template T)> _commands = new(); readonly Dictionary<(string, int), Template> _templates = new();
    readonly ArrayBufferWriter<byte> _payload = new(64 * 1024); readonly Utf8JsonWriter _json; readonly List<Guid> _ids = new(); readonly List<int> _types = new(); readonly List<(int, int)> _spans = new(); readonly List<ReadOnlyMemory<byte>> _contents = new();
    readonly NpgsqlBatchCommand _outbox, _claim; readonly NpgsqlParameter<List<Guid>> _pIds, _pClaim; readonly NpgsqlParameter<List<int>> _pTypes; readonly NpgsqlParameter<List<ReadOnlyMemory<byte>>> _pContents; readonly NpgsqlParameter<int> _pConsumer;
    readonly NpgsqlBatch _batch = new(); internal readonly List<Guid> Claimed = new();
    public Guid MessageId { get; internal set; }
    internal MessageContext()
    {
        _json = new(_payload);
        _outbox = new("INSERT INTO outbox.outbox_messages (id, type_id, content_format, content_encoding, content) SELECT u.id, u.t, 1::smallint, 0::smallint, u.c FROM unnest($1::uuid[], $2::integer[], $3::bytea[]) AS u(id, t, c)");
        _outbox.Parameters.Add(_pIds = new() { TypedValue = _ids }); _outbox.Parameters.Add(_pTypes = new() { TypedValue = _types }); _outbox.Parameters.Add(_pContents = new() { TypedValue = _contents, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bytea });
        // No ON CONFLICT: a duplicate fails the whole batch, and nothing of it is kept.
        _claim = new("INSERT INTO outbox.inbox_messages (message_id, consumer_id) SELECT id, $2 FROM unnest($1::uuid[]) AS u(id) ORDER BY id");
        _claim.Parameters.Add(_pClaim = new() { TypedValue = Claimed }); _claim.Parameters.Add(_pConsumer = new());
    }
    internal Template TemplateOf(string first, int holes) { if (!_templates.TryGetValue((first, holes), out var t)) _templates[(first, holes)] = t = new(first, holes); return t; }
    internal void Add(NpgsqlBatchCommand c, Template t) => _commands.Add((c, t));
    public void Execute([InterpolatedStringHandlerArgument("")] ref SqlHandler sql) => sql.Done();
    public void Publish<T>(T message, JsonTypeInfo<T> info, int typeId)
    {
        var start = _payload.WrittenCount; _json.Reset(); JsonSerializer.Serialize(_json, message, info); _json.Flush();
        _ids.Add(OutboxMessageIds.New()); _types.Add(typeId); _spans.Add((start, _payload.WrittenCount - start));
    }
    /// Forget what a handler recorded before it threw.
    internal (int, int, int) Mark => (_commands.Count, _ids.Count, _payload.WrittenCount);
    internal void Rewind((int Commands, int Events, int Bytes) m) { for (var i = _commands.Count - 1; i >= m.Commands; i--) { _commands[i].T.Return(_commands[i].Cmd); _commands.RemoveAt(i); } _ids.RemoveRange(m.Events, _ids.Count - m.Events); _types.RemoveRange(m.Events, _types.Count - m.Events); _spans.RemoveRange(m.Events, _spans.Count - m.Events); }
    internal int IndexOf(NpgsqlBatchCommand? c) { for (var i = 0; i < _commands.Count; i++) if (ReferenceEquals(_commands[i].Cmd, c)) return i; return -1; }
    internal int CommandCount => _commands.Count;
    internal void Clear() { foreach (var (c, t) in _commands) t.Return(c); _commands.Clear(); _ids.Clear(); _types.Clear(); _spans.Clear(); _contents.Clear(); _payload.ResetWrittenCount(); _batch.BatchCommands.Clear(); }
    /// Everything in one round trip and one implicit transaction. claim: false when an open transaction holds the marker already.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    internal async ValueTask SendAsync(NpgsqlConnection c, NpgsqlTransaction? tx, int consumer, bool claim, CancellationToken ct)
    {
        foreach (var (s, l) in _spans) _contents.Add(_payload.WrittenMemory.Slice(s, l));
        var b = _batch.BatchCommands; if (claim) { _pConsumer.TypedValue = consumer; b.Add(_claim); }
        foreach (var (cmd, _) in _commands) b.Add(cmd);
        if (_ids.Count > 0) b.Add(_outbox);
        if (b.Count == 0) return;
        _batch.Connection = c; _batch.Transaction = tx;
        var r = await _batch.ExecuteReaderAsync(ct); await r.DisposeAsync(); _batch.Connection = null; _batch.Transaction = null;
    }
}

public abstract class Route { public required string Type; public required int Consumer; internal abstract ValueTask RunAsync(ReadOnlySpan<byte> body, MessageContext context, CancellationToken ct); }
/// The generic type keeps the call typed: no reflection, no boxing, one virtual call.
public sealed class Route<T>(IHandle<T> handler, JsonTypeInfo<T> info) : Route
{
    internal override ValueTask RunAsync(ReadOnlySpan<byte> body, MessageContext context, CancellationToken ct) => handler.HandleAsync(JsonSerializer.Deserialize(body, info)!, context, ct);
}

sealed class Delivery { public ulong Tag; public Guid Id; public Route Route = null!; public byte[] Body = []; public int Length; public bool Alone; }

public sealed class Host(IConnection connection, NpgsqlDataSource db, int groupSize, int workers, params Route[] routes) : IAsyncBasicConsumer
{
    readonly FrozenDictionary<string, Route> _routes = routes.ToFrozenDictionary(r => r.Type);
    readonly Channel<Delivery> _buffer = System.Threading.Channels.Channel.CreateUnbounded<Delivery>(); readonly System.Collections.Concurrent.ConcurrentQueue<Delivery> _free = new();
    IChannel _channel = null!; Task _work = Task.CompletedTask; string _tag = ""; public Action<int>? OnCommitted; public int Fallbacks, Groups;
    public IChannel? Channel => _channel; // IAsyncBasicConsumer asks for it
    public async Task StartAsync(string queue)
    {
        _channel = await connection.CreateChannelAsync(); await _channel.BasicQosAsync(0, (ushort)(workers * Math.Max(2, groupSize)), false);
        _work = Task.WhenAll(Enumerable.Range(0, workers).Select(_ => Task.Run(WorkAsync))); _tag = await _channel.BasicConsumeAsync(queue, false, this);
    }
    // The same host on the prototype receiver.
    Raw? _raw; readonly (byte[] Name, Route Route)[] _byName = routes.Select(r => (Encoding.UTF8.GetBytes(r.Type), r)).ToArray();
    public async Task StartRawAsync(int port, string queue)
    {
        _raw = new((tag, redelivered, id, type, body) =>
        {
            foreach (var (name, route) in _byName) if (type.SequenceEqual(name))
            {
                if (!_free.TryDequeue(out var d)) d = new(); d.Body = ArrayPool<byte>.Shared.Rent(body.Length); body.CopyTo(d.Body); d.Length = body.Length; d.Tag = tag; d.Id = id; d.Route = route; d.Alone = redelivered; _buffer.Writer.TryWrite(d); return;
            }
            throw new InvalidOperationException("unknown type");
        });
        _work = Task.WhenAll(Enumerable.Range(0, workers).Select(_ => Task.Run(WorkAsync))); await _raw.StartAsync(port, queue, workers * Math.Max(2, groupSize));
    }
    public async Task StopRawAsync() { _buffer.Writer.TryComplete(); await _work; await _raw!.StopAsync(); }
    public async Task StopAsync() { await _channel.BasicCancelAsync(_tag); await _work; await _channel.CloseAsync(); await _channel.DisposeAsync(); }
    public Task HandleBasicDeliverAsync(string consumerTag, ulong deliveryTag, bool redelivered, string exchange, string routingKey, IReadOnlyBasicProperties p, ReadOnlyMemory<byte> body, CancellationToken ct = default)
    {
        if (!Guid.TryParse(p.MessageId, out var id) || p.Type is null || !_routes.TryGetValue(p.Type, out var route)) return _channel.BasicRejectAsync(deliveryTag, false, ct).AsTask();
        if (!_free.TryDequeue(out var d)) d = new();
        d.Body = ArrayPool<byte>.Shared.Rent(body.Length); body.CopyTo(d.Body); d.Length = body.Length; d.Tag = deliveryTag; d.Id = id; d.Route = route; d.Alone = redelivered;
        _buffer.Writer.TryWrite(d); return Task.CompletedTask;
    }
    public Task HandleBasicCancelOkAsync(string t, CancellationToken ct = default) { _buffer.Writer.TryComplete(); return Task.CompletedTask; }
    public Task HandleBasicCancelAsync(string t, CancellationToken ct = default) => Task.CompletedTask; public Task HandleBasicConsumeOkAsync(string t, CancellationToken ct = default) => Task.CompletedTask; public Task HandleChannelShutdownAsync(object c, RabbitMQ.Client.Events.ShutdownEventArgs r) { _buffer.Writer.TryComplete(); return Task.CompletedTask; }

    public int Batches, Rejected;
    async Task WorkAsync()
    {
        var group = new List<Delivery>(groupSize); var live = new List<Delivery>(groupSize); var failed = new List<Delivery>(); var ends = new List<int>(groupSize); var context = new MessageContext(); Delivery? held = null;
        while (held is not null || await _buffer.Reader.WaitToReadAsync())
        {
            group.Clear(); if (held is not null) { group.Add(held); held = null; }
            while (group.Count < groupSize && _buffer.Reader.TryRead(out var d)) { if (group.Count > 0 && d.Route != group[0].Route) { held = d; break; } group.Add(d); }
            if (group.Count == 0) continue;
            Interlocked.Increment(ref Groups); live.Clear(); live.AddRange(group); failed.Clear(); var claimFirst = false; foreach (var d in group) claimFirst |= d.Alone; if (claimFirst) Interlocked.Increment(ref Fallbacks);
            while (live.Count > 0)
            {
                var outcome = await TryAsync(live, failed, ends, context, claimFirst); context.Clear(); Interlocked.Increment(ref Batches);
                if (outcome == Outcome.Done) break; if (outcome == Outcome.Duplicate) { claimFirst = true; Interlocked.Increment(ref Fallbacks); }
            }
            foreach (var d in group)
            {
                if (failed.Contains(d)) { Interlocked.Increment(ref Rejected); await _channel.BasicRejectAsync(d.Tag, true); } else if (_raw is not null) _raw.Ack(d.Tag); else await _channel.BasicAckAsync(d.Tag, false);
                ArrayPool<byte>.Shared.Return(d.Body); d.Body = []; _free.Enqueue(d);
            }
            if (_raw is not null) await _raw.FlushAsync();
            OnCommitted?.Invoke(group.Count - failed.Count);
        }
    }
    enum Outcome { Done, Duplicate, OneFailed }
    /// One attempt for the group. A message that fails leaves the group; the others are sent without it.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    async ValueTask<Outcome> TryAsync(List<Delivery> live, List<Delivery> failed, List<int> ends, MessageContext context, bool claimFirst)
    {
        NpgsqlConnection? c = null; NpgsqlTransaction? tx = null; HashSet<Guid>? fresh = null; var consumer = live[0].Route.Consumer;
        try
        {
            if (claimFirst)
            {
                c = await db.OpenConnectionAsync(); tx = await c.BeginTransactionAsync();
                fresh = new(await Princz.Outbox.Persistence.Npgsql.NpgsqlInbox.TryClaimManyAsync(c, tx, live.Select(d => d.Id).ToArray(), consumer));
            }
            ends.Clear(); context.Claimed.Clear();
            for (var i = 0; i < live.Count; i++)
            {
                var d = live[i]; if (fresh is not null && !fresh.Remove(d.Id)) { ends.Add(context.CommandCount); continue; }
                var mark = context.Mark; context.MessageId = d.Id;
                try { await d.Route.RunAsync(d.Body.AsSpan(0, d.Length), context, default); context.Claimed.Add(d.Id); ends.Add(context.CommandCount); }
                catch (Exception) when (!claimFirst) { context.Rewind(mark); failed.Add(d); live.RemoveAt(i--); }
                catch (Exception) { failed.Add(d); live.RemoveAt(i); return Outcome.OneFailed; } // its marker is claimed already: start again without it
            }
            if (live.Count == 0) return Outcome.Done;
            c ??= await db.OpenConnectionAsync(); await context.SendAsync(c, tx, consumer, !claimFirst, default); if (tx is not null) await tx.CommitAsync(); return Outcome.Done;
        }
        catch (PostgresException e) when (!claimFirst && e.SqlState == "23505" && e.ConstraintName == "PK_inbox_messages") { return Outcome.Duplicate; }
        catch (PostgresException e) when (context.IndexOf(e.BatchCommand as NpgsqlBatchCommand) is >= 0 and var at) { var owner = ends.FindIndex(end => end > at); failed.Add(live[owner]); live.RemoveAt(owner); return Outcome.OneFailed; }
        finally { if (tx is not null) await tx.DisposeAsync(); if (c is not null) await c.DisposeAsync(); }
    }
}
