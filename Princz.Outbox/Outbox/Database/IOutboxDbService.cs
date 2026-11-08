using Princz.Outbox.Outbox.Interface;
using Microsoft.EntityFrameworkCore;

namespace Princz.Outbox.Outbox.Database
{
    [Obsolete("A second write path used only by tests. Write through IOutboxUnitOfWork or OutboxSaveChangesInterceptor. Removed in 2.0.")]
    public interface IOutboxDbService<T> where T : DbContext
    {
        OutboxMessageEntity AddOutboxMessage<TK>(DbContext dbContext, TK message) where TK : IOutboxEvent;
        T CreateDbContext();
        OutboxMessageEntity CreateOutboxMessageObject<TK>(DbContext dbContext, TK message) where TK : IOutboxEvent;
    }
}
