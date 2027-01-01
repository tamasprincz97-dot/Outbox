using System.Collections;
using System.Data.Common;
using System.Runtime.CompilerServices;
using CommunityToolkit.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace Princz.Outbox.Persistence.EFCore;

// The rows of outbox.For(db).Stage: tracked rows that the context's save stores. Only their signal and their count need the
// interceptor. Stage keeps a short list of its rows beside the context; the list decides about nothing that is stored (the wake
// rule of Q5 in docs/design/2026-12-26-adoption-questions-q5-q30.md). A context that never staged pays one table lookup a save.
public sealed partial class OutboxSaveChangesInterceptor
{
    private static readonly ConditionalWeakTable<DbContext, StagedRows> Staged = new();
    // A due signal belongs to the transaction, for every context and interceptor that saves in it.
    private static readonly ConditionalWeakTable<DbTransaction, StagedDue> StagedDues = new();
    // For an interceptor without a notifier: nobody waits on it, and TakeDue still finds the signal.
    private static readonly OutboxNotifier Nobody = new();

    /// <summary>The staged rows of <paramref name="db"/>; finds its interceptor under the lock on first use (rule 6).</summary>
    internal static StagedRows StagedRowsOf(DbContext db)
    {
        var rows = Staged.GetValue(db, static context => new StagedRows(context.ContextId));
        lock (rows)
        {
            // EF sets up a new context without a lock, so the first look at it is made under this one.
            if (rows.Interceptor is null)
            {
                var interceptor = FindInterceptor(db) ?? ThrowNotIntercepted(db);
                interceptor.CheckSchema(db);
                rows.Interceptor = interceptor;
            }
            rows.ResetForLease(db.ContextId);
        }
        return rows;
    }

    internal static void Stage<T>(DbContext db, StagedRows rows, T message, Guid eventId, OutboxPublishOptions? options) where T : notnull
    {
        var type = message.GetType();
        if (!MessageTypeHelper.IsRegistered(type))
        {
            ThrowHelper.ThrowInvalidOperationException(message is IEnumerable and not string
                ? $"{type.FullName} is a collection, not a registered message type. Call Stage once for each message."
                : $"The message type {type.FullName} is not registered. Register it with AddType<{type.Name}>(id); a derived type "
                    + "needs a registration of its own.");
        }
        var interceptor = rows.Interceptor!;
        OutboxMessageIds.EnsureTimeOrdered(eventId, interceptor._timeProvider.GetUtcNow(), interceptor._maxIdClockSkew, interceptor._maxIdAge);
        var serializer = interceptor._serializer.For(type);
        var metadata = OutboxEventId.MetadataOf(message, serializer, options);
        var correlationId = OutboxEventId.CorrelationOf(message, serializer, options);
        // Serialize<T> only for the exact type: a message held as an interface keeps all its fields. No box for a struct.
        var (content, encoding) = typeof(T) == type ? serializer.Serialize(message) : serializer.Serialize(message, type);
        var row = new OutboxMessageEntity
        {
            Id = eventId,
            TypeId = MessageTypeHelper.GetIdFromType(type),
            Content = content,
            ContentFormat = serializer.Format,
            ContentEncoding = encoding,
            TraceParent = OutboxEventId.CurrentTraceParent(),
            CorrelationId = correlationId,
            Metadata = metadata,
        };
        // An event the context holds through AddPendingMessage: its save would add a second row with the id. Looked at outside
        // the lock below, so the two locks are never held together.
        if (HoldsPendingMessage(db, eventId))
            ThrowHelper.ThrowInvalidOperationException($"This context already holds an event with the id {eventId}.");
        lock (rows)
        {
            rows.ResetForLease(db.ContextId);
            // The save's own check ran before this row was there (see StartStagedSave).
            if (rows.Save is { InPieces: true } && !HasTransaction(db)) ThrowInPieces();
            // Refused before the row is added: EF would throw while adding it, and every later save of the context would fail.
            if (FindStaged(db, eventId) is not null)
                ThrowHelper.ThrowInvalidOperationException($"This context already holds an event with the id {eventId}.");
            ((IOutboxDbContext)db).OutboxMessages.Add(row);
            rows.Rows.Add(new StagedRow(row));
        }
    }

    private static OutboxSaveChangesInterceptor ThrowNotIntercepted(DbContext db)
    {
        EnsureIntercepted(db);
        return ThrowHelper.ThrowInvalidOperationException<OutboxSaveChangesInterceptor>();
    }

    /// <summary>Finds a tracked outbox row by id without a search for changes, which costs a walk over the whole tracker.</summary>
    private static Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry<OutboxMessageEntity>? FindStaged(DbContext db, Guid id)
    {
        var tracker = db.ChangeTracker;
        var detect = tracker.AutoDetectChangesEnabled;
        tracker.AutoDetectChangesEnabled = false;
        try { return db.Set<OutboxMessageEntity>().Local.FindEntry(id); }
        finally { tracker.AutoDetectChangesEnabled = detect; }
    }

    /// <summary>
    /// Rule 2: looks at the staged rows at the start of a save (<paramref name="start"/>), after it (<paramref name="saved"/>),
    /// and when it fails or is canceled. Returns at the start how many of them the save inserts.
    /// </summary>
    private int LookAtStaged(DbContext? db, bool start, int? saved, bool answered = false)
    {
        if (db is null || !Staged.TryGetValue(db, out var rows)) return 0;
        StagedSave save;
        int due = 0, added = 0;
        lock (rows)
        {
            rows.ResetForLease(db.ContextId);
            // The transaction is read when the save begins, on the caller's thread (rule 4). A save whose first row was staged
            // after its start, by an interceptor registered after this one, reads it at its end. A nested save leaves the save
            // around it its own transaction: a blocking wait in a scope without async flow could not read it again.
            if (start)
            {
                rows.Save = save = new StagedSave(TransactionOf(db), answered, OutboxInstrumentation.StartCommit(), rows.Save);
            }
            else
            {
                save = rows.Save ?? new StagedSave(TransactionOf(db), answered: false, began: 0, enclosing: null);
                rows.Save = save.Enclosing;
            }
            var tracker = db.ChangeTracker;
            var detect = tracker.AutoDetectChangesEnabled;
            tracker.AutoDetectChangesEnabled = false;
            try
            {
                var local = db.Set<OutboxMessageEntity>().Local;
                var list = rows.Rows;
                for (var i = list.Count - 1; i >= 0; i--)
                {
                    var item = list[i];
                    var entry = local.FindEntry(item.Row.Id);
                    // Only this same row counts: one detached and staged again under its id would be counted twice.
                    var state = entry is not null && ReferenceEquals(entry.Entity, item.Row) ? entry.State : EntityState.Detached;
                    item.Added = state == EntityState.Added;
                    if (state == EntityState.Detached)
                    {
                        list.RemoveAt(i);
                    }
                    else if (item.Added)
                    {
                        added++;
                        // This save inserts it, perhaps again after a transaction that was lost.
                        if (start) item.Open = true;
                    }
                    else if (state == EntityState.Unchanged && item.Open)
                    {
                        item.Open = false;
                        due++;
                    }
                }
                // Rule 3: rows still Added after a save that kept them so (SaveChanges(false)). The count alone is no proof, because
                // an interceptor can answer a save without writing.
                if (saved is { } count && added > 0 && !save.Answered && count >= added)
                {
                    foreach (var item in list)
                    {
                        if (!item.Added || !item.Open) continue;
                        item.Open = false;
                        due++;
                    }
                }
            }
            finally { tracker.AutoDetectChangesEnabled = detect; }
        }
        if (due > 0)
        {
            // Only a save that EF committed itself, and once: a save that also writes AddPendingMessage events records its own.
            if (save.Transaction is null && !save.Answered && !HasOpenAttempt(db)) OutboxInstrumentation.RecordCommit(save.Began);
            GiveStagedSignal(save.Transaction, due);
        }
        return start ? added : 0;
    }

    private static object? TransactionOf(DbContext db) =>
        (object?)db.Database.CurrentTransaction?.GetDbTransaction() ?? AmbientOrEnlisted(db);

    private static bool HasTransaction(DbContext db) => db.Database.CurrentTransaction is not null || AmbientOrEnlisted(db) is not null;

    private static bool HasOpenAttempt(DbContext db)
    {
        if (!Contexts.TryGetValue(db, out var state)) return false;
        lock (state) return state.Attempt is not null;
    }

    /// <summary>
    /// Rule 4: a due signal is given at once without a transaction, at the commit of a <see cref="DbTransaction"/>, or at the end
    /// of a System.Transactions transaction that was not aborted.
    /// </summary>
    private void GiveStagedSignal(object? transaction, int due)
    {
        OutboxInstrumentation.CountEnqueued(due);
        var notifier = _notifier ?? Nobody;
        switch (transaction)
        {
            case null:
                Signal(notifier);
                break;
            case DbTransaction dbTransaction:
                StagedDues.GetOrCreateValue(dbTransaction).Notifier = notifier;
                break;
            default:
                SignalWhenCompleted(notifier, (System.Transactions.Transaction)transaction);
                break;
        }
    }

    /// <summary>
    /// Refuses a save of staged rows that EF would not run in one transaction: each batch would commit by itself. A save that
    /// holds none yet is marked, so that <see cref="Stage{T}"/> refuses a row that a later interceptor adds while it runs.
    /// </summary>
    private void StartStagedSave(DbContext? db, bool answered)
    {
        var inPieces = !answered && db is IOutboxDbContext && db.Database.AutoTransactionBehavior == AutoTransactionBehavior.Never
            && !HasTransaction(db);
        // The mark needs the list, also on a context that never staged.
        if (inPieces) Staged.GetValue(db!, static context => new StagedRows(context.ContextId));
        var added = LookAtStaged(db, start: true, saved: null, answered);
        if (!inPieces) return;
        // ! inPieces is true only for a context, and its list was made above.
        Staged.TryGetValue(db!, out var rows);
        lock (rows!)
        {
            if (added == 0)
            {
                rows.Save!.InPieces = true;
                return;
            }
            // This save ends here, without a callback.
            rows.Save = rows.Save!.Enclosing;
        }
        ThrowInPieces();
    }

    private static void ThrowInPieces() =>
        ThrowHelper.ThrowInvalidOperationException("This save holds staged events, but AutoTransactionBehavior is Never and there is "
            + "no transaction, so its batches could commit apart. Begin a transaction, or keep the default behavior.");

    private static void GiveStagedDue(DbTransaction transaction)
    {
        if (StagedDues.TryGetValue(transaction, out var due) && Interlocked.Exchange(ref due.Notifier, null) is { } notifier)
            Signal(notifier);
    }

    /// <summary>For a transaction that is committed outside EF: whether saves of the context stored events in it. The caller then wakes the
    /// dispatcher after the commit. True once.</summary>
    internal static bool TakeDue(DbContext context, DbTransaction transaction)
    {
        var due = StagedDues.TryGetValue(transaction, out var staged) && Interlocked.Exchange(ref staged.Notifier, null) is not null;
        if (!Contexts.TryGetValue(context, out var state)) return due;
        lock (state)
        {
            due |= state.SavedIn is not null;
            state.SavedIn = null;
        }
        return due;
    }

    // A rollback drops a due signal, and so does a new transaction on the same object, which Npgsql uses again.
    private static void DropStagedDue(DbTransaction transaction)
    {
        if (StagedDues.TryGetValue(transaction, out var due)) Volatile.Write(ref due.Notifier, null);
    }

    public override void SaveChangesFailed(DbContextErrorEventData eventData) => LookAtStaged(eventData.Context, start: false, saved: null);

    public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        LookAtStaged(eventData.Context, start: false, saved: null);
        return Task.CompletedTask;
    }

    public DbTransaction TransactionStarted(DbConnection connection, TransactionEndEventData eventData, DbTransaction result)
    {
        DropStagedDue(result);
        return result;
    }

    public ValueTask<DbTransaction> TransactionStartedAsync(DbConnection connection, TransactionEndEventData eventData,
        DbTransaction result, CancellationToken cancellationToken = default)
    {
        DropStagedDue(result);
        return ValueTask.FromResult(result);
    }

    public void TransactionRolledBack(DbTransaction transaction, TransactionEndEventData eventData) => DropStagedDue(transaction);

    public Task TransactionRolledBackAsync(DbTransaction transaction, TransactionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        DropStagedDue(transaction);
        return Task.CompletedTask;
    }

    /// <summary>A transaction's due signal: the notifier to call at its commit, or null.</summary>
    private sealed class StagedDue
    {
        public IOutboxNotifier? Notifier;
    }
}

/// <summary>The rows that <see cref="DbContextOutbox.Stage{T}(T)"/> added to one lease of a context (rule 1 of the wake rule).</summary>
internal sealed class StagedRows(DbContextId lease)
{
    private DbContextId _lease = lease;
    public List<StagedRow> Rows { get; } = [];
    /// <summary>The outbox interceptor of the context. Not reset per lease: a pool keeps the options.</summary>
    public OutboxSaveChangesInterceptor? Interceptor { get; set; }
    /// <summary>The save that runs now, or null. A save that threw before EF's own work gets no callback and stays here.</summary>
    public StagedSave? Save { get; set; }

    public void ResetForLease(DbContextId lease)
    {
        if (_lease == lease) return;
        _lease = lease;
        Rows.Clear();
        Save = null;
    }
}

/// <summary>What one running save began with.</summary>
internal sealed class StagedSave(object? transaction, bool answered, long began, StagedSave? enclosing)
{
    // Saves that threw before EF's own work stay in the chain, so it is cut; no real nesting is this deep.
    private const int MaxDepth = 16;
    private readonly int _depth = enclosing is null ? 0 : enclosing._depth + 1;

    /// <summary>The transaction the save began in: a DbTransaction, a System.Transactions one, or null.</summary>
    public object? Transaction { get; } = transaction;
    /// <summary>An earlier interceptor answered the save, so its count proves nothing.</summary>
    public bool Answered { get; } = answered;
    /// <summary>The start for <c>outbox.commit_duration</c>, or 0.</summary>
    public long Began { get; } = began;
    /// <summary>The save around this one, given back when this one ends.</summary>
    public StagedSave? Enclosing { get; } = enclosing;
    /// <summary>EF would commit each batch of the save by itself, so no event may join it.</summary>
    public bool InPieces { get; set; }
}

/// <summary>A staged row and its one flag: its signal is open.</summary>
internal sealed class StagedRow(OutboxMessageEntity row)
{
    public OutboxMessageEntity Row { get; } = row;
    public bool Open { get; set; } = true;
    /// <summary>Scratch of one look: the row was Added.</summary>
    public bool Added { get; set; }
}
