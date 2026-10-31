namespace Princz.Outbox.Outbox.UnitOfWork
{
    public interface IOutboxUnitOfWorkProvider
    {
        ValueTask<IOutboxUnitOfWork> CreateUnitOfWork();
    }
}
