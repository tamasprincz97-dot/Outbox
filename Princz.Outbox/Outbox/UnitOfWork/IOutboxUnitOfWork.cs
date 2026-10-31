using Princz.Outbox.Outbox.Interface;

namespace Princz.Outbox.Outbox.UnitOfWork
{
    public interface IOutboxUnitOfWork : IAsyncDisposable
    {
        void AddOutboxMessage<TK>(TK message) where TK : IOutboxEvent;

        Task CommitAsync(CancellationToken ct = default);
    }
}
