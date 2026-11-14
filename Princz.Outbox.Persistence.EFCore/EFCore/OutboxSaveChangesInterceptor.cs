using CommunityToolkit.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Princz.Outbox.Persistence.EFCore
{
    /// <summary>
    /// Adds pending messages to the same SaveChanges transaction as the application's entities.
    /// Register via optionsBuilder.AddInterceptors(...). Prefer the context-bound overloads
    /// when an async flow uses more than one DbContext.
    /// </summary>
    public sealed class OutboxSaveChangesInterceptor : SaveChangesInterceptor, IDbTransactionInterceptor
    {
        // The chain's links are immutable so additions in a child ExecutionContext cannot mutate its parent.
        // Each entry has shared ownership: consuming it survives AsyncLocal value restoration.
        private static readonly AsyncLocal<PendingMessage?> Pending = new();
        private static readonly ConditionalWeakTable<DbContext, ContextPendingMessages> Contexts = new();

        private readonly IOutboxSerializer _serializer;
        private readonly TimeProvider _timeProvider;
        private readonly TimeSpan _maxIdClockSkew;
        private readonly TimeSpan? _maxIdAge;
        private readonly IOutboxNotifier? _notifier;

        /// <param name="serializer">Serializes the pending messages at save.</param>
        /// <param name="timeProvider">The clock the id check (<see cref="OutboxOptions.MaxIdClockSkew"/>) uses.</param>
        /// <param name="maxIdClockSkew">Defaults to <see cref="OutboxOptions.DefaultMaxIdClockSkew"/>.</param>
        /// <param name="maxIdAge">See <see cref="OutboxOptions.MaxIdAge"/>; null keeps only the 2020-01-01 floor.</param>
        /// <param name="notifier">
        /// Signalled once a save that added messages is committed: right after a save that EF commits itself, or when a
        /// transaction started through the context commits. A transaction that is committed outside EF (an enlisted
        /// <c>DbTransaction</c>, a <c>TransactionScope</c>) gives no signal, so its messages wait for the worker's poll.
        /// </param>
        public OutboxSaveChangesInterceptor(IOutboxSerializer serializer, TimeProvider timeProvider, TimeSpan? maxIdClockSkew = null,
            TimeSpan? maxIdAge = null, IOutboxNotifier? notifier = null)
        {
            _notifier = notifier;
            _serializer = serializer;
            _timeProvider = timeProvider;
            _maxIdClockSkew = maxIdClockSkew ?? OutboxOptions.DefaultMaxIdClockSkew;
            _maxIdAge = maxIdAge;
        }

        /// <summary>
        /// Buffers a message for the next outbox-enabled context saved in this async flow.
        /// Inherited messages are consumed once; additions in a child flow stay in that child.
        /// Use the context-bound overload to select a particular context.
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
                state.Pending.Add(new PendingMessage(messageType, message, id, OutboxEventId.CurrentTraceParent(), previous: null));
            }
        }

        /// <summary>Returns the message's id, read once here so a retried save writes the same row id.</summary>
        private static Guid ValidateMessage(Type messageType, object message)
        {
            ArgumentNullException.ThrowIfNull(messageType);
            ArgumentNullException.ThrowIfNull(message);
            if (message is not IOutboxEvent outboxEvent)
                return ThrowHelper.ThrowArgumentException<Guid>(nameof(message), $"Message of type '{message.GetType().FullName}' must implement {nameof(IOutboxEvent)}.");
            if (!messageType.IsInstanceOfType(message))
                ThrowHelper.ThrowArgumentException(nameof(message), "The message must be assignable to its declared message type.");
            return OutboxEventId.Of(outboxEvent);
        }

        public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
        {
            if (!result.HasResult)
                AddPendingMessages(eventData.Context);
            return result;
        }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!result.HasResult)
                AddPendingMessages(eventData.Context);
            return ValueTask.FromResult(result);
        }

        public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
        {
            SignalOrDefer(eventData.Context, FinishSave(eventData.Context, succeeded: true));
            return result;
        }

        public override ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            SignalOrDefer(eventData.Context, FinishSave(eventData.Context, succeeded: true));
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
            // The rows are committed, so a notifier that throws must not fail the save; the poll still finds them.
            try { _notifier!.SignalNewMessages(); } catch (Exception) { }
        }

        public override void SaveChangesFailed(DbContextErrorEventData eventData) =>
            FinishSave(eventData.Context, succeeded: false);

        public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
        {
            FinishSave(eventData.Context, succeeded: false);
            return Task.CompletedTask;
        }

        public override void SaveChangesCanceled(DbContextEventData eventData) =>
            FinishSave(eventData.Context, succeeded: false);

        public override Task SaveChangesCanceledAsync(DbContextEventData eventData, CancellationToken cancellationToken = default)
        {
            FinishSave(eventData.Context, succeeded: false);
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
            SaveAttempt attempt;
            lock (state)
            {
                state.ResetForLease(dbContext.ContextId);
                if (state.Attempt is not null)
                    ThrowHelper.ThrowInvalidOperationException("An outbox SaveChanges operation is already in progress on this context.");
                if (state.Pending.Count == 0 && ambientHead is null)
                    return;
                // Sized for every candidate, so neither list grows while the save runs.
                var capacity = state.Pending.Count;
                for (var node = ambientHead; node is not null; node = node.Previous)
                    capacity++;
                attempt = new SaveAttempt(capacity);
                foreach (var pending in state.Pending)
                    attempt.Claim(pending);

                // The chain runs newest first; the claimed part is reversed so the rows keep their add order.
                var ambientStart = attempt.Messages.Count;
                for (var node = ambientHead; node is not null; node = node.Previous)
                    attempt.Claim(node);
                attempt.Messages.Reverse(ambientStart, attempt.Messages.Count - ambientStart);
                if (attempt.Messages.Count == 0)
                    return;
                state.Attempt = attempt;
            }

            try
            {
                var now = _timeProvider.GetUtcNow();
                var format = _serializer.Format;
                // The time check needs the clock, so it runs here, at save; the add overloads check only for an empty id.
                foreach (var item in attempt.Messages)
                    OutboxMessageIds.EnsureTimeOrdered(item.Id, now, _maxIdClockSkew, _maxIdAge);
                foreach (var item in attempt.Messages)
                {
                    var (content, encoding) = _serializer.Serialize(item.Message!, item.MessageType);
                    var entity = new OutboxMessageEntity
                    {
                        Id = item.Id,
                        TypeId = MessageTypeHelper.GetIdFromType(item.MessageType),
                        Content = content,
                        ContentFormat = format,
                        ContentEncoding = encoding,
                        // Captured when the message was added, which is its enqueue: the save may run under another Activity.
                        TraceParent = item.TraceParent,
                        CorrelationId = OutboxEventId.CorrelationOf(item.Message),
                    };
                    // Register before tracking so a tracking error also releases every created entity.
                    attempt.AddedMessages.Add(entity);
                    outboxContext.OutboxMessages.Add(entity);
                }
            }
            catch
            {
                FinishSave(dbContext, succeeded: false);
                throw;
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
                foreach (var pending in attempt.Messages)
                {
                    if (succeeded)
                        pending.Complete(attempt);
                    else
                        pending.Release(attempt);
                }
                if (succeeded)
                {
                    // Saved, not necessarily committed: an enclosing transaction may still roll back.
                    OutboxInstrumentation.MessagesEnqueued.Add(attempt.Messages.Count);
                    state.Pending.RemoveAll(static item => item.IsConsumed);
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
            public List<PendingMessage> Pending { get; } = [];
            public SaveAttempt? Attempt { get; set; }
            /// <summary>The transaction that holds saved, not yet committed messages; its commit signals the notifier.</summary>
            public Guid? SavedIn { get; set; }

            public void ResetForLease(DbContextId currentContextId)
            {
                if (_contextId == currentContextId)
                    return;

                // A pooled DbContext instance is reused; its lease identifies the logical owner.
                // Abandon explicit work from a disposed lease and release any ambient snapshot.
                if (Attempt is { } attempt)
                    foreach (var pending in attempt.Messages)
                        pending.Release(attempt);
                Pending.Clear();
                Attempt = null;
                SavedIn = null;
                _contextId = currentContextId;
            }
        }

        private sealed class SaveAttempt(int capacity)
        {
            public List<PendingMessage> Messages { get; } = new(capacity);
            public List<OutboxMessageEntity> AddedMessages { get; } = new(capacity);

            public void Claim(PendingMessage pending)
            {
                if (pending.TryClaim(this))
                    Messages.Add(pending);
            }
        }

        /// <summary>
        /// A buffered message, one object per message. An ambient one is also a link of the flow's chain (<see cref="Previous"/>);
        /// a context-bound one has none. TraceParent is the traceparent of the Activity recorded when it was added.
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
}
