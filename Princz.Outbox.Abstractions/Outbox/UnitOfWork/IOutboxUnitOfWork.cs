
namespace Princz.Outbox;

public interface IOutboxUnitOfWork : IAsyncDisposable
{
    /// <summary>Adds an event using its concrete type. <typeparamref name="TK"/> must match the event's runtime type.</summary>
    /// <exception cref="ArgumentException">The event was passed through a different type, such as a base class or interface.</exception>
    void AddOutboxMessage<TK>(TK message) where TK : IOutboxEvent;

    ValueTask CommitAsync(CancellationToken ct = default);
}
