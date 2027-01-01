using CommunityToolkit.Diagnostics;
using Npgsql;
using Princz.Outbox;
using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Messaging;

/// <summary>The open transaction of one message. The runtime commits it when the handler returns.</summary>
public sealed class TransactionContext
{
    private readonly NpgsqlOutboxWriter _writer;
    private Guid _messageId;
    private Delivery? _delivery;
    private NpgsqlConnection? _connection;
    private NpgsqlTransaction? _transaction;
    private NpgsqlArrayWriteBuffer? _events;
    private readonly TransactionEnlistment[] _enlistments;
    private readonly Func<IServiceProvider>? _openScope;
    // For each enlistment, or null while the handler has not asked for it.
    private readonly Enlisted?[] _enlisted;

    /// <param name="writer">Serializes the events.</param>
    /// <param name="enlistments">What else can join the transaction.</param>
    /// <param name="openScope">Begins the scope of a handler that has none.</param>
    internal TransactionContext(NpgsqlOutboxWriter writer, TransactionEnlistment[] enlistments, Func<IServiceProvider>? openScope)
    {
        _writer = writer;
        _enlistments = enlistments;
        _openScope = openScope;
        _enlisted = enlistments.Length == 0 ? [] : new Enlisted?[enlistments.Length];
    }

    /// <summary>The id of the message, the same at every delivery.</summary>
    public Guid MessageId
    {
        get
        {
            _ = Transaction;
            return _messageId;
        }
    }

    /// <summary>The connection of <see cref="Transaction"/>. Do not close it.</summary>
    public NpgsqlConnection Connection
    {
        get
        {
            _ = Transaction;
            return _connection!;
        }
    }

    /// <summary>Give it to each command, as Npgsql and Dapper ask for it. Savepoints are allowed; do not commit it and do not roll it back.</summary>
    /// <remarks>An SQL error that the handler catches still fails the message, because PostgreSQL has then aborted the transaction. To go on after
    /// an error, set a savepoint before the statement and roll back to it.</remarks>
    public NpgsqlTransaction Transaction => _transaction
        // One context serves a worker for its whole life, so a late call would write for another message.
        ?? ThrowHelper.ThrowInvalidOperationException<NpgsqlTransaction>("The handler has returned, so its context is closed. Await everything that uses the context.");

    /// <summary>Adds an event, which is written when the handler returns and sent after the commit, and returns its id.</summary>
    /// <param name="message">A message with a registered type.</param>
    /// <param name="options">What else to set, or null.</param>
    public Guid Publish<T>(T message, OutboxPublishOptions? options = null) where T : notnull
    {
        _ = Transaction;
        return _writer.Append(_events ??= _writer.RentBuffer(), message, options?.EventId, options, nameof(Publish) + " one by one",
            _delivery is { } delivery ? delivery.EventTraceParent() : OutboxEventId.CurrentTraceParent(), _delivery?.CorrelationId);
    }

    /// <summary>The scope of the message, for a handler that needs one.</summary>
    internal IServiceProvider? Services { get; set; }

    internal void Open(Guid messageId, NpgsqlConnection connection, NpgsqlTransaction transaction, Delivery? delivery = null) =>
        (_messageId, _connection, _transaction, _delivery) = (messageId, connection, transaction, delivery);

    /// <summary>The handler can do nothing more with it.</summary>
    internal void Close() => (_connection, _transaction) = (null, null);

    internal void BeginFlow()
    {
        foreach (var enlistment in _enlistments) enlistment.BeginFlow();
    }

    /// <summary>The unit of work of this type, in the transaction.</summary>
    /// <param name="service">Its type.</param>
    /// <param name="advice">How to register it, for the error.</param>
    internal object Enlist(Type service, string advice)
    {
        _ = Transaction;
        for (var i = 0; i < _enlistments.Length; i++)
            if (_enlistments[i].Service == service) return Enlist(i).Service;
        return ThrowHelper.ThrowInvalidOperationException<object>($"{service} is not known to the messaging library. {advice}");
    }

    /// <summary>Before the services of the scope are made: one of them can write with a unit of work that the handler does not see.</summary>
    internal void EnlistAll()
    {
        for (var i = 0; i < _enlistments.Length; i++) Enlist(i);
    }

    private Enlisted Enlist(int index) =>
        _enlisted[index] ??= _enlistments[index].Enlist(Services ??= _openScope!(), _connection!, _transaction!);

    internal bool HasEnlisted
    {
        get
        {
            foreach (var enlisted in _enlisted)
                if (enlisted is not null) return true;
            return false;
        }
    }

    internal async ValueTask SaveEnlistedAsync(CancellationToken ct)
    {
        foreach (var enlisted in _enlisted)
            if (enlisted is not null) await enlisted.SaveAsync(ct);
    }

    /// <summary>Whether one of them stored events.</summary>
    internal bool TakeStoredEvents()
    {
        var stored = false;
        foreach (var enlisted in _enlisted) stored |= enlisted?.TakeStoredEvents() == true;
        return stored;
    }

    /// <summary>Nothing is used any more. An error changes nothing for the message.</summary>
    internal void EndEnlisted()
    {
        for (var i = 0; i < _enlisted.Length; i++)
        {
            if (_enlisted[i] is not { } enlisted) continue;
            _enlisted[i] = null;
            try { enlisted.End(); }
            catch (Exception) { /* For example a context that the handler disposed. */ }
        }
    }

    /// <summary>The events of the handler, or null. They belong to the caller now.</summary>
    internal NpgsqlArrayWriteBuffer? TakeEvents()
    {
        var events = _events;
        _events = null;
        return events;
    }
}
