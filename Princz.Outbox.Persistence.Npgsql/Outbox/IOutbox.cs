using System.Runtime.CompilerServices;
using CommunityToolkit.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Princz.Outbox.Persistence.Npgsql;

/// <summary>
/// The publishing calls of the outbox. Inject it and name where the event goes: <c>outbox.For(db).Stage(message)</c> stages it on
/// an EF Core context (package Princz.Outbox.Persistence.EFCore), and <c>outbox.For(connection, transaction).InsertAsync(message)</c>
/// inserts it in an Npgsql transaction, which <see cref="CommitAsync"/> commits. The service holds no events and belongs to no
/// database: a handle uses the configuration of what it names. <c>AddOutboxWriter</c> and <c>AddNpgsqlOutboxServices</c> register
/// it. It is not meant to be replaced by a fake in tests: the handles are concrete.
/// </summary>
/// <remarks>
/// The handles of an Npgsql transaction write the table layout that <c>AddOutboxStorageLayout</c> registered, or
/// <see cref="OutboxStorageLayout.SingleTable"/> without it, also in an application that otherwise uses only EF Core. Their schema
/// is that of <c>AddOutboxSchema</c>, or else that of the outbox the host dispatches.
/// </remarks>
public interface IOutbox
{
    /// <summary>
    /// The handle that inserts events in <paramref name="transaction"/>. Nothing is committed: commit with
    /// <see cref="CommitAsync"/>, which wakes the dispatcher, or commit elsewhere and call <see cref="NotifyCommitted"/>. Allocates
    /// nothing. Use the handle only for this transaction.
    /// </summary>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    TransactionOutbox For(NpgsqlConnection connection, NpgsqlTransaction transaction);

    /// <summary>
    /// The handle that inserts events in the transaction of an inbox handler's <paramref name="session"/>, for one delivery or a
    /// group. The inbox commits them with its marker and wakes the dispatcher after that commit. Allocates nothing.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="session"/> is null.</exception>
    /// <exception cref="ArgumentException">The session is not one of the Npgsql inbox repository. With the EF Core inbox, stage the
    /// events on the context of the session: <c>outbox.For(session.GetDbContext&lt;TContext&gt;()).Stage(message)</c>.</exception>
    TransactionOutbox For(IInboxProcessingSession session);

    /// <summary>
    /// The handle that runs the statements of <paramref name="batch"/> and inserts events after them, in one round trip, in the
    /// batch's transaction. Nothing is committed. Allocates nothing. Every call on the handle runs the statements again.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="batch"/> is null.</exception>
    BatchOutbox For(NpgsqlBatch batch);

    /// <summary>
    /// The handle that runs the statements of <paramref name="batch"/> and inserts events after them, in one round trip, in the
    /// transaction of an inbox handler's <paramref name="session"/>. Each call sets the session's connection and transaction on the
    /// batch and unsets them when it ends. The inbox commits with its marker and wakes the dispatcher after that commit: throw to
    /// roll back, since returning commits. Allocates nothing.
    /// </summary>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException">The session is not one of the Npgsql inbox repository.</exception>
    BatchOutbox For(IInboxProcessingSession session, NpgsqlBatch batch);

    /// <summary>
    /// Commits <paramref name="transaction"/>, then wakes the dispatcher, also when it holds no event. The token is looked at only
    /// before the COMMIT is sent. The COMMIT has the command timeout of the connection as its time limit, or 30 s when that is 0.
    /// </summary>
    /// <remarks>
    /// <para>Returns: committed. <see cref="OperationCanceledException"/>: the token was canceled before the COMMIT, nothing is
    /// committed. <see cref="OutboxCommitUnknownException"/>, with empty <see cref="OutboxCommitUnknownException.EventIds"/>: the
    /// answer was lost, the server stayed silent until the time limit, or the connection broke; the transaction may have
    /// committed. Any other error, among them 40001 and a deferred 23505 at the COMMIT: nothing is committed. After a failure or
    /// an unknown outcome nobody is woken.</para>
    /// <para>Not for a transaction that EF Core uses: EF Core does not see this commit, and the next save on that context fails.
    /// Not for the transaction of an inbox session, which the inbox commits after its marker.</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException">The transaction is not the active one of <paramref name="connection"/>.</exception>
    /// <exception cref="InvalidOperationException">The call runs inside a <c>TransactionScope</c>, the transaction has ended, or
    /// PostgreSQL has aborted it after an error (thrown through the task; nothing is committed).</exception>
    ValueTask CommitAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken ct = default);

    /// <summary>
    /// Wakes the dispatcher after a commit that the library does not see: an event from <see cref="TransactionOutbox"/> that EF
    /// Core or <see cref="NpgsqlTransaction.CommitAsync(CancellationToken)"/> commits, or an event staged on a context whose
    /// transaction the application commits itself. Without it the event waits for the next poll. Called before the commit it is
    /// harmless. An exception of the notifier is swallowed.
    /// </summary>
    void NotifyCommitted();
}

/// <summary>The one implementation of <see cref="IOutbox"/>. The writer of the Npgsql handles is resolved at their first use.</summary>
internal sealed class OutboxService : IOutbox
{
    private readonly IServiceProvider? _services;
    private NpgsqlOutboxWriter? _writer;

    /// <summary>Without services: only <c>For(db)</c> works.</summary>
    internal OutboxService() { }

    internal OutboxService(IServiceProvider services) => _services = services;

    internal OutboxService(NpgsqlOutboxWriter writer) => _writer = writer;

    private NpgsqlOutboxWriter Writer => _writer ?? CreateWriter();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private NpgsqlOutboxWriter CreateWriter()
    {
        var services = _services ?? ThrowHelper.ThrowInvalidOperationException<IServiceProvider>(
            "This IOutbox has no services. Resolve it from a container with AddOutboxWriter or AddNpgsqlOutboxServices.");
        // AddNpgsqlOutboxServices registers the writer. An application with only EF Core gets one for the registered layout.
        var writer = services.GetService<NpgsqlOutboxWriter>()
            ?? NewWriter(services, OutboxLayoutSql.For(
                NpgsqlOutboxServiceCollectionExtensions.RegisteredLayout(services) ?? OutboxStorageLayout.SingleTable,
                NpgsqlOutboxServiceCollectionExtensions.Schema(services)));
        return Interlocked.CompareExchange(ref _writer, writer, null) ?? writer;
    }

    /// <summary>A writer from the registered serializer, clock, notifier and id checks. A host without a notifier wakes nobody.</summary>
    internal static NpgsqlOutboxWriter NewWriter(IServiceProvider services, OutboxLayoutSql sql)
    {
        var options = services.GetService<IOptions<OutboxOptions>>()?.Value;
        return new NpgsqlOutboxWriter(services.GetRequiredService<IOutboxSerializer>(), services.GetService<TimeProvider>() ?? TimeProvider.System,
            services.GetService<IOutboxNotifier>(), sql.Layout, options?.MaxIdClockSkew, options?.MaxIdAge, sql.Schema);
    }

    public TransactionOutbox For(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);
        return new TransactionOutbox(Writer, connection, transaction, null);
    }

    public TransactionOutbox For(IInboxProcessingSession session)
    {
        var npgsql = NpgsqlSession(session);
        return new TransactionOutbox(Writer, npgsql.Connection, npgsql.NpgsqlTransaction, npgsql);
    }

    public BatchOutbox For(NpgsqlBatch batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        return new BatchOutbox(Writer, batch, null);
    }

    public BatchOutbox For(IInboxProcessingSession session, NpgsqlBatch batch)
    {
        var npgsql = NpgsqlSession(session);
        ArgumentNullException.ThrowIfNull(batch);
        return new BatchOutbox(Writer, batch, npgsql);
    }

    private static NpgsqlInboxRepository.ProcessingSession NpgsqlSession(IInboxProcessingSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return session as NpgsqlInboxRepository.ProcessingSession
            ?? ThrowHelper.ThrowArgumentException<NpgsqlInboxRepository.ProcessingSession>(nameof(session),
                "This is not a session of the Npgsql inbox repository. With the EF Core inbox, stage the events on the context of the "
                + "session: outbox.For(session.GetDbContext<TContext>()).Stage(message). With another repository, use "
                + "outbox.For(connection, transaction) and call NotifyCommitted after the commit.");
    }

    public ValueTask CommitAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);
        // A raw COMMIT inside a scope stored the rows although the scope was never completed (Q8).
        if (System.Transactions.Transaction.Current is not null)
            ThrowHelper.ThrowInvalidOperationException("outbox.CommitAsync does not commit inside a TransactionScope. Complete the "
                + "scope instead, then call outbox.NotifyCommitted().");
        _ = transaction.IsolationLevel;
        if (!ReferenceEquals(transaction.Connection, connection))
            ThrowHelper.ThrowArgumentException(nameof(transaction), "Pass an active transaction from the supplied connection.");
        var writer = Writer;
        return ct.IsCancellationRequested ? ValueTask.FromCanceled(ct) : CommitAndWakeAsync(writer, transaction, ct);
    }

    // A failed or unknown commit throws before the wake.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private static async ValueTask CommitAndWakeAsync(NpgsqlOutboxWriter writer, NpgsqlTransaction transaction, CancellationToken ct)
    {
        await NpgsqlOutboxCommit.CommitAsync(transaction, ct);
        writer.NotifyCommitted();
    }

    public void NotifyCommitted() => Writer.NotifyCommitted();
}
