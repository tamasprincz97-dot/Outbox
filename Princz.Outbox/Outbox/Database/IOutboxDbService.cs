using Princz.Outbox.Outbox.Interface;
using Microsoft.EntityFrameworkCore;

namespace Princz.Outbox.Outbox.Database
{
    public interface IOutboxDbService<T> where T : DbContext
    {
        OutboxMessageEntity AddOutboxMessage<TK>(DbContext dbContext, TK message) where TK : IOutboxEvent;
        T CreateDbContext();
        OutboxMessageEntity CreateOutboxMessageObject<TK>(DbContext dbContext, TK message) where TK : IOutboxEvent;
    }
}
