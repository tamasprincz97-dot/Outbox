using System.Runtime.CompilerServices;
using CommunityToolkit.Diagnostics;
using Microsoft.Extensions.ObjectPool;
using Npgsql;

namespace Princz.Outbox.Persistence.Npgsql;

/// <summary>
/// Inserts events in a transaction the application owns, for code whose transaction is opened elsewhere (repositories on
/// Npgsql or Dapper, an inbox handler on <see cref="NpgsqlInbox.TryClaimAsync(NpgsqlConnection, NpgsqlTransaction, Guid, int, CancellationToken)"/>).
/// The events commit or roll back with the caller's writes. One instance serves any number of concurrent calls.
/// </summary>
/// <remarks>
/// <para>The transaction must be on the database the dispatcher reads; the writer cannot check this. It never commits, rolls
/// back, closes or disposes anything of the caller, so <see cref="OutboxOptions.CommitWithInsert"/> does not apply: the
/// caller sends COMMIT. After the commit, call <see cref="NotifyCommitted"/> to wake the dispatcher; without it the
/// dispatcher's polling finds the rows.</para>
/// <para>It writes like the <see cref="OutboxWriterMode.Array"/> unit of work, whatever writer mode is registered: the same
/// ids, type ids, payloads, trace parent and correlation, in one typed UNNEST insert.</para>
/// </remarks>
/// <param name="serializer">Serializes the payloads; a <see cref="IOutboxSerializerSelector"/> chooses per type.</param>
/// <param name="timeProvider">The clock of the id time check (<see cref="OutboxOptions.MaxIdClockSkew"/>).</param>
/// <param name="notifier">Woken by <see cref="NotifyCommitted"/>; null wakes nothing.</param>
/// <param name="layout">The table layout of the outbox schema.</param>
/// <param name="maxIdClockSkew">How far ahead of the clock an id may be; default <see cref="OutboxOptions.DefaultMaxIdClockSkew"/>.</param>
/// <param name="maxIdAge">How old an id may be; null for no limit (<see cref="OutboxOptions.MaxIdAge"/>).</param>
public sealed class NpgsqlOutboxWriter(
    IOutboxSerializer serializer,
    TimeProvider timeProvider,
    IOutboxNotifier? notifier = null,
    OutboxStorageLayout layout = OutboxStorageLayout.SingleTable,
    TimeSpan? maxIdClockSkew = null,
    TimeSpan? maxIdAge = null)
{
    // OutboxLayoutSql.For throws for an undefined layout, so a wrong value fails when the writer is built.
    private readonly ObjectPool<NpgsqlArrayWriteBuffer> _buffers = NpgsqlOutboxUnitOfWorkProvider.ArrayBufferPool(OutboxLayoutSql.For(layout));
    private readonly TimeSpan _maxIdClockSkew = maxIdClockSkew ?? OutboxOptions.DefaultMaxIdClockSkew;

    /// <summary>
    /// Serializes <paramref name="messages"/>, whatever their types, and inserts them in <paramref name="transaction"/> with
    /// one statement. Nothing is kept for later: the rows are in the transaction when the call returns. An empty collection
    /// sends nothing. The first call on a physical connection prepares the statement there, one more round trip, and so does
    /// the first call there whose events differ in serializer format, because that uses a second form of the statement.
    /// </summary>
    /// <remarks>
    /// <para>Every message is checked and serialized before anything is sent, so an argument error, or a token canceled before
    /// the call, leaves the transaction as it was. A failed insert, for example a duplicate id, and a cancellation or timeout
    /// while the insert runs leave the transaction aborted, as any failed statement does: roll it back, or back to a
    /// savepoint set before the call. Do not commit it: Npgsql's <c>CommitAsync</c> on an aborted transaction rolls back
    /// without throwing, so the caller's own writes are lost silently. Retrying the whole transaction is the caller's work.</para>
    /// <para><c>outbox.messages_enqueued</c> counts the messages at the insert, before the caller commits.</para>
    /// <para>Struct events are boxed in the collection, and the collection is the caller's allocation; the payloads go to a
    /// pooled buffer.</para>
    /// </remarks>
    /// <param name="connection">The caller's open connection; it runs the insert.</param>
    /// <param name="transaction">The caller's open transaction on <paramref name="connection"/>.</param>
    /// <param name="messages">The events. Each must have its own <see cref="IOutboxEvent.OutboxMessageId"/> and a registered type.</param>
    /// <param name="ct">Cancels the insert; a cancellation while it runs aborts the transaction.</param>
    /// <exception cref="ArgumentNullException">An argument, or an element of <paramref name="messages"/>, is null.</exception>
    /// <exception cref="ArgumentException">The transaction is not the active one of <paramref name="connection"/>, or an id is
    /// empty or out of range.</exception>
    /// <exception cref="InvalidOperationException">The transaction has ended, or a message type is not registered.</exception>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    public async ValueTask InsertAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, IReadOnlyCollection<IOutboxEvent> messages,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(messages);
        ct.ThrowIfCancellationRequested();
        // Refuses an ended transaction before anything is serialized, an empty collection too. Binding the command would
        // refuse it as well, but only after serialization.
        _ = transaction.IsolationLevel;
        // Npgsql hands the same transaction object to the next BeginTransaction on the physical connection, so a reference
        // kept after its disposal can belong to another caller; that caller's connection is not this one.
        if (!ReferenceEquals(transaction.Connection, connection))
            ThrowHelper.ThrowArgumentException(nameof(transaction), "Pass an active transaction from the supplied connection.");
        if (messages.Count == 0)
            return;

        int count;
        var buffer = _buffers.Get();
        try
        {
            var writer = buffer.Payload;
            long idUpperMs = 0;
            foreach (var message in messages)
            {
                if (message is null) ThrowHelper.ThrowArgumentNullException(nameof(messages), "The collection holds a null event.");
                var type = message.GetType();
                var typeId = MessageTypeHelper.GetIdFromType(type);
                var id = OutboxEventId.ForEnqueue(message, timeProvider, _maxIdClockSkew, maxIdAge, ref idUpperMs);
                var offset = writer.WrittenCount;
                var typeSerializer = serializer.For(type);
                var encoding = typeSerializer.Serialize(message, type, writer);
                buffer.Add(id, typeId, offset, writer.WrittenCount - offset, encoding, typeSerializer.Format,
                    OutboxEventId.CurrentTraceParent(), OutboxEventId.CorrelationOf(message));
            }
            count = buffer.Count;
            var command = buffer.Bind(connection, transaction, writer.WrittenMemory, end: false);
            await command.EnsurePreparedAsync(ct);
            await command.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            // After the command has finished with the payloads: the reset unbinds it before it returns their memory.
            _buffers.Return(buffer);
        }
        OutboxInstrumentation.MessagesEnqueued.Add(count);
    }

    /// <summary>
    /// Wakes the dispatcher. Call it after the caller's transaction has committed; called before, it is harmless, and the
    /// dispatcher's polling still finds the rows. An exception of the notifier is swallowed.
    /// </summary>
    public void NotifyCommitted()
    {
        if (notifier is null)
            return;
        try { notifier.SignalNewMessages(); }
        catch (Exception)
        {
            // The rows are committed. A notification failure must not make the caller retry; polling finds them.
        }
    }
}
