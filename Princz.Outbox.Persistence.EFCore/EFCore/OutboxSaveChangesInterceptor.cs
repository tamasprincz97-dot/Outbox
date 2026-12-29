using CommunityToolkit.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Npgsql;

namespace Princz.Outbox.Persistence.EFCore;

/// <summary>
/// Adds pending messages to the same SaveChanges transaction as the application's entities.
/// Register via optionsBuilder.AddInterceptors(...). Prefer the context-bound overloads: they throw on a context without
/// this interceptor and cannot reach another context of the flow.
/// </summary>
/// <param name="serializer">Serializes the pending messages at save.</param>
/// <param name="timeProvider">The clock the id check (<see cref="OutboxOptions.MaxIdClockSkew"/>) uses.</param>
/// <param name="maxIdClockSkew">Defaults to <see cref="OutboxOptions.DefaultMaxIdClockSkew"/>.</param>
/// <param name="maxIdAge">See <see cref="OutboxOptions.MaxIdAge"/>; null keeps only the 2020-01-01 floor.</param>
/// <param name="notifier">
/// Signalled once a save that added messages is committed: right after a save that EF commits itself, or when a
/// transaction started through the context commits. A save that repeats a rolled-back one counts too. An enlisted
/// <c>DbTransaction</c> committed outside EF gives no signal, nor does an EF commit whose answer was lost; then the messages
/// wait for the worker's poll. In a <c>TransactionScope</c>, or a System.Transactions transaction the context was enlisted
/// in, the signal comes once, when that transaction has ended with any status but <c>Aborted</c>, so also when the answer
/// of its commit was lost. The notifier is then called without an ambient transaction.
/// </param>
public sealed partial class OutboxSaveChangesInterceptor(IOutboxSerializer serializer, TimeProvider timeProvider, TimeSpan? maxIdClockSkew = null,
    TimeSpan? maxIdAge = null, IOutboxNotifier? notifier = null) : SaveChangesInterceptor, IDbTransactionInterceptor
{
    // The chain's links are immutable so additions in a child ExecutionContext cannot mutate its parent.
    // Each entry has shared ownership: consuming it survives AsyncLocal value restoration.
    private static readonly AsyncLocal<PendingMessage?> Pending = new();
    private static readonly ConditionalWeakTable<DbContext, ContextPendingMessages> Contexts = new();
    // One for each notifier, so that every interceptor of a notifier adds the same handler, and another notifier its own.
    private static readonly ConditionalWeakTable<IOutboxNotifier, CompletedSignal> CompletedSignals = new();

    /// <summary>
    /// How many rounds of rows a save builds at most. Building a row runs application code, which may enqueue another event;
    /// each round builds the rows of the events the round before enqueued.
    /// </summary>
    private const int MaxBuildRounds = 64;

    private const string BlockedMessage = "An event of this context was left without an outbox row by an earlier save that "
        + "failed, so this save was rolled back. Save again on the same context after fixing the cause, or discard the context. "
        + "The inner exception is the cause.";

    /// <summary>The <see cref="SaveAttempt.AnsweredCount"/> of a save no interceptor answered. A negative count is no evidence.</summary>
    private const int NotAnswered = -1;

    /// <summary>The <see cref="SaveAttempt.BlockedBy"/> of an attempt blocked without an exception.</summary>
    private static readonly Exception NoCause = new("The save was answered without a write or canceled by EF.");

    private readonly IOutboxSerializer _serializer = serializer;
    private readonly TimeProvider _timeProvider = timeProvider;
    private readonly TimeSpan _maxIdClockSkew = maxIdClockSkew ?? OutboxOptions.DefaultMaxIdClockSkew;
    private readonly TimeSpan? _maxIdAge = maxIdAge;
    private readonly IOutboxNotifier? _notifier = notifier;
    private EventHandler<SavedChangesEventArgs>? _onSavedChanges;
    private EventHandler<SaveChangesFailedEventArgs>? _onSaveChangesFailed;

    /// <summary>
    /// Buffers a message for the next outbox-enabled context saved in this async flow.
    /// Inherited messages are consumed once; additions in a child flow stay in that child.
    /// Use the context-bound overload to select a particular context. <typeparamref name="T"/> must match the runtime type.
    /// This overload does not know the context, so it cannot check that one has the interceptor: a flow whose contexts all
    /// lack it loses the message without an error. Prefer the context-bound overload, which checks.
    /// </summary>
    [Obsolete("This overload does not know the context, so an event is lost without an error when no context of the flow has the interceptor. Call AddPendingMessage(dbContext, ...) instead.", DiagnosticId = "OUTBOX001")]
    public static void AddPendingMessage<T>(T message) where T : IOutboxEvent =>
        AddPendingMessage(typeof(T), message);

    /// <summary>
    /// Buffers a message by runtime type for the next save in this async flow. Like the generic ambient overload it cannot
    /// check for the interceptor; prefer the context-bound overload.
    /// </summary>
    [Obsolete("This overload does not know the context, so an event is lost without an error when no context of the flow has the interceptor. Call AddPendingMessage(dbContext, ...) instead.", DiagnosticId = "OUTBOX001")]
    public static void AddPendingMessage(Type messageType, object message)
    {
        var id = ValidateMessage(messageType, message);
        Pending.Value = new PendingMessage(messageType, message, id, OutboxEventId.CurrentTraceParent(), TrimConsumedHead());
    }

    /// <summary>
    /// Buffers a message exclusively for <paramref name="dbContext"/>. Failed or canceled saves
    /// retain it for a retry on that same context; an EF Core inbox session on the context that ends without a commit drops it
    /// with the tracked rows; disposing the context abandons its pending work.
    /// <typeparamref name="T"/> must match the runtime type. The first add on a context is a use of it: it runs
    /// OnConfiguring and fixes the options, so set the tenant or connection before it, and do not run it at the same time as
    /// another first use of the context.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The context has no <see cref="OutboxSaveChangesInterceptor"/>, so the message would never be written. Nothing is buffered.
    /// </exception>
    public static void AddPendingMessage<T>(DbContext dbContext, T message) where T : IOutboxEvent =>
        AddPendingMessage(dbContext, typeof(T), message);

    /// <summary>
    /// Buffers a message by runtime type exclusively for the specified context. The first add on a context is a use of it:
    /// it runs OnConfiguring and fixes the options, so set the tenant or connection before it, and do not run it at the same
    /// time as another first use of the context.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The context has no <see cref="OutboxSaveChangesInterceptor"/>, so the message would never be written. Nothing is buffered.
    /// </exception>
    public static void AddPendingMessage(DbContext dbContext, Type messageType, object message)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        if (dbContext is not IOutboxDbContext)
            ThrowHelper.ThrowArgumentException(nameof(dbContext), $"The context must implement {nameof(IOutboxDbContext)}.");
        var id = ValidateMessage(messageType, message);
        var state = Contexts.GetValue(dbContext, static context => new ContextPendingMessages(context.ContextId));
        lock (state)
        {
            state.ResetForLease(dbContext.ContextId);
            // Under the lock, not in the factory above: that can run on several threads at once, and this may be the
            // context's first use, which EF initialises without a lock. A pooled instance keeps its options, so once is enough.
            if (!state.Intercepted)
            {
                EnsureIntercepted(dbContext);
                state.Intercepted = true;
            }
            state.Pending.Add(new PendingEntry(messageType, message, id, OutboxEventId.CurrentTraceParent()));
        }
    }

    /// <summary>
    /// Drops the messages bound to <paramref name="dbContext"/> that no save has written, and ends the save attempt that a failed
    /// save left open. An inbox session that ends without a commit calls it beside clearing the change tracker, so an event goes
    /// with the rows of its attempt. Ambient messages belong to the flow: those the attempt claimed are released, not dropped.
    /// </summary>
    internal static void DropPendingMessages(DbContext dbContext)
    {
        if (!Contexts.TryGetValue(dbContext, out var state)) return;
        // Cleared in place, not removed from the table: another thread may hold the state already and add to it after this.
        lock (state)
        {
            // EF clears these handlers only with a new lease or on disposal, and this lease goes on.
            if (state.Attempt is { } attempt) Unsubscribe(dbContext, attempt);
            state.Abandon();
        }
    }

    /// <summary>Whether events added to this lease of the context still wait beside the change tracker for a save.</summary>
    internal static bool HasPendingMessages(DbContext dbContext)
    {
        if (!Contexts.TryGetValue(dbContext, out var state)) return false;
        lock (state)
        {
            state.ResetForLease(dbContext.ContextId);
            return state.Pending.Count > 0;
        }
    }

    /// <summary>Throws unless the context has an outbox interceptor: without one its bound events are never written.</summary>
    private static void EnsureIntercepted(DbContext dbContext)
    {
        if (FindInterceptor(dbContext) is not null)
            return;

        ThrowHelper.ThrowInvalidOperationException($"The context {dbContext.GetType().FullName} has no {nameof(OutboxSaveChangesInterceptor)}, "
            + "so this event would never be written. Add it where the context is configured: options.UseOutbox(serviceProvider) after "
            + "services.AddOutboxWriter(), or options.AddInterceptors(interceptor).");
    }

    /// <summary>The schema of the host's store, inbox and notifier, null when nothing names one. Set by <c>AddOutboxWriter</c> only: an
    /// interceptor built by hand knows no host, so it checks nothing.</summary>
    internal Func<string?>? HostSchema { get; init; }
    private Microsoft.EntityFrameworkCore.Metadata.IModel? _checkedModel;

    /// <summary>
    /// Refuses events on a context whose tables are not in the host's schema: no worker of this host would read them, or its
    /// notifier would wake another service. One reference comparison for a model that was checked before.
    /// </summary>
    private void CheckSchema(DbContext dbContext)
    {
        if (HostSchema is null || ReferenceEquals(_checkedModel, dbContext.Model)) return;
        var schema = OutboxModelLayout.SqlOf(dbContext).Schema;
        var known = HostSchema();
        if (known is null && schema != Npgsql.OutboxSchemaName.Default)
        {
            ThrowHelper.ThrowInvalidOperationException($"The model of {dbContext.GetType().Name} has the library's tables in the schema {schema}, "
                + $"but nothing else in this host knows that schema. Call services.AddOutboxSchema(\"{schema}\").");
        }
        if (known is not null && known != schema) EFCoreOutboxServiceCollectionExtensions.ThrowOtherSchema(dbContext, schema, known);
        _checkedModel = dbContext.Model;
    }

    /// <summary>The first outbox interceptor of the context, or null. Allocates nothing: it runs at the first add on each context.</summary>
    private static OutboxSaveChangesInterceptor? FindInterceptor(DbContext dbContext) =>
        (dbContext.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>()?.Interceptors
            ?.FirstOrDefault(static interceptor => interceptor is OutboxSaveChangesInterceptor)
        // The second list: interceptors registered in EF's internal service provider (UseInternalServiceProvider, an options
        // extension).
        ?? dbContext.GetService<IEnumerable<IInterceptor>>().FirstOrDefault(static interceptor => interceptor is OutboxSaveChangesInterceptor))
        as OutboxSaveChangesInterceptor;

    /// <summary>Whether an event added with AddPendingMessage to this lease of the context, and not yet saved, has the id.</summary>
    private static bool HoldsPendingMessage(DbContext dbContext, Guid id)
    {
        if (!Contexts.TryGetValue(dbContext, out var state)) return false;
        lock (state)
        {
            state.ResetForLease(dbContext.ContextId);
            foreach (var entry in state.Pending)
                if (entry.Id == id) return true;
            return false;
        }
    }

    /// <summary>Returns the message's id, read once here so a retried save writes the same row id.</summary>
    private static Guid ValidateMessage(Type messageType, object message)
    {
        ArgumentNullException.ThrowIfNull(messageType);
        ArgumentNullException.ThrowIfNull(message);
        if (message is not IOutboxEvent outboxEvent)
            return ThrowHelper.ThrowArgumentException<Guid>(nameof(message), $"Message of type '{message.GetType().FullName}' must implement {nameof(IOutboxEvent)}.");
        MessageTypeHelper.EnsureExactType(messageType, message);
        return OutboxEventId.Of(outboxEvent);
    }

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        StartStagedSave(eventData.Context, result.HasResult);
        if (!result.HasResult || !CountSuppressedSave(eventData.Context))
            AddPendingMessages(eventData.Context, CancellationToken.None, result.HasResult ? result.Result : NotAnswered);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        // A canceled save that brings no event an open attempt does not cover throws at once, so a nested one leaves the open
        // attempt to the save around it. One that brings events goes on: the first token check of AddPendingMessages blocks it.
        if (cancellationToken.IsCancellationRequested && !HasUncoveredEvents(eventData.Context))
            cancellationToken.ThrowIfCancellationRequested();
        StartStagedSave(eventData.Context, result.HasResult);
        if (result.HasResult && CountSuppressedSave(eventData.Context))
            return ValueTask.FromResult(result);
        // A save with events checks the token before each round of rows and then leaves it to EF, whose cancellation
        // callback ends the attempt, so a canceled save is blocked like a failed one. EF does not check the token of a save
        // that an interceptor answered; that save's callback blocks the attempt instead.
        if (!AddPendingMessages(eventData.Context, cancellationToken, result.HasResult ? result.Result : NotAnswered))
            cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(result);
    }

    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        LookAtStaged(eventData.Context, start: false, eventData.EntitiesSavedCount);
        SignalOrDefer(eventData.Context, FinishIfWritten(eventData.Context, eventData.EntitiesSavedCount));
        return result;
    }

    public override ValueTask<int> SavedChangesAsync(
        SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        LookAtStaged(eventData.Context, start: false, eventData.EntitiesSavedCount);
        SignalOrDefer(eventData.Context, FinishIfWritten(eventData.Context, eventData.EntitiesSavedCount));
        return ValueTask.FromResult(result);
    }

    public void TransactionCommitted(System.Data.Common.DbTransaction transaction, TransactionEndEventData eventData)
    {
        SignalIfSavedIn(eventData);
        GiveStagedDue(transaction);
    }

    public Task TransactionCommittedAsync(System.Data.Common.DbTransaction transaction, TransactionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        SignalIfSavedIn(eventData);
        GiveStagedDue(transaction);
        return Task.CompletedTask;
    }

    /// <summary>Signals now when EF committed the save itself; inside a transaction, when that transaction commits.</summary>
    private void SignalOrDefer(DbContext? context, int saved)
    {
        // A save that saved messages always has a state.
        if (context is null || !Contexts.TryGetValue(context, out var state)) return;
        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction? transaction;
        System.Transactions.Transaction? outer;
        lock (state)
        {
            outer = state.Outer;
            // Kept while an attempt is open: a save around this one may still write it.
            if (saved > 0 || state.Attempt is null) state.Outer = null;
            if (saved == 0 || _notifier is null) return;
            transaction = context.Database.CurrentTransaction;
            state.SavedIn = transaction?.TransactionId ?? (state.RowsStillAdded || outer is not null ? Guid.Empty : null);
        }
        if (transaction is not null) return;
        if (outer is null)
        {
            Signal(_notifier);
            return;
        }
        SignalWhenCompleted(_notifier, outer);
    }

    /// <summary>Signals once when <paramref name="outer"/> has ended with any status but Aborted.</summary>
    private static void SignalWhenCompleted(IOutboxNotifier notifier, System.Transactions.Transaction outer)
    {
        // Removed before it is added, under one lock, so two contexts that save at the same moment do not both add it: one
        // registration, so one signal, for any number of saves, contexts and interceptors of one notifier in the transaction.
        // The list belongs to the transaction itself, so it also works when Transaction.Current is another clone. A
        // transaction that ended meanwhile calls the handler at once.
        var signal = CompletedSignals.GetValue(notifier, static notifier => new CompletedSignal(notifier));
        System.Transactions.TransactionCompletedEventHandler handler = signal.OnTransactionCompleted;
        try
        {
            lock (signal)
            {
                outer.TransactionCompleted -= handler;
                outer.TransactionCompleted += handler;
            }
        }
        catch (Exception)
        {
            // A transaction disposed meanwhile (ObjectDisposedException) cannot say how it ended, and its rows may be committed.
            // The save succeeded, so it must not fail here; a wake that finds nothing costs the worker one poll.
            signal.SignalOutsideTransactions();
        }
    }

    /// <summary>Signals at the end of a System.Transactions transaction. It holds the notifier only, not a context.</summary>
    private sealed class CompletedSignal(IOutboxNotifier notifier)
    {
        // Every end but a rollback: a commit whose answer was lost (InDoubt) may have stored the rows.
        public void OnTransactionCompleted(object? sender, System.Transactions.TransactionEventArgs e)
        {
            if (e.Transaction?.TransactionInformation.Status == System.Transactions.TransactionStatus.Aborted) return;
            SignalOutsideTransactions();
        }

        // Without an ambient transaction: after an inner RequiresNew scope the outer one is current here, and a connection that
        // the notifier opens would join it.
        public void SignalOutsideTransactions()
        {
            using (new System.Transactions.TransactionScope(System.Transactions.TransactionScopeOption.Suppress))
                Signal(notifier);
        }
    }

    /// <summary>
    /// The System.Transactions transaction the context saves in. Read from EF's connection, not from Transaction.Current: a
    /// connection with <c>Enlist=false</c> does not join the ambient one. Without the extension method, which throws for a
    /// provider without enlistment. Null after scope.Complete() while the scope is still open, where Transaction.Current
    /// throws: EF's own connection then throws inside EF's save, whose failure path keeps or blocks the rows as for any failure.
    /// </summary>
    private static System.Transactions.Transaction? AmbientOrEnlisted(DbContext context)
    {
        if (context.GetService<Microsoft.EntityFrameworkCore.Storage.IDbContextTransactionManager>()
            is not Microsoft.EntityFrameworkCore.Storage.ITransactionEnlistmentManager manager)
            return null;
        if (manager.EnlistedTransaction is { } enlisted) return enlisted;
        try
        {
            return manager.CurrentAmbientTransaction;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private void SignalIfSavedIn(TransactionEndEventData eventData)
    {
        if (_notifier is null || eventData.Context is not { } context || !Contexts.TryGetValue(context, out var state)) return;
        lock (state)
        {
            if (state.SavedIn != eventData.TransactionId) return;
            state.SavedIn = state.RowsStillAdded ? Guid.Empty : null;
        }
        Signal(_notifier);
    }

    private static void Signal(IOutboxNotifier notifier)
    {
        // The rows are committed, so a notifier that throws must not fail the save or the end of the transaction.
        try
        {
            notifier.SignalNewMessages();
        }
        catch (Exception) { /* the poll still finds the rows */ }
    }

    // A save ends with one terminal callback: EF's SavedChanges or SaveChangesFailed event, or the interceptor's
    // SaveChangesCanceled. One exception: EF raises SavedChanges inside its try, so a SavedChanges handler that throws gives
    // SavedChanges and then SaveChangesFailed for one save (EF-2 of the 2026-11-23 review); the attempt sees both only when
    // the first did not end it (a suppressed-save swallow, the EnclosingSaves keep, or a block). The events, not the
    // interceptor's SaveChangesFailed, carry failure: EF raises the event for every failure inside its try (a concurrency
    // exception reaches only the event), and handling both would end one save twice.
    // A throw before that try (a later interceptor's SavingChanges, DetectChanges) reaches nothing and leaves the attempt
    // open until the context's next save ends it (AddPendingMessages, owner decision A-3).
    private void OnSavedChanges(object? sender, SavedChangesEventArgs e)
    {
        var context = (DbContext)sender!;
        SignalOrDefer(context, EndSave(context, e, failure: null));
    }

    // A failure after EF wrote and committed the rows (an earlier interceptor that throws from SavedChanges) ends the
    // attempt as saved, so it signals like a save. A save that PostgreSQL rolled back because of the row that blocks the
    // attempt fails with an error that names the cause; an exception thrown here replaces EF's.
    private void OnSaveChangesFailed(object? sender, SaveChangesFailedEventArgs e)
    {
        var context = (DbContext)sender!;
        var refused = IsBlockingRowRefused(context, e.Exception, out var cause);
        SignalOrDefer(context, EndSave(context, saved: null, e.Exception));
        if (refused) ThrowHelper.ThrowInvalidOperationException(BlockedMessage, cause ?? e.Exception);
    }

    public override void SaveChangesCanceled(DbContextEventData eventData)
    {
        LookAtStaged(eventData.Context, start: false, saved: null);
        SignalOrDefer(eventData.Context, EndSave(eventData.Context, saved: null, failure: null));
    }

    public override Task SaveChangesCanceledAsync(DbContextEventData eventData, CancellationToken cancellationToken = default)
    {
        LookAtStaged(eventData.Context, start: false, saved: null);
        SignalOrDefer(eventData.Context, EndSave(eventData.Context, saved: null, failure: null));
        return Task.CompletedTask;
    }

    /// <summary>Builds the save's attempt; false when the save has no events, so it opened none.</summary>
    private bool AddPendingMessages(DbContext? dbContext, CancellationToken cancellationToken, int answeredCount)
    {
        if (dbContext is not IOutboxDbContext outboxContext)
            return false;

        var started = OutboxInstrumentation.StartCommit();
        var ambientHead = TrimConsumedHead();
        if (!Contexts.TryGetValue(dbContext, out var state))
        {
            if (ambientHead is null)
                return false;
            state = Contexts.GetValue(dbContext, static context => new ContextPendingMessages(context.ContextId));
        }
        CheckSchema(dbContext);
        // An attempt still open here was either written or not. Written (its rows are Unchanged): an interceptor registered
        // before this one saves again from its SavedChanges (audit interceptors do), after EF accepted the rows and before
        // this SavedChanges ran; end it as saved. Not written: a save that may still write it is running around this one (a
        // nested save), EF called nothing back for a throw before its try (a later interceptor's SavingChanges,
        // DetectChanges, an app SaveChangesFailed handler that throws first), or it is blocked. End it as failed, which
        // detaches its rows, releases its ambient claims and keeps the bound entries, before the empty-save return; this
        // save then builds one attempt from everything pending, the ended attempt's messages included.
        // A save that an earlier interceptor answered gets here only with events no open attempt covers; otherwise
        // SavingChanges counts it instead (CountSuppressedSave).
        // ponytail: with acceptAllChangesOnSuccess false (entities stay Added after a real save) a nested save still ends the
        // outer attempt as failed; EF then inserts every Added row again and fails with 23505 (a known limit).
        var healedSaved = 0;
        var enclosingSaves = 0;
        EnclosingSave? enclosing = null;
        lock (state)
        {
            state.ResetForLease(dbContext.ContextId);
            if (state.Attempt is { } open)
            {
                var written = IsWritten(state);
                // A blocked attempt has no save left that writes it, so the save around this one is not counted. The answered
                // saves still open around this one owe a callback too, and none of them ends this save's attempt.
                if (!written && !open.Blocked)
                {
                    enclosingSaves = open.EnclosingSaves + open.SuppressedSaves + 1;
                    // Read before FinishSave and SignalOrDefer clear them: the save that owns the open attempt gets them back
                    // when this one ends without writing.
                    enclosing = new EnclosingSave(state.Outer, state.SaveStarted, open.EnclosingSaves, state.Enclosing);
                }
                try
                {
                    healedSaved = FinishSave(dbContext, succeeded: written);
                }
                catch (Exception ex)
                {
                    // A StateChanged handler threw while the rows were detached; the attempt is still open, so it is blocked.
                    Block(dbContext, state, open, ex);
                    throw;
                }
            }
        }
        // The outer save's own SavedChanges now finds no attempt, so its signal is sent here.
        SignalOrDefer(dbContext, healedSaved);

        SaveAttempt attempt;
        lock (state)
        {
            state.ResetForLease(dbContext.ContextId);
            // Asked again for every save, because the caller may have given up a repeat that failed.
            state.RepeatsSavedRow = false;
            if (state.SavedIn is { } savedIn && savedIn != dbContext.Database.CurrentTransaction?.TransactionId)
            {
                state.RepeatsSavedRow = TracksAddedRow(dbContext);
                state.RowsStillAdded = false;
                if (!state.RepeatsSavedRow) state.SavedIn = null;
            }
            // Read only by a save that can store an event or repeats a saved row. After scope.Complete() it reads null (see
            // AmbientOrEnlisted), so a save with an event there fails on EF's own connection inside EF's save, and an empty
            // save works.
            var events = state.Pending.Count != 0 || ambientHead is not null;
            state.Outer = events || state.RepeatsSavedRow ? AmbientOrEnlisted(dbContext) : null;
            if (!events)
                return false;
            // Sized for every candidate, so neither list grows while the save runs unless building a row enqueues more.
            var capacity = state.Pending.Count;
            for (var node = ambientHead; node is not null; node = node.Previous)
                capacity++;
            attempt = new SaveAttempt(capacity);
            // The bound entries are copied, not referenced: an add during the save may grow the list. They are claimed by
            // their count, which stays a prefix because only this attempt's end or a new lease removes entries.
            attempt.Messages.AddRange(state.Pending);
            attempt.BoundCount = state.Pending.Count;

            // The chain runs newest first; the claimed part is reversed so the rows keep their add order.
            for (var node = ambientHead; node is not null; node = node.Previous)
                attempt.Claim(node);
            attempt.Messages.Reverse(attempt.BoundCount, attempt.Messages.Count - attempt.BoundCount);
            if (attempt.Messages.Count == 0)
                return false;
            state.Attempt = attempt;
            // A nested save that replaces an open attempt reports from its own start, as the save that writes the rows. When it
            // ends without writing, EndSave gives the save around it back its own start and transaction (Enclosing).
            state.SaveStarted = started;
            state.Enclosing = enclosing;
            // A save from a Tracked handler can end the previous attempt after its first row was taken as the evidence.
            state.AttemptEntry = null;
            attempt.EnclosingSaves = enclosingSaves;
            attempt.AnsweredCount = answeredCount;
            attempt.Owner = this;
            dbContext.SaveChangesFailed += _onSaveChangesFailed ??= OnSaveChangesFailed;
            dbContext.SavedChanges += _onSavedChanges ??= OnSavedChanges;
        }

        var seen = ambientHead;
        try
        {
            // Building a row runs application code (the serializer, the CorrelationId getter, ChangeTracker handlers), which
            // may add an entity and enqueue its event. The entity is written by this save, so the event is taken too, in the
            // next round. A failure, a cancellation or too many rounds blocks the attempt through the catch below.
            var round = attempt.Messages;
            for (var rounds = 1; ; rounds++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // The time check needs the clock, so it runs here, at save; the add overloads check only for an empty id. Read
                // for each round: an id enqueued while the rows were built may be later than an earlier reading.
                var now = _timeProvider.GetUtcNow();
                foreach (var item in round)
                    OutboxMessageIds.EnsureTimeOrdered(item.Id, now, _maxIdClockSkew, _maxIdAge);
                foreach (var item in round)
                    Track(CreateRow(item));
                if (TakeAddedMessages(dbContext, state, attempt, ref seen) is not { } added)
                    return true;
                if (rounds == MaxBuildRounds)
                {
                    ThrowHelper.ThrowInvalidOperationException(
                        $"The outbox rows of this save were built in {MaxBuildRounds} rounds, and each round enqueued another "
                        + "event: a serializer, CorrelationId getter or ChangeTracker handler enqueues another event each time a "
                        + "row is built.");
                }
                round = added;
            }
        }
        catch (Exception ex)
        {
            // The round that failed may have enqueued events already: they stay with the context for its retry.
            TakeAddedMessages(dbContext, state, attempt, ref seen);
            Block(dbContext, state, attempt, ex);
            throw;
        }

        void Track(OutboxMessageEntity entity)
        {
            // Register before tracking so a tracking error also releases every created entity.
            attempt.AddedMessages.Add(entity);
            var entry = outboxContext.OutboxMessages.Add(entity);
            state.AttemptEntry ??= entry;
        }
    }

    /// <summary>
    /// Whether the save inserts outbox rows that are tracked already, before it builds its own. Walks the tracked entities, so it
    /// is asked only after a transaction that ended without a commit that EF saw.
    /// </summary>
    private static bool TracksAddedRow(DbContext dbContext)
    {
        var tracker = dbContext.ChangeTracker;
        var detect = tracker.AutoDetectChangesEnabled;
        tracker.AutoDetectChangesEnabled = false;
        try { return tracker.Entries<OutboxMessageEntity>().Any(static entry => entry.State == EntityState.Added); }
        finally { tracker.AutoDetectChangesEnabled = detect; }
    }

    /// <summary>
    /// Takes into <paramref name="attempt"/> the messages enqueued since its rows were built: the entries appended to the
    /// context's list, at the end of its bound prefix. A free ambient message added to this flow's chain above
    /// <paramref name="seen"/> is moved to that list first: it was enqueued while this context's rows were built, so it stays
    /// with this context for a retry even after the flow that enqueued it has ended. Returns the taken messages, or null when
    /// there are none or the attempt is no longer the context's.
    /// </summary>
    private static List<PendingEntry>? TakeAddedMessages(DbContext dbContext, ContextPendingMessages state, SaveAttempt attempt,
        ref PendingMessage? seen)
    {
        var head = TrimConsumedHead();
        lock (state)
        {
            state.ResetForLease(dbContext.ContextId);
            if (!ReferenceEquals(state.Attempt, attempt)) return null;
            if (!ReferenceEquals(head, seen))
            {
                // A seen node that has been consumed since is no longer in the chain, so the walk stops at the first node
                // reachable from it: an older one, which another context's save may have released meanwhile, is not this
                // save's to take.
                var from = state.Pending.Count;
                for (var node = head; node is not null && !Reaches(seen, node); node = node.Previous)
                {
                    if (!node.TryClaim(attempt)) continue;
                    // ! A node this attempt claimed keeps its payload until the attempt completes it.
                    state.Pending.Add(new PendingEntry(node.MessageType, node.Message!, node.Id, node.TraceParent));
                    node.Complete(attempt);
                }
                state.Pending.Reverse(from, state.Pending.Count - from);
                seen = TrimConsumedHead();
            }
            if (state.Pending.Count == attempt.BoundCount) return null;
            var added = state.Pending.GetRange(attempt.BoundCount, state.Pending.Count - attempt.BoundCount);
            attempt.Messages.InsertRange(attempt.BoundCount, added);
            attempt.BoundCount = state.Pending.Count;
            return added;
        }
    }

    /// <summary>True when <paramref name="node"/> is <paramref name="from"/> or one of the nodes before it in its chain.</summary>
    // ponytail: walks the whole chain for each node taken, only when building rows enqueued an ambient event.
    private static bool Reaches(PendingMessage? from, PendingMessage node)
    {
        for (; from is not null; from = from.Previous)
        {
            if (ReferenceEquals(from, node)) return true;
        }
        return false;
    }

    private OutboxMessageEntity CreateRow(in PendingEntry item)
    {
        var serializer = _serializer.For(item.MessageType);
        var (content, encoding) = serializer.Serialize(item.Message, item.MessageType);
        return new OutboxMessageEntity
        {
            Id = item.Id,
            TypeId = MessageTypeHelper.GetIdFromType(item.MessageType),
            Content = content,
            ContentFormat = serializer.Format,
            ContentEncoding = encoding,
            // Captured when the message was added, which is its enqueue: the save may run under another Activity.
            TraceParent = item.TraceParent,
            CorrelationId = OutboxEventId.CorrelationOf(item.Message, serializer),
            // Read at the save, not when the message was added: a consumer adds and saves within one delivery.
            Metadata = OutboxEventId.MetadataOf(item.Message, serializer),
        };
    }

    /// <summary>
    /// Blocks <paramref name="attempt"/>: its save ended without its rows written, and no known save around it can still write
    /// them. Its ambient claims are released at once, so another context may write those messages. One of its rows stays
    /// tracked as Added without content, which PostgreSQL refuses (SQLSTATE 23502), so a save that would write the context's
    /// other changes without these events, such as the save around a swallowed nested one, is rolled back. Only the context's
    /// next save that reaches this interceptor, or a new lease, ends a blocked attempt. Blocking again keeps the first cause.
    /// </summary>
    private static void Block(DbContext dbContext, ContextPendingMessages state, SaveAttempt attempt, Exception? cause)
    {
        lock (state)
        {
            if (!ReferenceEquals(state.Attempt, attempt))
                return;
            // No save is left that writes the rows, so none reads the transaction it began in.
            state.Outer = null;
            state.Enclosing = null;
            if (!attempt.Blocked)
            {
                attempt.BlockedBy = cause ?? NoCause;
                // No node may point at the attempt: its cause can reach the context, which the flow's chain would keep alive.
                foreach (var node in attempt.Ambient)
                    node.Release(attempt);
            }
            // Runs application code (ChangeTracker handlers), and the caller's exception must still reach the caller.
            try
            {
                // Clearing the content of a row that is still Added raises no EF event.
                var refused = attempt.AddedMessages.Find(row => dbContext.Entry(row).State == EntityState.Added);
                if (refused is not null)
                {
                    refused.Content = null!;
                }
                else
                {
                    // No row of the attempt is tracked: one is added that only exists to be refused.
                    refused = new OutboxMessageEntity
                    {
                        Id = Guid.CreateVersion7(), TypeId = 0, Content = null!, ContentFormat = default, ContentEncoding = default,
                    };
                    attempt.AddedMessages.Add(refused);
                    ((IOutboxDbContext)dbContext).OutboxMessages.Add(refused);
                }
                foreach (var row in attempt.AddedMessages)
                {
                    if (ReferenceEquals(row, refused))
                        continue;
                    var entry = dbContext.Entry(row);
                    if (entry.State == EntityState.Detached)
                    {
                        // A row that EF refused to track for a duplicate id stays among its rows to insert, Detached, and fails
                        // every later save of the context. Tracked under a new id, it can be detached properly.
                        row.Id = Guid.CreateVersion7();
                        entry.State = EntityState.Added;
                    }
                    entry.State = EntityState.Detached;
                }
            }
            // ponytail: a Tracking handler that throws here leaves the attempt blocked without a refused row, so a save around
            // this one can write the context's other changes without these events (a documented limit).
            catch (Exception) { /* the caller rethrows its own exception */ }
        }
    }

    /// <summary>
    /// True when <paramref name="exception"/> is PostgreSQL refusing the empty content of an outbox row while the context's
    /// attempt is blocked: the save was rolled back because of the block. <paramref name="cause"/> is what blocked it, or null.
    /// </summary>
    private static bool IsBlockingRowRefused(DbContext context, Exception exception, out Exception? cause)
    {
        cause = null;
        if (exception is not DbUpdateException { InnerException: PostgresException refused }
            || refused.SqlState != PostgresErrorCodes.NotNullViolation || !Contexts.TryGetValue(context, out var state))
            return false;
        lock (state)
        {
            if (state.Attempt is not { Blocked: true } attempt)
                return false;
            cause = ReferenceEquals(attempt.BlockedBy, NoCause) ? null : attempt.BlockedBy;
        }
        // The content column of the outbox table, whichever layout the model maps.
        var content = context.Model.FindEntityType(typeof(OutboxMessageEntity))?.FindProperty(nameof(OutboxMessageEntity.Content));
        return content?.GetTableColumnMappings().Any(mapping => mapping.Column.Name == refused.ColumnName
            && mapping.Column.Table.Name == refused.TableName && mapping.Column.Table.Schema == refused.SchemaName) == true;
    }

    /// <summary>
    /// True when EF wrote and accepted the attempt's rows. One save writes all of them or none, so the first decides. A blocked
    /// attempt is never written: the application's AcceptAllChanges can make its rows Unchanged.
    /// </summary>
    private static bool IsWritten(ContextPendingMessages state) =>
        state.Attempt is { Blocked: false } && state.AttemptEntry is { State: EntityState.Unchanged };

    // A save that an earlier interceptor answered writes nothing, and EF still ends it with one callback. While an attempt
    // is open that callback is not the attempt's own, so it is counted here and swallowed in EndSave. Returns false, and
    // counts nothing, when the context has events that no open attempt covers (a nested save that brought its own): that save
    // then builds an attempt like any other, and its answer without a write blocks it unless a save around it can write it.
    // ponytail: a later interceptor that throws in SavingChanges of that suppressed save leaves the count one too high; the
    // attempt's own callback is then swallowed, which still ends it as saved on evidence and otherwise leaves it to the
    // context's next save. Track save frames if that shows up.
    private static bool CountSuppressedSave(DbContext? dbContext) => !HasUncoveredEvents(dbContext, countSuppressed: true);

    /// <summary>
    /// True when the context has events that no open attempt covers: a free ambient one in this flow, or a bound one added
    /// after the open attempt took its events. Otherwise counts the save as suppressed when <paramref name="countSuppressed"/>.
    /// </summary>
    private static bool HasUncoveredEvents(DbContext? dbContext, bool countSuppressed = false)
    {
        if (dbContext is not IOutboxDbContext) return false;
        for (var node = TrimConsumedHead(); node is not null; node = node.Previous)
        {
            if (node.IsFree) return true;
        }
        if (!Contexts.TryGetValue(dbContext, out var state)) return false;
        lock (state)
        {
            state.ResetForLease(dbContext.ContextId);
            if (state.Pending.Count > (state.Attempt?.BoundCount ?? 0)) return true;
            if (countSuppressed && state.Attempt is { } attempt) attempt.SuppressedSaves++;
            return false;
        }
    }

    /// <summary>
    /// Ends the attempt as saved when EF has written its rows; otherwise leaves it for the save's terminal callback. Not 0 also
    /// when this save repeated an earlier, rolled-back save and has no attempt of its own.
    /// </summary>
    private static int FinishIfWritten(DbContext? dbContext, int savedCount)
    {
        if (dbContext is null || !Contexts.TryGetValue(dbContext, out var state)) return 0;
        lock (state)
        {
            // 0 is a save that wrote nothing, such as one that an interceptor answered: the repeat may still come.
            var repeated = state.RepeatsSavedRow && savedCount > 0;
            if (repeated)
            {
                state.RepeatsSavedRow = false;
                state.RowsStillAdded = TracksAddedRow(dbContext);
            }
            if (state.Attempt is null) return repeated ? 1 : 0;
            if (!IsWritten(state)) return 0;
            ReadOuterOfTheWritingSave(dbContext, state);
            return FinishSave(dbContext, succeeded: true);
        }
    }

    /// <summary>
    /// Reads again the transaction of the save that wrote a nested replacement's rows. A nested save that throws before EF's try
    /// (a later interceptor's SavingChanges, DetectChanges) gets no callback, so it cannot give the save around it back its
    /// transaction and start (<see cref="ContextPendingMessages.Enclosing"/>), and that save would write the rows with the
    /// nested one's. The current transaction is the writing save's own: when it differs from the recorded one, the innermost
    /// save around with the same one gives back its start too. Without a current one, the recorded one stays while it is still
    /// active, which a scope without async flow needs, and also when no save around has none. Not on the heal path of <see cref="AddPendingMessages"/>, where the
    /// current one can be a nested save's.
    /// </summary>
    // ponytail: a nested save in Suppress or a completed scope that throws there, inside a save outside any transaction, has
    // the same (no) transaction as that save, so the value of outbox.commit_duration starts with the nested save.
    private static void ReadOuterOfTheWritingSave(DbContext dbContext, ContextPendingMessages state)
    {
        if (state.Attempt is not { EnclosingSaves: > 0 }) return;
        var current = AmbientOrEnlisted(dbContext);
        if (Equals(state.Outer, current)) return;
        // A blocking wait in a scope without async flow: the save ended on another thread, still inside its transaction.
        if (current is null && IsActive(state.Outer!)) return;
        for (var frame = state.Enclosing; frame is not null; frame = frame.Next)
        {
            if (!Equals(frame.Outer, current)) continue;
            state.Outer = current;
            state.SaveStarted = frame.Started;
            return;
        }
        if (current is not null) state.Outer = current;
    }

    private static bool IsActive(System.Transactions.Transaction transaction)
    {
        try { return transaction.TransactionInformation.Status == System.Transactions.TransactionStatus.Active; }
        catch (ObjectDisposedException) { return false; }
    }

    /// <summary>
    /// A save's terminal callback: EF's SavedChanges or SaveChangesFailed event, or a cancellation. <paramref name="saved"/> is
    /// null for a failure, and <paramref name="failure"/> is EF's exception when there is one. Saved needs evidence: the rows
    /// are Unchanged, or the save kept them Added on purpose (acceptAllChangesOnSuccess false) and reports at least as many
    /// saved entities as the attempt added. A save that ends otherwise blocks the attempt, unless a save around it may still
    /// write the rows. A blocked attempt stays as it is.
    /// </summary>
    private static int EndSave(DbContext? dbContext, SavedChangesEventArgs? saved, Exception? failure)
    {
        if (dbContext is null || !Contexts.TryGetValue(dbContext, out var state)) return 0;
        lock (state)
        {
            if (state.Attempt is not { } attempt) return 0;
            var written = IsWritten(state);
            if (attempt.SuppressedSaves > 0)
            {
                attempt.SuppressedSaves--;
                if (!written) return 0;
                ReadOuterOfTheWritingSave(dbContext, state);
                return FinishSave(dbContext, succeeded: true);
            }
            if (attempt.Blocked) return 0;
            // The callback of a save that an earlier interceptor answered reports the answer as its saved count, which is no
            // evidence. Another callback may come first (a save from an app's SavedChanges handler), so the count is compared.
            var answered = saved is not null && saved.EntitiesSavedCount == attempt.AnsweredCount;
            if (answered) attempt.AnsweredCount = NotAnswered;
            // ponytail: with acceptAllChangesOnSuccess false a suppressor registered after this interceptor that returns a
            // count this large still looks like a save; nothing in EF's callbacks tells the two apart.
            written |= !answered && saved is { AcceptAllChangesOnSuccess: false } && saved.EntitiesSavedCount >= attempt.AddedMessages.Count;
            if (written)
            {
                ReadOuterOfTheWritingSave(dbContext, state);
                return FinishSave(dbContext, succeeded: true);
            }
            // The save that built this attempt took it over from one that may still write (a nested save inside that save's
            // SavingChanges). Its rows stay tracked for that save; each nested level that fails uses up one.
            // ponytail: a save that threw before EF's try has no callback and stays counted, so the failure of a later retry, or
            // of the save around it, keeps the claims until the context's next save instead of releasing them at once. The
            // callbacks cannot tell that from a nested failure with a save still to write, where releasing loses the messages.
            if (attempt.EnclosingSaves > 0)
            {
                attempt.EnclosingSaves--;
                // The save around this one may still write the rows in its own transaction, at any depth: a frame applies
                // while more saves are left than the attempt it was taken from had.
                while (state.Enclosing is { } frame && attempt.EnclosingSaves < frame.Saves)
                    state.Enclosing = frame.Next;
                if (state.Enclosing is { } around)
                {
                    state.Outer = around.Outer;
                    state.SaveStarted = around.Started;
                }
                return 0;
            }
            Block(dbContext, state, attempt, failure);
            return 0;
        }
    }

    /// <summary>
    /// Ends the save attempt; returns how many messages it saved (0 when it failed or had none). A failed attempt's rows are
    /// detached first: when a StateChanged handler throws, the attempt stays open with a row still tracked.
    /// </summary>
    private static int FinishSave(DbContext? dbContext, bool succeeded)
    {
        if (dbContext is null || !Contexts.TryGetValue(dbContext, out var state))
            return 0;

        int saved;
        lock (state)
        {
            var attempt = state.Attempt;
            if (attempt is null)
                return 0;
            if (!succeeded)
            {
                foreach (var message in attempt.AddedMessages)
                    dbContext.Entry(message).State = EntityState.Detached;
            }
            saved = succeeded ? attempt.Messages.Count : 0;
            var rowsAccepted = IsWritten(state);
            state.Attempt = null;
            var started = state.SaveStarted;
            state.SaveStarted = 0;
            state.Enclosing = null;
            state.AttemptEntry = null;
            Unsubscribe(dbContext, attempt);
            foreach (var node in attempt.Ambient)
            {
                if (succeeded)
                    node.Complete(attempt);
                else
                    node.Release(attempt);
            }
            if (succeeded)
            {
                state.RowsStillAdded = !rowsAccepted;
                // Saved, not necessarily committed: an enclosing transaction may still roll back.
                OutboxInstrumentation.CountEnqueued(attempt.Messages.Count);
                // A commit time only for a save that EF committed itself: inside a transaction the rows are not durable yet.
                if (started != 0 && dbContext.Database.CurrentTransaction is null && state.Outer is null)
                    OutboxInstrumentation.RecordCommit(started);
                state.Pending.RemoveRange(0, attempt.BoundCount);
            }
        }
        Pending.Value = TrimConsumedHead();
        return saved;
    }

    /// <summary>Removes the handlers that <paramref name="attempt"/> added to the context's events.</summary>
    private static void Unsubscribe(DbContext dbContext, SaveAttempt attempt)
    {
        if (attempt.Owner is not { } owner) return;
        dbContext.SaveChangesFailed -= owner._onSaveChangesFailed;
        dbContext.SavedChanges -= owner._onSavedChanges;
    }

    private static PendingMessage? TrimConsumedHead()
    {
        var node = Pending.Value;
        while (node is not null && node.IsConsumed)
            node = node.Previous;
        return node;
    }

    private sealed class ContextPendingMessages(DbContextId contextId)
    {
        private DbContextId _contextId = contextId;
        public List<PendingEntry> Pending { get; } = [];
        public SaveAttempt? Attempt { get; set; }
        /// <summary>
        /// The entry of the open attempt's first outbox entity: its state is the evidence that EF wrote the attempt's rows.
        /// Kept here, not on the attempt: a claimed ambient node points at its attempt and may outlive the context in the
        /// flow's chain, and an entry reaches the context and its whole tracked graph.
        /// </summary>
        public EntityEntry<OutboxMessageEntity>? AttemptEntry { get; set; }
        /// <summary>
        /// The commit-time start of the open attempt's save (0 when nobody listened at its start). Kept here, not on the
        /// attempt, so the attempt keeps its size; the context's state is allocated once per context.
        /// </summary>
        public long SaveStarted { get; set; }
        /// <summary>
        /// The transaction and commit-time start of the saves around the open attempt's save that may still write its rows,
        /// innermost first; null when its <see cref="SaveAttempt.EnclosingSaves"/> is zero. Allocated only by a nested save that
        /// replaces an open attempt. Kept here, not on the attempt, for the same reason as <see cref="SaveStarted"/>.
        /// </summary>
        public EnclosingSave? Enclosing { get; set; }
        /// <summary>
        /// The transaction that holds saved, not yet committed messages; its commit signals the notifier. Guid.Empty for one that
        /// EF does not end (an ambient or enlisted one), or when <see cref="RowsStillAdded"/> leaves it open whether they are
        /// stored. Null once the messages are committed, or when nobody is to be notified.
        /// </summary>
        public Guid? SavedIn { get; set; }
        /// <summary>
        /// The System.Transactions transaction the running save joined, read when it began, on the caller's thread: a blocking
        /// wait on SaveChangesAsync in a <c>TransactionScope</c> without async flow ends the save on another thread, where
        /// none is current. Null when there is none, and once the save has ended. A nested save that ends without writing puts
        /// back the one of the save around it (<see cref="Enclosing"/>); after one that threw before EF's try, the save that
        /// writes the rows reads it again (<see cref="ReadOuterOfTheWritingSave"/>).
        /// </summary>
        public System.Transactions.Transaction? Outer { get; set; }
        /// <summary>
        /// The save that runs inserts outbox rows of an earlier one again: the transaction <see cref="SavedIn"/> ended without a
        /// commit, and rows are still Added (acceptAllChangesOnSuccess false) or the application made them Added again. A repeat
        /// without a new message has no attempt, so the next SavedChanges that reports saved rows signals for it. No row is
        /// remembered here: that would keep its content alive after the application cleared the tracker.
        /// </summary>
        public bool RepeatsSavedRow { get; set; }
        /// <summary>
        /// The last save that counted as done left its rows Added. Either the caller wanted that (acceptAllChangesOnSuccess
        /// false), or an interceptor registered after this one answered the save, and EF's callbacks do not tell which. So the
        /// save signals, and the next one still looks for the rows: a wake may be needless, but none is missed.
        /// </summary>
        public bool RowsStillAdded { get; set; }
        /// <summary>A bound add found the outbox interceptor on this context. Not reset per lease: a pool keeps the options.</summary>
        public bool Intercepted { get; set; }

        public void ResetForLease(DbContextId currentContextId)
        {
            if (_contextId == currentContextId)
                return;

            // A pooled DbContext instance is reused; its lease identifies the logical owner.
            Abandon();
            _contextId = currentContextId;
        }

        /// <summary>Abandons explicit work and releases any ambient snapshot. The list keeps its buffer.</summary>
        public void Abandon()
        {
            if (Attempt is { } attempt)
            {
                foreach (var node in attempt.Ambient)
                    node.Release(attempt);
            }

            Pending.Clear();
            Attempt = null;
            AttemptEntry = null;
            SaveStarted = 0;
            Enclosing = null;
            SavedIn = null;
            Outer = null;
            RepeatsSavedRow = false;
            RowsStillAdded = false;
        }
    }

    /// <summary>
    /// One save's messages: the context's first <see cref="BoundCount"/> entries, then the ambient nodes it claimed, in add
    /// order, as copies, so the save reads no list another thread may grow.
    /// </summary>
    private sealed class SaveAttempt(int capacity)
    {
        public List<PendingEntry> Messages { get; } = new(capacity);
        public int BoundCount { get; set; }
        public List<PendingMessage> Ambient { get; } = [];
        public List<OutboxMessageEntity> AddedMessages { get; } = new(capacity);
        /// <summary>Saves answered by an earlier interceptor while this attempt is open; each owes one callback to swallow.</summary>
        public int SuppressedSaves { get; set; }
        /// <summary>
        /// Saves that may still write this attempt's rows after the current one fails: one more than the not-written attempt it
        /// replaced had, because the save that owned that one may be running around this one. Zero when it replaced a blocked
        /// attempt or none.
        /// </summary>
        public int EnclosingSaves { get; set; }
        /// <summary>True once <see cref="Block"/> ran: the rows were not written, and one of them is refused by the database.</summary>
        public bool Blocked => BlockedBy is not null;
        /// <summary>
        /// The count an earlier interceptor answered the save that built this attempt with, until a callback reports it;
        /// otherwise <see cref="NotAnswered"/>. An int and a derived <see cref="Blocked"/> keep the object at its old size.
        /// </summary>
        public int AnsweredCount { get; set; } = NotAnswered;
        /// <summary>
        /// What blocked the attempt: <see cref="NoCause"/> when its save was answered without a write or canceled by EF; null
        /// while it is not blocked.
        /// </summary>
        public Exception? BlockedBy { get; set; }
        /// <summary>The interceptor whose DbContext.SavedChanges and SaveChangesFailed handlers the attempt subscribed.</summary>
        public OutboxSaveChangesInterceptor? Owner { get; set; }

        public void Claim(PendingMessage node)
        {
            if (!node.TryClaim(this))
                return;
            Ambient.Add(node);
            // ! A node this attempt claimed keeps its payload until the attempt completes it.
            Messages.Add(new PendingEntry(node.MessageType, node.Message!, node.Id, node.TraceParent));
        }
    }

    /// <summary>
    /// The <see cref="ContextPendingMessages.Outer"/> and <see cref="ContextPendingMessages.SaveStarted"/> of a save that a nested
    /// save interrupted. They apply again while the attempt has at least <paramref name="Saves"/> enclosing saves left: the
    /// count the interrupted save's attempt had, so a save around that one takes over below it (<paramref name="Next"/>).
    /// </summary>
    private sealed record EnclosingSave(System.Transactions.Transaction? Outer, long Started, int Saves, EnclosingSave? Next);

    /// <summary>A buffered message. TraceParent is the traceparent of the Activity recorded when it was added.</summary>
    private readonly record struct PendingEntry(Type MessageType, object Message, Guid Id, string? TraceParent);

    /// <summary>
    /// An ambient message: a link of the flow's chain (<see cref="Previous"/>) that any context's save may claim, so it carries
    /// its claim state. A context-bound message is a <see cref="PendingEntry"/> in its context's list.
    /// </summary>
    private sealed class PendingMessage(Type messageType, object message, Guid id, string? traceParent, PendingMessage? previous)
    {
        private static readonly object Consumed = new();
        private object? _owner;

        public PendingMessage? Previous { get; } = previous;
        public Type MessageType { get; } = messageType;
        public Guid Id { get; } = id;
        /// <summary>Null once consumed. Read only by the attempt that claimed it, so never null there.</summary>
        public object? Message { get; private set; } = message;
        public string? TraceParent { get; private set; } = traceParent;

        public bool IsConsumed => ReferenceEquals(Volatile.Read(ref _owner), Consumed);

        public bool IsFree => Volatile.Read(ref _owner) is null;

        public bool TryClaim(SaveAttempt owner) => Interlocked.CompareExchange(ref _owner, owner, null) is null;

        public void Complete(SaveAttempt owner)
        {
            if (!ReferenceEquals(Volatile.Read(ref _owner), owner))
                return;
            // A restored parent chain must not retain the consumed payload.
            Message = null;
            TraceParent = null;
            Interlocked.Exchange(ref _owner, Consumed);
        }

        public void Release(SaveAttempt owner) => Interlocked.CompareExchange(ref _owner, null, owner);
    }
}
