namespace Princz.Outbox.Outbox.UnitOfWork
{
    public interface IOutboxUnitOfWorkProvider
    {
        /// <summary>Opens a connection and begins the transaction the unit of work commits with.</summary>
        ValueTask<IOutboxUnitOfWork> CreateUnitOfWorkAsync(CancellationToken ct = default);
    }
}
