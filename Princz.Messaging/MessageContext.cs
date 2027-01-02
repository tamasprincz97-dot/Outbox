using System.Runtime.CompilerServices;
using CommunityToolkit.Diagnostics;
using Princz.Outbox;
using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Messaging;

/// <summary>Records what a handler wants to happen. All of it is committed with the inbox marker of the message, or none of it.</summary>
public sealed class MessageContext
{
    private readonly NpgsqlRecordedBatch _batch;
    private readonly RecordedSqlPool _pool;
    private Guid _messageId;
    private Delivery? _delivery;
    private bool _open;

    internal MessageContext(NpgsqlRecordedBatch batch, RecordedSqlPool pool)
    {
        _batch = batch;
        _pool = pool;
    }

    /// <summary>The id of the message, the same at every delivery.</summary>
    public Guid MessageId
    {
        get
        {
            EnsureOpen();
            return _messageId;
        }
    }

    /// <summary>
    /// Records a statement: <c>context.Execute($"INSERT INTO shipments (order_id) VALUES ({message.OrderId})")</c>. Each value in
    /// braces becomes a typed parameter and never a part of the text.
    /// </summary>
    /// <remarks>Rows that the statement returns are dropped, and it may change any number
    /// of rows, also none; see <see cref="ExecuteOne"/>.</remarks>
    /// <param name="sql">One statement that begins with INSERT, UPDATE, DELETE, MERGE, SELECT or WITH.</param>
    /// <exception cref="ArgumentException">The text begins with something else, or has a value in a string, a quoted name or a
    /// comment, or directly beside a name, a number or another value.</exception>
    public void Execute([InterpolatedStringHandlerArgument("")] ref RecordedSql sql) => Record(ref sql, one: false);

    /// <summary>
    /// Records a statement that must change exactly one row, such as an UPDATE with the version that was read in its WHERE. When it
    /// changes none or several, nothing of this message is committed, and the handler runs again, up to three times, to read again.
    /// After that the attempt counts as failed.
    /// </summary>
    /// <param name="sql">One INSERT, UPDATE, DELETE or, from PostgreSQL 17, MERGE, without RETURNING.</param>
    public void ExecuteOne([InterpolatedStringHandlerArgument("")] ref RecordedSql sql) => Record(ref sql, one: true);

    /// <summary>Records an event, which the outbox sends after the commit, and returns its id.</summary>
    /// <param name="message">A message with a registered type.</param>
    /// <param name="options">What else to set, or null.</param>
    public Guid Publish<T>(T message, OutboxPublishOptions? options = null) where T : notnull
    {
        Enter();
        try
        {
            return _delivery is { } delivery
                ? _batch.Publish(message, options?.EventId, options, delivery.EventTraceParent(), delivery.CorrelationId)
                : _batch.Publish(message, options?.EventId, options);
        }
        finally { Exit(); }
    }

    /// <summary>Records a message for one queue, which the outbox sends after the commit, and returns its id. The subscribers of its type do not
    /// get it.</summary>
    /// <param name="message">A message with a registered type.</param>
    /// <param name="queue">A queue that this host named with <c>SendsTo</c>.</param>
    /// <param name="options">What else to set, or null. To send it later, give <see cref="OutboxPublishOptions.Queue"/> to <see cref="Schedule"/>.</param>
    /// <exception cref="ArgumentException">The host did not name the queue, or the options name another one.</exception>
    public Guid Send<T>(T message, string queue, OutboxPublishOptions? options = null) where T : notnull => Publish(message, OutboxPublishOptions.To(queue, options));

    /// <summary>
    /// Records a message that is sent at <paramref name="dueAt"/> or soon after, never before, and returns its id for
    /// <see cref="CancelScheduled"/>. A process of the service must run <c>AddOutboxScheduleService</c>.
    /// </summary>
    /// <remarks>The clock of the database decides when it is due. A time in the past sends it as soon as possible.</remarks>
    /// <param name="message">A message with a registered type.</param>
    /// <param name="dueAt">The earliest time at which it is sent.</param>
    /// <param name="options">What else to set, or null.</param>
    public Guid Schedule<T>(T message, DateTimeOffset dueAt, OutboxPublishOptions? options = null) where T : notnull
    {
        EnsureOpen();
        return _batch.Schedule(message, dueAt, options,
            _delivery is { } delivery ? delivery.EventTraceParent() : OutboxEventId.CurrentTraceParent(), _delivery?.CorrelationId);
    }

    /// <summary>
    /// Records that a scheduled message is cancelled if it is still there. One that is on its way already is sent, and nothing says so: the
    /// statement runs after the handler. Where that matters, use <see cref="TransactionContext.CancelScheduledAsync"/>.
    /// </summary>
    /// <param name="id">What <see cref="Schedule"/> returned.</param>
    public void CancelScheduled(Guid id)
    {
        EnsureOpen();
        _batch.CancelScheduled(id);
    }

    /// <summary>For the filters around the handler. Made for the first message that has any.</summary>
    internal FilterContext Filtering => field ??= new(this, null);

    /// <summary>The scope of the group, for a handler that needs one.</summary>
    internal IServiceProvider? Services { get; set; }

    internal RecordedSqlPool Pool
    {
        get
        {
            EnsureOpen();
            return _pool;
        }
    }

    /// <param name="messageId">The id of the message.</param>
    /// <param name="delivery">What the events inherit from, or null.</param>
    internal void Open(Guid messageId, Delivery? delivery = null) => (_messageId, _delivery, _run, _open) = (messageId, delivery, _run + 1, true);

    internal void Close() { if (Mode == 5) { lock (_lock) _open = false; } else _open = false; }

    // PROTOTYPE. 0 today, 1 open again before the append, 2 run number in RecordedSql, 3 a new context for each run and open again,
    // 4 as 3 with an int that refuses overlapping calls and lets Close wait, 5 as 3 with a lock.
    internal static readonly int Mode = int.Parse(Environment.GetEnvironmentVariable("LATE_MODE") ?? "0", System.Globalization.CultureInfo.InvariantCulture);
    private readonly Lock _lock = Mode == 5 ? new() : null!;
    private int _busy, _run;

    internal int Run => _run;

    internal void Abandon() => _open = false;

    internal bool IsBusy => Mode == 4 && Volatile.Read(ref _busy) != 0;

    /// <summary>False while a call is running; then nothing has changed.</summary>
    internal bool TryClose()
    {
        if (Mode != 4) { Close(); return true; }
        if (Interlocked.CompareExchange(ref _busy, 2, 0) != 0) return false;
        _open = false;
        return true;
    }

    internal void Enter()
    {
        if (Mode == 5) _lock.Enter();
        if (Mode == 4 && Interlocked.CompareExchange(ref _busy, 1, 0) == 1)
            ThrowHelper.ThrowInvalidOperationException("Two calls of one context at a time. Read in parallel, then record in a plain loop.");
        if (_open) return;
        Exit();
        EnsureOpen();
    }

    internal void Exit()
    {
        if (Mode == 5) _lock.Exit();
        if (Mode == 4) Interlocked.CompareExchange(ref _busy, 0, 1);
    }

    private void Record(ref RecordedSql sql, bool one)
    {
        if (Mode == 0) { _batch.Execute(sql.Record(one)); return; }
        Enter();
        try
        {
            if (Mode >= 2 && sql.Run != _run) ThrowHelper.ThrowInvalidOperationException("The handler has returned, so its context is closed. Await everything that uses the context.");
            _batch.Execute(sql.Record(one));
        }
        finally { Exit(); }
    }

    // One context serves a worker for its whole life, so a late call would record for another message.
    private void EnsureOpen()
    {
        if (!_open) ThrowHelper.ThrowInvalidOperationException("The handler has returned, so its context is closed. Await everything that uses the context.");
    }
}
