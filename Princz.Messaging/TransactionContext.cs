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
    private NpgsqlConnection? _connection;
    private NpgsqlTransaction? _transaction;
    private NpgsqlArrayWriteBuffer? _events;

    internal TransactionContext(NpgsqlOutboxWriter writer) => _writer = writer;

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
        return _writer.Append(_events ??= _writer.RentBuffer(), message, options?.EventId, options, nameof(Publish) + " one by one");
    }

    /// <summary>The scope of the message, for a handler that needs one.</summary>
    internal IServiceProvider? Services { get; set; }

    internal void Open(Guid messageId, NpgsqlConnection connection, NpgsqlTransaction transaction) =>
        (_messageId, _connection, _transaction) = (messageId, connection, transaction);

    /// <summary>The handler can do nothing more with it.</summary>
    internal void Close() => (_connection, _transaction) = (null, null);

    /// <summary>The events of the handler, or null. They belong to the caller now.</summary>
    internal NpgsqlArrayWriteBuffer? TakeEvents()
    {
        var events = _events;
        _events = null;
        return events;
    }
}
