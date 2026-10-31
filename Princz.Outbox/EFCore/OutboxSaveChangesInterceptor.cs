using Princz.Outbox.Outbox.Database;
using Princz.Outbox.Outbox.Interface;
using Princz.Outbox.Outbox.OutboxMessage.GenerateOutboxMessageId;
using Princz.Outbox.Serialization;
using Princz.Outbox.Utils;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Princz.Outbox.EFCore
{
    /// <summary>
    /// EF Core SaveChanges interceptor that auto-inserts pending outbox messages
    /// into the outbox table within the same SaveChanges transaction.
    /// Register via: optionsBuilder.AddInterceptors(sp.GetRequiredService&lt;OutboxSaveChangesInterceptor&gt;())
    /// </summary>
    public sealed class OutboxSaveChangesInterceptor : SaveChangesInterceptor
    {
        // Thread/async-local buffer: each async call chain gets its own pending list
        private static readonly AsyncLocal<List<OutboxPendingMessage>?> _pending = new();
        private static readonly AsyncLocal<Dictionary<DbContext, List<OutboxMessageEntity>>?> _addedMessages = new();

        private readonly IOutboxSerializer _serializer;
        private readonly TimeProvider _timeProvider;
        private readonly IOutboxMessageIdGenerator _idGenerator;

        public OutboxSaveChangesInterceptor(IOutboxSerializer serializer, TimeProvider timeProvider, IOutboxMessageIdGenerator idGenerator)
        {
            _serializer = serializer;
            _timeProvider = timeProvider;
            _idGenerator = idGenerator;
        }

        /// <summary>Buffer an outbox message to be inserted on the next SaveChanges.</summary>
        public static void AddPendingMessage<T>(T message) where T : IOutboxEvent
        {
            _pending.Value ??= new List<OutboxPendingMessage>();
            _pending.Value.Add(new OutboxPendingMessage(typeof(T), message));
        }

        /// <summary>
        /// Buffer an outbox message by runtime type to be inserted on the next SaveChanges.
        /// Used by producers that route generically off a set of outbox-enabled types.
        /// </summary>
        /// <param name="messageType">The runtime type to persist the message under.</param>
        /// <param name="message">The message instance; must implement <see cref="IOutboxEvent"/>.</param>
        /// <exception cref="ArgumentNullException"><paramref name="messageType"/> or <paramref name="message"/> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="message"/> does not implement <see cref="IOutboxEvent"/>.</exception>
        public static void AddPendingMessage(Type messageType, object message)
        {
            ArgumentNullException.ThrowIfNull(messageType);
            ArgumentNullException.ThrowIfNull(message);

            if (message is not IOutboxEvent)
                throw new ArgumentException($"Message of type '{message.GetType().FullName}' must implement {nameof(IOutboxEvent)}.", nameof(message));

            _pending.Value ??= new List<OutboxPendingMessage>();
            _pending.Value.Add(new OutboxPendingMessage(messageType, message));
        }

        public override InterceptionResult<int> SavingChanges(
            DbContextEventData eventData, InterceptionResult<int> result)
        {
            AddPendingMessages(eventData);
            return result;
        }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            AddPendingMessages(eventData);
            return ValueTask.FromResult(result);
        }

        public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
        {
            ClearPendingMessagesIfFlushed(eventData.Context);
            return result;
        }

        public override ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            ClearPendingMessagesIfFlushed(eventData.Context);
            return ValueTask.FromResult(result);
        }

        public override void SaveChangesFailed(DbContextErrorEventData eventData)
        {
            DetachAddedMessages(eventData.Context);
        }

        public override Task SaveChangesFailedAsync(
            DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
        {
            DetachAddedMessages(eventData.Context);
            return Task.CompletedTask;
        }

        private void AddPendingMessages(DbContextEventData eventData)
        {
            var pending = _pending.Value;
            // Match on the interface, not the concrete OutboxDbContext, so the interceptor also works
            // for a "bring-your-own-DbContext" that implements IOutboxDbContext (via AddOutboxEntities)
            // without deriving from OutboxDbContext. The context is always also a DbContext.
            if (pending is not { Count: > 0 } || eventData.Context is not IOutboxDbContext outboxCtx)
                return;

            var dbContext = (DbContext)outboxCtx;
            var now = _timeProvider.GetUtcNow();
            var addedMessages = GetAddedMessages(dbContext);
            foreach (var item in pending)
            {
                var content = _serializer.Serialize(item.Message, item.MessageType);
                var id = _idGenerator.GenerateNewMessageId(now);
                var entity = new OutboxMessageEntity
                {
                    Id = id,
                    OccurredOnUtc = now.UtcDateTime,
                    TypeId = MessageTypeHelper.GetIdFromType(item.MessageType),
                    Content = content,
                };

                outboxCtx.OutboxMessages.Add(entity);
                addedMessages.Add(entity);
            }
        }

        private static List<OutboxMessageEntity> GetAddedMessages(DbContext dbContext)
        {
            var messagesByContext = _addedMessages.Value ??= [];
            if (!messagesByContext.TryGetValue(dbContext, out var messages))
            {
                messages = [];
                messagesByContext.Add(dbContext, messages);
            }

            return messages;
        }

        private static void ClearPendingMessagesIfFlushed(DbContext? dbContext)
        {
            if (dbContext is null)
                return;

            if (_addedMessages.Value?.Remove(dbContext) == true)
                _pending.Value = null;
        }

        private static void DetachAddedMessages(DbContext? dbContext)
        {
            if (dbContext is null)
                return;

            var messagesByContext = _addedMessages.Value;
            if (messagesByContext is null || !messagesByContext.Remove(dbContext, out var messages) || messages is null)
                return;

            foreach (var message in messages)
            {
                var entry = dbContext.Entry(message);
                if (entry.State != EntityState.Detached)
                    entry.State = EntityState.Detached;
            }
        }
    }

    internal sealed record OutboxPendingMessage(Type MessageType, object Message);
}
