
namespace Princz.Outbox
{
    public interface IOutboxUnitOfWork : IAsyncDisposable
    {
        void AddOutboxMessage<TK>(TK message) where TK : IOutboxEvent;

        ValueTask CommitAsync(CancellationToken ct = default);
    }
}
