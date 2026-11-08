using Princz.Outbox.Outbox.Interface;
using Princz.Outbox.Serialization;
using Princz.Outbox.Utils;
using Microsoft.EntityFrameworkCore;

namespace Princz.Outbox.Outbox.Database
{
    [Obsolete("A second write path used only by tests. Write through IOutboxUnitOfWork or OutboxSaveChangesInterceptor. Removed in 2.0.")]
    public sealed class OutboxDbService<T>(IDbContextFactory<T> dbContextFactory, IOutboxSerializer outboxSerializer, TimeProvider timeProvider) : IOutboxDbService<T> where T : DbContext
    {
        public T CreateDbContext() => dbContextFactory.CreateDbContext();


        public OutboxMessageEntity CreateOutboxMessageObject<TK>(DbContext dbContext, TK message) where TK : IOutboxEvent
        {
            return new OutboxMessageEntity()
            {
                Id = OutboxEventId.Of(message),
                OccurredOnUtc = timeProvider.GetUtcNow().UtcDateTime,
                TypeId = MessageTypeHelper.GetIdFromType<TK>(),
                Content = outboxSerializer.Serialize(message)
            };
        }

        public OutboxMessageEntity AddOutboxMessage<TK>(DbContext dbContext, TK message) where TK : IOutboxEvent
        {
            var outboxMessage = CreateOutboxMessageObject(dbContext, message);
            dbContext.Set<OutboxMessageEntity>().Add(outboxMessage);
            return outboxMessage;
        }
    }
}
