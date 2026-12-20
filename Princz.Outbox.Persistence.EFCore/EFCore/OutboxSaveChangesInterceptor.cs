using CommunityToolkit.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Princz.Outbox.Persistence.EFCore;

/// <summary>
/// Adds pending messages to the same SaveChanges transaction as the application's entities.
/// Register via optionsBuilder.AddInterceptors(...). Prefer the context-bound overloads
/// when an async flow uses more than one DbContext.
/// </summary>
/// <param name="serializer">Serializes the pending messages at save.</param>
/// <param name="timeProvider">The clock the id check (<see cref="OutboxOptions.MaxIdClockSkew"/>) uses.</param>
/// <param name="maxIdClockSkew">Defaults to <see cref="OutboxOptions.DefaultMaxIdClockSkew"/>.</param>
/// <param name="maxIdAge">See <see cref="OutboxOptions.MaxIdAge"/>; null keeps only the 2020-01-01 floor.</param>
/// <param name="notifier">
/// Signalled once a save that added messages is committed: right after a save that EF commits itself, or when a
/// transaction started through the context commits. An enlisted <c>DbTransaction</c> committed outside EF gives no signal;
/// under a <c>TransactionScope</c> EF sees no transaction, so the signal comes at save, before the scope commits. Either
/// way those messages wait for the worker's poll.
/// </param>
public sealed class OutboxSaveChangesInterceptor(IOutboxSerializer serializer, TimeProvider timeProvider, TimeSpan? maxIdClockSkew = null,
    TimeSpan? maxIdAge = null, IOutboxNotifier? notifier = null) : SaveChangesInterceptor, IDbTransactionInterceptor
{
    // The chain's links are immutable so additions in a child ExecutionContext cannot mutate its parent.
    // Each entry has shared ownership: consuming it survives AsyncLocal value restoration.
    private static readonly AsyncLocal<PendingMessage?> Pending = new();
    private static readonly ConditionalWeakTable<DbContext, ContextPendingMessages> Contexts = new();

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
    /// </summary>
    public static void AddPendingMessage<T>(T message) where T : IOutboxEvent =>
        AddPendingMessage(typeof(T), message);

    /// <summary>Buffers a message by runtime type for the next save in this async flow.</summary>
    public static void AddPendingMessage(Type messageType, object message)
    {
        var id = ValidateMessage(messageType, message);
        Pending.Value = new PendingMessage(messageType, message, id, OutboxEventId.CurrentTraceParent(), TrimConsumedHead());
    }

    /// <summary>
    /// Buffers a message exclusively for <paramref name="dbContext"/>. Failed or canceled saves
    /// retain it for a retry on that same context; disposing the context abandons its pending work.
    /// <typeparamref name="T"/> must match the runtime type.
    /// </summary>
    public static void AddPendingMessage<T>(DbContext dbContext, T message) where T : IOutboxEvent =>
        AddPendingMessage(dbContext, typeof(T), message);

    /// <summary>Buffers a message by runtime type exclusively for the specified context.</summary>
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
            state.Pending.Add(new PendingEntry(messageType, message, id, OutboxEventId.CurrentTraceParent()));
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
        if (result.HasResult) NoteSuppressedSave(eventData.Context);
        else AddPendingMessages(eventData.Context);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (result.HasResult) NoteSuppressedSave(eventData.Context);
        else AddPendingMessages(eventData.Context);
        return ValueTask.FromResult(result);
    }

    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        SignalOrDefer(eventData.Context, FinishIfWritten(eventData.Context));
        return result;
    }

    public override ValueTask<int> SavedChangesAsync(
        SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        SignalOrDefer(eventData.Context, FinishIfWritten(eventData.Context));
        return ValueTask.FromResult(result);
    }

    public void TransactionCommitted(System.Data.Common.DbTransaction transaction, TransactionEndEventData eventData) =>
        SignalIfSavedIn(eventData);

    public Task TransactionCommittedAsync(System.Data.Common.DbTransaction transaction, TransactionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        SignalIfSavedIn(eventData);
        return Task.CompletedTask;
    }

    /// <summary>Signals now when EF committed the save itself; inside a transaction, when that transaction commits.</summary>
    private void SignalOrDefer(DbContext? context, int saved)
    {
        if (saved == 0 || _notifier is null) return;
        // ! EF passes the context to SavedChanges whenever it saved rows.
        if (context!.Database.CurrentTransaction is not { } transaction) Signal();
        else if (Contexts.TryGetValue(context, out var state))
            lock (state) state.SavedIn = transaction.TransactionId;
    }

    private void SignalIfSavedIn(TransactionEndEventData eventData)
    {
        if (_notifier is null || eventData.Context is not { } context || !Contexts.TryGetValue(context, out var state)) return;
        lock (state)
        {
            if (state.SavedIn != eventData.TransactionId) return;
            state.SavedIn = null;
        }
        Signal();
    }

    private void Signal()
    {
        // The rows are committed, so a notifier that throws must not fail the save.
        try
        {
            // ! Both callers checked the notifier.
            _notifier!.SignalNewMessages();
        }
        catch (Exception) { /* the poll still finds the rows */ }
    }

    // A save ends with one terminal callback: EF's SavedChanges or SaveChangesFailed event, or the interceptor's
    // SaveChangesCanceled. One exception: EF raises SavedChanges inside its try, so a SavedChanges handler that throws gives
    // SavedChanges and then SaveChangesFailed for one save (EF-2 of the 2026-11-23 review); the attempt sees both only when
    // the first did not end it (a suppressed-save swallow, or the EnclosingSaves keep). The events, not the interceptor's
    // SaveChangesFailed, carry failure: EF raises the event for every failure inside its try (a concurrency exception
    // reaches only the event), and handling both would end one save twice.
    // A throw before that try (a later interceptor's SavingChanges, DetectChanges) reaches nothing and leaves the attempt
    // open until the context's next save ends it (AddPendingMessages, owner decision A-3).
    private void OnSavedChanges(object? sender, SavedChangesEventArgs e)
    {
        var context = (DbContext)sender!;
        SignalOrDefer(context, EndSave(context, e));
    }

    // A failure after EF wrote and committed the rows (an earlier interceptor that throws from SavedChanges) ends the
    // attempt as saved, so it signals like a save.
    private void OnSaveChangesFailed(object? sender, SaveChangesFailedEventArgs e)
    {
        var context = (DbContext)sender!;
        SignalOrDefer(context, EndSave(context, saved: null));
    }

    public override void SaveChangesCanceled(DbContextEventData eventData) =>
        SignalOrDefer(eventData.Context, EndSave(eventData.Context, saved: null));

    public override Task SaveChangesCanceledAsync(DbContextEventData eventData, CancellationToken cancellationToken = default)
    {
        SignalOrDefer(eventData.Context, EndSave(eventData.Context, saved: null));
        return Task.CompletedTask;
    }

    private void AddPendingMessages(DbContext? dbContext)
    {
        if (dbContext is not IOutboxDbContext outboxContext)
            return;

        var ambientHead = TrimConsumedHead();
        if (!Contexts.TryGetValue(dbContext, out var state))
        {
            if (ambientHead is null)
                return;
            state = Contexts.GetValue(dbContext, static context => new ContextPendingMessages(context.ContextId));
        }
        // An attempt still open here was either written or not. Written (its rows are Unchanged): an interceptor registered
        // before this one saves again from its SavedChanges (audit interceptors do), after EF accepted the rows and before
        // this SavedChanges ran; end it as saved. Not written: EF called nothing back for a throw before its try (a later
        // interceptor's SavingChanges, DetectChanges, an app SaveChangesFailed handler that throws first); end it as failed,
        // which releases its ambient claims, detaches its entities and keeps the bound entries, before the empty-save return.
        // A save that an earlier interceptor answered never gets here: SavingChanges counts it instead (NoteSuppressedSave).
        // ponytail: with acceptAllChangesOnSuccess false (entities stay Added after a real save) a nested save still ends the
        // outer attempt as failed; EF then inserts every Added row again and fails with 23505 (a known limit).
        // A save that is about to end an open attempt as not written first prepares the row of every message it would take
        // instead. A message without a usable row then fails this save before the outer attempt is undone, and the outer save
        // still writes its rows (R-4). The attempt below is built from these rows, so no serializer, type lookup or correlation
        // getter runs once the outer attempt is gone.
        // ponytail: the application's ChangeTracker handlers still run once the outer attempt is ended: StateChanged when its
        // rows are detached, Tracking and Tracked when the new rows are added. One that throws there loses the outer rows;
        // restore the outer attempt if that shows up.
        SaveAttempt? unwritten;
        List<PendingEntry>? bound = null;
        lock (state)
        {
            state.ResetForLease(dbContext.ContextId);
            unwritten = state.Attempt is { } current && !IsWritten(state) ? current : null;
            if (unwritten is not null) bound = [.. state.Pending];
        }
        // ! Set together with unwritten.
        var prepared = unwritten is null ? null : PrepareRows(dbContext, bound!, ambientHead, unwritten);

        var healedSaved = 0;
        var enclosingSaves = 0;
        lock (state)
        {
            state.ResetForLease(dbContext.ContextId);
            // The attempt these rows replace ended or was written in the meantime, and may have taken their messages with it.
            if (!ReferenceEquals(state.Attempt, unwritten) || IsWritten(state)) prepared = null;
            if (state.Attempt is { } open)
            {
                var written = IsWritten(state);
                if (!written) enclosingSaves = open.EnclosingSaves + 1;
                healedSaved = FinishSave(dbContext, succeeded: written);
            }
        }
        // The outer save's own SavedChanges now finds no attempt, so its signal is sent here.
        SignalOrDefer(dbContext, healedSaved);

        SaveAttempt attempt;
        List<OutboxMessageEntity>? rows = null;
        lock (state)
        {
            state.ResetForLease(dbContext.ContextId);
            if (state.Pending.Count == 0 && ambientHead is null)
                return;
            // Sized for every candidate, so neither list grows while the save runs.
            var capacity = state.Pending.Count;
            for (var node = ambientHead; node is not null; node = node.Previous)
                capacity++;
            attempt = new SaveAttempt(capacity);
            // The bound entries are copied, not referenced: an add during the save may grow the list. They are claimed by
            // their count, which stays a prefix because only this attempt's end or a new lease removes entries.
            if (prepared is null)
            {
                attempt.Messages.AddRange(state.Pending);
                attempt.BoundCount = state.Pending.Count;

                // The chain runs newest first; the claimed part is reversed so the rows keep their add order.
                for (var node = ambientHead; node is not null; node = node.Previous)
                    attempt.Claim(node);
                attempt.Messages.Reverse(attempt.BoundCount, attempt.Messages.Count - attempt.BoundCount);
            }
            else
            {
                // Only prepared messages are claimed. One added, or released by another save, since then waits for the next
                // save; an ambient one that another save has claimed since then is that save's.
                rows = new List<OutboxMessageEntity>(prepared.Count);
                foreach (var (message, node, row) in prepared)
                {
                    if (node is null)
                    {
                        attempt.Messages.Add(message);
                        attempt.BoundCount++;
                    }
                    else if (!attempt.Claim(node))
                    {
                        continue;
                    }
                    rows.Add(row);
                }
            }
            if (attempt.Messages.Count == 0)
                return;
            state.Attempt = attempt;
            attempt.EnclosingSaves = enclosingSaves;
            attempt.OnFailed = _onSaveChangesFailed ??= OnSaveChangesFailed;
            dbContext.SaveChangesFailed += attempt.OnFailed;
            attempt.OnSaved = _onSavedChanges ??= OnSavedChanges;
            dbContext.SavedChanges += attempt.OnSaved;
        }

        try
        {
            if (rows is null)
            {
                var now = _timeProvider.GetUtcNow();
                // The time check needs the clock, so it runs here, at save; the add overloads check only for an empty id.
                foreach (var item in attempt.Messages)
                    OutboxMessageIds.EnsureTimeOrdered(item.Id, now, _maxIdClockSkew, _maxIdAge);
            }
            for (var i = 0; i < attempt.Messages.Count; i++)
            {
                var entity = rows is null ? CreateRow(attempt.Messages[i]) : rows[i];
                // Register before tracking so a tracking error also releases every created entity.
                attempt.AddedMessages.Add(entity);
                var entry = outboxContext.OutboxMessages.Add(entity);
                state.AttemptEntry ??= entry;
            }
        }
        catch
        {
            FinishSave(dbContext, succeeded: false);
            throw;
        }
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
            CorrelationId = OutboxEventId.CorrelationOf(item.Message),
        };
    }

    /// <summary>
    /// The rows of the messages a save that ends <paramref name="replaced"/> can take, in add order: the bound entries, then
    /// the ambient messages that are free or claimed by <paramref name="replaced"/>, which ending it releases. Throws what
    /// building the attempt would throw, an id that the context could not track included. Claims and tracks nothing.
    /// </summary>
    private List<PreparedRow> PrepareRows(DbContext dbContext, List<PendingEntry> bound, PendingMessage? ambientHead, SaveAttempt replaced)
    {
        var now = _timeProvider.GetUtcNow();
        var prepared = new List<PreparedRow>(bound.Count);
        var ids = new HashSet<Guid>(bound.Count);
        foreach (var item in bound)
            Prepare(item, null);
        for (var node = ambientHead; node is not null; node = node.Previous)
        {
            if (node.IsAvailableTo(replaced) && node.Message is { } message)
                Prepare(new PendingEntry(node.MessageType, message, node.Id, node.TraceParent), node);
        }
        // The chain runs newest first.
        prepared.Reverse(bound.Count, prepared.Count - bound.Count);

        // The replaced attempt's own rows are detached before these are added, and EF lets a row take the id of one it deletes.
        var detached = new HashSet<OutboxMessageEntity>(replaced.AddedMessages, ReferenceEqualityComparer.Instance);
        foreach (var entry in dbContext.ChangeTracker.Entries<OutboxMessageEntity>())
        {
            if (entry.State != EntityState.Deleted && ids.Contains(entry.Entity.Id) && !detached.Contains(entry.Entity))
                ThrowDuplicateId(entry.Entity.Id);
        }
        return prepared;

        void Prepare(in PendingEntry item, PendingMessage? node)
        {
            OutboxMessageIds.EnsureTimeOrdered(item.Id, now, _maxIdClockSkew, _maxIdAge);
            if (!ids.Add(item.Id)) ThrowDuplicateId(item.Id);
            prepared.Add(new PreparedRow(item, node, CreateRow(item)));
        }
    }

    private static void ThrowDuplicateId(Guid id) => ThrowHelper.ThrowInvalidOperationException(
        $"The context already has an outbox message with id {id}. Give every event its own id, for example Guid.CreateVersion7().");

    /// <summary>True when EF wrote and accepted the attempt's rows. One save writes all of them or none, so the first decides.</summary>
    private static bool IsWritten(ContextPendingMessages state) => state.AttemptEntry is { State: EntityState.Unchanged };

    // A save that an earlier interceptor answered writes nothing, and EF still ends it with one callback. While an attempt
    // is open that callback is not the attempt's own, so it is counted here and swallowed in EndSave.
    // ponytail: a later interceptor that throws in SavingChanges of that suppressed save leaves the count one too high; the
    // attempt's own callback is then swallowed, which still ends it as saved on evidence and otherwise leaves it to the
    // context's next save. Track save frames if that shows up.
    private static void NoteSuppressedSave(DbContext? dbContext)
    {
        if (dbContext is null || !Contexts.TryGetValue(dbContext, out var state)) return;
        lock (state)
        {
            state.ResetForLease(dbContext.ContextId);
            if (state.Attempt is { } attempt) attempt.SuppressedSaves++;
        }
    }

    /// <summary>Ends the attempt as saved when EF has written its rows; otherwise leaves it for the save's terminal callback.</summary>
    private static int FinishIfWritten(DbContext? dbContext)
    {
        if (dbContext is null || !Contexts.TryGetValue(dbContext, out var state)) return 0;
        lock (state) return state.Attempt is { } attempt && IsWritten(state) ? FinishSave(dbContext, succeeded: true) : 0;
    }

    /// <summary>
    /// A save's terminal callback: EF's SavedChanges or SaveChangesFailed event, or a cancellation. <paramref name="saved"/> is
    /// null for a failure. Saved needs evidence: the rows are Unchanged, or the save kept them Added on purpose
    /// (acceptAllChangesOnSuccess false) and reports at least as many saved entities as the attempt added.
    /// </summary>
    private static int EndSave(DbContext? dbContext, SavedChangesEventArgs? saved)
    {
        if (dbContext is null || !Contexts.TryGetValue(dbContext, out var state)) return 0;
        lock (state)
        {
            if (state.Attempt is not { } attempt) return 0;
            var written = IsWritten(state);
            if (attempt.SuppressedSaves > 0)
            {
                attempt.SuppressedSaves--;
                return written ? FinishSave(dbContext, succeeded: true) : 0;
            }
            // ponytail: with acceptAllChangesOnSuccess false a suppressor that returns a count this large still looks like a
            // save; nothing in EF's callbacks tells the two apart.
            written |= saved is { AcceptAllChangesOnSuccess: false } && saved.EntitiesSavedCount >= attempt.AddedMessages.Count;
            // The save that built this attempt took it over from one that may still write (a nested save inside that save's
            // SavingChanges). Its rows stay tracked for that save; each nested level that fails uses up one.
            // ponytail: a save that threw before EF's try has no callback and stays counted, so the failure of a later retry, or
            // of the save around it, keeps the claims until the context's next save instead of releasing them at once. The
            // callbacks cannot tell that from a nested failure with a save still to write, where releasing loses the messages.
            if (!written && attempt.EnclosingSaves > 0)
            {
                attempt.EnclosingSaves--;
                return 0;
            }
            return FinishSave(dbContext, written);
        }
    }

    /// <summary>Ends the save attempt; returns how many messages it saved (0 when it failed or had none).</summary>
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
            saved = succeeded ? attempt.Messages.Count : 0;
            state.Attempt = null;
            state.AttemptEntry = null;
            if (attempt.OnFailed is { } onFailed) dbContext.SaveChangesFailed -= onFailed;
            if (attempt.OnSaved is { } onSaved) dbContext.SavedChanges -= onSaved;
            foreach (var node in attempt.Ambient)
            {
                if (succeeded)
                    node.Complete(attempt);
                else
                    node.Release(attempt);
            }
            if (succeeded)
            {
                // Saved, not necessarily committed: an enclosing transaction may still roll back.
                OutboxInstrumentation.MessagesEnqueued.Add(attempt.Messages.Count);
                state.Pending.RemoveRange(0, attempt.BoundCount);
            }
            else
            {
                foreach (var message in attempt.AddedMessages)
                    dbContext.Entry(message).State = EntityState.Detached;
            }
        }
        Pending.Value = TrimConsumedHead();
        return saved;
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
        /// <summary>The transaction that holds saved, not yet committed messages; its commit signals the notifier.</summary>
        public Guid? SavedIn { get; set; }

        public void ResetForLease(DbContextId currentContextId)
        {
            if (_contextId == currentContextId)
                return;

            // A pooled DbContext instance is reused; its lease identifies the logical owner.
            // Abandon explicit work from a disposed lease and release any ambient snapshot.
            if (Attempt is { } attempt)
            {
                foreach (var node in attempt.Ambient)
                    node.Release(attempt);
            }

            Pending.Clear();
            Attempt = null;
            AttemptEntry = null;
            SavedIn = null;
            _contextId = currentContextId;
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
        /// replaced had, because the save that owned that one may be running around this one.
        /// </summary>
        public int EnclosingSaves { get; set; }
        /// <summary>The DbContext.SavedChanges handler, kept to unsubscribe it.</summary>
        public EventHandler<SavedChangesEventArgs>? OnSaved { get; set; }
        /// <summary>The DbContext.SaveChangesFailed handler, kept to unsubscribe it.</summary>
        public EventHandler<SaveChangesFailedEventArgs>? OnFailed { get; set; }

        public bool Claim(PendingMessage node)
        {
            if (!node.TryClaim(this))
                return false;
            Ambient.Add(node);
            // ! A node this attempt claimed keeps its payload until the attempt completes it.
            Messages.Add(new PendingEntry(node.MessageType, node.Message!, node.Id, node.TraceParent));
            return true;
        }
    }

    /// <summary>A buffered message. TraceParent is the traceparent of the Activity recorded when it was added.</summary>
    private readonly record struct PendingEntry(Type MessageType, object Message, Guid Id, string? TraceParent);

    /// <summary>A message's row, built before the attempt it replaces is ended. Node is null for a context-bound message.</summary>
    private readonly record struct PreparedRow(PendingEntry Message, PendingMessage? Node, OutboxMessageEntity Row);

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

        public bool TryClaim(SaveAttempt owner) => Interlocked.CompareExchange(ref _owner, owner, null) is null;

        /// <summary>Free, or claimed by <paramref name="owner"/>: a save that ends that attempt can take it.</summary>
        public bool IsAvailableTo(SaveAttempt owner) => Volatile.Read(ref _owner) is var current
            && (current is null || ReferenceEquals(current, owner));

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
